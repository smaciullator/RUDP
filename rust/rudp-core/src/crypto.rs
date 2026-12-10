//! Crittografia di sessione: keyset per direzione (AEAD), derivazione HKDF, anti-replay.
//!
//! Formato dei materiali derivati dall'handshake (identico alla libreria C#):
//! `HKDF-SHA256(shared_x, salt = client_random || server_random, info = "rudp1 session keys")`
//! -> 72 byte: `k_c2s[32] || iv_c2s[4] || k_s2c[32] || iv_s2c[4]`.

use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::{Aes256Gcm, Nonce};
use hkdf::Hkdf;
use sha2::{Digest, Sha256};
use std::fmt;

pub const KEY_SIZE: usize = 32;
pub const IV_SIZE: usize = 4;
pub const TAG_SIZE: usize = 16;
const SESSION_KEY_LABEL: &[u8] = b"rudp1 session keys";
const REKEY_LABEL: &[u8] = b"rudp1 rekey";

/// Materiale di una direzione. Una sola istanza di AES-GCM per keyset: costruirla per pacchetto
/// costava piu' del cifrato stesso.
pub struct Keyset {
    key: [u8; KEY_SIZE],
    iv: [u8; IV_SIZE],
    epoch: u32,
    cipher: Aes256Gcm,
}

impl Keyset {
    pub fn new(key: [u8; KEY_SIZE], iv: [u8; IV_SIZE]) -> Self {
        Self {
            key,
            iv,
            epoch: 0,
            cipher: Aes256Gcm::new_from_slice(&key).expect("lunghezza chiave verificata"),
        }
    }

    pub fn epoch(&self) -> u32 {
        self.epoch
    }

    fn nonce(&self, pn: u32) -> [u8; 12] {
        let mut nonce = [0u8; 12];
        nonce[..IV_SIZE].copy_from_slice(&self.iv);
        // Packet number in BE: il nonce deve essere unico e monotono anche attraverso i rekey.
        nonce[IV_SIZE..].copy_from_slice(&(pn as u64).to_be_bytes());
        nonce
    }

    /// Cifra `plain` e appende il risultato (ciphertext + tag 16) a `out`.
    pub fn seal(&self, pn: u32, aad: &[u8], plain: &[u8], out: &mut Vec<u8>) {
        let nonce = self.nonce(pn);
        let sealed = self
            .cipher
            .encrypt(Nonce::from_slice(&nonce), Payload { msg: plain, aad })
            .expect("la cifratura non fallisce con buffer validi");
        out.extend_from_slice(&sealed);
    }

    /// Decifra `cipher` (ciphertext + tag). `None` = tag non valido / pacchetto manomesso.
    pub fn open(&self, pn: u32, aad: &[u8], cipher: &[u8]) -> Option<Vec<u8>> {
        if cipher.len() < TAG_SIZE {
            return None;
        }
        let nonce = self.nonce(pn);
        self.cipher
            .decrypt(Nonce::from_slice(&nonce), Payload { msg: cipher, aad })
            .ok()
    }

    /// Rekey deterministico: entrambi i lati ruotano allo stesso packet number
    /// (`pn / 2^24`), quindi non serve negoziazione.
    pub fn rekey(&mut self) {
        let hk = Hkdf::<Sha256>::new(None, &self.key);
        let mut okm = [0u8; KEY_SIZE + IV_SIZE];
        hk.expand(REKEY_LABEL, &mut okm)
            .expect("lunghezza okm valida");
        self.key.copy_from_slice(&okm[..KEY_SIZE]);
        self.iv.copy_from_slice(&okm[KEY_SIZE..]);
        self.epoch += 1;
        self.cipher = Aes256Gcm::new_from_slice(&self.key).expect("lunghezza chiave verificata");
    }

    fn clone_keys(&self) -> Self {
        Self::new(self.key, self.iv)
    }
}

impl fmt::Debug for Keyset {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "Keyset(epoch {})", self.epoch)
    }
}

