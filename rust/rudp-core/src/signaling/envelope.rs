//! Envelope di signaling: firma Schnorr dell'autore su tutto (header + ciphertext) e, se il
//! destinatario e' specificato, payload AEAD con la chiave ECDH della coppia.
//!
//! Il server puo' verificare la firma ma **non leggere gli endpoint**; il destinatario autentica
//! l'autore e decifra. Layout identico alla libreria C# (`RUDP/V2/Signaling/Envelope.cs`).

use crate::crypto::sha256;
use crate::keys::{verify_payload, Npub, Nsec};
use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::{Aes256Gcm, Nonce};
use hkdf::Hkdf;
use sha2::Sha256;

pub const VERSION: u8 = 2;
pub const KIND_ANNOUNCE: u8 = 0;
pub const KIND_REVOKE: u8 = 1;
pub const NONCE_SIZE: usize = 12;
pub const SIG_SIZE: usize = 64;
/// 1 + 1 + 2 + 32 + 32 + 12 + 8 + 2
pub const HEADER_SIZE: usize = 90;
pub const MAX_SIZE: usize = 4096;
const KDF_LABEL: &[u8] = b"rudp/v2/signaling/announce";
const PAYLOAD_FIXED: usize = 1 + 32 + 32 + 1 + 8 + 8 + 1;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EndpointCandidate {
    pub endpoint: String,
    pub mtu: u16,
    pub local: bool,
}

impl EndpointCandidate {
    pub fn new(endpoint: impl Into<String>, mtu: u16, local: bool) -> Self {
        Self {
            endpoint: endpoint.into(),
            mtu,
            local,
        }
    }
}

#[derive(Debug, Clone)]
pub struct EnvelopeHeader {
    pub kind: u8,
    pub from: [u8; 32],
    pub to: [u8; 32],
    pub created_at_ms: u64,
    pub payload_len: usize,
    pub size: usize,
}

impl EnvelopeHeader {
    pub fn is_public(&self) -> bool {
        self.to == [0u8; 32]
    }

    pub fn from_npub(&self) -> Option<Npub> {
        Npub::from_bytes(&self.from).ok()
    }
}

#[derive(Debug, Clone)]
pub struct Announcement {
    pub from: Npub,
    pub to: Option<Npub>,
    pub to_hex: Option<[u8; 32]>,
    pub revoked: bool,
    pub counter: u64,
    pub created_at_ms: u64,
    pub endpoints: Vec<EndpointCandidate>,
}

/// Crea un envelope. `None` se supera `MAX_SIZE` o gli endpoint non sono serializzabili.
/// Ritorna anche l'`id` = sha256(header || payload).
pub fn create(
    from: &Nsec,
    to: Option<&Npub>,
    kind: u8,
    counter: u64,
    endpoints: &[EndpointCandidate],
    created_at_ms: u64,
) -> Option<(Vec<u8>, [u8; 32])> {
    let from_bytes = from.npub().to_bytes();
    let to_bytes = to.map(|n| n.to_bytes()).unwrap_or([0u8; 32]);

    let payload = build_payload(
        &from_bytes,
        &to_bytes,
        kind,
        counter,
        created_at_ms,
        endpoints,
    );
    let encrypted = to.is_some();
    let ct_len = payload.len() + if encrypted { 16 } else { 0 };
    if HEADER_SIZE + ct_len + SIG_SIZE > MAX_SIZE {
        return None;
    }

    let mut nonce = [0u8; NONCE_SIZE];
    rand::RngCore::fill_bytes(&mut rand::thread_rng(), &mut nonce);

    let mut env = vec![0u8; HEADER_SIZE];
    env[0] = VERSION;
    env[1] = kind;
    env[2..4].copy_from_slice(&0u16.to_le_bytes());
    env[4..36].copy_from_slice(&from_bytes);
    env[36..68].copy_from_slice(&to_bytes);
    env[68..80].copy_from_slice(&nonce);
    env[80..88].copy_from_slice(&created_at_ms.to_le_bytes());
    env[88..90].copy_from_slice(&(ct_len as u16).to_le_bytes());

    if let Some(peer) = to {
        let key = pair_key(from, peer);
        let cipher = Aes256Gcm::new_from_slice(&key).ok()?;
        let sealed = cipher
            .encrypt(
                Nonce::from_slice(&nonce),
                Payload {
                    msg: &payload,
                    aad: &env[..HEADER_SIZE],
                },
            )
            .ok()?;
        env.extend_from_slice(&sealed);
    } else {
        env.extend_from_slice(&payload);
    }

    let signed_len = HEADER_SIZE + ct_len;
    let sig = from.sign_payload(&env[..signed_len]);
    let id = sha256(&env[..signed_len]);
    env.extend_from_slice(&sig);
    Some((env, id))
}

