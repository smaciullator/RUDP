//! Bech32 (BIP-173, checksum const 1 — quello usato dalle chiavi Nostr `npub`/`nsec`).
//!
//! Implementato qui invece di prendere una dipendenza: sono ~80 righe, la specifica e' chiusa e
//! l'unico requisito e' essere bit-compatibile con l'implementazione C# (`RUDP/Cryptography/Bech32.cs`).

const CHARSET: &[u8; 32] = b"qpzry9x8gf2tvdw0s3jn54khce6mua7l";

const GENERATOR: [u32; 5] = [
    0x3b6a_57b2,
    0x2650_8e6d,
    0x1ea1_19fa,
    0x3d42_33dd,
    0x2a14_62b3,
];

fn polymod(values: &[u8]) -> u32 {
    let mut chk: u32 = 1;
    for &v in values {
        let top = chk >> 25;
        chk = ((chk & 0x01ff_ffff) << 5) ^ (v as u32);
        for (i, g) in GENERATOR.iter().enumerate() {
            if (top >> i) & 1 == 1 {
                chk ^= g;
            }
        }
    }
    chk
}

fn hrp_expand(hrp: &str) -> Vec<u8> {
    let mut out = Vec::with_capacity(hrp.len() * 2 + 1);
    out.extend(hrp.bytes().map(|b| b >> 5));
    out.push(0);
    out.extend(hrp.bytes().map(|b| b & 0x1f));
    out
}

fn create_checksum(hrp: &str, data: &[u8]) -> [u8; 6] {
    let mut values = hrp_expand(hrp);
    values.extend_from_slice(data);
    values.extend_from_slice(&[0u8; 6]);
    let polymod = polymod(&values) ^ 1;
    let mut out = [0u8; 6];
    for (i, o) in out.iter_mut().enumerate() {
        *o = ((polymod >> (5 * (5 - i))) & 0x1f) as u8;
    }
    out
}

fn chars_to_bytes(s: &str) -> Option<Vec<u8>> {
    let mut out = Vec::with_capacity(s.len());
    for c in s.bytes() {
        let idx = CHARSET.iter().position(|&x| x == c)?;
        out.push(idx as u8);
    }
    Some(out)
}

fn convert_bits(data: &[u8], from: u32, to: u32, pad: bool) -> Option<Vec<u8>> {
    let mut acc: u32 = 0;
    let mut bits: u32 = 0;
    let max_out = (1u32 << to) - 1;
    let mut out = Vec::with_capacity(data.len() * from as usize / to as usize + 1);

    for &value in data {
        if (value as u32) >> from != 0 {
            return None;
        }
        acc = (acc << from) | value as u32;
        bits += from;
        while bits >= to {
            bits -= to;
            out.push(((acc >> bits) & max_out) as u8);
        }
    }

    if pad {
        if bits > 0 {
            out.push(((acc << (to - bits)) & max_out) as u8);
        }
    } else if bits >= from || ((acc << (to - bits)) & max_out) != 0 {
        return None;
    }
    Some(out)
}

/// Codifica `data` (byte) con l'HRP dato, lowercase.
pub fn encode(hrp: &str, data: &[u8]) -> String {
    let base5 = convert_bits(data, 8, 5, true).expect("input a 8 bit");
    let checksum = create_checksum(hrp, &base5);
    let mut s = String::with_capacity(hrp.len() + 1 + base5.len() + 6);
    s.push_str(hrp);
    s.push('1');
    for v in base5.iter().chain(checksum.iter()) {
        s.push(CHARSET[*v as usize] as char);
    }
    s
}

/// Decodifica una stringa bech32 e ritorna (hrp, data in byte).
pub fn decode(s: &str) -> Option<(String, Vec<u8>)> {
    if s.len() > 90 || s.is_empty() {
        return None;
    }
    if s.bytes().any(|b| !(33..=126).contains(&b)) {
        return None;
    }
    // Misto maiuscole/minuscole non valido; si accetta tutto minuscolo o tutto maiuscolo.
    let lower = s.to_lowercase();
    let upper = s.to_uppercase();
    if s != lower && s != upper {
        return None;
    }
    let s = lower.as_str();

    let split = s.rfind('1')?;
    if split == 0 || split + 7 > s.len() {
        return None;
    }
    let hrp = &s[..split];
    let payload = chars_to_bytes(&s[split + 1..])?;

    let mut values = hrp_expand(hrp);
    values.extend_from_slice(&payload);
    if polymod(&values) != 1 {
        return None;
    }

    let data5 = &payload[..payload.len() - 6];
    let data = convert_bits(data5, 5, 8, false)?;
    Some((hrp.to_string(), data))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::keys::{Npub, Nsec};

    #[test]
    fn nostr_reference_vector() {
        // Vettori generati con l'implementazione di riferimento C# (`RUDP.Keys`): verificano la
        // compatibilita' dei due stack, non solo il round-trip locale.
        let nsec =
            Nsec::from_hex("e126f68f7eafcc8b74f54d269fe206be715000f94dac067d1c04a8ca3b2db734")
                .unwrap();
        assert_eq!(
            nsec.to_bech32(),
            "nsec1uyn0drm74lxgka84f5nflcsxhec4qq8efkkqvlguqj5v5wedku6qgt3fyw"
        );
        assert_eq!(
            nsec.npub().to_bech32(),
            "npub1uu2k4cempgsg6p6yrxgkx9m7jz0gq9mw2hvh5tezrm0qly6dmxksqt4cym"
        );

        let npub =
            Npub::from_hex("3bf0c63fcb93463407af97a5e5ee64fa883d107ef9e558472c4eb9aaaefa459d")
                .unwrap();
        assert_eq!(
            npub.to_bech32(),
            "npub180cvv07tjdrrgpa0j7j7tmnyl2yr6yr7l8j4s3evf6u64th6gkwsyjh6w6"
        );
    }

    #[test]
    fn round_trip_and_rejects_corruption() {
        let data = [0xab; 32];
        let s = encode("npub", &data);
        let (hrp, back) = decode(&s).expect("decode");
        assert_eq!(hrp, "npub");
        assert_eq!(back, data);

        let mut bad = s.clone();
        bad.replace_range(s.len() - 1.., "q");
        assert!(decode(&bad).is_none(), "checksum non deve passare");
    }

    #[test]
    fn rejects_mixed_case() {
        let s = encode("nsec", &[7u8; 32]);
        let mixed = format!("N{}", &s[1..]);
        assert!(decode(&mixed).is_none());
    }
}
