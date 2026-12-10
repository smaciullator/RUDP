//! Signaling v2: envelope firmato/cifrato, codec dei messaggi, riferimenti ai server.
//!
//! Il client (pubblicazione, PROBE, FETCH) e il server (inbox, federazione, rate limit) si
//! appoggiano a questo modulo; la logica di orchestrazione vive fuori dalla libreria di trasporto.

pub mod envelope;
pub mod messages;
pub mod server_ref;

pub use envelope::{Announcement, EndpointCandidate, EnvelopeHeader};
pub use messages::{SigFramer, SigMsg};
pub use server_ref::ServerRef;
