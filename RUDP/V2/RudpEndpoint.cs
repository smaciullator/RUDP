using RUDP.Keys;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RUDP.V2
{
    public enum EndpointState
    {
        Stopped = 0,
        Running = 1
    }

    /// <summary>
    /// Endpoint v2: demux per connection id, ricezione a batch su un buffer pinned,
    /// timer per ritrasmissioni/pacing. La connessione possiede tutta la logica di protocollo.
    /// </summary>
    public sealed class RudpEndpoint : IDisposable
    {
        public event Action<RudpConnection>? IncomingConnection;
        public event Action<Exception>? Error;

        public string NPubBech32 { get; }
        public EndpointState State { get; private set; } = EndpointState.Stopped;
        public EndPoint? LocalEndPoint => _socket?.LocalEndPoint;
        public int MaxMtu { get; }
        public double SimulatedTxLossRate { get; set; }

        /// <summary>
        /// Whitelist applicativa valutata PRIMA di completare l'handshake in ingresso:
        /// se ritorna false il peer non viene accettato (nessun ACCEPT, nessuna sessione).
        /// </summary>
        public Func<string, bool>? PeerAcceptFilter { get; set; }

        internal bool AcceptPeer(string npubBech32) => PeerAcceptFilter?.Invoke(npubBech32) ?? true;

        private const int TickIntervalMs = 2;

        private readonly string _nsecBech32;
        private readonly int _port;
        private readonly ConcurrentDictionary<ulong, RudpConnection> _connections = new();
        private Socket? _socket;
        private CancellationTokenSource? _cts;
        private Thread? _rxThread;
        private Thread? _tickThread;

        public RudpEndpoint(int port = 0, string? nsecBech32 = null, int maxMtu = 1500)
        {
            _port = port;
            MaxMtu = Math.Clamp(maxMtu, 1200, Wire.MaxMtu);
            if (string.IsNullOrEmpty(nsecBech32))
                _nsecBech32 = KeyPair.GenerateNew().NSec.Bech32;
            else
                _nsecBech32 = nsecBech32!;
            NPubBech32 = NSec.FromBech32(_nsecBech32).DerivePublicKey().Bech32;
        }

        public void Start()
        {
            if (State == EndpointState.Running)
                return;

            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                _socket.SetIPProtectionLevel(IPProtectionLevel.Unrestricted);
            _socket.DontFragment = true;
            _socket.SendBufferSize = 4 * 1024 * 1024;
            _socket.ReceiveBufferSize = 4 * 1024 * 1024;
            _socket.Bind(new IPEndPoint(IPAddress.Any, _port));

            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;

            _rxThread = new Thread(() => ReceiveLoop(token)) { IsBackground = true, Name = "rudp-v2-rx" };
            _tickThread = new Thread(() => TickLoop(token)) { IsBackground = true, Name = "rudp-v2-tick" };
            _rxThread.Start();
            _tickThread.Start();
            State = EndpointState.Running;
        }

        public void Stop()
        {
            if (State != EndpointState.Running)
                return;

            _cts?.Cancel();
            try { _socket?.Close(); } catch { }
            _socket = null;

            _rxThread?.Join(500);
            _tickThread?.Join(500);
            _rxThread = null;
            _tickThread = null;
            _cts?.Dispose();
            _cts = null;

            foreach (RudpConnection c in _connections.Values)
                c.Close("endpoint stopped");
            _connections.Clear();

            State = EndpointState.Stopped;
        }

        public async Task<RudpConnection> ConnectAsync(EndPoint remote, string? expectedNPubBech32 = null,
            int timeoutMs = 5000, CancellationToken ct = default)
        {
            if (State != EndpointState.Running)
                throw new InvalidOperationException("Endpoint non avviato");

            ulong connId = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
            RudpConnection conn = new(this, true, remote, connId, _nsecBech32);
            _connections[connId] = conn;

            conn.StartHandshake(expectedNPubBech32);

            try
            {
                await conn.HandshakeCompletion.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                conn.Close("connect failed");
                throw;
            }

            conn.ProbePathMtu(MaxMtu);
            return conn;
        }

        internal void SendRaw(EndPoint to, byte[] data, int length)
        {
            Socket? s = _socket;
            if (s is null)
                return;
            if (SimulatedTxLossRate > 0 && Random.Shared.NextDouble() < SimulatedTxLossRate)
                return;

            try
            {
                s.SendTo(data, 0, length, SocketFlags.None, to);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
            {
                Error?.Invoke(ex);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Error?.Invoke(ex);
            }
        }

        /// <summary>
        /// Datagramma di punch: esce dal socket dati e serve solo ad aprire il mapping NAT verso
        /// il destinatario. Nessuna risposta, nessuno stato, nessun payload.
        /// </summary>
        internal void SendPunch(EndPoint to)
        {
            byte[] pkt = new byte[Wire.HeaderSize];
            Wire.WriteHeader(pkt, Wire.TypePunch, 0, 0, 0);
            SendRaw(to, pkt, pkt.Length);
        }

        internal void SendVersionNegotiation(EndPoint to)
        {
            byte[] pkt = new byte[Wire.HeaderSize];
            Wire.WriteHeader(pkt, Wire.TypeVersionNegotiation, 0, 0, 0);
            SendRaw(to, pkt, pkt.Length);
        }

        internal void RemoveConnection(RudpConnection conn)
        {
            _connections.TryRemove(conn.ConnectionId, out _);
        }

        private void ReceiveLoop(CancellationToken token)
        {
            byte[] buffer = GC.AllocateArray<byte>(Wire.MaxMtu, pinned: true);
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);

            while (!token.IsCancellationRequested)
            {
                int length;
                try
                {
                    from = new IPEndPoint(IPAddress.Any, 0);
                    length = _socket!.ReceiveFrom(buffer, ref from);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    if (token.IsCancellationRequested)
                        return;
                    continue;
                }
                catch (Exception ex)
                {
                    Error?.Invoke(ex);
                    continue;
                }

                if (length < Wire.HeaderSize)
                    continue;

                try
                {
                    Dispatch(buffer, length, from);
                }
                catch (Exception ex)
                {
                    Error?.Invoke(ex);
                }
            }
        }

        private void Dispatch(byte[] buffer, int length, EndPoint from)
        {
            if (!Wire.TryReadHeader(buffer.AsSpan(0, length), out byte type, out _, out ulong connId,
                    out _, out byte version))
                return;

            if (_connections.TryGetValue(connId, out RudpConnection? conn))
            {
                conn.OnDatagram(buffer, length, from);
                MaybeAnnounce(conn);
                return;
            }

            // Handshake in ingresso: crea la connessione lato server
            if (version != Wire.Version || type != Wire.TypeHandshake || length <= Wire.HeaderSize + 1)
                return;
            if (buffer[Wire.HeaderSize] != Wire.HsHello)
                return;

            RudpConnection created = new(this, false, from, connId, _nsecBech32);
            _connections[connId] = created;
            created.OnDatagram(buffer, length, from);
            MaybeAnnounce(created);
        }

        private void MaybeAnnounce(RudpConnection conn)
        {
            if (conn.IsClient || conn.Announced || !conn.Established)
                return;
            conn.Announced = true;
            IncomingConnection?.Invoke(conn);
        }

        private void TickLoop(CancellationToken token)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (!token.IsCancellationRequested)
            {
                long now = Stopwatch.GetTimestamp();
                foreach (RudpConnection conn in _connections.Values)
                {
                    try
                    {
                        conn.Tick(now);
                    }
                    catch (Exception ex)
                    {
                        Error?.Invoke(ex);
                    }
                }

                int sleep = TickIntervalMs - (int)sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                Thread.Sleep(Math.Max(1, sleep));
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
