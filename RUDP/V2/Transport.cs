namespace RUDP.V2
{
    /// <summary>Un pezzo di flusso con offset assoluto nel flusso.</summary>
    internal sealed class Segment
    {
        public uint StreamId;
        public ulong Offset;
        public byte[] Data = Array.Empty<byte>();
        public int Length => Data.Length;
        public bool Fin;
    }

    internal sealed class SendStream
    {
        public uint Id;
        public bool Reliable;

        public readonly Queue<Segment> Unsent = new();
        public readonly Queue<Segment> Retransmit = new();
        public readonly SortedDictionary<ulong, Segment> InFlight = new();

        public ulong NextOffset;
        public ulong AckedOffset;
        public ulong MaxOffset = 1UL << 20;

        /// <summary>Byte accodati e non ancora confermati (Unsent+Retransmit+InFlight). O(1).</summary>
        public long Queued;

        public bool FinQueued;
        public ulong FinOffset;
        public bool FinAcked;

        public long QueuedBytes => Queued;

        public bool HasData => Retransmit.Count > 0 || Unsent.Count > 0 || (FinQueued && !FinAcked);
    }

    internal sealed class RecvStream
    {
        public uint Id;
        public bool Reliable;
        public ulong NextOffset;
        public readonly SortedDictionary<ulong, byte[]> Pending = new();
        public ulong AdvertisedMax;
        public long PendingBytes;
        public bool FinReceived;
        public ulong FinalSize;
    }

    internal sealed class SentPacket
    {
        public uint Pn;
        public int Size;
        public long SentTicks;
        public bool AckEliciting;
        public readonly List<Segment> Segments = new();
        public readonly List<byte[]> Frames = new();
    }

    /// <summary>
    /// Congestion control in byte in volo (non byte/secondo) + pacing.
    /// Slow start / congestion avoidance / decrease moltiplicativa una volta per RTT.
    /// </summary>
    internal sealed class CongestionControl
    {
        public const int MssDefault = 1200;

        public int Mss = MssDefault;
        public double Cwnd;
        public double Ssthresh = double.MaxValue;

        public double SrttMs;
        public double RttVarMs;
        public bool HasRtt;

        public long InFlight;

        public double PacingRate;   // byte/s
        public double Tokens;
        private long _lastRefillTicks;
        private long _lastReductionTicks;

        public CongestionControl() => Cwnd = 10.0 * MssDefault;

        public void OnRttSample(double rttMs)
        {
            if (!HasRtt)
            {
                SrttMs = rttMs;
                RttVarMs = rttMs / 2;
                HasRtt = true;
                return;
            }
            RttVarMs = 0.75 * RttVarMs + 0.25 * Math.Abs(SrttMs - rttMs);
            SrttMs = 0.875 * SrttMs + 0.125 * rttMs;
        }

        public void OnAck(long bytesAcked, long nowTicks)
        {
            InFlight = Math.Max(0, InFlight - bytesAcked);

            if (Cwnd < Ssthresh)
                Cwnd += bytesAcked;                                  // slow start
            else
                Cwnd += (double)Mss * bytesAcked / Math.Max(Cwnd, Mss); // congestion avoidance

            Cwnd = Math.Min(Cwnd, 1L << 30);
            _lastRefillTicks = nowTicks; // forza un refill pulito dopo un ack
        }

        public void OnLoss(int lostBytes, long nowTicks)
        {
            // Al massimo una riduzione per RTT (evita di dimezzare per ogni pacchetto del volo)
            long rttTicks = HasRtt ? (long)(Math.Max(SrttMs, 1) * 10_000) : 10_000_000;
            if (nowTicks - _lastReductionTicks < rttTicks)
                return;

            _lastReductionTicks = nowTicks;
            Cwnd = Math.Max(Cwnd / 2.0, 2.0 * Mss);
            Ssthresh = Cwnd;
        }

        public void Refill(long nowTicks)
        {
            double rate = PacingRate;
            if (rate <= 0)
            {
                double rtt = HasRtt ? Math.Max(SrttMs, 1) : 50;
                rate = Cwnd * 1000.0 / rtt;
                PacingRate = rate;
            }

            if (_lastRefillTicks == 0)
            {
                _lastRefillTicks = nowTicks;
                if (Tokens <= 0)
                    Tokens = 2.0 * Mss; // burst iniziale, altrimenti il primo invio si blocca
                return;
            }

            double elapsedSec = (nowTicks - _lastRefillTicks) / 10_000_000.0;
            _lastRefillTicks = nowTicks;
            Tokens = Math.Min(Tokens + elapsedSec * rate, Math.Max(Cwnd, 2.0 * Mss));
        }

        public bool CanSend(int size, long nowTicks)
        {
            Refill(nowTicks);
            return InFlight + size <= Cwnd && Tokens >= size;
        }

        public void OnSent(int size, long nowTicks)
        {
            InFlight += size;
            Tokens -= size;
            PacingRate = 0; // ricalcolata al prossimo refill con il nuovo srtt
        }

        public double PtoMs => HasRtt ? Math.Max(200, SrttMs + 4 * RttVarMs) : 500;
    }
}