fn build_payload(
    from: &[u8; 32],
    to: &[u8; 32],
    kind: u8,
    counter: u64,
    created_at_ms: u64,
    endpoints: &[EndpointCandidate],
) -> Vec<u8> {
    let count = endpoints.len().min(8);
    let mut out = Vec::with_capacity(PAYLOAD_FIXED + count * 32);
    out.push(1); // versione payload
    out.extend_from_slice(from);
    out.extend_from_slice(to);
    out.push(kind);
    out.extend_from_slice(&counter.to_le_bytes());
    out.extend_from_slice(&created_at_ms.to_le_bytes());
    out.push(count as u8);
    for ep in endpoints.iter().take(count) {
        let text = ep.endpoint.as_bytes();
        out.push(if ep.local { 1 } else { 0 });
        out.extend_from_slice(&ep.mtu.to_le_bytes());
        out.extend_from_slice(&(text.len() as u16).to_le_bytes());
        out.extend_from_slice(text);
    }
    out
}

/// Legge l'header senza verificare nulla.
pub fn read_header(env: &[u8]) -> Option<EnvelopeHeader> {
    if env.len() < HEADER_SIZE + SIG_SIZE || env.len() > MAX_SIZE {
        return None;
    }
    if env[0] != VERSION {
        return None;
    }
    let ct_len = u16::from_le_bytes([env[88], env[89]]) as usize;
    if ct_len == 0 || HEADER_SIZE + ct_len + SIG_SIZE != env.len() {
        return None;
    }
    Some(EnvelopeHeader {
        kind: env[1],
        from: env[4..36].try_into().ok()?,
        to: env[36..68].try_into().ok()?,
        created_at_ms: u64::from_le_bytes(env[80..88].try_into().ok()?),
        payload_len: ct_len,
        size: env.len(),
    })
}

/// Solo autenticita': usata dal server, che non deve (e non puo') leggere il payload.
pub fn verify_author(env: &[u8]) -> Option<EnvelopeHeader> {
    let header = read_header(env)?;
    let author = header.from_npub()?;
    let sig_offset = HEADER_SIZE + header.payload_len;
    if sig_offset + SIG_SIZE > env.len() {
        return None;
    }
    if !verify_payload(
        &author,
        &env[..sig_offset],
        &env[sig_offset..sig_offset + SIG_SIZE],
    ) {
        return None;
    }
    Some(header)
}

/// Verifica firma, autentica il destinatario e decifra.
pub fn open(env: &[u8], me: &Nsec) -> Option<Announcement> {
    let header = verify_author(env)?;
    let my_pub = me.npub().to_bytes();

    if !header.is_public() && header.to != my_pub {
        return None; // non e' per me
    }

    let plain = if header.is_public() {
        if header.payload_len < PAYLOAD_FIXED {
            return None;
        }
        env[HEADER_SIZE..HEADER_SIZE + header.payload_len].to_vec()
    } else {
        if header.payload_len <= 16 {
            return None;
        }
        let peer = header.from_npub()?;
        let key = pair_key(me, &peer);
        let cipher = Aes256Gcm::new_from_slice(&key).ok()?;
        let ct = &env[HEADER_SIZE..HEADER_SIZE + header.payload_len];
        cipher
            .decrypt(
                Nonce::from_slice(&env[68..80]),
                Payload {
                    msg: ct,
                    aad: &env[..HEADER_SIZE],
                },
            )
            .ok()?
    };

    let announcement = parse_payload(&plain)?;

    // Binding: anti-riflessione e anti-sostituzione dell'header.
    if announcement.from.to_bytes() != header.from {
        return None;
    }
    match (&announcement.to_hex, header.is_public()) {
        (Some(to), false) if *to == header.to => {}
        (None, true) => {}
        _ => return None,
    }
    Some(announcement)
}

