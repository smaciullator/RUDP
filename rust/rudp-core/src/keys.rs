//! Identita' = coppia di chiavi secp256k1 con codifica Nostr (`nsec` / `npub`).
//!
//! - `nsec` = chiave privata a 32 byte in bech32 HRP "nsec"
//! - `npub` = chiave pubblica **x-only** (32 byte, BIP340) in bech32 HRP "npub"
//!
//! Le firme sono BIP340 Schnorr su `sha256(payload)`, esattamente come fa la libreria C#
//! (`NSec.SignHex` hasha il payload, `NPub.IsHexSignatureValid` verifica sull'hash).

use crate::bech32;
use secp256k1::ecdh::shared_secret_point;
use secp256k1::schnorr::Signature;
use secp256k1::{Keypair, Message, Parity, PublicKey, Secp256k1, SecretKey, XOnlyPublicKey};
use sha2::{Digest, Sha256};
use std::fmt;
use std::sync::OnceLock;

fn ctx() -> &'static Secp256k1<secp256k1::All> {
    static CTX: OnceLock<Secp256k1<secp256k1::All>> = OnceLock::new();
    CTX.get_or_init(Secp256k1::new)
}

/// Chiave pubblica x-only (32 byte) con la sua forma bech32.
#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct Npub(XOnlyPublicKey);

impl Npub {
    pub fn from_bytes(bytes: &[u8; 32]) -> Result<Self, KeyError> {
        if bytes.iter().all(|b| *b == 0) {
            return Err(KeyError::InvalidPublicKey);
        }
        XOnlyPublicKey::from_slice(bytes)
            .map(Npub)
            .map_err(|_| KeyError::InvalidPublicKey)
    }

    pub fn from_hex(hex: &str) -> Result<Self, KeyError> {
        let bytes = hex::decode(hex).map_err(|_| KeyError::InvalidHex)?;
        if bytes.len() != 32 {
            return Err(KeyError::InvalidPublicKey);
        }
        Self::from_bytes(&bytes.try_into().expect("32 byte"))
    }

    pub fn from_bech32(s: &str) -> Result<Self, KeyError> {
        let (hrp, data) = bech32::decode(s).ok_or(KeyError::InvalidBech32)?;
        if hrp != "npub" {
            return Err(KeyError::WrongHrp(hrp));
        }
        if data.len() != 32 {
            return Err(KeyError::InvalidPublicKey);
        }
        Self::from_bytes(&data.try_into().expect("32 byte"))
    }

    pub fn to_bytes(self) -> [u8; 32] {
        self.0.serialize()
    }

    pub fn to_hex(self) -> String {
        hex::encode(self.to_bytes())
    }

    pub fn to_bech32(self) -> String {
        bech32::encode("npub", &self.to_bytes())
    }

    /// Chiave pubblica completa usata per l'ECDH: si ricostruisce con parita' pari (0x02),
    /// come fa `NSec.DeriveSharedKey`. Con chiavi x-only la X del punto condiviso e' la stessa
    /// per entrambe le parita', quindi il risultato resta simmetrico.
    pub(crate) fn to_full(self) -> PublicKey {
        PublicKey::from_x_only_public_key(self.0, Parity::Even)
    }
}

impl fmt::Display for Npub {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.to_bech32())
    }
}

impl fmt::Debug for Npub {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let bech32 = self.to_bech32();
        write!(f, "Npub({}..)", &bech32[..12.min(bech32.len())])
    }
}

/// Chiave privata (identita' o effimera di sessione).
#[derive(Clone)]
pub struct Nsec(SecretKey);

impl Nsec {
    pub fn generate() -> Self {
        let (sk, _) = ctx().generate_keypair(&mut rand::thread_rng());
        Self(sk)
    }

    /// Scalar casuale valido; ritenta se il valore non e' un segreto valido.
    pub fn generate_ephemeral() -> Self {
        for _ in 0..16 {
            let mut bytes = [0u8; 32];
            rand::RngCore::fill_bytes(&mut rand::thread_rng(), &mut bytes);
            if let Ok(sk) = SecretKey::from_slice(&bytes) {
                return Self(sk);
            }
        }
        Self::generate()
    }

    pub fn from_bytes(bytes: &[u8; 32]) -> Result<Self, KeyError> {
        SecretKey::from_slice(bytes)
            .map(Nsec)
            .map_err(|_| KeyError::InvalidSecretKey)
    }

    pub fn from_hex(hex: &str) -> Result<Self, KeyError> {
        let bytes = hex::decode(hex).map_err(|_| KeyError::InvalidHex)?;
        if bytes.len() != 32 {
            return Err(KeyError::InvalidSecretKey);
        }
        Self::from_bytes(&bytes.try_into().expect("32 byte"))
    }

