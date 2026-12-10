using RUDP.Keys;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace RUDP.V2.Signaling
{
    public sealed class FederatedServerRef
    {
        public EndPoint EndPoint = null!;
        public string NPubBech32 = "";
        public override string ToString() => $"{EndPoint} ({NPubBech32[..Math.Min(12, NPubBech32.Length)]}...)";
    }

    /// <summary>
    /// Signaling server v2: autentica i peer con l'handshake, tiene una inbox di envelope
    /// (firmati, cifrati al destinatario) e federa con i server in whitelist.
    /// Non puo' leggere ne' alterare gli endpoint: verifica solo la firma dell'autore.
    /// </summary>
    public sealed class SignalingServerHost : IDisposable
    {
        public const int EnvelopeTtlSeconds = 90;
        public const int MaxEnvelopesPerRecipient = 128;
        public const int MaxFetchResults = 32;

        public event Action<string>? Log;
        public event Action<PeerAnnouncement>? AnnouncementSeen; // solo metadati, per diagnostica

        public int InboxCount { get { lock (_sync) return _inbox.Count; } }

        public string DebugInbox()
        {
            lock (_sync)
                return string.Join(" ", _inbox.Values.Select(e =>
                    $"{(e.FromHex.Length > 8 ? e.FromHex[..8] : e.FromHex)}>{(e.ToHex == "*" ? "pub" : e.ToHex[..8])}:k{e.Kind}"));
        }
        public int PeerCount => _peers.Count;
        public int FederationLinkCount => _federation.Count;
        public string NPubBech32 { get; }

        private sealed class ConnCtx
        {
            public RudpConnection Conn = null!;
            public string NpubHex = "";
            public bool IsFederation;
            public SigFramer Framer = new();
        }

        private sealed class InboxEntry
        {
            public byte[] Envelope = Array.Empty<byte>();
            public string FromHex = "";
            public string ToHex = "*";
            public bool IsPublic;
            public byte Kind;
            public long CreatedAtMs;
            public long ExpiresTicks;
        }

        private readonly RudpEndpoint _endpoint;
        private readonly string _npubHex;
        private readonly string _nsec;
        private readonly Dictionary<string, FederatedServerRef> _whitelist = new();
        private readonly Dictionary<ulong, ConnCtx> _conns = new();
        private readonly ConcurrentDictionary<string, RudpConnection> _peers = new();
        private readonly ConcurrentDictionary<string, RudpConnection> _federation = new();
        private readonly Dictionary<string, InboxEntry> _inbox = new();
        private readonly Dictionary<string, long> _seenEnvelopes = new();
        private readonly Dictionary<string, (long WindowStart, int Count)> _announceBudget = new();
        private readonly object _sync = new();
        private CancellationTokenSource? _cts;
        private Task? _federationLoop;
        private Task? _sweepLoop;

        public SignalingServerHost(int port, string nsecBech32,
            IEnumerable<FederatedServerRef>? federationWhitelist = null, RudpEndpoint? endpoint = null)
        {
            // se l'identita' non e' configurata se ne genera una effimera (come faceva la v1)
            _nsec = string.IsNullOrEmpty(nsecBech32) ? KeyPair.GenerateNew().NSec.Bech32 : nsecBech32;
            NSec identity = NSec.FromBech32(_nsec);
            _npubHex = Convert.ToHexString(identity.DerivePublicKey().Ec.ToBytes()).ToLowerInvariant();
            NPubBech32 = identity.DerivePublicKey().Bech32;

            foreach (FederatedServerRef r in federationWhitelist ?? Array.Empty<FederatedServerRef>())
            {
                string hex = Convert.ToHexString(NPub.FromBech32(r.NPubBech32).Ec.ToBytes()).ToLowerInvariant();
                if (hex != _npubHex)
                    _whitelist[hex] = r;
            }

            _endpoint = endpoint ?? new RudpEndpoint(port, _nsec, maxMtu: 9000);
            _endpoint.IncomingConnection += OnIncomingConnection;
            _endpoint.Error += e => Log?.Invoke($"endpoint: {e.Message}");
        }

        public void Start()
        {
            _endpoint.Start();
            _cts = new CancellationTokenSource();
            _federationLoop = Task.Run(() => FederationLoopAsync(_cts.Token));
            _sweepLoop = Task.Run(() => SweepLoopAsync(_cts.Token));
            Log?.Invoke($"signaling server su {_endpoint.LocalEndPoint}, npub {NPubBech32[..12]}..., whitelist {_whitelist.Count}");
        }

        // ------------------------------------------------------------ connessioni

        private void OnIncomingConnection(RudpConnection conn)
        {
            string hex = ToHex(conn.RemoteNPubBech32);
            bool federation = _whitelist.ContainsKey(hex);
            Register(conn, hex, federation);
        }

        private void Register(RudpConnection conn, string npubHex, bool federation)
        {
            ConnCtx ctx = new() { Conn = conn, NpubHex = npubHex, IsFederation = federation };
            lock (_sync) _conns[conn.ConnectionId] = ctx;

            if (federation)
            {
                _federation[npubHex] = conn;
                FlushInboxTo(conn);
            }
            else
            {
                _peers[npubHex] = conn;
            }

            conn.DataReceived += e => OnData(ctx, e);
            conn.ConnectionClosed += (_, reason) =>
            {
                lock (_sync) _conns.Remove(conn.ConnectionId);
                if (federation)
                    _federation.TryRemove(npubHex, out _);
                else
                    _peers.TryRemove(npubHex, out _);
                Log?.Invoke($"{(federation ? "federazione" : "peer")} {npubHex[..12]}.. disconnesso: {reason}");
            };
        }

        private void FlushInboxTo(RudpConnection fed)
        {
            List<byte[]> pending = new();
            long now = DateTime.UtcNow.Ticks;
            lock (_sync)
                foreach (InboxEntry entry in _inbox.Values)
                    if (entry.ExpiresTicks >= now)
                        pending.Add(entry.Envelope);

            foreach (byte[] env in pending)
                fed.Send(0, SigCodec.Fwd(env));
        }

        private void OnData(ConnCtx ctx, StreamDataEventArgs e)
        {
            if (e.StreamId != 0)
                return;
            ctx.Framer.Append(e.Data);
            while (ctx.Framer.TryRead(out SigMsg type, out byte[] payload))
            {
                try
                {
                    Handle(ctx, type, payload);
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"errore {type} da {ctx.NpubHex[..12]}..: {ex.Message}");
                }
            }
        }

        // ------------------------------------------------------------ messaggi

        private void Handle(ConnCtx ctx, SigMsg type, byte[] payload)
        {
            switch (type)
            {
                case SigMsg.Probe:
                {
                    if (payload.Length < 8)
                        return;
                    ulong nonce = BitConverter.ToUInt64(payload, 0);
                    string ep = (ctx.Conn.RemoteEndPoint as IPEndPoint)?.ToString() ?? "";
                    ctx.Conn.Send(0, SigCodec.ProbeAck(nonce, ep, (ushort)EnvelopeTtlSeconds));
                    break;
                }

                case SigMsg.Announce:
                {
                    if (payload.Length > Envelope.MaxSize)
                    {
                        return;
                    }
                    byte[] id = SHA256.HashData(payload);
                    if (!Envelope.VerifyAuthor(payload, out EnvelopeHeader h))
                    {
                        ctx.Conn.Send(0, SigCodec.AnnounceAck(id, false, 1)); // firma non valida
                        Log?.Invoke($"annuncio rifiutato: firma non valida (da {ctx.NpubHex[..12]}..)");
                        return;
                    }
                    if (h.FromHex != ctx.NpubHex)
                    {
                        ctx.Conn.Send(0, SigCodec.AnnounceAck(id, false, 3)); // autore != sessione
                        return;
                    }
                    if (!RateLimitAnnounce(ctx.NpubHex))
                    {
                        ctx.Conn.Send(0, SigCodec.AnnounceAck(id, false, 2)); // rate limit
                        return;
                    }
                    Store(id, payload, h, forward: !ctx.IsFederation);
                    ctx.Conn.Send(0, SigCodec.AnnounceAck(id, true, 0));
                    break;
                }

                case SigMsg.Fwd:
                {
                    if (!ctx.IsFederation)
                        return;
                    if (payload.Length > Envelope.MaxSize)
                        return;
                    byte[] id = SHA256.HashData(payload);
                    if (!Envelope.VerifyAuthor(payload, out EnvelopeHeader h))
                    {
                        Log?.Invoke($"FWD rifiutato: firma non valida da server {ctx.NpubHex[..12]}..");
                        return;
                    }
                    Store(id, payload, h, forward: false); // un solo hop: la mesh e' completa
                    break;
                }

                case SigMsg.Fetch:
                {
                    List<string> authors = ParseAuthors(payload);
                    List<byte[]> results = new();
                    long now = DateTime.UtcNow.Ticks;

                    lock (_sync)
                    {
                        foreach (InboxEntry entry in _inbox.Values)
                        {
                            if (entry.ExpiresTicks < now)
                                continue;
                            bool mine = !entry.IsPublic && entry.ToHex == ctx.NpubHex;
                            bool publicWanted = entry.IsPublic &&
                                                (authors.Count == 0 || authors.Contains(entry.FromHex));
                            if (mine || publicWanted)
                                results.Add(entry.Envelope);
                            if (results.Count >= MaxFetchResults)
                                break;
                        }
                    }

                    foreach (byte[] env in results)
                        ctx.Conn.Send(0, SigCodec.Deliver(env));
                    break;
                }
            }
        }

        private static List<string> ParseAuthors(byte[] payload)
        {
            List<string> list = new();
            if (payload.Length < 1)
                return list;
            int count = payload[0];
            for (int i = 0; i < count; i++)
            {
                int off = 1 + i * 32;
                if (off + 32 > payload.Length)
                    break;
                list.Add(Convert.ToHexString(payload, off, 32).ToLowerInvariant());
            }
            return list;
        }

        // ------------------------------------------------------------ inbox

        private void Store(byte[] id, byte[] envelope, EnvelopeHeader h, bool forward)
        {
            string key = h.FromHex + "|" + (h.IsPublic ? "*" : h.ToHex);
            long now = DateTime.UtcNow.Ticks;
            long expires = now + TimeSpan.FromSeconds(EnvelopeTtlSeconds).Ticks;

            lock (_sync)
            {
                if (h.Kind == Envelope.KindRevoke)
                {
                    _inbox.Remove(key);
                }
                else
                {
                    _inbox[key] = new InboxEntry
                    {
                        Envelope = envelope,
                        FromHex = h.FromHex,
                        ToHex = h.IsPublic ? "*" : h.ToHex,
                        IsPublic = h.IsPublic,
                        Kind = h.Kind,
                        CreatedAtMs = (long)h.CreatedAtMs,
                        ExpiresTicks = expires
                    };

                    int perRecipient = _inbox.Values.Count(e => e.ToHex == (h.IsPublic ? "*" : h.ToHex));
                    if (perRecipient > MaxEnvelopesPerRecipient)
                        EvictOldest(h.IsPublic ? "*" : h.ToHex);
                }

                _seenEnvelopes[Convert.ToHexString(id).ToLowerInvariant()] = expires;
            }

            // consegna immediata al destinatario se connesso
            if (!h.IsPublic && _peers.TryGetValue(h.ToHex, out RudpConnection? target))
                target.Send(0, SigCodec.Deliver(envelope));

            if (!forward)
                return;

            foreach (RudpConnection fed in _federation.Values)
                fed.Send(0, SigCodec.Fwd(envelope));
        }

        private void EvictOldest(string toHex)
        {
            KeyValuePair<string, InboxEntry>? oldest = null;
            foreach (KeyValuePair<string, InboxEntry> kv in _inbox)
                if (kv.Value.ToHex == toHex && (oldest is null || kv.Value.CreatedAtMs < oldest.Value.Value.CreatedAtMs))
                    oldest = kv;
            if (oldest is not null)
                _inbox.Remove(oldest.Value.Key);
        }

        /// <summary>
        /// Budget a finestra: un peer pubblica legittimamente un burst (pubblico + grant + revoca),
        /// quindi 8 annunci ogni 10 s, non 1 ogni 5.
        /// </summary>
        private bool RateLimitAnnounce(string npubHex)
        {
            const int maxPerWindow = 8;
            long now = DateTime.UtcNow.Ticks;
            lock (_sync)
            {
                if (!_announceBudget.TryGetValue(npubHex, out (long WindowStart, int Count) b) ||
                    now - b.WindowStart > TimeSpan.FromSeconds(10).Ticks)
                {
                    _announceBudget[npubHex] = (now, 1);
                    return true;
                }
                if (b.Count >= maxPerWindow)
                    return false;
                _announceBudget[npubHex] = (b.WindowStart, b.Count + 1);
                return true;
            }
        }

        // ------------------------------------------------------------ loop

        private async Task SweepLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                    long now = DateTime.UtcNow.Ticks;
                    lock (_sync)
                    {
                        foreach (string k in _inbox.Where(kv => kv.Value.ExpiresTicks < now).Select(kv => kv.Key).ToArray())
                            _inbox.Remove(k);
                        foreach (string k in _seenEnvelopes.Where(kv => kv.Value < now).Select(kv => kv.Key).ToArray())
                            _seenEnvelopes.Remove(k);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"sweep: {ex.Message}");
                }
            }
        }

        /// <summary>La mesh e' completa: apre la connessione solo il server con npub lessicograficamente minore.</summary>
        private async Task FederationLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (KeyValuePair<string, FederatedServerRef> kv in _whitelist)
                {
                    if (_federation.ContainsKey(kv.Key))
                        continue;
                    if (string.CompareOrdinal(_npubHex, kv.Key) >= 0)
                        continue; // la apre l'altro

                    try
                    {
                        RudpConnection conn = await _endpoint.ConnectAsync(kv.Value.EndPoint, kv.Value.NPubBech32, 3000, ct)
                            .ConfigureAwait(false);
                        Register(conn, kv.Key, federation: true);
                        Log?.Invoke($"federazione stabilita con {kv.Value.EndPoint}");
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        // riprova al giro successivo
                    }
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private static string ToHex(string bech32) =>
            Convert.ToHexString(NPub.FromBech32(bech32).Ec.ToBytes()).ToLowerInvariant();

        public void Dispose()
        {
            _cts?.Cancel();
            _endpoint.Dispose();
            _cts?.Dispose();
            _cts = null;
        }
    }
}
