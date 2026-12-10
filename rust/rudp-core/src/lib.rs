//! # RUDP v2 — trasporto affidabile, cifrato e a stream su UDP
//!
//! Implementazione Rust dello stack `RUDP.V2` gia' presente nella soluzione C#: **formato sul filo
//! identico**, quindi i peer delle due implementazioni possono parlarsi.
//!
//! ## Struttura
//!
//! | modulo | contenuto |
//! |---|---|
//! | [`wire`] | magic/versione/header 16 B, varint, tipi di frame, writer/cursor |
//! | [`keys`] | identita' secp256k1 (nsec/npub bech32), BIP340 Schnorr, ECDH x-only |
//! | [`crypto`] | keyset per direzione (AES-256-GCM), HKDF, rekey deterministico, anti-replay |
//! | [`transport`] | stato degli stream e controllo di congestione (cwnd in byte + pacing) |
//! | [`connection`] | handshake, packetizer, frame, ACK/loss, file, timer |
//! | [`endpoint`] | socket UDP, demux per conn id, thread rx + tick, canale eventi |
//! | [`files`] | ricezione file con ripresa legata al file (`.part` + `.part.meta`) |
//! | [`signaling`] | envelope firmato/cifrato, codec messaggi, riferimento `npub@ip:porta` |
//! | [`nat`] | stima dell'algoritmo NAT e espansione dei candidati |
//! | [`rate`] | misuratore byte/s e pkt/s |
//!
//! ## Uso
//!
//! ```no_run
//! use rudp_core::{Endpoint, EndpointConfig};
//! use std::net::SocketAddr;
//! use std::time::Duration;
//!
//! # fn main() -> Result<(), Box<dyn std::error::Error>> {
//! let server = Endpoint::bind(EndpointConfig::new(40001))?;
//! let _server_events = server.start()?;
//!
//! let client = Endpoint::bind(EndpointConfig::new(0))?;
//! let _client_events = client.start()?;
//!
//! let addr: SocketAddr = "127.0.0.1:40001".parse()?;
//! let conn = client.connect(addr, Some(server.npub()), Duration::from_secs(5))?;
//!
//! let stream = conn.open_stream(true).expect("stream affidabile");
//! conn.send(stream, b"ciao");
//! # Ok(())
//! # }
//! ```
//!
//! ## Invarianti (non da rinegoziare)
//!
//! 1. **Si autentica una volta, si cifra sempre**: firma Schnorr sull'handshake, AEAD su ogni
//!    pacchetto successivo.
//! 2. **Chiavi e IV separati per direzione**, nonce = `iv[4] || packet_number[8]`.
//! 3. **Un packet number per trasmissione**: la ritrasmissione ne prende uno nuovo, quindi i
//!    campioni di RTT non sono ambigui e la finestra anti-replay e' banale.
//! 4. **Header in chiaro di 16 B**, tutti i frame dentro il ciphertext, tag 16 B.
//! 5. **ACK a range**, loss detection a soglia di pacchetto o di tempo, cwnd in byte in volo con
//!    pacing; gli ACK non consumano cwnd.
//! 6. **Flow control per stream monotono**, con riannuncio periodico lato ricevente.
//! 7. **Legame dell'identita' attesa** nell'handshake: un signaling compromesso non puo' dirottare.

#![deny(rust_2018_idioms)]

pub mod bech32;
pub mod connection;
pub mod crypto;
pub mod endpoint;
pub mod events;
pub mod files;
pub mod keys;
pub mod nat;
pub mod rate;
pub mod signaling;
pub mod transport;
pub mod wire;

pub use connection::{Connection, Stats};
pub use endpoint::{Endpoint, EndpointConfig, PeerAcceptFilter};
pub use events::{DataEvent, Event, FileEvent, FileSentEvent};
pub use keys::{Npub, Nsec};
pub use nat::{expand_candidates, guess_port_algorithm, NatPortAlgorithm, NatPrediction};
pub use rate::RateCounter;
pub use wire::{DEFAULT_MTU, MAX_MTU, MIN_MTU};
