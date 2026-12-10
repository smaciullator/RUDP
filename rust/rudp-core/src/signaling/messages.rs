//! Messaggi del protocollo di signaling: lunghezza-prefissata (`u8 tipo, u32 len, payload`) su
//! **stream 0** di una normale connessione v2. Nessuna modifica al trasporto, sono byte applicativi.

use crate::keys::Npub;
use std::net::SocketAddr;

pub const HEADER_LEN: usize = 5;
const MAX_MESSAGE: usize = 1 << 20;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum SigMsg {
    Probe = 1,
    ProbeAck = 2,
    Announce = 3,
    AnnounceAck = 4,
    Fetch = 5,
    Deliver = 6,
    Fwd = 7,
}

impl SigMsg {
    pub fn from_u8(v: u8) -> Option<Self> {
        Some(match v {
            1 => SigMsg::Probe,
            2 => SigMsg::ProbeAck,
            3 => SigMsg::Announce,
            4 => SigMsg::AnnounceAck,
            5 => SigMsg::Fetch,
            6 => SigMsg::Deliver,
            7 => SigMsg::Fwd,
            _ => return None,
        })
    }
}

pub fn frame(kind: SigMsg, payload: &[u8]) -> Vec<u8> {
    let mut buf = Vec::with_capacity(HEADER_LEN + payload.len());
    buf.push(kind as u8);
    buf.extend_from_slice(&(payload.len() as u32).to_le_bytes());
    buf.extend_from_slice(payload);
    buf
}

pub fn probe(nonce: u64) -> Vec<u8> {
    frame(SigMsg::Probe, &nonce.to_le_bytes())
}

pub fn probe_ack(nonce: u64, endpoint: &str, ttl_seconds: u16) -> Vec<u8> {
    let text = endpoint.as_bytes();
    let mut p = Vec::with_capacity(12 + text.len());
    p.extend_from_slice(&nonce.to_le_bytes());
    p.extend_from_slice(&ttl_seconds.to_le_bytes());
    p.extend_from_slice(&(text.len() as u16).to_le_bytes());
    p.extend_from_slice(text);
    frame(SigMsg::ProbeAck, &p)
}

pub fn announce(envelope: &[u8]) -> Vec<u8> {
    frame(SigMsg::Announce, envelope)
}

pub fn announce_ack(envelope_id: &[u8; 32], ok: bool, reason: u8) -> Vec<u8> {
    let mut p = [0u8; 34];
    p[..32].copy_from_slice(envelope_id);
    p[32] = if ok { 1 } else { 0 };
    p[33] = if ok { 0 } else { reason };
    frame(SigMsg::AnnounceAck, &p)
}

pub fn fetch(authors: &[Npub]) -> Vec<u8> {
    let count = authors.len().min(8);
    let mut p = Vec::with_capacity(1 + count * 32);
    p.push(count as u8);
    for a in authors.iter().take(count) {
        p.extend_from_slice(&a.to_bytes());
    }
    frame(SigMsg::Fetch, &p)
}

pub fn deliver(envelope: &[u8]) -> Vec<u8> {
    frame(SigMsg::Deliver, envelope)
}

pub fn fwd(envelope: &[u8]) -> Vec<u8> {
    frame(SigMsg::Fwd, envelope)
}

/// Riassembla i messaggi dagli chunk arbitrari dello stream (uno stream non preserva i confini).
#[derive(Debug, Default)]
pub struct SigFramer {
    buf: Vec<u8>,
}

impl SigFramer {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn append(&mut self, data: &[u8]) {
        self.buf.extend_from_slice(data);
    }

    /// Prossimo messaggio completo, se presente.
    pub fn try_read(&mut self) -> Option<(SigMsg, Vec<u8>)> {
        if self.buf.len() < HEADER_LEN {
            return None;
        }
        let kind = SigMsg::from_u8(self.buf[0]);
        let len = u32::from_le_bytes(self.buf[1..5].try_into().ok()?) as usize;
        if len > MAX_MESSAGE {
            self.buf.clear(); // stream desincronizzato: si riparte
            return None;
        }
        if self.buf.len() < HEADER_LEN + len {
            return None;
        }
        let payload = self.buf[HEADER_LEN..HEADER_LEN + len].to_vec();
        self.buf.drain(..HEADER_LEN + len);
        Some((kind?, payload))
    }
}

/// Payload dei messaggi che ne hanno uno strutturato.
#[derive(Debug, Clone)]
pub struct ProbeAck {
    pub nonce: u64,
    pub ttl_seconds: u16,
    pub endpoint: SocketAddr,
}

