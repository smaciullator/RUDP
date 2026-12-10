//! RUDP v2 — formato sul filo.
//!
//! Header in chiaro, minimo e fisso (16 B); tutti i frame stanno DENTRO il ciphertext AEAD.
//! Questo modulo e' l'unica descrizione del layout: trasporto e signaling lo condividono.

/// Magic "RP" — un datagramma casuale non viene interpretato come header valido.
pub const MAGIC: u16 = 0x5052;
/// Versione del protocollo sul filo.
pub const VERSION: u8 = 1;

pub const HEADER_SIZE: usize = 16;
pub const TAG_SIZE: usize = 16;
/// Header + tag: quello che resta dell'MTU per i frame.
pub const OVERHEAD: usize = HEADER_SIZE + TAG_SIZE;

pub const DEFAULT_MTU: usize = 1400;
pub const MAX_MTU: usize = 9000;
pub const MIN_MTU: usize = 1200;

pub const TYPE_HANDSHAKE: u8 = 0;
pub const TYPE_DATA: u8 = 1;
pub const TYPE_VERSION_NEGOTIATION: u8 = 2;
pub const TYPE_PUNCH: u8 = 3;

pub const HS_HELLO: u8 = 1;
pub const HS_ACCEPT: u8 = 2;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Header {
    pub version: u8,
    pub typ: u8,
    pub flags: u8,
    pub conn_id: u64,
    pub pn: u32,
}

pub fn write_header(dst: &mut [u8], typ: u8, flags: u8, conn_id: u64, pn: u32) {
    debug_assert!(dst.len() >= HEADER_SIZE);
    dst[0..2].copy_from_slice(&MAGIC.to_le_bytes());
    dst[2] = VERSION;
    dst[3] = (typ & 0x0F) | ((flags & 0x0F) << 4);
    dst[4..12].copy_from_slice(&conn_id.to_le_bytes());
    dst[12..16].copy_from_slice(&pn.to_le_bytes());
}

pub fn read_header(src: &[u8]) -> Option<Header> {
    if src.len() < HEADER_SIZE {
        return None;
    }
    if u16::from_le_bytes([src[0], src[1]]) != MAGIC {
        return None;
    }
    Some(Header {
        version: src[2],
        typ: src[3] & 0x0F,
        flags: src[3] >> 4,
        conn_id: u64::from_le_bytes(src[4..12].try_into().ok()?),
        pn: u32::from_le_bytes(src[12..16].try_into().ok()?),
    })
}

// ---------------------------------------------------------------- varint

/// Varint compatto QUIC-like: 1, 2, 4 o 8 byte, prefisso a 2 bit (i bit del valore
/// piu' significativi, quindi lettura/scrittura big-endian).
pub fn varint_size(v: u64) -> usize {
    if v < 1 << 6 {
        1
    } else if v < 1 << 14 {
        2
    } else if v < 1 << 30 {
        4
    } else {
        8
    }
}

pub fn write_varint(dst: &mut [u8], v: u64) -> usize {
    if v < 1 << 6 {
        dst[0] = v as u8;
        1
    } else if v < 1 << 14 {
        dst[0..2].copy_from_slice(&((v as u16) | (1 << 14)).to_be_bytes());
        2
    } else if v < 1 << 30 {
        dst[0..4].copy_from_slice(&((v as u32) | (2 << 30)).to_be_bytes());
        4
    } else {
        dst[0..8].copy_from_slice(&(v | (3 << 62)).to_be_bytes());
        8
    }
}

pub fn read_varint(src: &[u8]) -> Option<(u64, usize)> {
    let first = *src.first()?;
    let len = 1usize << (first >> 6);
    if src.len() < len {
        return None;
    }
    let raw = match len {
        1 => first as u64,
        2 => u16::from_be_bytes([src[0], src[1]]) as u64,
        4 => u32::from_be_bytes([src[0], src[1], src[2], src[3]]) as u64,
        _ => u64::from_be_bytes(src[0..8].try_into().ok()?),
    };
    let mask = if len == 8 {
        (1u64 << 62) - 1
    } else {
        (1u64 << (len * 8 - 2)) - 1
    };
    Some((raw & mask, len))
}

// ---------------------------------------------------------------- frame

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum FrameType {
    Pad = 0,
    StreamData = 1,
    StreamFin = 2,
    StreamReset = 3,
    Ack = 4,
    MaxStreamData = 5,
    Ping = 6,
    PingAck = 7,
    HandshakeDone = 8,
    FileOffer = 9,
    FileAccept = 10,
    Close = 11,
}