fn parse_payload(p: &[u8]) -> Option<Announcement> {
    if p.len() < PAYLOAD_FIXED || p[0] != 1 {
        return None;
    }
    let from_bytes: [u8; 32] = p[1..33].try_into().ok()?;
    let to_bytes: [u8; 32] = p[33..65].try_into().ok()?;
    let revoked = p[65] == KIND_REVOKE;
    let counter = u64::from_le_bytes(p[66..74].try_into().ok()?);
    let created_at_ms = u64::from_le_bytes(p[74..82].try_into().ok()?);
    let count = p[82] as usize;
    let mut o = 83;
    if o + count * 5 > p.len() {
        return None;
    }

    let mut endpoints = Vec::with_capacity(count);
    for _ in 0..count {
        let flags = p[o];
        let mtu = u16::from_le_bytes([p[o + 1], p[o + 2]]);
        let len = u16::from_le_bytes([p[o + 3], p[o + 4]]) as usize;
        o += 5;
        if len == 0 || o + len > p.len() {
            return None;
        }
        endpoints.push(EndpointCandidate {
            endpoint: String::from_utf8_lossy(&p[o..o + len]).to_string(),
            mtu,
            local: flags & 1 != 0,
        });
        o += len;
    }

    Some(Announcement {
        from: Npub::from_bytes(&from_bytes).ok()?,
        to: Npub::from_bytes(&to_bytes).ok(),
        to_hex: if to_bytes == [0u8; 32] {
            None
        } else {
            Some(to_bytes)
        },
        revoked,
        counter,
        created_at_ms,
        endpoints,
    })
}

/// Chiave di coppia con salt **canonico** (chiavi pubbliche ordinate): altrimenti A e B
/// deriverebbero chiavi diverse e lo schema funzionerebbe in una sola direzione.
fn pair_key(mine: &Nsec, peer: &Npub) -> [u8; 32] {
    let mut a = mine.npub().to_bytes();
    let mut b = peer.to_bytes();
    if a > b {
        std::mem::swap(&mut a, &mut b);
    }
    let mut salt = [0u8; 64];
    salt[..32].copy_from_slice(&a);
    salt[32..].copy_from_slice(&b);

    let shared = mine.shared_x(peer);
    let hk = Hkdf::<Sha256>::new(Some(&salt), &shared);
    let mut okm = [0u8; 32];
    hk.expand(KDF_LABEL, &mut okm).expect("okm valido");
    okm
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ep(name: &str) -> EndpointCandidate {
        EndpointCandidate::new(name, 1400, false)
    }

    #[test]
    fn pair_envelope_opens_only_for_recipient() {
        let a = Nsec::generate();
        let b = Nsec::generate();
        let c = Nsec::generate();

        let (env, id) = create(
            &a,
            Some(&b.npub()),
            KIND_ANNOUNCE,
            1,
            &[ep("1.2.3.4:5000")],
            1_700_000_000_000,
        )
        .expect("envelope");

        let opened = open(&env, &b).expect("B apre");
        assert_eq!(opened.from, a.npub());
        assert_eq!(opened.to_hex, Some(b.npub().to_bytes()));
        assert_eq!(opened.endpoints[0].endpoint, "1.2.3.4:5000");
        assert_eq!(opened.counter, 1);
        assert_eq!(id, sha256(&env[..env.len() - SIG_SIZE]));

        assert!(open(&env, &c).is_none(), "un terzo non apre");
        assert!(verify_author(&env).is_some(), "il server verifica la firma");
    }

    #[test]
    fn tampering_breaks_signature() {
        let a = Nsec::generate();
        let b = Nsec::generate();
        let (env, _) =
            create(&a, Some(&b.npub()), KIND_ANNOUNCE, 1, &[ep("1.2.3.4:1")], 0).unwrap();

        let mut changed_ct = env.clone();
        changed_ct[HEADER_SIZE] ^= 0xff;
        assert!(verify_author(&changed_ct).is_none());

        let mut changed_header = env.clone();
        changed_header[80] ^= 0x01; // created_at
        assert!(verify_author(&changed_header).is_none());
    }

    #[test]
    fn public_announcement_is_readable_by_anyone() {
        let a = Nsec::generate();
        let other = Nsec::generate();
        let (env, _) = create(&a, None, KIND_ANNOUNCE, 7, &[ep("5.6.7.8:9000")], 42).unwrap();
        let opened = open(&env, &other).expect("chiunque con l'npub");
        assert!(opened.to_hex.is_none());
        assert_eq!(opened.endpoints[0].endpoint, "5.6.7.8:9000");
        assert_eq!(opened.created_at_ms, 42);
    }

    #[test]
    fn reflection_is_impossible() {
        let a = Nsec::generate();
        let b = Nsec::generate();
        let (env, _) =
            create(&a, Some(&b.npub()), KIND_ANNOUNCE, 1, &[ep("1.1.1.1:1")], 0).unwrap();
        // un envelope A->B riflesso ad A non si apre: il destinatario non e' A
        assert!(open(&env, &a).is_none());
    }

    #[test]
    fn union_pair_key_is_symmetric() {
        let a = Nsec::generate();
        let b = Nsec::generate();
        assert_eq!(pair_key(&a, &b.npub()), pair_key(&b, &a.npub()));
    }
}
