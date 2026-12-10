//! Facciata applicativa: endpoint + signaling + connettore, con il canale eventi gia' pronto.
//!
//! Stream 0 = signaling (interno), stream 0/4.. = dati applicativi (il signaling usa un proprio
//! endpoint solo se non condividi la Session: qui la Session e' la stessa).

use crate::client::SignalingClient;
use crate::connector::PeerConnector;
use crate::session::{Session, SessionConfig};
use rudp_core::signaling::ServerRef;
use rudp_core::{Connection, Event, Npub};
use std::sync::mpsc::Receiver;
use std::sync::Arc;
use std::time::Duration;

pub const RELIABLE_STREAM: u32 = 0;
pub const UNRELIABLE_STREAM: u32 = 1;

pub struct PeerSessionConfig {
    pub session: SessionConfig,
    pub servers: Vec<ServerRef>,
    pub publish_public: bool,
}

pub struct PeerSession {
    pub session: Arc<Session>,
    pub signaling: SignalingClient,
    pub connector: Arc<PeerConnector>,
    events: Receiver<Event>,
}

impl PeerSession {
    /// Apre l'endpoint, si connette ai signaling server e registra connettore ed eventi.
    pub fn start(cfg: PeerSessionConfig) -> Result<Self, String> {
        let session = Arc::new(Session::new(cfg.session).map_err(|e| e.to_string())?);
        let events = session
            .events()
            .ok_or_else(|| "canale eventi gia' preso".to_string())?;
        let signaling = SignalingClient::new(Arc::clone(&session), cfg.servers, cfg.publish_public);
        let connector = PeerConnector::new(Arc::clone(&session), signaling.clone());
        signaling.start()?;

        Ok(Self {
            session,
            signaling,
            connector,
            events,
        })
    }

    pub fn npub(&self) -> Npub {
        self.session.npub()
    }

    pub fn port(&self) -> u16 {
        self.session.port()
    }

    pub fn try_recv(&self) -> Option<Event> {
        self.events.try_recv().ok()
    }

    pub fn recv_timeout(&self, timeout: Duration) -> Option<Event> {
        self.events.recv_timeout(timeout).ok()
    }

    pub fn grant(&self, peer: Npub) {
        self.signaling.grant(peer);
    }

    pub fn revoke(&self, peer: Npub) {
        self.signaling.revoke(peer);
    }

    pub fn connect(&self, peer: Npub, timeout: Duration) -> Result<Connection, String> {
        self.connector.connect(peer, timeout)
    }

    pub fn send(&self, conn: &Connection, data: &[u8]) -> bool {
        conn.send(RELIABLE_STREAM, data)
    }

    pub fn send_unreliable(&self, conn: &Connection, data: &[u8]) -> bool {
        conn.send_unreliable(UNRELIABLE_STREAM, data)
    }

    pub fn shutdown(&self) {
        self.signaling.shut_down();
        self.session.shutdown();
    }
}
