//! Stato degli stream e controllo di congestione.
//!
//! Il controllo di congestione lavora in **byte in volo** (non byte/secondo) con pacing a token
//! bucket: slow start, congestion avoidance, riduzione moltiplicativa al massimo una volta per RTT.

use std::collections::{BTreeMap, VecDeque};
use std::sync::Arc;
use std::time::{Duration, Instant};

/// Finestra di flusso iniziale per stream (1 MB).
pub const FLOW_WINDOW: u64 = 1 << 20;
/// Segmenti in attesa di consegna ordinata al massimo = 4 finestre.
pub const MAX_PENDING: u64 = 4 * FLOW_WINDOW;

#[derive(Debug)]
pub(crate) struct Segment {
    pub stream_id: u32,
    pub offset: u64,
    pub data: Vec<u8>,
}

impl Segment {
    pub fn len(&self) -> usize {
        self.data.len()
    }
}

#[derive(Debug)]
pub(crate) struct SendStream {
    pub id: u32,
    pub reliable: bool,
    pub unsent: VecDeque<Arc<Segment>>,
    pub retransmit: VecDeque<Arc<Segment>>,
    pub in_flight: BTreeMap<u64, Arc<Segment>>,
    pub next_offset: u64,
    pub acked_offset: u64,
    pub max_offset: u64,
    /// Byte accodati e non ancora confermati: contatore O(1), non un `sum()` sulle code.
    pub queued: i64,
    pub fin_queued: bool,
    pub fin_offset: u64,
    pub fin_acked: bool,
}

impl SendStream {
    pub fn new(id: u32, reliable: bool) -> Self {
        Self {
            id,
            reliable,
            unsent: VecDeque::new(),
            retransmit: VecDeque::new(),
            in_flight: BTreeMap::new(),
            next_offset: 0,
            acked_offset: 0,
            max_offset: FLOW_WINDOW,
            queued: 0,
            fin_queued: false,
            fin_offset: 0,
            fin_acked: false,
        }
    }

    pub fn has_data(&self) -> bool {
        !self.retransmit.is_empty()
            || !self.unsent.is_empty()
            || (self.fin_queued && !self.fin_acked)
    }

    pub fn queue(&mut self, offset: u64, data: Vec<u8>) {
        let len = data.len();
        self.unsent.push_back(Arc::new(Segment {
            stream_id: self.id,
            offset,
            data,
        }));
        self.next_offset = offset + len as u64;
        self.queued += len as i64;
    }
}

#[derive(Debug)]
pub(crate) struct RecvStream {
    pub id: u32,
    pub reliable: bool,
    pub next_offset: u64,
    pub pending: BTreeMap<u64, Vec<u8>>,
    pub advertised_max: u64,
    pub pending_bytes: u64,
    pub fin_received: bool,
    pub final_size: u64,
}

impl RecvStream {
    pub fn new(id: u32, reliable: bool, next_offset: u64) -> Self {
        Self {
            id,
            reliable,
            next_offset,
            pending: BTreeMap::new(),
            advertised_max: next_offset + FLOW_WINDOW,
            pending_bytes: 0,
            fin_received: false,
            final_size: 0,
        }
    }
}

#[derive(Debug)]
pub(crate) struct SentPacket {
    pub size: usize,
    pub sent_at: Instant,
    pub ack_eliciting: bool,
    pub segments: Vec<Arc<Segment>>,
    pub frames: Vec<Vec<u8>>,
}

impl SentPacket {
    pub fn new() -> Self {
        Self {
            size: 0,
            sent_at: Instant::now(),
            ack_eliciting: false,
            segments: Vec::new(),
            frames: Vec::new(),
        }
    }
}

/// MSS di riferimento prima della MTU discovery.
pub const MSS_DEFAULT: usize = 1200;

#[derive(Debug)]
pub(crate) struct CongestionControl {
    pub mss: usize,
    pub cwnd: f64,
    pub ssthresh: f64,
    pub srtt_ms: f64,
    pub rttvar_ms: f64,
    pub has_rtt: bool,
    pub in_flight: i64,
    tokens: f64,
    last_refill: Option<Instant>,
    last_reduction: Option<Instant>,
}