pub fn parse_probe_ack(payload: &[u8]) -> Option<ProbeAck> {
    if payload.len() < 12 {
        return None;
    }
    let nonce = u64::from_le_bytes(payload[0..8].try_into().ok()?);
    let ttl_seconds = u16::from_le_bytes([payload[8], payload[9]]);
    let len = u16::from_le_bytes([payload[10], payload[11]]) as usize;
    if payload.len() < 12 + len {
        return None;
    }
    let text = std::str::from_utf8(&payload[12..12 + len]).ok()?;
    let endpoint = parse_socket_addr(text)?;
    Some(ProbeAck {
        nonce,
        ttl_seconds,
        endpoint,
    })
}

pub fn parse_announce_ack(payload: &[u8]) -> Option<([u8; 32], bool, u8)> {
    if payload.len() < 34 {
        return None;
    }
    let id: [u8; 32] = payload[..32].try_into().ok()?;
    Some((id, payload[32] == 1, payload[33]))
}

pub fn parse_fetch(payload: &[u8]) -> Option<Vec<Npub>> {
    let count = *payload.first()? as usize;
    if count > 8 || payload.len() < 1 + count * 32 {
        return None;
    }
    let mut out = Vec::with_capacity(count);
    for i in 0..count {
        let bytes: [u8; 32] = payload[1 + i * 32..1 + (i + 1) * 32].try_into().ok()?;
        out.push(Npub::from_bytes(&bytes).ok()?);
    }
    Some(out)
}

/// `ip:porta` (IPv4). Gli endpoint nel signaling sono sempre IPv4 numerici.
pub fn parse_socket_addr(text: &str) -> Option<SocketAddr> {
    let idx = text.rfind(':')?;
    if idx == 0 || idx == text.len() - 1 {
        return None;
    }
    let ip: std::net::Ipv4Addr = text[..idx].parse().ok()?;
    let port: u16 = text[idx + 1..].parse().ok()?;
    if port == 0 {
        return None;
    }
    Some(SocketAddr::from((ip, port)))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::Ipv4Addr;

    #[test]
    fn framer_reassembles_split_messages() {
        let a = announce(&[1, 2, 3]);
        let b = probe(7);
        let mut stream = Vec::new();
        stream.extend_from_slice(&a);
        stream.extend_from_slice(&b);

        let mut framer = SigFramer::new();
        // arriva in tre pezzi arbitrari
        for chunk in stream.chunks(4) {
            framer.append(chunk);
        }
        let (t1, p1) = framer.try_read().expect("primo");
        assert_eq!(t1, SigMsg::Announce);
        assert_eq!(p1, vec![1, 2, 3]);
        let (t2, p2) = framer.try_read().expect("secondo");
        assert_eq!(t2, SigMsg::Probe);
        assert_eq!(p2, 7u64.to_le_bytes());
        assert!(framer.try_read().is_none());
    }

    #[test]
    fn probe_ack_round_trip() {
        let msg = probe_ack(99, "203.0.113.7:40000", 90);
        let mut framer = SigFramer::new();
        framer.append(&msg);
        let (kind, payload) = framer.try_read().expect("probe ack");
        assert_eq!(kind, SigMsg::ProbeAck);
        let ack = parse_probe_ack(&payload).expect("parse");
        assert_eq!(ack.nonce, 99);
        assert_eq!(ack.ttl_seconds, 90);
        assert_eq!(
            ack.endpoint,
            SocketAddr::from((Ipv4Addr::new(203, 0, 113, 7), 40000))
        );
    }

    #[test]
    fn fetch_round_trip() {
        let a = crate::keys::Nsec::generate().npub();
        let b = crate::keys::Nsec::generate().npub();
        let msg = fetch(&[a, b]);
        let mut framer = SigFramer::new();
        framer.append(&msg);
        let (kind, payload) = framer.try_read().unwrap();
        assert_eq!(kind, SigMsg::Fetch);
        assert_eq!(parse_fetch(&payload).unwrap(), vec![a, b]);
    }

    #[test]
    fn announce_ack_round_trip() {
        let msg = announce_ack(&[5u8; 32], false, 3);
        let mut framer = SigFramer::new();
        framer.append(&msg);
        let (kind, payload) = framer.try_read().unwrap();
        assert_eq!(kind, SigMsg::AnnounceAck);
        assert_eq!(parse_announce_ack(&payload), Some(([5u8; 32], false, 3)));
    }

    #[test]
    fn rejects_bad_addresses() {
        assert!(parse_socket_addr("").is_none());
        assert!(parse_socket_addr("1.2.3.4").is_none());
        assert!(parse_socket_addr("1.2.3.4:0").is_none());
        assert!(parse_socket_addr("nohost:80").is_none());
        assert!(parse_socket_addr("1.2.3.4:8080").is_some());
    }
}
