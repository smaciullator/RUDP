//! RUDP v2 — signaling su un trasporto affidabile, cifrato e autenticato.
//!
//! Moduli:
//! - [`session`]: `Session` = endpoint + dispatcher degli eventi (un solo socket per signaling,
//!   punch e traffico peer: il PROBE annuncia proprio quel mapping NAT).
//! - [`client`]: PROBE, pubblicazione (pubblica e per-pair cifrata), fetch, refresh.
//! - [`server`]: inbox di envelope firmati, federazione in whitelist, rate limit.
//! - [`connector`]: da npub a connessione (annuncio, punch, handshake sui candidati).
//! - [`peer_session`]: facciata pronta all'uso.

pub mod client;
pub mod connector;
pub mod peer_session;
pub mod server;
pub mod session;

pub use client::SignalingClient;
pub use connector::{parse_socket, KnownPeer, PeerConnector};
pub use peer_session::{PeerSession, PeerSessionConfig, RELIABLE_STREAM, UNRELIABLE_STREAM};
pub use server::{ServerConfig, SignalingServerHost};
pub use session::{EventHook, MessageHandler, Session, SessionConfig};