impl FrameType {
    pub fn from_u8(v: u8) -> Option<Self> {
        Some(match v {
            0 => FrameType::Pad,
            1 => FrameType::StreamData,
            2 => FrameType::StreamFin,
            3 => FrameType::StreamReset,
            4 => FrameType::Ack,
            5 => FrameType::MaxStreamData,
            6 => FrameType::Ping,
            7 => FrameType::PingAck,
            8 => FrameType::HandshakeDone,
            9 => FrameType::FileOffer,
            10 => FrameType::FileAccept,
            11 => FrameType::Close,
            _ => return None,
        })
    }
}

/// Accumulatore dei frame di un pacchetto (quello che diventa il payload in chiaro).
#[derive(Debug, Default)]
pub struct FrameWriter {
    buf: Vec<u8>,
}

impl FrameWriter {
    pub fn new(capacity: usize) -> Self {
        Self {
            buf: Vec::with_capacity(capacity),
        }
    }

    pub fn len(&self) -> usize {
        self.buf.len()
    }

    pub fn is_empty(&self) -> bool {
        self.buf.is_empty()
    }

    pub fn as_slice(&self) -> &[u8] {
        &self.buf
    }

    pub fn into_vec(self) -> Vec<u8> {
        self.buf
    }

    pub fn clear(&mut self) {
        self.buf.clear();
    }

    pub fn byte(&mut self, b: u8) {
        self.buf.push(b);
    }

    pub fn var(&mut self, v: u64) {
        let mut tmp = [0u8; 8];
        let n = write_varint(&mut tmp, v);
        self.buf.extend_from_slice(&tmp[..n]);
    }

    pub fn bytes(&mut self, b: &[u8]) {
        self.buf.extend_from_slice(b);
    }
}

/// Lettore posizionale dei frame di un pacchetto decifrato.
pub struct FrameCursor<'a> {
    src: &'a [u8],
    pos: usize,
}

impl<'a> FrameCursor<'a> {
    pub fn new(src: &'a [u8]) -> Self {
        Self { src, pos: 0 }
    }

    pub fn done(&self) -> bool {
        self.pos >= self.src.len()
    }

    pub fn byte(&mut self) -> Option<u8> {
        let b = *self.src.get(self.pos)?;
        self.pos += 1;
        Some(b)
    }

    pub fn var(&mut self) -> Option<u64> {
        let (v, n) = read_varint(&self.src[self.pos..])?;
        self.pos += n;
        Some(v)
    }

    pub fn take(&mut self, len: usize) -> Option<&'a [u8]> {
        let end = self.pos.checked_add(len)?;
        if end > self.src.len() {
            return None;
        }
        let s = &self.src[self.pos..end];
        self.pos = end;
        Some(s)
    }

    pub fn rest(&mut self) -> &'a [u8] {
        let s = &self.src[self.pos..];
        self.pos = self.src.len();
        s
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn header_round_trip() {
        let mut buf = [0u8; HEADER_SIZE];
        write_header(&mut buf, TYPE_DATA, 0, 0x1122_3344_5566_7788, 42);
        assert_eq!(&buf[0..2], b"RP");
        let h = read_header(&buf).expect("header");
        assert_eq!(h.typ, TYPE_DATA);
        assert_eq!(h.conn_id, 0x1122_3344_5566_7788);
        assert_eq!(h.pn, 42);
    }

    #[test]
    fn varint_boundaries() {
        for v in [
            0u64,
            1,
            63,
            64,
            16383,
            16384,
            (1 << 30) - 1,
            1 << 30,
            u64::MAX >> 2,
        ] {
            let mut buf = [0u8; 8];
            let n = write_varint(&mut buf, v);
            assert_eq!(n, varint_size(v));
            let (back, read) = read_varint(&buf[..n]).expect("varint");
            assert_eq!(back, v);
            assert_eq!(read, n);
        }
    }

    #[test]
    fn frame_writer_cursor_round_trip() {
        let mut w = FrameWriter::new(64);
        w.byte(FrameType::StreamData as u8);
        w.var(300);
        w.var(70000);
        w.bytes(&[1, 2, 3]);

        let mut c = FrameCursor::new(w.as_slice());
        assert_eq!(c.byte(), Some(FrameType::StreamData as u8));
        assert_eq!(c.var(), Some(300));
        assert_eq!(c.var(), Some(70000));
        assert_eq!(c.take(3), Some(&[1u8, 2, 3][..]));
        assert!(c.done());
    }
}
