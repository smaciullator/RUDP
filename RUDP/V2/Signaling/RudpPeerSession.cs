using RUDP.Keys;
using System.Collections.Concurrent;

namespace RUDP.V2.Signaling
{
    /// <summary>
    /// Facciata applicativa: endpoint + signaling + connettore per npub, con un modello a eventi
    /// unico usato dalla console, dall'app WinForms e dalle probe.
    /// Stream 0 = dati affidabili, stream 1 = dati in modalità stream.
    /// </summary>
    public sealed class RudpPeerSession : IDisposable
    {
        public const uint ReliableStream = 0;
        public const uint UnreliableStream = 1;

        public RudpEndpoint Endpoint { get; }
        public SignalingClient Signaling { get; }
        public PeerConnector Connector { get; }
        public string NPubBech32 { get; }

        /// <summary>Se false, accetta connessioni solo dagli npub a cui abbiamo concesso la connessione.</summary>
        public bool AutoAcceptPeers { get; set; } = true;

        public event Action<RudpConnection>? PeerConnected;
        public event Action<RudpConnection, uint, byte[]>? DataReceived;
        public event Action<RudpConnection, FileReceivedEventArgs>? FileReceived;
        public event Action<string>? Log;

        private readonly NSec _nsec;
        private readonly ConcurrentDictionary<string, byte> _granted = new();
        private readonly ConcurrentDictionary<ulong, byte> _wired = new();

        public RudpPeerSession(string nsecBech32, int port, IEnumerable<SignalingServerRef> servers,
            int maxMtu = 1500)
        {
            _nsec = NSec.FromBech32(nsecBech32);
            NPubBech32 = _nsec.DerivePublicKey().Bech32;
            Endpoint = new RudpEndpoint(port, nsecBech32, maxMtu);
            Signaling = new SignalingClient(Endpoint, nsecBech32, servers);
            Connector = new PeerConnector(Endpoint, Signaling);

            Endpoint.PeerAcceptFilter = AcceptIncomingPeer;
            Endpoint.Error += e => Log?.Invoke($"endpoint: {e.Message}");
            Signaling.Log += m => Log?.Invoke($"signaling: {m}");
            Connector.Log += m => Log?.Invoke($"connector: {m}");
            Connector.ConnectionEstablished += OnPeerConnected;
        }

        private bool AcceptIncomingPeer(string peerNPubBech32) =>
            AutoAcceptPeers || _granted.ContainsKey(peerNPubBech32);

        private void OnPeerConnected(RudpConnection conn)
        {
            if (!_wired.TryAdd(conn.ConnectionId, 0))
                return;

            conn.DataReceived += e => DataReceived?.Invoke(conn, e.StreamId, e.Data);
            conn.FileReceived += e => FileReceived?.Invoke(conn, e);
            conn.ConnectionClosed += (closedConn, reason) =>
            {
                _wired.TryRemove(conn.ConnectionId, out _);
                Log?.Invoke($"connessione chiusa con {conn.RemoteNPubBech32}: {reason}");
            };

            PeerConnected?.Invoke(conn);
        }

        public async Task StartAsync(CancellationToken ct = default)
        {
            Endpoint.Start();
            await Signaling.StartAsync(ct).ConfigureAwait(false);
            Log?.Invoke($"session pronta: npub {NPubBech32[..12]}..., endpoint {Endpoint.LocalEndPoint}");
        }

        public Task<RudpConnection> ConnectAsync(string peerNPubBech32, int timeoutMs = 15000,
            CancellationToken ct = default) => Connector.ConnectAsync(peerNPubBech32, timeoutMs, ct);

        /// <summary>Concede la connessione a un peer (pubblica un annuncio pair cifrato verso di lui).</summary>
        public void Grant(string peerNPubBech32)
        {
            _granted[peerNPubBech32] = 0;
            Signaling.Grant(peerNPubBech32);
        }

        public void Revoke(string peerNPubBech32)
        {
            _granted.TryRemove(peerNPubBech32, out _);
            Signaling.Revoke(peerNPubBech32);
        }

        public bool Send(RudpConnection conn, ReadOnlySpan<byte> data) => conn.Send(ReliableStream, data);

        public bool SendUnreliable(RudpConnection conn, ReadOnlySpan<byte> data) =>
            conn.SendUnreliable(UnreliableStream, data);

        public Task<ulong> SendFileAsync(RudpConnection conn, string localPath, string? remoteName = null) =>
            conn.SendFileAsync(localPath, remoteName);

        public void Dispose()
        {
            Signaling.Dispose();
            Connector.Dispose();
            Endpoint.Dispose();
        }
    }
}