    pub fn from_bech32(s: &str) -> Result<Self, KeyError> {
        let (hrp, data) = bech32::decode(s).ok_or(KeyError::InvalidBech32)?;
        if hrp != "nsec" {
            return Err(KeyError::WrongHrp(hrp));
        }
        if data.len() != 32 {
            return Err(KeyError::InvalidSecretKey);
        }
        Self::from_bytes(&data.try_into().expect("32 byte"))
    }

    pub fn to_bytes(&self) -> [u8; 32] {
        self.0.secret_bytes()
    }

    pub fn to_hex(&self) -> String {
        hex::encode(self.to_bytes())
    }

    pub fn to_bech32(&self) -> String {
        bech32::encode("nsec", &self.to_bytes())
    }

    pub fn npub(&self) -> Npub {
        Npub(
            PublicKey::from_secret_key(ctx(), &self.0)
                .x_only_public_key()
                .0,
        )
    }

    /// Firma BIP340 su un digest gia' calcolato (32 byte).
    pub fn sign_digest(&self, digest: &[u8; 32]) -> [u8; 64] {
        let keypair = Keypair::from_secret_key(ctx(), &self.0);
        let msg = Message::from_digest(*digest);
        ctx().sign_schnorr(&msg, &keypair).serialize()
    }

    /// Firma BIP340 di `payload`: `sha256(payload)` come nella libreria C#.
    pub fn sign_payload(&self, payload: &[u8]) -> [u8; 64] {
        let digest: [u8; 32] = Sha256::digest(payload).into();
        self.sign_digest(&digest)
    }

    /// ECDH sulla sola X: la X di kA*kB*G, che e' invariante per cambio di segno.
    pub fn shared_x(&self, peer: &Npub) -> [u8; 32] {
        let point = shared_secret_point(&peer.to_full(), &self.0);
        let mut out = [0u8; 32];
        out.copy_from_slice(&point[..32]);
        out
    }
}

impl fmt::Debug for Nsec {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("Nsec(<hidden>)")
    }
}

/// Verifica una firma Schnorr sul digest `sha256(payload)`.
pub fn verify_payload(peer: &Npub, payload: &[u8], signature: &[u8]) -> bool {
    if signature.len() != 64 {
        return false;
    }
    let digest: [u8; 32] = Sha256::digest(payload).into();
    verify_digest(peer, &digest, signature)
}

pub fn verify_digest(peer: &Npub, digest: &[u8; 32], signature: &[u8]) -> bool {
    let Ok(sig) = Signature::from_slice(signature) else {
        return false;
    };
    let msg = Message::from_digest(*digest);
    ctx().verify_schnorr(&sig, &msg, &peer.0).is_ok()
}

pub fn sha256(data: &[u8]) -> [u8; 32] {
    Sha256::digest(data).into()
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum KeyError {
    InvalidHex,
    InvalidBech32,
    InvalidPublicKey,
    InvalidSecretKey,
    WrongHrp(String),
}

impl fmt::Display for KeyError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            KeyError::InvalidHex => f.write_str("hex non valido"),
            KeyError::InvalidBech32 => f.write_str("bech32 non valido"),
            KeyError::InvalidPublicKey => f.write_str("chiave pubblica non valida"),
            KeyError::InvalidSecretKey => f.write_str("chiave privata non valida"),
            KeyError::WrongHrp(h) => write!(f, "prefisso bech32 inatteso: {h}"),
        }
    }
}

impl std::error::Error for KeyError {}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sign_and_verify_round_trip() {
        let nsec = Nsec::generate();
        let payload = b"hello rudp";
        let sig = nsec.sign_payload(payload);
        assert!(verify_payload(&nsec.npub(), payload, &sig));
        assert!(!verify_payload(&nsec.npub(), b"hello rudq", &sig));
    }

    #[test]
    fn ecdh_x_is_symmetric() {
        let a = Nsec::generate();
        let b = Nsec::generate();
        assert_eq!(a.shared_x(&b.npub()), b.shared_x(&a.npub()));
    }

    #[test]
    fn npub_bech32_round_trip() {
        let nsec = Nsec::generate();
        let npub = nsec.npub();
        let parsed = Npub::from_bech32(&npub.to_bech32()).unwrap();
        assert_eq!(parsed, npub);
        assert!(npub.to_bech32().starts_with("npub1"));
        assert!(nsec.to_bech32().starts_with("nsec1"));
    }
}
