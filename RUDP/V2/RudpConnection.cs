using RUDP.Keys;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RUDP.V2
{
    public sealed class StreamDataEventArgs : EventArgs
    {
        public uint StreamId { get; init; }
        public ulong Offset { get; init; }
        public byte[] Data { get; init; } = Array.Empty<byte>();
    }

    public sealed class FileReceivedEventArgs : EventArgs
    {
        public string Path { get; init; } = "";
        public ulong Size { get; init; }
        public bool HashVerified { get; init; }
    }

    internal sealed class FileSendState
    {
        public uint StreamId;
        public string Path = "";
        public string RemoteName = "";
        public ulong Size;
        public byte[] Hash = Array.Empty<byte>();
        public ulong Offset;
        public bool Accepted;
        public bool Finished;
        public TaskCompletionSource<ulong> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FileStream? Stream;
    }

    internal sealed class FileRecvState
    {
        public uint StreamId;
        public string FinalPath = "";
        public string TempPath = "";
        public string MetaPath = "";
        public ulong Size;
        public byte[] Hash = Array.Empty<byte>();
        public ulong WrittenOffset;
        public FileStream? Stream;
        public IncrementalHash? Hasher;
    }

    /// <summary>
    /// Connessione v2: handshake firmato (Schnorr) con chiavi effimere, poi SOLO AEAD per pacchetto.
    /// Un lock per connessione: il percorso caldo e' dominato da AEAD e syscall.
    /// </summary>
    public sealed class RudpConnection : IDisposable
    {
        public const int FlowWindow = 1 << 20;
        public const ulong RekeyPackets = 1UL << 24;

        public string RemoteNPubBech32 { get; private set; } = "";
        public EndPoint RemoteEndPoint { get; internal set; }
        public bool IsClient { get; }
        public ulong ConnectionId { get; }
        public bool Established { get; private set; }
        public bool Closed { get; private set; }
        public int PathMtu { get; private set; } = Wire.DefaultMtu;
        public int Mss => Math.Max(256, PathMtu - Wire.Overhead - 16);

        public double Cwnd => _cc.Cwnd;
        public double BytesInFlight => _cc.InFlight;
        public double SrttMs => _cc.SrttMs;
        public ulong PacketsSent => _packetsSent;
        public ulong PacketsReceived => _packetsReceived;
        public ulong BytesSent { get; private set; }
        public ulong BytesReceived { get; private set; }
        public int SentPacketsInMemory => _sent.Count;

        /// <summary>
        /// Byte accodati e non ancora usciti sul filo (unsent + da ritrasmettere + in volo).
        /// Serve alle applicazioni che producono più di quanto la pipe regga: leggendo questo
        /// valore possono saltare il payload successivo invece di accumulare ritardo in coda.
        /// </summary>
        public long QueuedBytes
        {
            get
            {
                lock (_sync)
                {
                    long total = 0;
                    foreach (SendStream stream in _sendStreams.Values)
                        total += stream.Queued;
                    return total;
                }
            }
        }

        /// <summary>Diagnostica per i test: stato interno compatto.</summary>
        internal int _dbgCompleted, _dbgRaised;

        public string DebugState =>
            $"done={_dbgCompleted} evt={_dbgRaised} filesIn={_filesIn.Count} filesOut={_filesOut.Count} q={_controlQueue.Count} " +
            $"recv=[{string.Join(",", _recvStreams.Values.Select(r => $"{r.Id}:{r.NextOffset}/{r.Pending.Count}{(r.FinReceived ? "/FIN" : "")}"))}] " +
            $"send=[{string.Join(",", _sendStreams.Values.Select(x => $"{x.Id}:{x.NextOffset}/{x.Queued}{(x.FinAcked ? "/FA" : x.FinQueued ? "/FQ" : "")}"))}]";

        public event Action<StreamDataEventArgs>? DataReceived;
        public event Action<FileReceivedEventArgs>? FileReceived;
        public event Action<RudpConnection, string>? ConnectionClosed;

        public bool AutoAcceptFiles { get; set; } = true;
        public string DownloadFolder { get; set; } = Path.Combine(Path.GetTempPath(), "RUDP_V2_DOWNLOAD");

        /// <summary>Hook diagnostico per i test: simula perdita in ricezione (0 = spento).</summary>
        public double SimulatedRxLossRate { get; set; }

        internal TaskCompletionSource<bool> HandshakeCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Lato server: se impostato, accetta solo questo npub.</summary>
        public string? RequirePeerNPub { get; set; }

        /// <summary>True quando il server ha gia' notificato la connessione all'app.</summary>
        internal bool Announced { get; set; }

        private readonly object _sync = new();
        private readonly RudpEndpoint _endpoint;
        private readonly KeyPair _identity;

        private NSec? _eph;
        private byte[] _clientRandom = Array.Empty<byte>();
        private byte[] _serverRandom = Array.Empty<byte>();
        private byte[] _helloBytes = Array.Empty<byte>();
        private byte[] _acceptBytes = Array.Empty<byte>();

        private Keyset? _sendKeys;
        private Keyset? _recvKeys;
        private Keyset? _recvPrevKeys;
        private int _sendEpoch;
        private int _recvEpoch;

        private readonly Dictionary<uint, SendStream> _sendStreams = new();
        private readonly Dictionary<uint, RecvStream> _recvStreams = new();
        private readonly Dictionary<uint, FileSendState> _filesOut = new();
        private readonly Dictionary<uint, FileRecvState> _filesIn = new();
        private readonly HashSet<uint> _closedRecvStreams = new();
        private readonly Queue<uint> _closedRecvOrder = new();
        private uint _nextStreamId;

        private readonly Dictionary<uint, SentPacket> _sent = new();
        private readonly Queue<byte[]> _controlQueue = new();

        private readonly SortedSet<uint> _received = new();
        private uint _largestRecvPn;
        private bool _hasReceived;
        private long _largestRecvTicks;
        private bool _ackPending;
        private readonly AntiReplayWindow _antiReplay = new();

        private uint _sendPn;
        private ulong _packetsSent;
        private ulong _packetsReceived;
        private double _ptoBackoff = 1;
        private readonly CongestionControl _cc = new();

        private string? _expectedPeerNPub;
        private long _handshakeStartedTicks;
        private long _lastHelloSentTicks;
        private bool _acceptSent;
        private bool _handshakeDoneQueued;

        internal RudpConnection(RudpEndpoint endpoint, bool isClient, EndPoint remote, ulong connId, string nsecBech32)
        {
            _endpoint = endpoint;
            IsClient = isClient;
            RemoteEndPoint = remote;
            ConnectionId = connId;
            _identity = KeyPair.From(NSec.FromBech32(nsecBech32));
        }

        public string LocalNPubBech32 => _identity.NPub.Bech32;

        // ------------------------------------------------------------ handshake

        internal void StartHandshake(string? expectedNPubBech32)
        {
            lock (_sync)
            {
                (_eph, NPub ephX) = V2Crypto.NewEphemeral();
                _clientRandom = RandomNumberGenerator.GetBytes(16);
                _handshakeStartedTicks = Stopwatch.GetTimestamp();
                _lastHelloSentTicks = _handshakeStartedTicks;
                _expectedPeerNPub = expectedNPubBech32;

                FrameWriter w = new(256);
                w.Byte(Wire.HsHello);
                w.Byte(Wire.Version);
                w.Bytes(_identity.NPub.Ec.ToBytes());
                w.Bytes(string.IsNullOrEmpty(expectedNPubBech32)
                    ? new byte[32]
                    : NPub.FromBech32(expectedNPubBech32).Ec.ToBytes());
                w.Bytes(_clientRandom);
                w.Bytes(ephX.Ec.ToBytes());

                byte[] body = w.ToArray();
                byte[] sig = V2Crypto.SignPayload(_identity.NSec, body);
                _helloBytes = new byte[body.Length + 64];
                body.CopyTo(_helloBytes, 0);
                sig.CopyTo(_helloBytes, body.Length);

                SendHandshakePacket(_helloBytes);
            }
        }

        internal bool HandleHandshake(ReadOnlySpan<byte> payload, EndPoint from)
        {
            if (payload.Length < 2)
                return false;
            lock (_sync)
            {
                return payload[0] switch
                {
                    Wire.HsHello => HandleHello(payload, from),
                    Wire.HsAccept => HandleAccept(payload, from),
                    _ => false
                };
            }
        }

        private bool HandleHello(ReadOnlySpan<byte> payload, EndPoint from)
        {
            const int fixedLen = 2 + 32 + 32 + 16 + 32;
            if (payload.Length != fixedLen + 64)
                return false;

            byte[] npubBytes = payload.Slice(2, 32).ToArray();
            byte[] targetBytes = payload.Slice(34, 32).ToArray();
            byte[] cRandom = payload.Slice(66, 16).ToArray();
            byte[] ephBytes = payload.Slice(82, 32).ToArray();
            byte[] sig = payload.Slice(114, 64).ToArray();
            byte[] signed = payload[..fixedLen].ToArray();

            NPub clientNPub;
            try { clientNPub = NPub.FromHex(Convert.ToHexString(npubBytes).ToLowerInvariant()); }
            catch { return false; }

            if (!V2Crypto.VerifyPayload(clientNPub, signed, sig))
                return false;

            // Il peer deve volere NOI: un signaling server non puo' dirottare la connessione.
            bool targetEmpty = true;
            foreach (byte b in targetBytes)
                if (b != 0) { targetEmpty = false; break; }

            if (!targetEmpty)
            {
                string target = NPub.FromHex(Convert.ToHexString(targetBytes).ToLowerInvariant()).Bech32;
                if (!string.Equals(target, _identity.NPub.Bech32, StringComparison.Ordinal))
                    return false;
            }
            if (!string.IsNullOrEmpty(RequirePeerNPub) &&
                !string.Equals(RequirePeerNPub, clientNPub.Bech32, StringComparison.Ordinal))
                return false;

            // Whitelist applicativa dell'endpoint: vale per TUTTE le connessioni in ingresso.
            if (!_endpoint.AcceptPeer(clientNPub.Bech32))
                return false;

            if (_acceptSent) // HELLO duplicato: rimanda ACCEPT, chiavi gia' derivate
            {
                SendHandshakePacket(_acceptBytes);
                return true;
            }

            _clientRandom = cRandom;
            _helloBytes = payload.ToArray();
            RemoteNPubBech32 = clientNPub.Bech32;
            RemoteEndPoint = from;

            (_eph, NPub ephS) = V2Crypto.NewEphemeral();
            _serverRandom = RandomNumberGenerator.GetBytes(16);

            FrameWriter w = new(256);
            w.Byte(Wire.HsAccept);
            w.Byte(Wire.Version);
            w.Bytes(_identity.NPub.Ec.ToBytes());
            w.Bytes(_serverRandom);
            w.Bytes(ephS.Ec.ToBytes());
            w.Bytes(SHA256.HashData(_helloBytes));

            byte[] body = w.ToArray();
            byte[] serverSig = V2Crypto.SignPayload(_identity.NSec, body);
            _acceptBytes = new byte[body.Length + 64];
            body.CopyTo(_acceptBytes, 0);
            serverSig.CopyTo(_acceptBytes, body.Length);

            DeriveKeys(ephBytes);
            _acceptSent = true;
            Established = true;
            SendHandshakePacket(_acceptBytes);
            HandshakeCompletion.TrySetResult(true);
            return true;
        }

        private bool HandleAccept(ReadOnlySpan<byte> payload, EndPoint from)
        {
            const int fixedLen = 2 + 32 + 16 + 32 + 32;
            if (payload.Length != fixedLen + 64)
                return false;

            byte[] npubBytes = payload.Slice(2, 32).ToArray();
            byte[] sRandom = payload.Slice(34, 16).ToArray();
            byte[] ephBytes = payload.Slice(50, 32).ToArray();
            byte[] helloHash = payload.Slice(82, 32).ToArray();
            byte[] sig = payload.Slice(114, 64).ToArray();
            byte[] signed = payload[..fixedLen].ToArray();

            if (!SHA256.HashData(_helloBytes).AsSpan().SequenceEqual(helloHash))
                return false;

            NPub serverNPub;
            try { serverNPub = NPub.FromHex(Convert.ToHexString(npubBytes).ToLowerInvariant()); }
            catch { return false; }

            if (!V2Crypto.VerifyPayload(serverNPub, signed, sig))
                return false;

            if (!string.IsNullOrEmpty(_expectedPeerNPub) &&
                !string.Equals(_expectedPeerNPub, serverNPub.Bech32, StringComparison.Ordinal))
                return false; // npub diverso da quello richiesto: possibile MITM del signaling

            _serverRandom = sRandom;
            RemoteNPubBech32 = serverNPub.Bech32;
            RemoteEndPoint = from;

            DeriveKeys(ephBytes);
            Established = true;

            if (!_handshakeDoneQueued)
            {
                _handshakeDoneQueued = true;
                FrameWriter w = new(8);
                w.Byte((byte)FrameType.HandshakeDone);
                _controlQueue.Enqueue(w.ToArray());
            }

            HandshakeCompletion.TrySetResult(true);
            FlushSend();
            return true;
        }

        private void DeriveKeys(byte[] peerEphXOnly)
        {
            NPub peerEph = NPub.FromHex(Convert.ToHexString(peerEphXOnly).ToLowerInvariant());
            byte[] shared = V2Crypto.SharedX(_eph!, peerEph);
            byte[] salt = new byte[32];
            _clientRandom.CopyTo(salt, 0);
            _serverRandom.CopyTo(salt, 16);

            (Keyset c2s, Keyset s2c) = V2Crypto.DeriveSessionKeys(shared, salt);
            _sendKeys = IsClient ? c2s : s2c;
            _recvKeys = IsClient ? s2c : c2s;

            _cc.Mss = Mss;
            _cc.Cwnd = 10.0 * Mss;
        }

        private void SendHandshakePacket(byte[] payload)
        {
            byte[] pkt = new byte[Wire.HeaderSize + payload.Length];
            Wire.WriteHeader(pkt, Wire.TypeHandshake, 0, ConnectionId, 0);
            payload.CopyTo(pkt, Wire.HeaderSize);
            _endpoint.SendRaw(RemoteEndPoint, pkt, pkt.Length);
        }

        // ------------------------------------------------------------ API

        public uint OpenStream(bool reliable = true)
        {
            lock (_sync)
            {
                if (!Established)
                    throw new InvalidOperationException("Connessione non stabilita");
                uint id = _nextStreamId;
                _nextStreamId += 4;
                _sendStreams[id] = new SendStream { Id = id, Reliable = reliable, MaxOffset = FlowWindow };
                _recvStreams[id] = new RecvStream { Id = id, Reliable = reliable, AdvertisedMax = FlowWindow };
                return id;
            }
        }

        public bool Send(uint streamId, ReadOnlySpan<byte> data)
        {
            if (data.Length == 0)
                return true;

            lock (_sync)
            {
                if (!Established || Closed)
                    return false;

                if (!_sendStreams.TryGetValue(streamId, out SendStream? s))
                {
                    s = new SendStream { Id = streamId, Reliable = true, MaxOffset = FlowWindow };
                    _sendStreams[streamId] = s;
                }
                if (s.NextOffset + (ulong)data.Length > s.MaxOffset)
                    return false;

                int mss = Math.Max(64, Mss - 16); // margine per l'header del frame (tipo+stream+offset+len)
                int off = 0;
                while (off < data.Length)
                {
                    int take = Math.Min(mss, data.Length - off);
                    Segment seg = new()
                    {
                        StreamId = streamId,
                        Offset = s.NextOffset,
                        Data = data.Slice(off, take).ToArray()
                    };
                    s.NextOffset += (ulong)take;
                    s.Unsent.Enqueue(seg);
                    s.Queued += take;
                    off += take;
                }
                FlushSend();
                return true;
            }
        }

        public bool SendUnreliable(uint streamId, ReadOnlySpan<byte> data)
        {
            lock (_sync)
            {
                if (!Established || Closed)
                    return false;

                if (!_sendStreams.TryGetValue(streamId, out SendStream? s))
                {
                    s = new SendStream { Id = streamId, Reliable = false };
                    _sendStreams[streamId] = s;
                }

                int mss = Math.Max(64, Mss - 16);
                int off = 0;
                while (off < data.Length)
                {
                    int take = Math.Min(mss, data.Length - off);
                    Segment seg = new()
                    {
                        StreamId = streamId,
                        Offset = s.NextOffset,
                        Data = data.Slice(off, take).ToArray()
                    };
                    s.NextOffset += (ulong)take;
                    s.Unsent.Enqueue(seg); // non tracciato: se si perde, si perde (modalita' stream)
                    s.Queued += take;
                    off += take;
                }
                FlushSend();
                return true;
            }
        }

        public void CloseStream(uint streamId)
        {
            lock (_sync)
            {
                if (!_sendStreams.TryGetValue(streamId, out SendStream? s))
                    return;
                s.FinQueued = true;
                s.FinOffset = s.NextOffset;
                FlushSend();
            }
        }

        // ------------------------------------------------------------ files

        public Task<ulong> SendFileAsync(string localPath, string? remoteName = null)
        {
            FileInfo fi = new(localPath);
            if (!fi.Exists)
                throw new FileNotFoundException(localPath);

            FileSendState st = new()
            {
                Path = localPath,
                RemoteName = string.IsNullOrEmpty(remoteName) ? fi.Name : remoteName!,
                Size = (ulong)fi.Length
            };
            using (FileStream fs = File.OpenRead(localPath))
                st.Hash = SHA256.HashData(fs);

            uint streamId = OpenStream(true);
            st.StreamId = streamId;

            lock (_sync)
            {
                _filesOut[streamId] = st;
                FrameWriter w = new(300);
                w.Byte((byte)FrameType.FileOffer);
                w.Var(streamId);
                w.Var(st.Size);
                w.Bytes(st.Hash);
                byte[] name = Encoding.UTF8.GetBytes(Path.GetFileName(st.RemoteName));
                w.Var((ulong)name.Length);
                w.Bytes(name);
                _controlQueue.Enqueue(w.ToArray());
                FlushSend();
            }
            return st.Completion.Task;
        }

        // ------------------------------------------------------------ send path

        internal void FlushSend()
        {
            if (!Established || Closed || _sendKeys is null)
                return;

            long now = Stopwatch.GetTimestamp();

            // Gli ACK non consumano cwnd: bloccarli bloccherebbe anche la liberazione della finestra.
            if (_ackPending && !HasAppWork())
            {
                SendAckOnlyPacket(now);
                return;
            }

            int budget = 64;
            while (budget-- > 0)
            {
                if (!_cc.CanSend(Mss, now))
                    break;

                if (!TryBuildDataPacket(now, out byte[] pkt, out SentPacket? tracked, out bool ackEliciting))
                    break;

                _endpoint.SendRaw(RemoteEndPoint, pkt, pkt.Length);
                _packetsSent++;
                BytesSent += (ulong)pkt.Length;

                if (ackEliciting)
                {
                    tracked!.Pn = _sendPn - 1;
                    tracked.Size = pkt.Length;
                    tracked.SentTicks = now;
                    _sent[tracked.Pn] = tracked;
                    _cc.OnSent(pkt.Length, now);
                }
            }

            if (_ackPending)
                SendAckOnlyPacket(now);
        }

        private bool HasAppWork()
        {
            if (_controlQueue.Count > 0)
                return true;
            foreach (SendStream s in _sendStreams.Values)
                if (s.HasData)
                    return true;
            return false;
        }

        private void SendAckOnlyPacket(long now)
        {
            FrameWriter body = new(64);
            WriteAckFrame(body, now);
            _ackPending = false;
            if (body.Length == 0)
                return;

            byte[] pkt = SealPacket(body, now, out _);
            _endpoint.SendRaw(RemoteEndPoint, pkt, pkt.Length);
            _packetsSent++;
            BytesSent += (ulong)pkt.Length;
        }

        private bool TryBuildDataPacket(long now, out byte[] packet, out SentPacket? tracked, out bool ackEliciting)
        {
            packet = Array.Empty<byte>();
            tracked = null;
            ackEliciting = false;

            FrameWriter body = new(Mss);
            bool hasContent = false;

            if (_ackPending)
            {
                _ackPending = false;
                WriteAckFrame(body, now);
                hasContent = true;
            }

            while (_controlQueue.Count > 0)
            {
                byte[] frame = _controlQueue.Peek();
                if (body.Length + frame.Length > Mss)
                    break;
                _controlQueue.Dequeue();
                body.Bytes(frame);
                tracked ??= new SentPacket();
                tracked.Frames.Add(frame);
                hasContent = true;
                ackEliciting = true;
            }

            foreach (SendStream s in _sendStreams.Values)
            {
                if (body.Length >= Mss)
                    break;

                if (!s.Reliable)
                {
                    while (s.Unsent.Count > 0)
                    {
                        Segment seg = s.Unsent.Peek();
                        if (body.Length + seg.Length + 12 > Mss)
                            break;
                        s.Unsent.Dequeue();
                        // i segmenti non affidabili non entrano in InFlight (non si ritrasmettono), ma
                        // restano contati in Queued: senza questa sottrazione Queued cresce per sempre
                        // e chi legge QueuedBytes per fare backpressure smette di inviare per sempre
                        s.Queued -= seg.Length;
                        WriteStreamFrame(body, s.Id, seg);
                        hasContent = true;
                        ackEliciting = true;
                    }
                    continue;
                }

                while (s.Retransmit.Count > 0)
                {
                    Segment seg = s.Retransmit.Peek();
                    if (body.Length + seg.Length + 12 > Mss)
                        break;
                    s.Retransmit.Dequeue();
                    s.InFlight[seg.Offset] = seg;
                    WriteStreamFrame(body, s.Id, seg);
                    tracked ??= new SentPacket();
                    tracked.Segments.Add(seg);
                    hasContent = true;
                    ackEliciting = true;
                }

                while (s.Unsent.Count > 0)
                {
                    Segment seg = s.Unsent.Peek();
                    if (body.Length + seg.Length + 12 > Mss)
                        break;
                    s.Unsent.Dequeue();
                    s.InFlight[seg.Offset] = seg;
                    WriteStreamFrame(body, s.Id, seg);
                    tracked ??= new SentPacket();
                    tracked.Segments.Add(seg);
                    hasContent = true;
                    ackEliciting = true;
                }

                if (s.FinQueued && !s.FinAcked && body.Length + 16 <= Mss)
                {
                    s.FinQueued = false;
                    FrameWriter fin = new(16);
                    fin.Byte((byte)FrameType.StreamFin);
                    fin.Var(s.Id);
                    fin.Var(s.FinOffset);
                    byte[] frame = fin.ToArray();
                    body.Bytes(frame);
                    tracked ??= new SentPacket();
                    tracked.Frames.Add(frame);
                    hasContent = true;
                    ackEliciting = true;
                }
            }

            if (!hasContent)
                return false;

            packet = SealPacket(body, now, out _);
            tracked ??= new SentPacket();
            tracked.AckEliciting = ackEliciting;
            return true;
        }

        private byte[] SealPacket(FrameWriter body, long now, out uint pn)
        {
            // Epoch di rekey dedotto dal packet number: entrambi i lati concordano senza negoziazione.
            int epoch = (int)(_sendPn / RekeyPackets);
            while (_sendEpoch < epoch)
            {
                _sendKeys!.Rekey();
                _sendEpoch++;
            }

            pn = _sendPn++;
            byte[] packet = new byte[Wire.HeaderSize + body.Length + Wire.TagSize];
            Wire.WriteHeader(packet, Wire.TypeData, 0, ConnectionId, pn);
            V2Crypto.Seal(_sendKeys!, pn, packet.AsSpan(0, Wire.HeaderSize), body.Span,
                packet.AsSpan(Wire.HeaderSize));
            return packet;
        }

        private static void WriteStreamFrame(FrameWriter w, uint streamId, Segment seg)
        {
            w.Byte((byte)FrameType.StreamData);
            w.Var(streamId);
            w.Var(seg.Offset);
            w.Var((ulong)seg.Length);
            w.Bytes(seg.Data);
        }

        // ------------------------------------------------------------ receive path

        internal void OnDatagram(byte[] data, int length, EndPoint from)
        {
            if (!Wire.TryReadHeader(data.AsSpan(0, length), out byte type, out _, out ulong connId,
                    out uint pn, out byte version))
                return;

            if (version != Wire.Version)
            {
                _endpoint.SendVersionNegotiation(from);
                return;
            }
            if (connId != ConnectionId)
                return;

            if (type == Wire.TypeHandshake)
            {
                HandleHandshake(data.AsSpan(Wire.HeaderSize, length - Wire.HeaderSize), from);
                return;
            }
            if (type != Wire.TypeData)
                return;

            lock (_sync)
            {
                if (!Established || Closed || _recvKeys is null)
                    return;

                int cipherLen = length - Wire.HeaderSize;
                if (cipherLen < Wire.TagSize)
                    return;

                int epoch = (int)(pn / RekeyPackets);
                while (_recvEpoch < epoch)
                {
                    _recvPrevKeys?.Dispose();
                    _recvPrevKeys = _recvKeys;
                    _recvKeys = CloneAndRekey(_recvKeys!);
                    _recvEpoch++;
                }

                byte[] plain = new byte[cipherLen - Wire.TagSize];
                ReadOnlySpan<byte> aad = data.AsSpan(0, Wire.HeaderSize);
                ReadOnlySpan<byte> cipher = data.AsSpan(Wire.HeaderSize, cipherLen);

                bool opened = V2Crypto.Open(_recvKeys, pn, aad, cipher, plain);
                if (!opened && _recvPrevKeys is not null)
                    opened = V2Crypto.Open(_recvPrevKeys, pn, aad, cipher, plain);

                if (!opened)
                    return; // autenticazione fallita

                if (!_antiReplay.Check(pn))
                    return; // replay

                _packetsReceived++;
                BytesReceived += (ulong)length;

                if (!from.Equals(RemoteEndPoint))
                    RemoteEndPoint = from; // path migration: il conn id resta valido

                if (!_hasReceived || pn > _largestRecvPn)
                {
                    _largestRecvPn = pn;
                    _largestRecvTicks = Stopwatch.GetTimestamp();
                    _hasReceived = true;
                }
                _received.Add(pn);
                if (_received.Count > 4096)
                    PruneReceived();

                if (ProcessFrames(plain))
                    _ackPending = true;

                FlushSend();
            }
        }

        private static Keyset CloneAndRekey(Keyset src)
        {
            Keyset k = new();
            k.Set((byte[])src.Key.Clone(), (byte[])src.Iv.Clone(), src.Epoch);
            k.Rekey();
            return k;
        }

        private void PruneReceived()
        {
            uint floor = _largestRecvPn >= 1024 ? _largestRecvPn - 1024 : 0;
            while (_received.Count > 1024)
            {
                uint first = _received.Min;
                if (first >= floor)
                    break;
                _received.Remove(first);
            }
        }

        /// <summary>Ritorna true se il pacchetto era ack-eliciting.</summary>
        private bool ProcessFrames(ReadOnlySpan<byte> plain)
        {
            FrameCursor c = new(plain);
            bool ackEliciting = false;
            List<StreamDataEventArgs>? deliveries = null;
            List<FileReceivedEventArgs>? files = null;
            AckFrame? ack = null;

            while (!c.End)
            {
                if (!c.TryByte(out byte t))
                    break;
                FrameType ft = (FrameType)t;

                switch (ft)
                {
                    case FrameType.Pad:
                        if (!c.TryVar(out ulong pad) || !c.TrySlice((int)Math.Min(pad, 1 << 20), out _))
                            return ackEliciting;
                        break;

                    case FrameType.StreamData:
                    {
                        ackEliciting = true;
                        if (!c.TryVar(out ulong sid) || !c.TryVar(out ulong off) || !c.TryVar(out ulong len) ||
                            !c.TrySlice((int)len, out ReadOnlySpan<byte> payload))
                            return ackEliciting;
                        HandleStreamData((uint)sid, off, payload, ref deliveries, ref files);
                        break;
                    }

                    case FrameType.StreamFin:
                    {
                        ackEliciting = true;
                        if (!c.TryVar(out ulong sid) || !c.TryVar(out ulong finalSize))
                            return ackEliciting;
                        HandleStreamFin((uint)sid, finalSize, ref files);
                        break;
                    }

                    case FrameType.Ack:
                    {
                        if (!c.TryVar(out ulong largest) || !c.TryVar(out ulong delay) || !c.TryVar(out ulong count) || !c.TryVar(out ulong firstLen))
                            return ackEliciting;
                        ack = new AckFrame { Largest = largest, DelayMicros = delay };
                        ulong firstLow = largest >= firstLen ? largest - firstLen : 0;
                        ack.Ranges.Add((firstLow, largest));
                        ulong prevLow = firstLow;
                        for (ulong i = 0; i < count && i < 8; i++)
                        {
                            if (!c.TryVar(out ulong gap) || !c.TryVar(out ulong len))
                                break;
                            ulong high = prevLow >= gap + 2 ? prevLow - gap - 2 : 0;
                            ulong low = high >= len ? high - len : 0;
                            if (high >= low)
                                ack.Ranges.Add((low, high));
                            prevLow = low;
                        }
                        break;
                    }

                    case FrameType.MaxStreamData:
                        if (!c.TryVar(out ulong msid) || !c.TryVar(out ulong max))
                            break;
                        if (_sendStreams.TryGetValue((uint)msid, out SendStream? ss))
                        {
                            // monotona: un MAX_STREAM_DATA ritrasmesso e arrivato in ritardo non
                            // deve stringere la finestra (causava il blocco del trasferimento)
                            if (max > ss.MaxOffset)
                                ss.MaxOffset = max;
                        }
                        break;

                    case FrameType.Ping:
                    {
                        ackEliciting = true;
                        if (!c.TryVar(out _))
                            break;
                        FrameWriter w = new(16);
                        w.Byte((byte)FrameType.PingAck);
                        w.Var((ulong)(plain.Length + Wire.HeaderSize + Wire.TagSize));
                        _controlQueue.Enqueue(w.ToArray());
                        break;
                    }

                    case FrameType.PingAck:
                    {
                        if (!c.TryVar(out ulong seen))
                            break;
                        if (seen > (ulong)PathMtu && seen <= (ulong)Wire.MaxMtu)
                        {
                            PathMtu = (int)seen;
                            _cc.Mss = Mss;
                        }
                        break;
                    }

                    case FrameType.HandshakeDone:
                        ackEliciting = true;
                        break;

                    case FrameType.Close:
                        Terminate("peer close", notifyPeer: false);
                        return ackEliciting;

                    case FrameType.FileOffer:
                    {
                        ackEliciting = true;
                        if (!c.TryVar(out ulong sid) || !c.TryVar(out ulong size) ||
                            !c.TrySlice(32, out ReadOnlySpan<byte> hash) || !c.TryVar(out ulong nameLen) ||
                            !c.TrySlice((int)nameLen, out ReadOnlySpan<byte> name))
                            return ackEliciting;
                        HandleFileOffer((uint)sid, size, hash.ToArray(), Encoding.UTF8.GetString(name));
                        break;
                    }

                    case FrameType.FileAccept:
                    {
                        ackEliciting = true;
                        if (!c.TryVar(out ulong sid) || !c.TryVar(out ulong off))
                            break;
                        HandleFileAccept((uint)sid, off);
                        break;
                    }

                    default:
                        return ackEliciting;
                }
            }

            if (ack is not null)
                ProcessAck(ack);

            if (deliveries is not null)
                foreach (StreamDataEventArgs e in deliveries)
                    DataReceived?.Invoke(e);
            if (files is not null)
                foreach (FileReceivedEventArgs e in files)
                {
                    _dbgRaised++;
                    FileReceived?.Invoke(e);
                }

            return ackEliciting;
        }

        private void HandleStreamData(uint streamId, ulong offset, ReadOnlySpan<byte> payload,
            ref List<StreamDataEventArgs>? deliveries, ref List<FileReceivedEventArgs>? files)
        {
            if (_closedRecvStreams.Contains(streamId))
                return; // stream gia' chiuso: duplicato tardivo

            if (!_recvStreams.TryGetValue(streamId, out RecvStream? rs))
            {
                rs = new RecvStream { Id = streamId, Reliable = true, AdvertisedMax = FlowWindow };
                _recvStreams[streamId] = rs;
            }

            if (!rs.Reliable)
            {
                (deliveries ??= new()).Add(new StreamDataEventArgs
                {
                    StreamId = streamId,
                    Offset = offset,
                    Data = payload.ToArray()
                });
                return;
            }

            ulong end = offset + (ulong)payload.Length;
            if (end > rs.AdvertisedMax + (ulong)FlowWindow)
                return; // oltre la tolleranza: si scarta per non far crescere la memoria

            if (end <= rs.NextOffset)
                return; // duplicato

            if (offset > rs.NextOffset)
            {
                if (rs.PendingBytes + payload.Length > 4L * FlowWindow)
                    return; // pressione: il mittente ritrasmettera'
                if (!rs.Pending.ContainsKey(offset))
                {
                    rs.Pending[offset] = payload.ToArray();
                    rs.PendingBytes += payload.Length;
                }
            }
            else
            {
                DeliverOrdered(rs, offset, payload.ToArray(), ref deliveries, ref files);
                DrainPending(rs, ref deliveries, ref files);
            }

            if (rs.NextOffset + (ulong)(FlowWindow / 2) > rs.AdvertisedMax)
            {
                rs.AdvertisedMax = rs.NextOffset + (ulong)FlowWindow;
                FrameWriter w = new(16);
                w.Byte((byte)FrameType.MaxStreamData);
                w.Var(streamId);
                w.Var(rs.AdvertisedMax);
                _controlQueue.Enqueue(w.ToArray());
            }
        }

        private void DrainPending(RecvStream rs, ref List<StreamDataEventArgs>? deliveries,
            ref List<FileReceivedEventArgs>? files)
        {
            while (rs.Pending.Count > 0)
            {
                KeyValuePair<ulong, byte[]> first = rs.Pending.First();
                if (first.Key > rs.NextOffset)
                    break;
                rs.Pending.Remove(first.Key);
                rs.PendingBytes -= first.Value.Length;
                if (first.Key + (ulong)first.Value.Length <= rs.NextOffset)
                    continue;
                DeliverOrdered(rs, first.Key, first.Value, ref deliveries, ref files);
            }
        }

        private void DeliverOrdered(RecvStream rs, ulong offset, byte[] data,
            ref List<StreamDataEventArgs>? deliveries, ref List<FileReceivedEventArgs>? files)
        {
            if (_filesIn.TryGetValue(rs.Id, out FileRecvState? fs) && fs.Stream is not null)
            {
                fs.Stream.Write(data, 0, data.Length);
                fs.Hasher?.AppendData(data);
                fs.WrittenOffset += (ulong)data.Length;
                rs.NextOffset = fs.WrittenOffset;

                // Il FIN puo' arrivare prima dell'ultimo dato (ritrasmissione): ricontrolla qui.
                if (rs.FinReceived && fs.WrittenOffset >= rs.FinalSize)
                {
                    FileReceivedEventArgs? completed = CompleteFile(fs);
                    if (completed is not null)
                        (files ??= new List<FileReceivedEventArgs>()).Add(completed);
                }
                return;
            }

            rs.NextOffset = offset + (ulong)data.Length;
            (deliveries ??= new()).Add(new StreamDataEventArgs
            {
                StreamId = rs.Id,
                Offset = offset,
                Data = data
            });
        }

        private void HandleStreamFin(uint streamId, ulong finalSize, ref List<FileReceivedEventArgs>? files)
        {
            if (!_recvStreams.TryGetValue(streamId, out RecvStream? rs))
            {
                rs = new RecvStream { Id = streamId, Reliable = true, AdvertisedMax = FlowWindow };
                _recvStreams[streamId] = rs;
            }
            rs.FinReceived = true;
            rs.FinalSize = finalSize;

            if (_filesIn.TryGetValue(streamId, out FileRecvState? fs) && fs.WrittenOffset >= finalSize)
            {
                FileReceivedEventArgs? completed = CompleteFile(fs);
                if (completed is not null)
                    (files ??= new List<FileReceivedEventArgs>()).Add(completed);
            }
        }

        private FileReceivedEventArgs? CompleteFile(FileRecvState fs)
        {
            fs.Stream?.Flush();
            fs.Stream?.Dispose();
            fs.Stream = null;

            byte[] actual = fs.Hasher?.GetHashAndReset() ?? Array.Empty<byte>();
            bool ok = actual.AsSpan().SequenceEqual(fs.Hash);
            string finalPath = fs.FinalPath;

            if (ok)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
                if (File.Exists(finalPath))
                    File.Delete(finalPath);
                File.Move(fs.TempPath, finalPath);
                if (File.Exists(fs.MetaPath))
                    File.Delete(fs.MetaPath);
            }
            else
            {
                if (File.Exists(fs.TempPath))
                    File.Delete(fs.TempPath);
                if (File.Exists(fs.MetaPath))
                    File.Delete(fs.MetaPath);
            }

            _filesIn.Remove(fs.StreamId);
            _dbgCompleted++;
            return new FileReceivedEventArgs
            {
                Path = ok ? finalPath : "",
                Size = fs.WrittenOffset,
                HashVerified = ok
            };
        }

        private void HandleFileOffer(uint streamId, ulong size, byte[] hash, string name)
        {
            string safeName = Path.GetFileName(string.IsNullOrEmpty(name) ? $"file_{streamId}.bin" : name);
            Directory.CreateDirectory(DownloadFolder);
            string finalPath = Path.Combine(DownloadFolder, safeName);
            string tempPath = finalPath + ".part";

            FileRecvState fs = new()
            {
                StreamId = streamId,
                FinalPath = finalPath,
                TempPath = tempPath,
                Size = size,
                Hash = hash,
                Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
            };

            string metaPath = tempPath + ".meta";
            fs.MetaPath = metaPath;

            ulong offset = 0;
            bool resumable = File.Exists(tempPath) && MetaMatches(metaPath, size, hash);
            if (resumable)
            {
                ulong existingLength = (ulong)new FileInfo(tempPath).Length;
                if (existingLength < size)
                {
                    offset = existingLength;
                    using FileStream existing = File.OpenRead(tempPath);
                    byte[] buf = new byte[64 * 1024];
                    int read;
                    while ((read = existing.Read(buf, 0, buf.Length)) > 0)
                        fs.Hasher.AppendData(buf, 0, read);
                }
                else
                {
                    File.Delete(tempPath);
                }
            }
            else
            {
                // .part senza metadati coerenti: non possiamo sapere a quale file appartiene,
                // ripartiamo da zero invece di rischiare un file corrotto
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
                if (File.Exists(metaPath))
                    File.Delete(metaPath);
            }

            try
            {
                File.WriteAllText(metaPath,
                    "size=" + size + Environment.NewLine +
                    "sha256=" + Convert.ToHexString(hash).ToLowerInvariant() + Environment.NewLine);
            }
            catch
            {
                // se non riusciamo a scrivere i metadati il resume semplicemente non avverra'
            }

            fs.Stream = new FileStream(tempPath, offset > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.Read);
            fs.WrittenOffset = offset;
            _filesIn[streamId] = fs;

            _recvStreams[streamId] = new RecvStream
            {
                Id = streamId,
                Reliable = true,
                NextOffset = offset,
                AdvertisedMax = offset + (ulong)FlowWindow
            };

            FrameWriter w = new(16);
            w.Byte((byte)FrameType.FileAccept);
            w.Var(streamId);
            w.Var(offset);
            _controlQueue.Enqueue(w.ToArray());
        }

        /// <summary>Il .part e' riprendibile solo se i metadati dichiarano lo stesso file (size + sha256).</summary>
        private static bool MetaMatches(string metaPath, ulong size, byte[] hash)
        {
            try
            {
                if (!File.Exists(metaPath))
                    return false;
                string[] lines = File.ReadAllLines(metaPath);
                string? sizeLine = lines.FirstOrDefault(l => l.StartsWith("size="));
                string? hashLine = lines.FirstOrDefault(l => l.StartsWith("sha256="));
                if (sizeLine is null || hashLine is null)
                    return false;
                if (!ulong.TryParse(sizeLine[5..].Trim(), out ulong metaSize) || metaSize != size)
                    return false;
                string expected = Convert.ToHexString(hash).ToLowerInvariant();
                return string.Equals(hashLine[7..].Trim(), expected, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private void HandleFileAccept(uint streamId, ulong offset)
        {
            if (!_filesOut.TryGetValue(streamId, out FileSendState? st))
                return;

            st.Accepted = true;
            st.Offset = offset;
            st.Stream = new FileStream(st.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            st.Stream.Position = (long)offset;

            if (!_sendStreams.TryGetValue(streamId, out SendStream? s))
            {
                s = new SendStream { Id = streamId, Reliable = true };
                _sendStreams[streamId] = s;
            }
            s.MaxOffset = offset + (ulong)FlowWindow;
            s.NextOffset = offset;
        }

        // ------------------------------------------------------------ ack / loss

        private void ProcessAck(AckFrame ack)
        {
            long now = Stopwatch.GetTimestamp();
            long ackedBytes = 0;
            bool rttSampled = false;

            void AckOne(uint pn)
            {
                if (!_sent.Remove(pn, out SentPacket? p))
                    return;

                ackedBytes += p.Size;
                _cc.InFlight = Math.Max(0, _cc.InFlight - p.Size);

                foreach (Segment seg in p.Segments)
                {
                    if (_sendStreams.TryGetValue(seg.StreamId, out SendStream? s))
                    {
                        s.InFlight.Remove(seg.Offset);
                        s.Queued -= seg.Length;
                        if (seg.Offset == s.AckedOffset)
                            s.AckedOffset = seg.Offset + (ulong)seg.Length;
                    }
                }

                foreach (byte[] f in p.Frames)
                {
                    if (f.Length > 1 && (FrameType)f[0] == FrameType.StreamFin)
                    {
                        FrameCursor fc = new(f.AsSpan(1));
                        if (fc.TryVar(out ulong sid) && _sendStreams.TryGetValue((uint)sid, out SendStream? s2))
                            s2.FinAcked = true;
                    }
                }

                if (!rttSampled && pn == ack.Largest)
                {
                    double sample = (now - p.SentTicks) / 10_000.0 - ack.DelayMicros / 1000.0;
                    if (sample > 0)
                    {
                        _cc.OnRttSample(sample);
                        rttSampled = true;
                        _ptoBackoff = 1;
                    }
                }
            }

            AckOne((uint)ack.Largest);
            foreach ((ulong low, ulong high) in ack.Ranges)
            {
                int guard = 0;
                for (ulong pn = low; pn <= high && pn < ack.Largest && guard < 4096; pn++, guard++)
                    AckOne((uint)pn);
            }

            if (ackedBytes > 0)
                _cc.OnAck(ackedBytes, now);

            double lossDelayTicks = Math.Max(1.0, _cc.SrttMs) * 9.0 / 8.0 * 10_000;
            List<uint> lost = new();
            foreach (KeyValuePair<uint, SentPacket> kv in _sent)
            {
                if (kv.Key > ack.Largest)
                    continue;
                if (ack.Largest - kv.Key >= 3 || now - kv.Value.SentTicks > lossDelayTicks)
                    lost.Add(kv.Key);
            }
            foreach (uint pn in lost)
                HandleLoss(pn, now);
        }

        private void HandleLoss(uint pn, long now)
        {
            if (!_sent.Remove(pn, out SentPacket? p))
                return;

            _cc.InFlight = Math.Max(0, _cc.InFlight - p.Size);
            _cc.OnLoss(p.Size, now);

            foreach (Segment seg in p.Segments)
                if (_sendStreams.TryGetValue(seg.StreamId, out SendStream? s))
                {
                    s.InFlight.Remove(seg.Offset);
                    s.Retransmit.Enqueue(seg);
                }

            foreach (byte[] f in p.Frames)
                _controlQueue.Enqueue(f);
        }

        // ------------------------------------------------------------ timers

        /// <summary>
        /// Discovery MTU: manda un PING paddato alla dimensione target come pacchetto a se'.
        /// Il peer risponde PingAck con la lunghezza del datagramma ricevuto: quella e' l'MTU raggiunta.
        /// </summary>
        internal void ProbePathMtu(int maxMtu)
        {
            lock (_sync)
            {
                if (!Established || Closed || _sendKeys is null)
                    return;

                List<int> targets = new();
                if (maxMtu >= 1500)
                    targets.Add(1500);
                if (maxMtu > 1500)
                    targets.Add(maxMtu);

                long now = Stopwatch.GetTimestamp();
                foreach (int target in targets)
                {
                    if (target <= PathMtu)
                        continue;
                    int bodyLen = target - Wire.Overhead;
                    if (bodyLen < 8)
                        continue;

                    FrameWriter w = new(bodyLen);
                    w.Byte((byte)FrameType.Ping);
                    w.Var(1);
                    // Riempimento con frame PAD da 2 byte (tipo + varint 0): dimensione esatta,
                    // senza rischiare di sforare l'MTU target di un byte.
                    while (bodyLen - w.Length >= 2)
                    {
                        w.Byte(0);
                        w.Var(0);
                    }

                    byte[] pkt = SealPacket(w, now, out _);
                    _endpoint.SendRaw(RemoteEndPoint, pkt, pkt.Length);
                    _packetsSent++;
                    BytesSent += (ulong)pkt.Length;
                }
            }
        }

        internal void Tick(long now)
        {
            if (Closed)
                return;

            lock (_sync)
            {
                if (!Established)
                {
                    if (!IsClient)
                        return;

                    if (now - _handshakeStartedTicks > TimeSpan.FromSeconds(10).Ticks)
                    {
                        HandshakeCompletion.TrySetException(new TimeoutException("handshake v2 scaduto"));
                        Close("handshake timeout");
                        return;
                    }
                    if (now - _lastHelloSentTicks > TimeSpan.FromMilliseconds(300).Ticks)
                    {
                        _lastHelloSentTicks = now;
                        SendHandshakePacket(_helloBytes);
                    }
                    return;
                }

                CleanupStreams();
                PumpFiles();

                if (_sent.Count > 0)
                {
                    double ptoTicks = _cc.PtoMs * _ptoBackoff * 10_000;
                    uint oldestPn = 0;
                    long oldestTicks = long.MaxValue;
                    foreach (KeyValuePair<uint, SentPacket> kv in _sent)
                        if (kv.Value.SentTicks < oldestTicks)
                        {
                            oldestTicks = kv.Value.SentTicks;
                            oldestPn = kv.Key;
                        }

                    if (oldestTicks != long.MaxValue && now - oldestTicks > ptoTicks)
                    {
                        _ptoBackoff = Math.Min(_ptoBackoff * 2, 8);
                        HandleLoss(oldestPn, now);
                    }
                }

                if (_ackPending && now - _largestRecvTicks > TimeSpan.FromMilliseconds(10).Ticks)
                    SendAckOnlyPacket(now);

                RefreshWindowsIfNeeded();

                FlushSend();
            }
        }

        /// <summary>Rilascia lo stato degli stream completati (altrimenti cresce senza limite).</summary>
        private void CleanupStreams()
        {
            if (_sendStreams.Count > 0)
            {
                List<uint> done = new();
                foreach (KeyValuePair<uint, SendStream> kv in _sendStreams)
                    if (kv.Value.FinAcked && kv.Value.Queued <= 0)
                        done.Add(kv.Key);
                foreach (uint id in done)
                {
                    _sendStreams.Remove(id);
                    _filesOut.Remove(id);
                }
            }

            if (_recvStreams.Count > 0)
            {
                List<uint> done = new();
                foreach (KeyValuePair<uint, RecvStream> kv in _recvStreams)
                    if (kv.Value.FinReceived && kv.Value.Pending.Count == 0 && !_filesIn.ContainsKey(kv.Key))
                        done.Add(kv.Key);

                foreach (uint id in done)
                {
                    _recvStreams.Remove(id);
                    _closedRecvStreams.Add(id);
                    _closedRecvOrder.Enqueue(id);
                    while (_closedRecvOrder.Count > 4096)
                        _closedRecvStreams.Remove(_closedRecvOrder.Dequeue());
                }
            }
        }

        /// <summary>
        /// Se una finestra di ricezione si sta esaurendo, la riannuncia: senza questo, se il
        /// mittente si ferma esattamente al limite e non arriva piu' dato, nessuno sblocca nulla.
        /// </summary>
        private void RefreshWindowsIfNeeded()
        {
            if (_recvStreams.Count == 0)
                return;

            foreach (RecvStream rs in _recvStreams.Values)
            {
                if (rs.AdvertisedMax - rs.NextOffset > (ulong)(FlowWindow / 4))
                    continue;

                rs.AdvertisedMax = rs.NextOffset + (ulong)FlowWindow;
                FrameWriter w = new(16);
                w.Byte((byte)FrameType.MaxStreamData);
                w.Var(rs.Id);
                w.Var(rs.AdvertisedMax);
                _controlQueue.Enqueue(w.ToArray());
            }
        }

        private void PumpFiles()
        {
            foreach (FileSendState st in _filesOut.Values)
            {
                if (!st.Accepted || st.Stream is null || st.Finished)
                    continue;
                if (!_sendStreams.TryGetValue(st.StreamId, out SendStream? s))
                    continue;

                int mss = Mss;
                int segmentSize = Math.Max(64, mss - 16);
                int budget = 256 * 1024;
                byte[] buf = new byte[segmentSize];

                while (budget > 0 && !s.FinQueued && s.Queued < FlowWindow)
                {
                    if (s.NextOffset + (ulong)segmentSize > s.MaxOffset)
                        break; // flow control del ricevente

                    int read = st.Stream.Read(buf, 0, Math.Min(buf.Length, budget));
                    if (read <= 0)
                    {
                        s.FinQueued = true;
                        s.FinOffset = s.NextOffset;
                        st.Finished = true;
                        st.Stream.Dispose();
                        st.Stream = null;
                        st.Completion.TrySetResult(s.NextOffset - st.Offset);
                        break;
                    }

                    Segment seg = new()
                    {
                        StreamId = st.StreamId,
                        Offset = s.NextOffset,
                        Data = buf.AsSpan(0, read).ToArray()
                    };
                    s.NextOffset += (ulong)read;
                    s.Unsent.Enqueue(seg);
                    s.Queued += read;
                    budget -= read;
                }
            }
        }

        /// <summary>Chiusura esplicita lato applicazione (avvisa il peer).</summary>
        public void Close(string reason = "closed by app") => Terminate(reason, notifyPeer: true);

        internal void Terminate(string reason, bool notifyPeer = true)
        {
            bool raise;
            lock (_sync)
            {
                if (Closed)
                    return;

                if (notifyPeer && Established && _sendKeys is not null)
                {
                    try
                    {
                        FrameWriter w = new(2);
                        w.Byte((byte)FrameType.Close);
                        _controlQueue.Enqueue(w.ToArray());
                        FlushSend();
                    }
                    catch
                    {
                        // best effort: se non parte, il peer lo scoprira' dal timeout
                    }
                }

                Closed = true;
                Established = false;
                raise = true;

                foreach (FileSendState st in _filesOut.Values)
                {
                    st.Stream?.Dispose();
                    st.Completion.TrySetCanceled();
                }
                foreach (FileRecvState fs in _filesIn.Values)
                    fs.Stream?.Dispose();

                _sendKeys?.Dispose();
                _recvKeys?.Dispose();
                _recvPrevKeys?.Dispose();
            }

            if (raise)
                ConnectionClosed?.Invoke(this, reason);
            _endpoint.RemoveConnection(this);
        }

        public void Dispose() => Close("disposed");

        private sealed class AckFrame
        {
            public ulong Largest;
            public ulong DelayMicros;
            public readonly List<(ulong Low, ulong High)> Ranges = new();
        }

        private void WriteAckFrame(FrameWriter w, long now)
        {
            if (!_hasReceived)
                return;

            List<(ulong Low, ulong High)> ranges = new();
            ulong high = _largestRecvPn;
            ulong low = high;
            bool first = true;

            foreach (uint pn in _received.Reverse())
            {
                if (first)
                {
                    if (pn != _largestRecvPn)
                        continue;
                    first = false;
                    continue;
                }
                if (pn + 1 == low)
                {
                    low = pn;
                    continue;
                }
                ranges.Add((low, high));
                if (ranges.Count >= 8)
                    break;
                high = pn;
                low = pn;
            }
            ranges.Add((low, high));

            ulong delayMicros = now > _largestRecvTicks ? (ulong)((now - _largestRecvTicks) / 10) : 0;

            w.Byte((byte)FrameType.Ack);
            w.Var(ranges[0].High);
            w.Var(delayMicros);
            w.Var((ulong)(ranges.Count - 1));
            // Lunghezza del primo range: senza, il decoder deve indovinare dove finisce la testa
            // e legge i range successivi spostati in alto di len0 (ack di pacchetti mai ricevuti).
            w.Var(ranges[0].High - ranges[0].Low);
            ulong prevLow = ranges[0].Low;
            for (int i = 1; i < ranges.Count; i++)
            {
                w.Var(prevLow - ranges[i].High - 2);
                w.Var(ranges[i].High - ranges[i].Low);
                prevLow = ranges[i].Low;
            }
        }
    }
}
