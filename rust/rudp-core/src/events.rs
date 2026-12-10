//! Eventi consegnati all'applicazione. Un solo canale per endpoint, nessun callback invocato
//! mentre lo stato della connessione e' bloccato (evita deadlock e re-entranza).

use crate::connection::Connection;
use std::fmt;
use std::path::PathBuf;

#[derive(Clone)]
pub struct DataEvent {
    pub conn: u64,
    pub stream: u32,
    pub offset: u64,
    pub data: Vec<u8>,
}

impl fmt::Debug for DataEvent {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "Data {{ conn: {:#x}, stream: {}, offset: {}, len: {} }}",
            self.conn,
            self.stream,
            self.offset,
            self.data.len()
        )
    }
}

#[derive(Clone, Debug)]
pub struct FileEvent {
    pub conn: u64,
    pub stream: u32,
    pub path: PathBuf,
    pub size: u64,
    pub hash_verified: bool,
    /// Byte gia' presenti nel `.part` prima di questa offerta (ripresa).
    pub resumed_from: u64,
}

#[derive(Clone, Debug)]
pub struct FileSentEvent {
    pub conn: u64,
    pub stream: u32,
    pub bytes: u64,
}

#[derive(Clone)]
pub enum Event {
    /// Connessione in ingresso completata (lato server).
    Connected(Connection),
    Data(DataEvent),
    FileReceived(FileEvent),
    /// Tutti i byte del file sono stati accodati (il peer li confermera' con gli ACK).
    FileSent(FileSentEvent),
    Closed {
        conn: u64,
        reason: String,
    },
    Warning(String),
}

impl fmt::Debug for Event {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Event::Connected(c) => write!(f, "Connected({:#x})", c.id()),
            Event::Data(d) => write!(f, "Data({d:?})"),
            Event::FileReceived(e) => write!(f, "FileReceived({e:?})"),
            Event::FileSent(e) => write!(f, "FileSent({e:?})"),
            Event::Closed { conn, reason } => write!(f, "Closed({conn:#x}, {reason})"),
            Event::Warning(w) => write!(f, "Warning({w})"),
        }
    }
}
