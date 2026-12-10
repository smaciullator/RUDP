//! Riferimento a un signaling server: `npub@ip:porta`.
//!
//! Un solo parser condiviso fra app, dialoghi e test (la v2 ha bisogno anche dell'**identita'** del
//! server: l'handshake verifica l'npub atteso, quindi un IP giusto con npub sbagliato non basta).

use crate::keys::Npub;
use std::fmt;
use std::net::SocketAddr;

pub const FORMAT: &str = "npub@ip:porta";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ServerRef {
    pub npub: Npub,
    pub endpoint: SocketAddr,
}

impl ServerRef {
    pub fn new(npub: Npub, endpoint: SocketAddr) -> Self {
        Self { npub, endpoint }
    }
}

impl fmt::Display for ServerRef {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}@{}", self.npub, self.endpoint)
    }
}

/// `Ok(None)` = voce non configurata (stringa vuota), `Err(motivo)` = formato non valido.
pub fn parse(text: &str) -> Result<Option<ServerRef>, String> {
    let text = text.trim();
    if text.is_empty() {
        return Ok(None);
    }

    let Some(at) = text.find('@') else {
        return Err(format!("manca l'identita': atteso {FORMAT}"));
    };
    if at == 0 {
        return Err(format!("manca l'identita': atteso {FORMAT}"));
    }

    let npub_text = text[..at].trim();
    let host_port = text[at + 1..].trim();

    let npub = Npub::from_bech32(npub_text)
        .map_err(|_| "npub non valido (deve iniziare con 'npub1')".to_string())?;

    let Some(colon) = host_port.rfind(':') else {
        return Err(format!("manca la porta: atteso {FORMAT}"));
    };
    if colon == 0 || colon == host_port.len() - 1 {
        return Err(format!("manca la porta: atteso {FORMAT}"));
    }

    let host = host_port[..colon].trim();
    let port_text = host_port[colon + 1..].trim();
    let Ok(ip) = host.parse::<std::net::Ipv4Addr>() else {
        return Err("indirizzo IP non valido (serve un IPv4 numerico)".to_string());
    };
    let Ok(port) = port_text.parse::<u16>() else {
        return Err("porta non valida (1..65535)".to_string());
    };
    if port == 0 {
        return Err("porta non valida (1..65535)".to_string());
    }

    Ok(Some(ServerRef::new(npub, SocketAddr::from((ip, port)))))
}

/// Parsa una lista di riferimenti, scartando le voci vuote e riportando gli errori contestualizzati.
pub fn parse_list<I, S>(items: I) -> Result<Vec<ServerRef>, String>
where
    I: IntoIterator<Item = S>,
    S: AsRef<str>,
{
    let mut out = Vec::new();
    for (i, item) in items.into_iter().enumerate() {
        match parse(item.as_ref()) {
            Ok(Some(r)) => out.push(r),
            Ok(None) => {}
            Err(e) => return Err(format!("server {}: {e}", i + 1)),
        }
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::keys::Nsec;

    #[test]
    fn parses_and_normalizes() {
        let npub = Nsec::generate().npub();
        let text = format!("{npub}@127.0.0.1:40001");
        let parsed = parse(&text).unwrap().expect("valido");
        assert_eq!(parsed.npub, npub);
        assert_eq!(parsed.endpoint.to_string(), "127.0.0.1:40001");
        assert_eq!(parsed.to_string(), text);
    }

    #[test]
    fn rejects_bad_shapes() {
        let npub = Nsec::generate().npub();
        assert!(parse("").unwrap().is_none());
        assert!(parse("127.0.0.1:4000").is_err(), "senza identita'");
        assert!(parse(&format!("{}:4000", "npub1xxxx")).is_err());
        assert!(parse(&format!("{npub}@127.0.0.1")).is_err(), "senza porta");
        assert!(
            parse(&format!("{npub}@host:4000")).is_err(),
            "host non numerico"
        );
        assert!(parse(&format!("{npub}@127.0.0.1:0")).is_err(), "porta 0");
        assert!(parse(&format!("{npub}@127.0.0.1:70000")).is_err());
    }
}
