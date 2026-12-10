using RUDP.Keys;
using RUDP.Utilities;
using System.Diagnostics;
using System.Net;

namespace RUDP.V2.Signaling
{
    public sealed class SignalingServerRef
    {
        public EndPoint EndPoint = null!;
        public string NPubBech32 = "";
        public override string ToString() => $"{EndPoint} ({NPubBech32[..Math.Min(12, NPubBech32.Length)]}...)";
    }

    /// <summary>
    /// Client di signaling v2: si connette a 1..3 server, raccoglie i propri endpoint pubblici
    /// con PROBE, pubblica gli annunci (firmati, e cifrati quando destinati a un singolo peer)
    /// e riceve gli annunci a lui indirizzati.
    /// </summary>
    public sealed class SignalingClient : IDisposable
    {
        public const int RefreshSeconds = 30;
        public const int AnnounceTtlSeconds = 90;
        public const string StreamNote = "signaling v2 su stream 0";

        public event Action<PeerAnnouncement>? Announcement;
        public event Action<string>? Log;
        public event Action<string, bool>? PublishResult; // envelope id hex, ok

        public bool PublishPublic { get; set; }

        private readonly RudpEndpoint _endpoint;
        private readonly NSec _nsec;
        private readonly string _myHex;
        private readonly List<SignalingServerRef> _servers;
        private readonly List<Link> _links = new();
        private readonly HashSet<string> _grants = new();
        private readonly Dictionary<string, ulong> _sendCounters = new();
        private readonly Dictionary<string, ulong> _seenCounters = new();
        private readonly List<string> _observed = new();
        private readonly object _sync = new();
        private CancellationTokenSource? _cts;
        private Task? _loop;

        private sealed class Link
        {
            public SignalingServerRef Ref = null!;
            public RudpConnection Conn = null!;
            public SigFramer Framer = new();
            public TaskCompletionSource<string>? Probe;
            public ulong ProbeNonce;
        }

        public SignalingClient(RudpEndpoint endpoint, string nsecBech32, IEnumerable<SignalingServerRef> servers,
            bool publishPublic = true)
        {
            _endpoint = endpoint;
            _nsec = NSec.FromBech32(nsecBech32);
            _myHex = Convert.ToHexString(_nsec.DerivePublicKey().Ec.ToBytes()).ToLowerInvariant();
            _servers = servers.ToList();
            PublishPublic = publishPublic;
        }

        public string LocalNPubBech32 => NPub.FromHex(_myHex).Bech32;
        public string LocalNPubHex => _myHex;

        public IReadOnlyList<string> ObservedEndpoints
        {
            get { lock (_sync) return _observed.ToArray(); }
        }

        public async Task StartAsync(CancellationToken ct = default)
        {
            if (_servers.Count == 0)
                throw new InvalidOperationException("Nessun signaling server configurato");
            if (_servers.Count > 3)
                throw new InvalidOperationException("Massimo 3 signaling server per peer");

            foreach (SignalingServerRef s in _servers)
                await ConnectAsync(s, ct).ConfigureAwait(false);

            await ProbeAllAsync().ConfigureAwait(false);
            PublishAll();
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => LoopAsync(_cts.Token));
        }

        private async Task ConnectAsync(SignalingServerRef s, CancellationToken ct)
        {
            RudpConnection conn = await _endpoint.ConnectAsync(s.EndPoint, s.NPubBech32, 5000, ct).ConfigureAwait(false);
            Link link = new() { Ref = s, Conn = conn };
            conn.DataReceived += e => OnData(link, e);
            conn.ConnectionClosed += (_, reason) =>
            {
                lock (_sync) _links.Remove(link);
                Log?.Invoke($"server {s.EndPoint} disconnesso: {reason}");
            };
            lock (_sync) _links.Add(link);
            // recupera subito cio' che il server ha gia' per me (pair) e gli annunci pubblici
            conn.Send(0, SigCodec.Fetch(Array.Empty<string>()));
            Log?.Invoke($"connesso a {s.EndPoint}");
        }

        private async Task ProbeAllAsync()
        {
            List<Link> snapshot;
            lock (_sync) snapshot = _links.ToList();
            if (snapshot.Count == 0)
                return;

            List<Task<string>> waits = new();
            foreach (Link l in snapshot)
            {
                l.Probe = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                l.ProbeNonce = (ulong)Random.Shared.NextInt64();
                waits.Add(l.Probe.Task);
                l.Conn.Send(0, SigCodec.Probe(l.ProbeNonce));
            }

            await Task.WhenAny(Task.WhenAll(waits), Task.Delay(1000)).ConfigureAwait(false);

            lock (_sync)
            {
                _observed.Clear();
                foreach (Link l in snapshot)
                    if (l.Probe is not null && l.Probe.Task.IsCompletedSuccessfully)
                    {
                        string ep = l.Probe.Task.Result;
                        if (!_observed.Contains(ep))
                            _observed.Add(ep);
                    }
            }
        }