impl CongestionControl {
    pub fn new(mss: usize) -> Self {
        Self {
            mss,
            cwnd: 10.0 * mss as f64,
            ssthresh: f64::MAX,
            srtt_ms: 0.0,
            rttvar_ms: 0.0,
            has_rtt: false,
            in_flight: 0,
            tokens: 0.0,
            last_refill: None,
            last_reduction: None,
        }
    }

    pub fn on_rtt_sample(&mut self, rtt_ms: f64) {
        if !self.has_rtt {
            self.srtt_ms = rtt_ms;
            self.rttvar_ms = rtt_ms / 2.0;
            self.has_rtt = true;
            return;
        }
        self.rttvar_ms = 0.75 * self.rttvar_ms + 0.25 * (self.srtt_ms - rtt_ms).abs();
        self.srtt_ms = 0.875 * self.srtt_ms + 0.125 * rtt_ms;
    }

    /// Byte confermati: libera la finestra e cresce secondo slow start / CA.
    pub fn on_ack(&mut self, acked_bytes: u64) {
        self.in_flight = (self.in_flight - acked_bytes as i64).max(0);
        if (self.cwnd as u64) < self.ssthresh as u64 {
            self.cwnd += acked_bytes as f64;
        } else {
            self.cwnd += self.mss as f64 * acked_bytes as f64 / self.cwnd.max(self.mss as f64);
        }
        self.cwnd = self.cwnd.min((1u64 << 30) as f64);
    }

    pub fn on_loss(&mut self, now: Instant) {
        let rtt = Duration::from_secs_f64((self.srtt_ms.max(1.0)) / 1000.0);
        if let Some(last) = self.last_reduction {
            if now.duration_since(last) < rtt {
                return;
            }
        }
        self.last_reduction = Some(now);
        self.cwnd = (self.cwnd / 2.0).max(2.0 * self.mss as f64);
        self.ssthresh = self.cwnd;
    }

    fn refill(&mut self, now: Instant) {
        let rtt_s = if self.has_rtt {
            (self.srtt_ms.max(1.0)) / 1000.0
        } else {
            0.05
        };
        let rate = self.cwnd / rtt_s;

        match self.last_refill {
            None => {
                self.last_refill = Some(now);
                if self.tokens <= 0.0 {
                    // Burst iniziale: senza, il primo invio si blocca sempre.
                    self.tokens = 2.0 * self.mss as f64;
                }
            }
            Some(last) => {
                let elapsed = now.saturating_duration_since(last).as_secs_f64();
                self.last_refill = Some(now);
                self.tokens =
                    (self.tokens + elapsed * rate).min((self.cwnd).max(2.0 * self.mss as f64));
            }
        }
    }

    pub fn can_send(&mut self, size: usize, now: Instant) -> bool {
        self.refill(now);
        self.in_flight + size as i64 <= self.cwnd as i64 && self.tokens >= size as f64
    }

    pub fn on_sent(&mut self, size: usize) {
        self.in_flight += size as i64;
        self.tokens -= size as f64;
    }

    pub fn pto(&self) -> Duration {
        let ms = if self.has_rtt {
            (self.srtt_ms + 4.0 * self.rttvar_ms).max(200.0)
        } else {
            500.0
        };
        Duration::from_secs_f64(ms / 1000.0)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cwnd_grows_in_slow_start_then_halves_on_loss() {
        let mut cc = CongestionControl::new(1200);
        let start = cc.cwnd;
        cc.on_ack(1200);
        assert!(cc.cwnd > start);
        let before = cc.cwnd;
        cc.on_loss(Instant::now());
        assert!(cc.cwnd <= before / 2.0 + 1.0);
    }

    #[test]
    fn loss_reduction_is_limited_to_once_per_rtt() {
        let mut cc = CongestionControl::new(1200);
        cc.on_rtt_sample(100.0);
        let now = Instant::now();
        cc.on_loss(now);
        let after_first = cc.cwnd;
        cc.on_loss(now);
        assert_eq!(
            cc.cwnd, after_first,
            "seconda perdita nello stesso RTT ignorata"
        );
    }

    #[test]
    fn pto_floor() {
        let mut cc = CongestionControl::new(1200);
        assert_eq!(cc.pto(), Duration::from_millis(500));
        cc.on_rtt_sample(10.0);
        assert_eq!(cc.pto(), Duration::from_millis(200));
        cc.on_rtt_sample(300.0);
        assert!(cc.pto() > Duration::from_millis(200));
    }
}