/// Deriva le due direzioni da salt pubblico: chiavi separate e IV indipendenti.
pub fn derive_session_keys(shared_x: [u8; 32], salt: &[u8; 32]) -> (Keyset, Keyset) {
    let hk = Hkdf::<Sha256>::new(Some(salt), &shared_x);
    let mut okm = [0u8; 72];
    hk.expand(SESSION_KEY_LABEL, &mut okm)
        .expect("lunghezza okm valida");

    let c2s = Keyset::new(
        okm[..KEY_SIZE].try_into().unwrap(),
        okm[32..36].try_into().unwrap(),
    );
    let s2c = Keyset::new(
        okm[36..68].try_into().unwrap(),
        okm[68..72].try_into().unwrap(),
    );
    (c2s, s2c)
}

/// Finestra anti-replay RFC 4303 su 64 pacchetti.
#[derive(Debug, Default)]
pub struct AntiReplayWindow {
    largest: u64,
    bitmap: u64,
    initialized: bool,
}

impl AntiReplayWindow {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn reset(&mut self) {
        *self = Self::default();
    }

    /// `true` se il pacchetto non e' un replay; aggiorna lo stato.
    pub fn check(&mut self, pn: u64) -> bool {
        if !self.initialized {
            self.initialized = true;
            self.largest = pn;
            self.bitmap = 1;
            return true;
        }

        if pn > self.largest {
            let shift = pn - self.largest;
            self.bitmap = if shift >= 64 {
                1
            } else {
                (self.bitmap << shift) | 1
            };
            self.largest = pn;
            return true;
        }

        let delta = self.largest - pn;
        if delta >= 64 {
            return false;
        }
        let bit = 1u64 << delta;
        if self.bitmap & bit != 0 {
            return false;
        }
        self.bitmap |= bit;
        true
    }
}

/// Ricostruisce un keyset ruotato partendo da quello precedente (lato ricezione: la chiave
/// precedente resta viva per i pacchetti gia' in volo).
pub fn clone_and_rekey(src: &Keyset) -> Keyset {
    let mut k = src.clone_keys();
    k.rekey();
    k
}

pub fn sha256(data: &[u8]) -> [u8; 32] {
    Sha256::digest(data).into()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn seal_open_round_trip_and_tamper() {
        let k = Keyset::new([7u8; 32], [1u8; 4]);
        let aad = [0u8; 16];
        let mut out = Vec::new();
        k.seal(5, &aad, b"payload", &mut out);
        assert_eq!(out.len(), 7 + TAG_SIZE);
        assert_eq!(k.open(5, &aad, &out).as_deref(), Some(&b"payload"[..]));

        // stesso cipher con un packet number diverso: il nonce cambia, il tag non regge
        assert!(k.open(6, &aad, &out).is_none());

        let mut bad = out.clone();
        bad[0] ^= 0xff;
        assert!(k.open(5, &aad, &bad).is_none());
    }

    #[test]
    fn rekey_is_deterministic_and_forward() {
        let base = Keyset::new([9u8; 32], [3u8; 4]);
        let a = clone_and_rekey(&base);
        let b = clone_and_rekey(&base);
        assert_eq!(a.epoch(), 1);
        assert_eq!(b.epoch(), 1);

        let mut pa = Vec::new();
        let mut pb = Vec::new();
        a.seal(1, &[0u8; 16], b"x", &mut pa);
        b.seal(1, &[0u8; 16], b"x", &mut pb);
        assert_eq!(pa, pb, "stesse chiavi -> stesso ciphertext");
        assert!(
            base.open(1, &[0u8; 16], &pa).is_none(),
            "la chiave vecchia non apre"
        );
    }

    #[test]
    fn anti_replay_window() {
        let mut w = AntiReplayWindow::new();
        assert!(w.check(10));
        assert!(!w.check(10));
        assert!(w.check(12));
        assert!(w.check(11));
        assert!(!w.check(11));
        assert!(w.check(80));
        assert!(!w.check(10), "fuori dalla finestra di 64");
        assert!(w.check(79));
    }

    #[test]
    fn session_keys_are_directional() {
        let (c2s, s2c) = derive_session_keys([42u8; 32], &[0u8; 32]);
        let mut a = Vec::new();
        c2s.seal(0, &[0u8; 16], b"hi", &mut a);
        assert!(s2c.open(0, &[0u8; 16], &a).is_none());
    }
}