        private void OnData(Link link, StreamDataEventArgs e)
        {
            if (e.StreamId != 0)
                return;

            link.Framer.Append(e.Data);
            while (link.Framer.TryRead(out SigMsg type, out byte[] payload))
            {
                try
                {
                    Handle(link, type, payload);
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"errore messaggio {type}: {ex.Message}");
                }
            }
        }

        private void Handle(Link link, SigMsg type, byte[] payload)
        {
            switch (type)
            {
                case SigMsg.ProbeAck:
                {
                    if (payload.Length < 12)
                        return;
                    ulong nonce = BitConverter.ToUInt64(payload, 0);
                    int len = BitConverter.ToUInt16(payload, 10);
                    if (payload.Length < 12 + len)
                        return;
                    string ep = System.Text.Encoding.ASCII.GetString(payload, 12, len);
                    if (link.Probe is not null && link.ProbeNonce == nonce)
                        link.Probe.TrySetResult(ep);
                    break;
                }
                case SigMsg.AnnounceAck:
                {
                    if (payload.Length < 34)
                        return;
                    bool ok = payload[32] == 1;
                    PublishResult?.Invoke(Convert.ToHexString(payload, 0, 32).ToLowerInvariant(), ok);
                    if (!ok)
                        Log?.Invoke($"annuncio rifiutato dal server {link.Ref.EndPoint} (motivo {payload[33]})");
                    break;
                }
                case SigMsg.Deliver:
                {
                    if (!Envelope.TryOpen(payload, _nsec, out PeerAnnouncement a))
                    {
                        Log?.Invoke("annuncio ricevuto non valido (firma o cifratura)");
                        return;
                    }
                    if (!AcceptFreshness(a))
                    {
                        Log?.Invoke("annuncio scartato: replay o troppo vecchio");
                        return;
                    }
                    // La controparte deve essere una di quelle a cui ho concesso la connessione.
                    Announcement?.Invoke(a);
                    break;
                }
            }
        }

        /// <summary>Timestamp + contatore monotono per coppia: blocca replay e riordini.</summary>
        private bool AcceptFreshness(PeerAnnouncement a)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (a.CreatedAtMs > now + 60_000)
                return false;
            if (now - a.CreatedAtMs > AnnounceTtlSeconds * 1000L)
                return false;

            string key = a.FromNPub + "|" + (a.ToNPub ?? "*");
            lock (_sync)
            {
                if (_seenCounters.TryGetValue(key, out ulong last) && a.Counter <= last)
                    return false;
                _seenCounters[key] = a.Counter;
                return true;
            }
        }

        // ------------------------------------------------------------ pubblicazione

        public void Grant(string peerNPubBech32)
        {
            string hex = Convert.ToHexString(NPub.FromBech32(peerNPubBech32).Ec.ToBytes()).ToLowerInvariant();
            lock (_sync) _grants.Add(hex);
            PublishTo(hex);
        }

        public void Revoke(string peerNPubBech32)
        {
            string hex = Convert.ToHexString(NPub.FromBech32(peerNPubBech32).Ec.ToBytes()).ToLowerInvariant();
            lock (_sync) _grants.Remove(hex);
            Announce(hex, Envelope.KindRevoke, Array.Empty<EndpointCandidate>());
        }

        public void PublishAll()
        {
            if (PublishPublic)
                Announce(null, Envelope.KindAnnounce, CurrentCandidates());
            foreach (string g in _grants.ToArray())
                Announce(g, Envelope.KindAnnounce, CurrentCandidates());
        }

        private void PublishTo(string toHex) => Announce(toHex, Envelope.KindAnnounce, CurrentCandidates());

        private List<EndpointCandidate> CurrentCandidates()
        {
            List<EndpointCandidate> list = new();
            int mtu = _endpoint.MaxMtu;
            lock (_sync)
            {
                foreach (string ep in _observed)
                    list.Add(new EndpointCandidate { Endpoint = ep, Mtu = 1400, Local = false });
            }

            try
            {
                string localEp = $"{NetworkUtilities.GetLocalIPAddress()}:{((IPEndPoint)_endpoint.LocalEndPoint!).Port}";
                if (!list.Any(x => x.Endpoint == localEp))
                    list.Add(new EndpointCandidate { Endpoint = localEp, Mtu = mtu, Local = true });
            }
            catch
            {
                // nessuna interfaccia IPv4: si pubblica solo cio' che si e' osservato
            }
            return list;
        }

        private void Announce(string? toHex, byte kind, IReadOnlyList<EndpointCandidate> eps)
        {
            string key = toHex ?? "*";
            ulong counter;
            lock (_sync)
            {
                _sendCounters.TryGetValue(key, out ulong last);
                counter = last + 1;
                _sendCounters[key] = counter;
            }

            NPub? to = toHex is null ? null : NPub.FromHex(toHex);
            byte[] env;
            try
            {
                env = Envelope.Create(_nsec, to, kind, counter, eps, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out byte[] id);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"creazione envelope fallita: {ex.Message}");
                return;
            }

            List<Link> links;
            lock (_sync) links = _links.ToList();
            foreach (Link l in links)
                l.Conn.Send(0, SigCodec.Announce(env));
        }

        public void Request(string peerNPubBech32)
        {
            string hex = Convert.ToHexString(NPub.FromBech32(peerNPubBech32).Ec.ToBytes()).ToLowerInvariant();
            List<Link> links;
            lock (_sync) links = _links.ToList();
            foreach (Link l in links)
                l.Conn.Send(0, SigCodec.Fetch(new[] { hex }));
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(RefreshSeconds), ct).ConfigureAwait(false);
                    await ProbeAllAsync().ConfigureAwait(false);
                    PublishAll();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"refresh fallito: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            _cts?.Cancel();
            List<Link> links;
            lock (_sync)
            {
                links = _links.ToList();
                _links.Clear();
            }
            foreach (Link l in links)
                l.Conn.Close("signaling client disposed");
            _cts?.Dispose();
            _cts = null;
        }
    }
}
