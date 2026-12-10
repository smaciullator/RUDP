using System.Diagnostics;

namespace RUDP.V2
{
    /// <summary>
    /// Misuratore di velocità: si alimenta con i valori cumulativi (byte/pacchetti) a intervalli
    /// regolari e calcola la velocità istantanea sull'intervallo trascorso.
    /// Riusabile da form, console e test.
    /// </summary>
    public sealed class RateCounter
    {
        private double _minimumIntervalSeconds;

        public double BytesPerSecond { get; private set; }
        public double PacketsPerSecond { get; private set; }
        public bool HasSample { get; private set; }

        public RateCounter(double minimumIntervalSeconds = 0.2)
        {
            _minimumIntervalSeconds = minimumIntervalSeconds;
        }

        private ulong _lastBytes;
        private ulong _lastPackets;
        private long _lastTicks;

        /// <summary>
        /// Aggiorna il campione e ritorna la velocità in byte/s.
        /// Il primo campione serve solo a fissare la base (ritorna 0).
        /// </summary>
        public double Sample(ulong totalBytes, ulong totalPackets, long nowTicks)
        {
            if (!HasSample)
            {
                HasSample = true;
                _lastBytes = totalBytes;
                _lastPackets = totalPackets;
                _lastTicks = nowTicks;
                BytesPerSecond = 0;
                PacketsPerSecond = 0;
                return 0;
            }

            double seconds = (nowTicks - _lastTicks) / (double)Stopwatch.Frequency;
            if (seconds < _minimumIntervalSeconds)
                return BytesPerSecond;

            // i contatori della connessione sono monotoni: se calano (connessione nuova, id riusato)
            // si riparte dalla base senza produrre un picco negativo
            if (totalBytes < _lastBytes || totalPackets < _lastPackets)
            {
                _lastBytes = totalBytes;
                _lastPackets = totalPackets;
                _lastTicks = nowTicks;
                BytesPerSecond = 0;
                PacketsPerSecond = 0;
                return 0;
            }

            BytesPerSecond = (totalBytes - _lastBytes) / seconds;
            PacketsPerSecond = (totalPackets - _lastPackets) / seconds;

            _lastBytes = totalBytes;
            _lastPackets = totalPackets;
            _lastTicks = nowTicks;
            return BytesPerSecond;
        }

        public void Reset()
        {
            HasSample = false;
            BytesPerSecond = 0;
            PacketsPerSecond = 0;
            _lastBytes = 0;
            _lastPackets = 0;
            _lastTicks = 0;
        }

        /// <summary>Formattazione compatta: B/s, KB/s, MB/s.</summary>
        public static string Format(double bytesPerSecond)
        {
            if (double.IsNaN(bytesPerSecond) || bytesPerSecond < 0)
                return "-";
            if (bytesPerSecond < 1024)
                return $"{bytesPerSecond:F0} B/s";
            if (bytesPerSecond < 1024 * 1024)
                return $"{bytesPerSecond / 1024:F1} KB/s";
            if (bytesPerSecond < 1024L * 1024 * 1024)
                return $"{bytesPerSecond / (1024 * 1024):F2} MB/s";
            return $"{bytesPerSecond / (1024L * 1024 * 1024):F2} GB/s";
        }
    }
}
