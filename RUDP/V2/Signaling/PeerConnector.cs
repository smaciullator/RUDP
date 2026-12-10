using RUDP.Enums;
using RUDP.Keys;
using RUDP.Utilities;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace RUDP.V2.Signaling
{
    /// <summary>
    /// Trasforma "conosco l'npub di B" in "sono connesso a B":
    /// 1) recupera (o attende) l'annuncio di B, 2) pubblica il proprio annuncio verso B perché anche
    /// lui apra il NAT, 3) fora su tutti i candidati con PUNCH, 4) tenta l'handshake in sequenza sui
    /// candidati (con predizione delle porte per i NAT simmetrici), 5) tiene la prima connessione.
    /// </summary>
    public sealed class PeerConnector : IDisposable
    {
        public const int PunchIntervalMs = 300;
        public const int PunchWindowSeconds = 6;
        public const int AnnounceWaitMs = 2500;

        public event Action<RudpConnection>? ConnectionEstablished;
        public event Action<string>? Log;

        public sealed class KnownPeer
        {
            public string NPubHex = "";
            public string NPubBech32 = "";
            public List<EndpointCandidate> Candidates = new();
            public ulong Counter;
            public long UpdatedAtMs;
        }

        private readonly RudpEndpoint _endpoint;
        private readonly SignalingClient _signaling;
        private readonly string _myHex;
        private readonly ConcurrentDictionary<string, RudpConnection> _peers = new();
        private readonly ConcurrentDictionary<string, KnownPeer> _known = new();
        private readonly ConcurrentDictionary<string, Task<RudpConnection>> _inFlight = new();
        private readonly ConcurrentDictionary<string, byte> _punching = new();
        private readonly object _sync = new();

        public PeerConnector(RudpEndpoint endpoint, SignalingClient signaling)
        {
            _endpoint = endpoint;
            _signaling = signaling;
            _myHex = signaling.LocalNPubHex;
            _signaling.Announcement += OnAnnouncement;
            _endpoint.IncomingConnection += OnIncoming;
        }

        public IReadOnlyCollection<RudpConnection> Connections => _peers.Values.ToArray();
        public IReadOnlyCollection<KnownPeer> KnownPeers => _known.Values.ToArray();

        public RudpConnection? TryGetConnection(string peerNPubBech32) =>
            _peers.TryGetValue(ToHex(peerNPubBech32), out RudpConnection? c) && c.Established ? c : null;

        // ------------------------------------------------------------ annunci in ingresso

        private void OnAnnouncement(PeerAnnouncement a)
        {
            if (a.Revoked)
            {
                _known.TryRemove(a.FromNPub, out _);
                return;
            }

            _known.AddOrUpdate(a.FromNPub,
                _ => new KnownPeer
                {
                    NPubHex = a.FromNPub,
                    NPubBech32 = ToBech32(a.FromNPub),
                    Candidates = a.Endpoints.ToList(),
                    Counter = a.Counter,
                    UpdatedAtMs = a.CreatedAtMs
                },
                (_, old) =>
                {
                    if (a.Counter <= old.Counter)
                        return old;
                    old.Candidates = a.Endpoints.ToList();
                    old.Counter = a.Counter;
                    old.UpdatedAtMs = a.CreatedAtMs;
                    return old;
                });

            // Solo un annuncio *pair* rivolto a me significa "voglio che ti connetta": quello
            // fa partire il punch. Un annuncio pubblico non deve poterci far mandare pacchetti.
            if (a.ToNPub is not null && a.ToNPub == _myHex && a.Endpoints.Count > 0)
                StartPunchWindow(a.FromNPub, a.Endpoints.Select(x => x.Endpoint).ToArray());
        }

        private void StartPunchWindow(string peerHex, string[] endpoints)
        {
            if (!_punching.TryAdd(peerHex, 0))
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    while (sw.Elapsed < TimeSpan.FromSeconds(PunchWindowSeconds))
                    {
                        foreach (string ep in endpoints)
                            if (TryParse(ep, out EndPoint? target))
                                _endpoint.SendPunch(target);
                        await Task.Delay(PunchIntervalMs).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _punching.TryRemove(peerHex, out _);
                }
            });
        }

        // ------------------------------------------------------------ connessioni in ingresso

        private void OnIncoming(RudpConnection conn)
        {
            string hex = ToHex(conn.RemoteNPubBech32);
            lock (_sync)
            {
                if (_peers.TryGetValue(hex, out RudpConnection? existing) && existing.Established &&
                    existing.ConnectionId != conn.ConnectionId)
                {
                    // Connessione simultanea dai due lati: entrambi tengono quella con conn id minore.
                    if (existing.ConnectionId < conn.ConnectionId)
                    {
                        Log?.Invoke($"doppia connessione con {hex[..12]}..: tengo quella esistente");
                        conn.Terminate("duplicate connection", notifyPeer: false);
                        return;
                    }
                    existing.Terminate("replaced by lower conn id", notifyPeer: false);
                }
                _peers[hex] = conn;
            }

            Log?.Invoke($"peer connesso (in ingresso): {hex[..12]}.. da {conn.RemoteEndPoint}");
            ConnectionEstablished?.Invoke(conn);
        }

        // ------------------------------------------------------------ connessione in uscita

        public async Task<RudpConnection> ConnectAsync(string peerNPubBech32, int timeoutMs = 15000,
            CancellationToken ct = default)
        {
            string hex = ToHex(peerNPubBech32);
            if (TryGetConnection(peerNPubBech32) is RudpConnection already)
                return already;

            Task<RudpConnection> task = _inFlight.GetOrAdd(hex,
                _ => ConnectCoreAsync(hex, peerNPubBech32, timeoutMs, ct));
            try
            {
                return await task.ConfigureAwait(false);
            }
            finally
            {
                _inFlight.TryRemove(hex, out _);
            }
        }

        private async Task<RudpConnection> ConnectCoreAsync(string hex, string peerNPubBech32, int timeoutMs,
            CancellationToken ct)
        {
            Stopwatch sw = Stopwatch.StartNew();

            if (!_known.TryGetValue(hex, out KnownPeer? peer) || peer.Candidates.Count == 0)
            {
                _signaling.Request(peerNPubBech32);
                peer = await WaitForAnnouncementAsync(hex, AnnounceWaitMs, ct).ConfigureAwait(false);
            }
            if (peer is null || peer.Candidates.Count == 0)
                throw new TimeoutException($"nessun annuncio valido per {peerNPubBech32[..12]}..");

            // Dico al peer che voglio connettermi: lui aprira' il proprio NAT verso di me.
            _signaling.Grant(peerNPubBech32);

            List<EndPoint> candidates = ExpandCandidates(peer.Candidates);
            Log?.Invoke($"connessione a {hex[..12]}.. su {candidates.Count} candidati");

            using CancellationTokenSource punchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task punch = Task.Run(() => PunchLoopAsync(candidates, punchCts.Token));

            try
            {
                foreach (EndPoint ep in candidates)
                {
                    int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                    if (remaining <= 200 || ct.IsCancellationRequested)
                        break;

                    int perAttempt = Math.Min(1500, remaining);
                    try
                    {
                        RudpConnection conn = await _endpoint.ConnectAsync(ep, peerNPubBech32, perAttempt, ct)
                            .ConfigureAwait(false);
                        lock (_sync) _peers[hex] = conn;
                        Log?.Invoke($"connesso a {hex[..12]}.. via {ep} in {sw.ElapsedMilliseconds} ms");
                        ConnectionEstablished?.Invoke(conn);
                        return conn;
                    }
                    catch (TimeoutException)
                    {
                        Log?.Invoke($"candidato {ep} non risponde");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                }
            }
            finally
            {
                punchCts.Cancel();
                try { await punch.ConfigureAwait(false); } catch { }
            }

            throw new TimeoutException($"impossibile connettersi a {peerNPubBech32[..12]}..");
        }

        private async Task<KnownPeer?> WaitForAnnouncementAsync(string hex, int ms, CancellationToken ct)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (_known.TryGetValue(hex, out KnownPeer? p) && p.Candidates.Count > 0)
                    return p;
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            return _known.TryGetValue(hex, out KnownPeer? last) ? last : null;
        }

        private async Task PunchLoopAsync(List<EndPoint> candidates, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (EndPoint ep in candidates)
                    _endpoint.SendPunch(ep);
                try
                {
                    await Task.Delay(PunchIntervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Candidati diretti + predizione per i NAT simmetrici: dai mapping osservati si deduce
        /// l'algoritmo di allocazione delle porte e si provano le successive.
        /// </summary>
        private List<EndPoint> ExpandCandidates(List<EndpointCandidate> candidates)
        {
            List<EndPoint> direct = new();
            foreach (EndpointCandidate c in candidates)
                if (TryParse(c.Endpoint, out EndPoint? ep) && !direct.Any(x => x.Equals(ep)))
                    direct.Add(ep);

            List<EndPoint> result = new(direct);
            foreach (IGrouping<string, IPEndPoint> group in direct
                         .OfType<IPEndPoint>()
                         .GroupBy(e => e.Address.ToString())
                         .Where(g => g.Count() >= 2))
            {
                IPEndPoint[] sorted = group.OrderBy(e => e.Port).ToArray();
                EndPoint? e1 = sorted.ElementAtOrDefault(0);
                EndPoint? e2 = sorted.ElementAtOrDefault(1);
                EndPoint? e3 = sorted.ElementAtOrDefault(2);

                NATPortAlgorithm alg = NATUtilities.GuessUserNATPortAlgorithm(e1, e2, e3,
                    out int nextPort, out int interval);

                if (nextPort <= 0 || nextPort > 65535)
                    continue;

                IPAddress addr = sorted[0].Address;
                List<int> predicted = new();
                if (alg == NATPortAlgorithm.Skip && interval > 0)
                    for (int i = 1; i <= 3; i++)
                        predicted.Add(nextPort + (i - 1) * interval);
                else
                    for (int i = 0; i < 3; i++)
                        predicted.Add(nextPort + i);

                foreach (int port in predicted)
                {
                    if (port <= 0 || port > 65535)
                        continue;
                    IPEndPoint ep = new(addr, port);
                    if (!result.Any(x => x.Equals(ep)))
                        result.Add(ep);
                }
            }

            return result;
        }

        internal static bool TryParse(string s, out EndPoint? ep)
        {
            ep = null;
            int idx = s.LastIndexOf(':');
            if (idx <= 0 || idx == s.Length - 1)
                return false;
            if (!IPAddress.TryParse(s[..idx], out IPAddress? ip))
                return false;
            if (!int.TryParse(s[(idx + 1)..], out int port) || port <= 0 || port > 65535)
                return false;
            ep = new IPEndPoint(ip, port);
            return true;
        }

        private static string ToHex(string bech32) =>
            Convert.ToHexString(NPub.FromBech32(bech32).Ec.ToBytes()).ToLowerInvariant();

        private static string ToBech32(string hex) =>
            NPub.FromHex(hex).Bech32;

        public void Dispose()
        {
            _signaling.Announcement -= OnAnnouncement;
            _endpoint.IncomingConnection -= OnIncoming;
        }
    }
}
