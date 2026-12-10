//! Misuratore di velocita': si alimenta con i valori cumulativi (byte/pacchetti) a intervalli
//! regolari e calcola la velocita' sull'intervallo trascorso. Sicuro su reset del contatore
//! (connessione nuova): si riparte dalla base senza produrre un picco negativo.

use std::time::{Duration, Instant};

#[derive(Debug, Clone)]
pub struct RateCounter {
    minimum_interval: Duration,
    last_bytes: u64,
    last_packets: u64,
    last_at: Option<Instant>,
    pub bytes_per_second: f64,
    pub packets_per_second: f64,
    pub has_sample: bool,
}

impl Default for RateCounter {
    fn default() -> Self {
        Self::new(Duration::from_millis(200))
    }
}

impl RateCounter {
    pub fn new(minimum_interval: Duration) -> Self {
        Self {
            minimum_interval,
            last_bytes: 0,
            last_packets: 0,
            last_at: None,
            bytes_per_second: 0.0,
            packets_per_second: 0.0,
            has_sample: false,
        }
    }

    /// Aggiorna il campione e ritorna la velocita' in byte/s. Il primo campione fissa la base.
    pub fn sample(&mut self, total_bytes: u64, total_packets: u64, now: Instant) -> f64 {
        let Some(last_at) = self.last_at else {
            self.has_sample = true;
            self.last_bytes = total_bytes;
            self.last_packets = total_packets;
            self.last_at = Some(now);
            return 0.0;
        };

        let seconds = now.saturating_duration_since(last_at).as_secs_f64();
        if seconds < self.minimum_interval.as_secs_f64() {
            return self.bytes_per_second;
        }

        if total_bytes < self.last_bytes || total_packets < self.last_packets {
            self.last_bytes = total_bytes;
            self.last_packets = total_packets;
            self.last_at = Some(now);
            self.bytes_per_second = 0.0;
            self.packets_per_second = 0.0;
            return 0.0;
        }

        self.bytes_per_second = (total_bytes - self.last_bytes) as f64 / seconds;
        self.packets_per_second = (total_packets - self.last_packets) as f64 / seconds;
        self.last_bytes = total_bytes;
        self.last_packets = total_packets;
        self.last_at = Some(now);
        self.bytes_per_second
    }

    pub fn reset(&mut self) {
        self.has_sample = false;
        self.bytes_per_second = 0.0;
        self.packets_per_second = 0.0;
        self.last_bytes = 0;
        self.last_packets = 0;
        self.last_at = None;
    }

    /// Formattazione compatta: B/s, KB/s, MB/s, GB/s.
    pub fn format(bytes_per_second: f64) -> String {
        if !bytes_per_second.is_finite() || bytes_per_second < 0.0 {
            return "-".to_string();
        }
        if bytes_per_second < 1024.0 {
            format!("{bytes_per_second:.0} B/s")
        } else if bytes_per_second < 1024.0 * 1024.0 {
            format!("{:.1} KB/s", bytes_per_second / 1024.0)
        } else if bytes_per_second < 1024.0 * 1024.0 * 1024.0 {
            format!("{:.2} MB/s", bytes_per_second / (1024.0 * 1024.0))
        } else {
            format!("{:.2} GB/s", bytes_per_second / (1024.0 * 1024.0 * 1024.0))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn measures_and_handles_counter_reset() {
        let mut rc = RateCounter::new(Duration::from_millis(100));
        let t0 = Instant::now();
        assert_eq!(rc.sample(0, 0, t0), 0.0);

        let t1 = t0 + Duration::from_millis(500);
        let rate = rc.sample(500_000, 100, t1);
        assert!((rate - 1_000_000.0).abs() < 1.0, "1 MB/s");
        assert!((rc.packets_per_second - 200.0).abs() < 1.0);

        // contatore azzerato (connessione nuova): nessun picco negativo
        let t2 = t1 + Duration::from_millis(500);
        assert_eq!(rc.sample(10, 1, t2), 0.0);
        assert_eq!(rc.bytes_per_second, 0.0);
    }

    #[test]
    fn formats_units() {
        assert_eq!(RateCounter::format(512.0), "512 B/s");
        assert_eq!(RateCounter::format(2048.0), "2.0 KB/s");
        assert_eq!(RateCounter::format(3.5 * 1024.0 * 1024.0), "3.50 MB/s");
        assert_eq!(RateCounter::format(-1.0), "-");
    }
}
