using RUDP.Enums;
using RUDP.Extensions;
using RUDP.Keys;
using RUDP.Models;
using RUDP.Utilities;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading;

namespace RUDP
{
    public class BaseRUDPSocket : IDisposable
    {
        public delegate void EventHandler();
        public delegate void EventHandler<T1>(T1 p1);
        public delegate void EventHandler<T1, T2>(T1 p1, T2 p2);
        public delegate void EventHandler<T1, T2, T3>(T1 p1, T2 p2, T3 p3);
        public delegate void EventHandler<T1, T2, T3, T4>(T1 p1, T2 p2, T3 p3, T4 p4);
        public event EventHandler<Exception> OnException;
        public event EventHandler<EndPoint, Header, byte[], long> OnPacketReceived;
        /// <summary>
        /// Triggered when a connection is succesfully completed (path found, mtu negotiation, identities exchanged
        /// </summary>
        public event EventHandler<EndPoint, string, bool, byte> OnConnectionConfirmed;
        public event EventHandler<EndPoint> OnConnectionFailed;
        public event EventHandler<EndPoint, string> OnConnectionClosed;
        public event EventHandler<EndPoint, string, byte> OnSignalingPropagation;
        public event EventHandler<EndPoint, string, string> OnP2PCoordinationRequest;
        public event EventHandler<EndPoint, string> OnUnknownIdentity;
        /// <summary>
        /// Triggered when a viable network path has been found to connect with a peer.
        /// NOTE: only triggered if i first requested the P2P coordination (i asked for this connection)
        /// </summary>
        public event EventHandler<EndPoint, string> OnP2PConnectionPossible;
        /// <summary>
        /// Triggered when a viable network path has been found to connect with a peer.
        /// NOTE: only triggered if i received the P2P coordination (a peer is asking to connect)
        /// </summary>
        public event EventHandler<EndPoint, string> OnP2PConnectionRequest;
        public event EventHandler<EndPoint, string, byte[], long> OnData;
        public event EventHandler<EndPoint, string, byte[], long> OnStream;
        /// <summary>
        /// Triggered when a file sending has succesfully ended
        /// </summary>
        public event EventHandler<EndPoint, string> OnFileSent;
        /// <summary>
        /// Triggered when a file reception has succesfully ended
        /// </summary>
        public event EventHandler<EndPoint, string, string> OnFileReceived;
        /// <summary>
        /// Return each second some informations about the total upload/download rates, details for each single connected endpoint
        /// and a value indicating the fill percentage of the send buffer.
        /// </summary>
        public event EventHandler<Rates, List<EPInfo>, int> OnRateUpdated;


        public SocketStatus Status => socket is null ? SocketStatus.NotInitialized : socket.Status;
        public EndPoint? LocalEndpoint => socket is null ? null : socket.LocalEP;
        public int TotalConnectedSigServers => _epsInfo.Where(x => x.Value.IsSigServer && x.Value.IsConnected).Count();
        public int TotalConnectedPeers => _epsInfo.Where(x => !x.Value.IsSigServer && x.Value.IsConnected).Count();
        public IEnumerable<EPInfo> SignalingServersNetwork => _epsInfo.Where(x => x.Value.IsSigServer).Select(x => x.Value);
        public IEnumerable<EPInfo> PeersNetwork => _epsInfo.Where(x => !x.Value.IsSigServer).Select(x => x.Value);
        internal KeyPair Identity { get; set; }
        public string Bech32NPub => Identity is not null ? Identity.NPub.Bech32 : "";


        private MultiThreadUDPSocket? socket { get; set; } = null;
        private bool SigServer { get; set; } = false;
        private ConcurrentDictionary<EndPoint, EPInfo> _epsInfo { get; set; } = new();
        private ConcurrentDictionary<string, ConnectionStatus> _connectionAttemptsWithBech32 { get; set; } = new();
        private ConcurrentDictionary<EndPoint, ConcurrentDictionary<EndPoint, byte>> _sigServersCoordinatingConnections { get; set; } = new();
        private ConcurrentDictionary<EndPoint, long> _recentlyDisconnectedEndpoints { get; set; } = new();
        private int _chunksHardCap { get; set; } = 50000;
        private long _peerSessionIdTimeoutSeconds { get; set; } = 60;


        private string _defaultTempFileFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RUDPSocket_TEMP");
        private ConcurrentDictionary<EndPoint, ConcurrentDictionary<uint, uint>> _receivingChunks { get; set; } = new();
        private ConcurrentDictionary<EndPoint, ConcurrentDictionary<uint, string>> _sendingFiles { get; set; } = new();
        private ConcurrentDictionary<EndPoint, ConcurrentDictionary<uint, FileData>> _receivingFiles { get; set; } = new();


        public BaseRUDPSocket(bool sigServer, int customPort = 0, string? bech32NSec = null, int chunksHardCap = 50000, long peerSessionIdTimeoutSeconds = 60)
        {
            SigServer = sigServer;
            socket = new MultiThreadUDPSocket(customPort);
            _chunksHardCap = chunksHardCap;
            _peerSessionIdTimeoutSeconds = peerSessionIdTimeoutSeconds;
            BindEvents();
            SetMyIdentity(bech32NSec);
        }
        public SocketStatus Start()
        {
            if (socket is null)
                return SocketStatus.NotInitialized;
            SocketStatus newStatus = socket.Start();
            TryStartBackgroundTasks();
            return newStatus;
        }
        public SocketStatus Restart()
        {
            if (socket is null)
                return SocketStatus.NotInitialized;
            return socket.Restart();
        }
        public SocketStatus Stop()
        {
            if (socket is null)
                return SocketStatus.NotInitialized;

            foreach (KeyValuePair<EndPoint, EPInfo> ep in _epsInfo)
                DisconnectFrom(ep.Key);

            // We try to wait up to 5 seconds for each peer to be safely disconnected
            Stopwatch limit = Stopwatch.StartNew();
            while (limit.Elapsed.TotalSeconds < 10 && _epsInfo.Count > 0)
                ThreadUtilities.PauseThread(50);
            limit.Stop();

            return socket.Stop();
        }


        public bool SetMyIdentity(string? bech32NSec)
        {
            try
            {
                if (string.IsNullOrEmpty(bech32NSec))
                    Identity = KeyPair.GenerateNew();
                else
                {
                    NSec nsec = NSec.FromBech32(bech32NSec);
                    Identity = string.IsNullOrEmpty(nsec.Bech32) ? KeyPair.GenerateNew() : KeyPair.From(nsec);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
        /// <summary>
        /// Set the global upload speed limit for this socket instance, calculated with the sum of all bytes sent per second to any endpoint
        /// Expressed in bytes
        /// </summary>
        /// <param name="maxUploadSpeed">Expressed in bytes</param>
        public void SetMaxUploadSpeed(double maxUploadSpeed)
        {
            socket?.SetMaxUploadSpeed(maxUploadSpeed);
        }
        /// <summary>
        /// Set the upload speed limit for a specific endpoint.
        /// </summary>
        /// <param name="ep"></param>
        /// <param name="maxUploadSpeed">Expressed in bytes</param>
        public void SetMaxEndPointUploadSpeed(EndPoint ep, double maxUploadSpeed)
        {
            if (!_epsInfo.TryGetValue(ep, out EPInfo? outEP) || outEP is null)
                return;
            outEP.MaxUploadSpeed = maxUploadSpeed;
            socket?.SetEPMaxUploadSpeed(ep, maxUploadSpeed);
        }


        /// <summary>
        /// To be used to begin an MTU Size negotiation between you and the desired endpoint.
        /// Can be called to try the connection with a well-knwon Signaling Server's endpoint,
        /// or right after a CNP (Connection Possible) packet when trying to connect with a peer
        /// </summary>
        /// <param name="ep"></param>
        /// <param name="relativeIndex">0 = try connect with a Peer, 1,2,3 = try connect with a signaling server. If not specified and sent to a Signaling Server, the value will be interpreted as index 1</param>
        public void TryConnectWith(EndPoint ep, byte relativeIndex = 0, int secondsTimeout = 15)
        {
            // It create the new EndPoint informations, or not if already exist
            _epsInfo.AddOrUpdate(
                ep,
                addValue: new(ep),
                updateValueFactory: (endpoint, value) => value
            );

            if (_epsInfo[ep].IsConnected || (_epsInfo[ep].AmIConnecting.HasValue && _epsInfo[ep].AmIConnecting.Value))
                return;

            _epsInfo[ep].SetAmIConnecting(true);
            SendMTUDiscovery(ep, Convert.ToInt32(_epsInfo[ep].MTUSize), relativeIndex);

            Task.Factory.StartNew(() =>
            {
                Stopwatch limit = Stopwatch.StartNew();
                while (limit.Elapsed.TotalSeconds < secondsTimeout && !_epsInfo[ep].IsConnected)
                    ThreadUtilities.PauseThread(50);
                limit.Stop();

                if (!_epsInfo[ep].IsConnected)
                {
                    _epsInfo.TryRemove(ep, out EPInfo? info);
                    if (info is not null)
                        info.Dispose();
                    OnConnectionFailed?.Invoke(ep);
                }
            }, TaskCreationOptions.LongRunning);
        }
        public void TryConnectLocallyWith(EndPoint ep)
        {
            Task.Factory.StartNew(() =>
            {
                Stopwatch limit = Stopwatch.StartNew();
                while (limit.Elapsed.TotalSeconds < 5 && !_epsInfo.ContainsKey(ep))
                {
                    // Send multiple packets in case they get dropped
                    SendConnectionPossible(ep);
                    ThreadUtilities.PauseThread(50);
                }
                SendConnectionPossible(ep);
                limit.Stop();

                if (!_epsInfo.ContainsKey(ep))
                    OnConnectionFailed?.Invoke(ep);
            }, TaskCreationOptions.LongRunning);
        }
        /// <summary>
        /// Used to begin a collaborative disconnection
        /// </summary>
        /// <param name="ep"></param>
        public void DisconnectFrom(EndPoint ep)
        {
            if (socket is null || !_epsInfo.TryGetValue(ep, out EPInfo? outEP) || outEP is null)
                return;
            outEP.SetAmIDisconnecting(true);
            SendDisconnection(ep);
        }
        private void RemovePeerConnection(EndPoint ep)
        {
            NPub? disconnectingNPub = GetEPNPub(ep);
            string disconnectedNPubBech32 = disconnectingNPub is null ? "" : disconnectingNPub.Bech32;
            // Recently disconnected eps get stacked on a temporary buffer to prevent further send/receive for a short amount of time
            _recentlyDisconnectedEndpoints.TryAdd(ep, Stopwatch.GetTimestamp());
            _epsInfo[ep].Dispose();
            _epsInfo.TryRemove(ep, out _);
            socket?.DisconnectEndPoint(ep);
            OnConnectionClosed?.Invoke(ep, disconnectedNPubBech32);
        }


        /// <summary>
        /// Send an RTTA Packet and store its timestamp for subsequent channel latency statistics
        /// </summary>
        /// <param name="sendTo"></param>
        /// <returns></returns>
        private bool SendRTTA(EndPoint sendTo)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;
            uint num = outEP.GetNextSendNumeration();
            outEP.AddRTTA(num);
            return Send(sendTo, PacketUtilities.RTTA(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), num));
        }
        /// <summary>
        /// Send an RTTB packet with the same packet identifier of the corresponding RTTA packet received
        /// </summary>
        /// <param name="sendTo"></param>
        /// <param name="RTTA"></param>
        /// <returns></returns>
        private bool SendRTTB(EndPoint sendTo, byte[] RTTA)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;
            uint? num = Header.Deserialize(RTTA).PacketIdentifier;
            if (num.HasValue)
                return Send(sendTo, PacketUtilities.RTTB(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), num.Value));
            return false;
        }
        /// <summary>
        /// Send the ACKL packet to the specified endpoint.
        /// Also takes the original full packet (header + data) received to parse the header
        /// </summary>
        /// <param name="sendTo"></param>
        /// <param name="pkt"></param>
        /// <returns></returns>
        private bool SendAcknowledge(EndPoint sendTo, byte[] pkt)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;
            Header header = Header.Deserialize(pkt);
            return Send(sendTo, PacketUtilities.ACKNOWLEDGEMENT(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), header.PacketIdentifier ?? 0, header.ChunkNumber));
        }


        /// <summary>
        /// Send an MTUD (MTU Discovery) packet to begin the channel size discovery with a peer
        /// </summary>
        /// <param name="sendTo"></param>
        /// <param name="dataSize"></param>
        /// <param name="relativeIndex"></param>
        /// <returns></returns>
        private bool SendMTUDiscovery(EndPoint sendTo, int dataSize, byte relativeIndex = 0)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;
            return Send(sendTo, PacketUtilities.MTU_DISCOVERY(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), outEP.GetNextSendNumeration(), dataSize, relativeIndex), true);
        }
        /// <summary>
        /// Send an MTUF (MTU Found) packet after an MTUD is received, to end the channel size discovery and set the size on both peers.
        /// </summary>
        /// <param name="sendTo"></param>
        /// <returns></returns>
        private bool SendMTUFound(EndPoint sendTo, ushort dataLenght)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;
            return Send(sendTo, PacketUtilities.MTU_FOUND(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), outEP.GetNextSendNumeration(), dataLenght, SigServer), true);
        }
        /// <summary>
        /// Try to send a DISCONNECTION packet to do a collaborative disconnection with the other peer
        /// </summary>
        /// <param name="sendTo"></param>
        /// <returns></returns>
        private bool SendDisconnection(EndPoint sendTo)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null || !outEP.IsConnected)
                return false;
            return Send(sendTo, PacketUtilities.DISCONNECTION(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), outEP.GetNextSendNumeration()), true);
        }


        /// <summary>
        /// Send a P2PR (Peer To Peer Coordination Request) to the specified endpoint.
        /// NOTE: the endpoint has to be an already connected Signaling Server
        /// </summary>
        /// <param name="sendTo"></param>
        /// <param name="bech32PeerNPub"></param>
        /// <returns></returns>
        public bool SendP2PCoordinationRequest(EndPoint sendTo, string bech32PeerNPub)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null || !outEP.IsSigServer)
                return false;
            if (
                _connectionAttemptsWithBech32.TryGetValue(bech32PeerNPub, out ConnectionStatus status)
                && status != ConnectionStatus.NotConnected
            )
                return true;

            try
            {
                return Send(sendTo, PacketUtilities.P2P_COORDINATION_REQUEST(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), outEP.GetNextSendNumeration(), NPub.FromBech32(bech32PeerNPub)), true);
            }
            catch
            {
                return false;
            }
        }
        /// <summary>
        /// Used by Signaling Servers to answer a P2PR (Peer To Peer Coordination Request) from a peer
        /// who requested an NPub that the Signaling Server doesn't know.
        /// </summary>
        /// <param name="sendTo"></param>
        /// <param name="bech32PeerNPub"></param>
        /// <returns></returns>
        public bool SendUnknownIdentity(EndPoint sendTo, string bech32PeerNPub)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;

            try
            {
                return Send(sendTo, PacketUtilities.UNKNOWN_IDENTITY(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), outEP.GetNextSendNumeration(), NPub.FromBech32(bech32PeerNPub)), true);
            }
            catch
            {
                return false;
            }
        }
        /// <summary>
        /// Used by Signaling Server to coordinate 2 peers on they attempt to connect P2P
        /// </summary>
        /// <param name="sendTo"></param>
        /// <param name="bech32PeerNPub"></param>
        /// <param name="peerEP1"></param>
        /// <param name="peerEP2"></param>
        /// <param name="peerEP3"></param>
        /// <returns></returns>
        public bool SendP2PConnectionCoordination(EndPoint sendTo, string bech32PeerNPub, EndPoint? peerEP1, EndPoint? peerEP2, EndPoint? peerEP3)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;

            try
            {
                return Send(sendTo, PacketUtilities.P2P_CONNECTION_COORDINATION(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), outEP.GetNextSendNumeration(), NPub.FromBech32(bech32PeerNPub), peerEP1, peerEP2, peerEP3), true);
            }
            catch
            {
                return false;
            }
        }
        public bool SendConnectionPossible(EndPoint sendTo)
        {
            try
            {
                return Send(sendTo, PacketUtilities.CONNECTION_POSSIBLE(Identity), true);
            }
            catch
            {
                return false;
            }
        }


        /// <summary>
        /// Try to send a propagation packet from this Signaling Server to every other known and connected Signaling Servers
        /// </summary>
        /// <param name="peerEP">The endpoint of a peer we want to propagate</param>
        /// <param name="relativeIndex">The relative index we received this peer ep from</param>
        /// <returns></returns>
        public void SendSignalingPropagation(EndPoint peerEP, byte relativeIndex)
        {
            foreach (KeyValuePair<EndPoint, EPInfo> sigSer in _epsInfo.Where(x => x.Value.IsSigServer && x.Value.IsConnected))
                SendSignalingPropagation(sigSer.Key, peerEP, relativeIndex);
        }
        /// <summary>
        /// Try to send a propagation packet from this Signaling Server to another Signaling Server
        /// </summary>
        /// <param name="sendTo">The endpoint of the Signaling Server we want to inform</param>
        /// <param name="peerEP">The endpoint of a peer we want to propagate</param>
        /// <param name="relativeIndex">The relative index we received this peer ep from</param>
        /// <returns></returns>
        public bool SendSignalingPropagation(EndPoint sendTo, EndPoint peerEP, byte relativeIndex)
        {
            if (!SigServer || !_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null || !outEP.IsConnected || !outEP.IsSigServer)
                return false;
            return Send(sendTo, PacketUtilities.SIGNALING_PROPAGATION(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), outEP.GetNextSendNumeration(), GetEPNPub(peerEP), peerEP, relativeIndex, GetEPNPub(sendTo)), true);
        }


        /// <summary>
        /// Send some data to the specified endpoint.
        /// This packet could eventually be splitted into multiple chunks depending on its size and current MTU size with the endpoint.
        /// Also, this specific packet will trigger a confirmation packet (ACK) sent by the recipient when received.
        /// </summary>
        /// <param name="sendTo"></param>
        /// <param name="rawData"></param>
        /// <returns></returns>
        public bool SendData(EndPoint sendTo, byte[] rawData)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;
            return Send(sendTo, PacketUtilities.DATA(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), outEP.GetNextSendNumeration(), 0, rawData, GetEPNPub(sendTo)), true);
        }
        /// <summary>
        /// Send a stream to the specified endpoint.
        /// This packet could eventually be splitted into multiple chunks depending on its size and current MTU size with the endpoint.
        /// This packet will never be acknowledged, so if it gets lost it will not be sent again.
        /// </summary>
        /// <param name="sendTo"></param>
        /// <param name="rawData"></param>
        /// <returns></returns>
        public bool SendStream(EndPoint sendTo, byte[] rawData)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;
            return Send(sendTo, PacketUtilities.STREAM(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), rawData, GetEPNPub(sendTo)));
        }

        #region Files
        public bool SendFile(EndPoint sendTo, string fileFullPath)
        {
            using (FileStream file = File.Open(fileFullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                return SendFilePresentation(sendTo, fileFullPath, file.Length);
        }
        private bool SendFilePresentation(EndPoint sendTo, string fileFullPath, long fileSize)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;

            byte[] body = Path.GetFileName(fileFullPath).UTF8AsByteArray();

            uint uniqueIdentifier = outEP.GetNextSendNumeration();
            _sendingFiles.AddOrUpdate(
                sendTo,
                addValue: new(new List<KeyValuePair<uint, string>>() { new KeyValuePair<uint, string>(uniqueIdentifier, fileFullPath) }),
                updateValueFactory: (identifier, value) => value
            );
            return Send(sendTo, PacketUtilities.FILE_PRESENTATION(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), uniqueIdentifier, 0, body, GetEPNPub(sendTo)), true);
        }
        private bool SendFilePresentationConfirm(EndPoint sendTo, uint packetIdentifier)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;

            return Send(sendTo, PacketUtilities.FILE_PRESENTATION_CONFIRM(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), packetIdentifier, GetEPNPub(sendTo)), true);
        }
        private bool SendFileContent(EndPoint sendTo, uint packetIdentifier, uint chunkNumber, byte[] chunk)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;

            return Send(sendTo, PacketUtilities.FILE_CONTENT(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), packetIdentifier, chunkNumber, chunk, GetEPNPub(sendTo)), true);
        }
        private bool SendFileContentConfirm(EndPoint sendTo, uint packetIdentifier)
        {
            if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null)
                return false;

            return Send(sendTo, PacketUtilities.FILE_CONTENT_CONFIRM(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), packetIdentifier, GetEPNPub(sendTo)), true);
        }
        #endregion


        private bool Send(EndPoint sendTo, (Header header, byte[]? data) pkt, bool requireAck = false)
        {
            if (socket is null || _recentlyDisconnectedEndpoints.ContainsKey(sendTo))
                return false;

            // If the current MTU Size is too small we can't procede
            int maxPktSize = GetEPMTUSize(sendTo);
            if (maxPktSize < Header._minSize)
                return false;

            if (pkt.header.Type == PacketType.FILE_CONTENT)
            {
                byte[] data = PacketUtilities.CreatePacket(pkt.header, pkt.data);
                bool sent = socket.Send(sendTo, data);
                if (requireAck)
                    _epsInfo.AddOrUpdate(sendTo, addValue: new(sendTo), updateValueFactory: (endpoint, value) => value.AddUnackPacket(pkt.header, data));
                return sent;
            }
            else
            {
                List<byte[]>? chunks = GetChunks(sendTo, pkt, maxPktSize);
                if (chunks is null)
                    return false;
                foreach (byte[] chunk in chunks)
                {
                    socket.Send(sendTo, chunk);
                    if (requireAck)
                        _epsInfo.AddOrUpdate(sendTo, addValue: new(sendTo), updateValueFactory: (endpoint, value) => value.AddUnackPacket(pkt.header, chunk));
                }
                chunks.Clear();
                return true;
            }
        }
        private List<byte[]>? GetChunks(EndPoint sendTo, (Header header, byte[]? data) pkt, int maxPktSize)
        {
            List<byte[]> chunks = new();
            int dataLength = pkt.data is null ? 0 : pkt.data.Length;

            // If this packet doesn't exceed the current MTU Size for the endpoint
            if (pkt.header.Length + dataLength <= maxPktSize)
                chunks.Add(PacketUtilities.CreatePacket(pkt.header, pkt.data));
            // If the packet must be divided in chunks
            else
            {
                // If we are exceeding the max packet size only with header wen cannot send anything
                if (dataLength == 0)
                    return null;

                // Only DATA and FILE_PRESENTATION packets can be chunked
                if (pkt.header.Type != PacketType.DATA && pkt.header.Type != PacketType.FILE_PRESENTATION)
                    return null;

                if (!_epsInfo.TryGetValue(sendTo, out EPInfo? outEP) || outEP is null || outEP.NPub is null)
                    return null;

                int maxDataSize = maxPktSize - 100 - pkt.header.Length;
                uint chunksNumber = Convert.ToUInt32(dataLength / maxDataSize);
                if (dataLength % maxDataSize > 0)
                    chunksNumber += 1;

                int offset = 0,
                    chunkSize;
                byte[] chunkData;

                Send(sendTo, PacketUtilities.CHUNKS_PRESENTATION(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), pkt.header.PacketIdentifier.Value, chunksNumber, outEP.NPub), true);

                // All chunks start from number 0
                for (uint i = 0; i < chunksNumber; i++)
                {
                    chunkSize = Math.Min(dataLength - offset, maxDataSize);
                    chunkData = new byte[chunkSize];
                    for (int j = 0; j < chunkData.Length && (offset + j) < dataLength; j++)
                        chunkData[j] = pkt.data[offset + j];

                    (Header header, byte[]? data) chunkedPacket = new(new(), null);
                    if (pkt.header.Type == PacketType.DATA)
                        chunkedPacket = PacketUtilities.DATA(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), pkt.header.PacketIdentifier.Value, i, chunkData, outEP.NPub);
                    if (pkt.header.Type == PacketType.FILE_PRESENTATION)
                        chunkedPacket = PacketUtilities.FILE_PRESENTATION(Identity, outEP.GetMySessionId(_peerSessionIdTimeoutSeconds), pkt.header.PacketIdentifier.Value, i, chunkData, outEP.NPub);

                    chunks.Add(PacketUtilities.CreatePacket(chunkedPacket.header, chunkedPacket.data));
                    offset += chunkSize;
                }
            }

            return chunks;
        }


        public int GetEPMTUSize(EndPoint ep)
        {
            return _epsInfo.TryGetValue(ep, out EPInfo? outEP) && outEP is not null ? Convert.ToInt32(outEP.MTUSize) : 1500;
        }
        private NPub? GetEPNPub(EndPoint ep)
        {
            return _epsInfo.TryGetValue(ep, out EPInfo? outEP) && outEP is not null ? outEP.NPub : null;
        }
        private void SetEPMTUSize(EndPoint ep, ushort mtuSize)
        {
            _epsInfo.AddOrUpdate(ep, addValue: new(ep, mtuSize), updateValueFactory: (endpoint, value) => value.SetMTUSize(mtuSize));
        }
        private void SetEPTrusted(EndPoint ep, bool trusted)
        {
            if (_epsInfo.TryGetValue(ep, out EPInfo? outEP) && outEP is not null)
                outEP.SetTrusted(trusted);
        }


        private void Socket_OnReceive(EndPoint receivedFrom, byte[] packet, long timestamp)
        {
            try
            {
                _epsInfo.AddOrUpdate(
                    receivedFrom,
                    addValue: new(receivedFrom),
                    updateValueFactory: (endpoint, value) => value
                );

                if (packet[0] == (byte)PacketType.P2P_CONNECTION_COORDINATION)
                {
                    string a = "";
                }

                if (
                    _recentlyDisconnectedEndpoints.ContainsKey(receivedFrom)
                    || packet.Length > GetEPMTUSize(receivedFrom)
                    || packet.Length < Header._minSize
                )
                    return;

                Header header = Header.Deserialize(packet);

                if (
                    header is null
                    || (// If I'm a SigServer i will not accept any of those packets
                        SigServer
                        && (
                            header.Type == PacketType.CHUNKS_PRESENTATION
                            || header.Type == PacketType.DATA
                            || header.Type == PacketType.FILE_PRESENTATION
                            || header.Type == PacketType.FILE_PRESENTATION_CONFIRM
                            || header.Type == PacketType.FILE_CONTENT
                            || header.Type == PacketType.FILE_CONTENT_CONFIRM
                            || header.Type == PacketType.STREAM
                            || header.Type == PacketType.UNKNOWN_IDENTITY
                            || header.Type == PacketType.P2P_CONNECTION_COORDINATION
                            || header.Type == PacketType.CONNECTION_POSSIBLE
                        )
                    )
                    || (// If I'm NOT a SigServer i will not accept any of those packets
                        !SigServer
                        && (
                            header.Type == PacketType.P2P_COORDINATION_REQUEST
                            || header.Type == PacketType.SIGNALING_PROPAGATION
                        )
                    )
                )
                    return;
                if (header.Type != PacketType.CONNECTION_POSSIBLE && header.SessionId is null)
                    return;
                if (header.ChunkNumber.HasValue && header.ChunkNumber.Value > _chunksHardCap)
                {
                    // TODO: add another PacketType to notify other peer about the hard limit hit
                    return;
                }

                Span<byte> rawBody = default;
                if (packet.Length > header.Length)
                    rawBody = new Span<byte>(packet).Slice(header.Length);

                if (!_epsInfo.TryGetValue(receivedFrom, out EPInfo? outEP) || outEP is null)
                    return;

                if (
                    ( // This 3 packet types have a custom signature validation pattern
                        header.Type != PacketType.MTU_DISCOVERY
                        && header.Type != PacketType.MTU_FOUND
                        && header.Type != PacketType.CONNECTION_POSSIBLE
                        // All other packet types fall under this pattern
                        && outEP.NPub is not null
                        && !PacketUtilities.IsSignatureValid(Identity, outEP.NPub, header, rawBody)
                    )
                )
                {
                    SetEPTrusted(receivedFrom, false);
                    return;
                }

                // Thise packet types doesn't require ACKNOWLEDGEMENT in return
                if (
                    header.Type != PacketType.STREAM
                    && header.Type != PacketType.ACKNOWLEDGEMENT
                    && header.Type != PacketType.RTTA
                    && header.Type != PacketType.RTTB
                    && header.Type != PacketType.CONNECTION_POSSIBLE
                )
                    SendAcknowledge(receivedFrom, packet);

                OnPacketReceived?.Invoke(receivedFrom, header, rawBody.ToArray(), timestamp);

                long curTicks = 0;
                try
                {
                    curTicks = Stopwatch.GetTimestamp();
                }
                catch (Exception ex)
                {
                    string b = "";
                }
                switch (header.Type)
                {
                    case PacketType.CHUNKS_PRESENTATION:
                        if (!header.PacketIdentifier.HasValue || !header.ChunkNumber.HasValue)
                            break;

                        outEP.UpdatePeerSessionId(header.SessionId);

                        _receivingChunks.AddOrUpdate(
                            receivedFrom,
                            addValue: new(new List<KeyValuePair<uint, uint>>() { new KeyValuePair<uint, uint>(header.PacketIdentifier.Value, header.ChunkNumber.Value) }),
                            updateValueFactory: (identifier, value) => value = new(new List<KeyValuePair<uint, uint>>() { new KeyValuePair<uint, uint>(header.PacketIdentifier.Value, header.ChunkNumber.Value) })
                        );
                        break;
                    case PacketType.DATA:
                        if (!header.PacketIdentifier.HasValue || !header.ChunkNumber.HasValue)
                            break;

                        if (!ManageDataChunks(receivedFrom, header, Body.ExtractFromPacket(packet), out byte[] fullData))
                            break;

                        OnData?.Invoke(receivedFrom, outEP.NPubBech32, PacketUtilities.DecryptMessage(fullData, Identity.NSec, outEP.NPub), timestamp);
                        break;
                    case PacketType.FILE_PRESENTATION:
                        if (!header.PacketIdentifier.HasValue || !header.ChunkNumber.HasValue)
                            break;

                        if (!ManageFilePresentationChunks(receivedFrom, header, Body.ExtractFromPacket(packet), out byte[] fullFilePresentation))
                            break;

                        SendFilePresentationConfirm(receivedFrom, header.PacketIdentifier.Value);
                        break;
                    case PacketType.FILE_PRESENTATION_CONFIRM:
                        if (!header.PacketIdentifier.HasValue)
                            break;

                        ManageFilePresentationAcknowledgment(receivedFrom, header.PacketIdentifier.Value);
                        break;
                    case PacketType.FILE_CONTENT:
                        if (!header.PacketIdentifier.HasValue || !header.ChunkNumber.HasValue)
                            break;

                        if (ManageFileContentChunks(receivedFrom, header.PacketIdentifier.Value, header.ChunkNumber.Value, rawBody.ToArray()))
                            SendFileContentConfirm(receivedFrom, header.PacketIdentifier.Value);
                        break;
                    case PacketType.FILE_CONTENT_CONFIRM:
                        if (!header.PacketIdentifier.HasValue)
                            break;

                        if (
                            _sendingFiles.TryRemove(receivedFrom, out ConcurrentDictionary<uint, string>? sendingFileItems)
                            && sendingFileItems is not null
                            && sendingFileItems.TryRemove(header.PacketIdentifier.Value, out string? fileFullPath)
                            && !string.IsNullOrEmpty(fileFullPath)
                        )
                            OnFileSent?.Invoke(receivedFrom, fileFullPath);
                        break;
                    case PacketType.STREAM:
                        byte[] decryptedStream = PacketUtilities.DecryptMessage(Body.ExtractFromPacket(packet), Identity.NSec, outEP.NPub);

                        OnStream?.Invoke(receivedFrom, outEP.NPubBech32, decryptedStream, timestamp);
                        break;
                    case PacketType.ACKNOWLEDGEMENT:
                        bool removed = outEP._unack.TryRemove(new UnackData(header, packet).UID, out UnackData? data);
                        if (removed && data is not null && data.Timestamp.HasValue)
                        {
                            socket?.SetEPCongestionWindow(receivedFrom, outEP.CalculateCongestionWindow((curTicks - Convert.ToDouble(data.Timestamp)) / 10000));
                            data.Dispose();
                        }

                        break;
                    case PacketType.RTTA:
                        SendRTTB(receivedFrom, packet);
                        break;
                    case PacketType.RTTB:
                        uint? num = Header.Deserialize(packet).PacketIdentifier;
                        if (!num.HasValue)
                            break;

                        outEP._rttaBuffer.TryRemove(num.Value, out long rttaTimestamp);
                        outEP.ClearEarlierRTTAs(rttaTimestamp);
                        socket?.SetEPCongestionWindow(receivedFrom, outEP.CalculateCongestionWindow((curTicks - rttaTimestamp) / 10000));
                        break;
                    case PacketType.P2P_COORDINATION_REQUEST:
                        if (!Body.P2P_COORDINATION_REQUEST(rawBody, out NPub? targetNPub_1) || targetNPub_1 is null)
                            break;

                        OnP2PCoordinationRequest?.Invoke(receivedFrom, outEP.NPub.Bech32, targetNPub_1.Bech32);
                        break;
                    case PacketType.UNKNOWN_IDENTITY:
                        if (
                            !Body.UNKNOWN_IDENTITY(rawBody, out NPub? targetNPub_2)
                            || targetNPub_2 is null
                        )
                            break;

                        OnUnknownIdentity?.Invoke(receivedFrom, targetNPub_2.Bech32);
                        break;
                    case PacketType.P2P_CONNECTION_COORDINATION:
                        if (
                            !Body.P2P_CONNECTION_COORDINATION(rawBody, out NPub? p2pNPub, out EndPoint? ep1, out EndPoint? ep2, out EndPoint? ep3)
                            || p2pNPub is null
                            || ep1 is null
                        )
                            break;

                        _sigServersCoordinatingConnections.AddOrUpdate(
                            receivedFrom,
                            addValue: new(),
                            updateValueFactory: (sigServerEP, coordinationInfo) => coordinationInfo
                        );
                        // If we already received a not yet finished coordination from this Signaling Server for this specific endpoint
                        if (_sigServersCoordinatingConnections[receivedFrom].ContainsKey(ep1))
                            break;
                        // If this is the first time we receive this coordination from this Signaling Server
                        _sigServersCoordinatingConnections[receivedFrom].TryAdd(ep1, 0);

                        _connectionAttemptsWithBech32.AddOrUpdate(
                            p2pNPub.Bech32,
                            addValue: ConnectionStatus.CheckingIfPossible_RECEIVER, // If i'm receiving this coordination
                            updateValueFactory: (key, value) => value = ConnectionStatus.CheckingIfPossible_REQUESTER // If i have initiated this connection attempt
                        );

                        TryUdpHolePunch(receivedFrom, ep1, ep2, ep3);
                        break;
                    case PacketType.CONNECTION_POSSIBLE:
                        if (!Body.CONNECTION_POSSIBLE(rawBody, out NPub? npubCNPO) || npubCNPO is null)
                            break;

                        if (!PacketUtilities.IsSignatureValid(Identity, npubCNPO, header, rawBody))
                            break;

                        // If this packet is arriving from a sigServer-coordinated connection process
                        if (_connectionAttemptsWithBech32.TryGetValue(npubCNPO.Bech32, out ConnectionStatus cpStatus))
                        {
                            // If i'm receiving this packet
                            if (cpStatus == ConnectionStatus.CheckingIfPossible_RECEIVER)
                                OnP2PConnectionRequest?.Invoke(receivedFrom, npubCNPO.Bech32);
                            // If it's me who started this connection process
                            else if (cpStatus == ConnectionStatus.CheckingIfPossible_REQUESTER)
                                OnP2PConnectionPossible?.Invoke(receivedFrom, npubCNPO.Bech32);

                        }
                        // If this is arriving from a local direct connection process
                        else
                            OnP2PConnectionRequest?.Invoke(receivedFrom, npubCNPO.Bech32);

                        _connectionAttemptsWithBech32.AddOrUpdate(
                            npubCNPO.Bech32,
                            addValue: ConnectionStatus.ConnectionPossible, // If i'm receiving this coordination
                            updateValueFactory: (key, value) => value = ConnectionStatus.ConnectionPossible // If i have initiated this connection attempt
                        );
                        break;
                    case PacketType.MTU_DISCOVERY:
                        if (!Body.MTU_DISCOVERY(rawBody, out NPub? npubMTUD, out byte relativeIndexMTU) || npubMTUD is null)
                            break;

                        if (!PacketUtilities.IsSignatureValid(Identity, npubMTUD, header, rawBody))
                        {
                            SetEPTrusted(receivedFrom, false);
                            break;
                        }
                        
                        if (
                            _connectionAttemptsWithBech32.TryGetValue(npubMTUD.Bech32, out ConnectionStatus mtuDStatus)
                            && mtuDStatus != ConnectionStatus.ConnectionPossible
                        )
                            break;

                        _connectionAttemptsWithBech32.AddOrUpdate(
                            npubMTUD.Bech32,
                            addValue: ConnectionStatus.Connecting,
                            updateValueFactory: (key, value) => value = ConnectionStatus.Connecting
                        );

                        SetEPMTUSize(receivedFrom, Convert.ToUInt16(packet.Length));

                        if (!_epsInfo.TryGetValue(receivedFrom, out outEP) || outEP is null)
                            break;

                        outEP.SetNPub(npubMTUD);
                        outEP.SetAmIConnecting(false);
                        if (SigServer)
                            outEP.SetRelativeIndex(relativeIndexMTU == 0 ? (byte)1 : relativeIndexMTU);

                        SendMTUFound(receivedFrom, Convert.ToUInt16(packet.Length));
                        break;
                    case PacketType.MTU_FOUND:
                        if (
                            !Body.MTU_FOUND(rawBody, out NPub? npubMTUF, out ushort? dataLength, out bool? isSigServer)
                            || npubMTUF is null
                            || !dataLength.HasValue
                            || !isSigServer.HasValue
                        )
                            break;

                        if (!PacketUtilities.IsSignatureValid(Identity, outEP.NPub is null ? npubMTUF : outEP.NPub, header, rawBody))
                        {
                            SetEPTrusted(receivedFrom, false);
                            break;
                        }

                        _connectionAttemptsWithBech32.TryRemove(npubMTUF.Bech32, out _);

                        SetEPMTUSize(receivedFrom, dataLength.Value);
                        SetEPTrusted(receivedFrom, true);

                        if (outEP.NPub is null)
                        {
                            outEP.SetNPub(npubMTUF);
                            SendMTUFound(receivedFrom, Convert.ToUInt16(dataLength));
                        }

                        outEP.SetConnected(true);
                        outEP.SetAmIConnecting(null);
                        outEP.SetIsSigServer(isSigServer.Value);

                        OnConnectionConfirmed?.Invoke(receivedFrom, outEP.NPub.Bech32, isSigServer.Value, outEP.RelativeIndex);
                        break;
                    case PacketType.DISCONNECTION:
                        if (!_epsInfo[receivedFrom].AmIDisconnecting.HasValue)
                        {
                            SendDisconnection(receivedFrom);
                            RemovePeerConnection(receivedFrom);
                        }
                        else if (_epsInfo[receivedFrom].AmIDisconnecting.Value)
                            RemovePeerConnection(receivedFrom);
                        break;
                    case PacketType.SIGNALING_PROPAGATION:
                        byte[] decryptedSigProp = PacketUtilities.DecryptMessage(Body.ExtractFromPacket(packet), Identity.NSec, outEP.NPub);
                        if (!Body.SIGNALING_PROPAGATION(decryptedSigProp, out NPub? peerNPubSigProp, out EndPoint? peerEPSigProp, out byte relativeIndexSigProp)
                            || peerNPubSigProp is null || peerEPSigProp is null || relativeIndexSigProp == 0)
                            break;

                        OnSignalingPropagation?.Invoke(peerEPSigProp, peerNPubSigProp.Bech32, relativeIndexSigProp);
                        break;
                };
            }
            catch (Exception ex)
            {
                OnException?.Invoke(ex);
            }
        }
        private bool ManageDataChunks(EndPoint ep, Header header, byte[] body, out byte[] fullData)
        {
            fullData = new byte[0];

            if (
                _receivingChunks.TryGetValue(ep, out ConcurrentDictionary<uint, uint>? recvChunksItems)
                && recvChunksItems is not null
                && header.PacketIdentifier.HasValue
                && recvChunksItems.TryGetValue(header.PacketIdentifier.Value, out uint totalChunksNumber)
                && header.ChunkNumber.HasValue
                && _epsInfo.TryGetValue(ep, out EPInfo? outEP)
                && outEP is not null
            )
            {
                outEP._chunks.AddOrUpdate(
                    header.PacketIdentifier.Value,
                    addValue: new(),
                    updateValueFactory: (packetIdentifier, data) => data
                );
                outEP._chunks[header.PacketIdentifier.Value].AddOrUpdate(
                    header.ChunkNumber.Value,
                    addValue: body,
                    updateValueFactory: (chunkNumber, data) => data
                );

                // If we received all packets
                if (totalChunksNumber == outEP._chunks[header.PacketIdentifier.Value].Count)
                {
                    int offset = 0;
                    fullData = new byte[outEP._chunks[header.PacketIdentifier.Value].Sum(c => c.Value.Length)];
                    foreach (KeyValuePair<uint, byte[]> chunk in outEP._chunks[header.PacketIdentifier.Value].OrderBy(x => x.Key))
                    {
                        Array.Copy(chunk.Value, 0, fullData, offset, chunk.Value.Length);
                        offset += chunk.Value.Length;
                    }

                    return _receivingChunks.TryRemove(ep, out ConcurrentDictionary<uint, uint>? outItems)
                        && outItems is not null
                        && outItems.TryRemove(header.PacketIdentifier.Value, out _);
                }
            }
            else
            {
                fullData = body;
                return true;
            }

            return false;
        }
        private void ManageFilePresentationAcknowledgment(EndPoint receivedFrom, uint packetIdentifier)
        {
            if (
                !_sendingFiles.TryGetValue(receivedFrom, out ConcurrentDictionary<uint, string>? sendingFileItems)
                || sendingFileItems is null
                || !sendingFileItems.TryGetValue(packetIdentifier, out string? fileFullPath)
                || string.IsNullOrEmpty(fileFullPath)
            )
                return;

            Task.Run(() =>
            {
                int chunkContentSize = GetEPMTUSize(receivedFrom) - Header._minFileContentSize;
                if (chunkContentSize <= 0)
                    return;

                using FileStream file = File.Open(fileFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int readBytes = 0;
                uint chunkNumber = 0;
                file.Position = 0;

                byte[] buffer = new byte[chunkContentSize];
                while ((readBytes = file.Read(buffer, 0, buffer.Length)) > 0)
                    SendFileContent(receivedFrom, packetIdentifier, chunkNumber++, new Span<byte>(buffer).Slice(0, readBytes).ToArray());

                file.Dispose();
            });
        }
        private bool ManageFilePresentationChunks(EndPoint ep, Header header, byte[] body, out byte[] decryptedFullData)
        {
            decryptedFullData = new byte[0];

            if (
                _receivingChunks.TryGetValue(ep, out ConcurrentDictionary<uint, uint>? recvChunksItems)
                && recvChunksItems is not null
                && header.PacketIdentifier.HasValue
                && recvChunksItems.TryGetValue(header.PacketIdentifier.Value, out uint totalChunksNumber)
                && header.ChunkNumber.HasValue
                && _epsInfo.TryGetValue(ep, out EPInfo? outEP)
                && outEP is not null
            )
            {
                outEP._chunks.AddOrUpdate(
                    header.PacketIdentifier.Value,
                    addValue: new(),
                    updateValueFactory: (packetIdentifier, data) => data
                );
                outEP._chunks[header.PacketIdentifier.Value].AddOrUpdate(
                    header.ChunkNumber.Value,
                    addValue: body,
                    updateValueFactory: (chunkNumber, data) => data
                );

                // If we received all packets
                if (totalChunksNumber == outEP._chunks[header.PacketIdentifier.Value].Count)
                {
                    int offset = 0;
                    byte[] encryptedFullData = new byte[outEP._chunks[header.PacketIdentifier.Value].Sum(x => x.Value.Length)];
                    foreach (KeyValuePair<uint, byte[]> chunk in outEP._chunks[header.PacketIdentifier.Value].OrderBy(x => x.Key))
                    {
                        Array.Copy(chunk.Value, 0, encryptedFullData, offset, chunk.Value.Length);
                        offset += chunk.Value.Length;
                    }
                    if (
                        !_receivingChunks.TryRemove(ep, out ConcurrentDictionary<uint, uint>? outItems)
                        || outItems is null
                        || !outItems.TryRemove(header.PacketIdentifier.Value, out uint outTotalChunksNumber)
                    )
                        return false;

                    decryptedFullData = PacketUtilities.DecryptMessage(encryptedFullData, Identity.NSec, GetEPNPub(ep));

                    string fileName = Encoding.UTF8.GetString(decryptedFullData);
                    string temporaryFileName = $"{Path.GetFileNameWithoutExtension(fileName)}{Path.GetExtension(fileName)}";
                    string fileFullPath = Path.Combine(_defaultTempFileFolder, temporaryFileName);
                    int counter = 1;

                    // We create a temporary file to write file data to disk as soon as they arrive, to prevent abusing ram
                    if (!Directory.Exists(_defaultTempFileFolder))
                        Directory.CreateDirectory(_defaultTempFileFolder);

                    while (File.Exists(fileFullPath))
                    {
                        temporaryFileName = $"{Path.GetFileNameWithoutExtension(fileName)}_{counter++}{Path.GetExtension(fileName)}";
                        fileFullPath = Path.Combine(_defaultTempFileFolder, temporaryFileName);
                    }

                    FileStream fs = File.Create(fileFullPath);

                    _receivingFiles.AddOrUpdate(
                        ep,
                        addValue: new(new List<KeyValuePair<uint, FileData>>() { new KeyValuePair<uint, FileData>(header.PacketIdentifier.Value, new(fileFullPath, totalChunksNumber, fs)) }),
                        updateValueFactory: (identifier, value) => value = new(new List<KeyValuePair<uint, FileData>>() { new KeyValuePair<uint, FileData>(header.PacketIdentifier.Value, new(fileFullPath, totalChunksNumber, fs)) })
                    );

                    return true;
                }
            }

            return false;
        }
        private bool ManageFileContentChunks(EndPoint receivedFrom, uint packetIdentifier, uint chunkNumber, byte[] data)
        {
            if (
                !_receivingFiles.TryGetValue(receivedFrom, out ConcurrentDictionary<uint, FileData>? recvFileItems)
                || recvFileItems is null
                || !recvFileItems.TryGetValue(packetIdentifier, out FileData? fileItem)
                || fileItem is null
            )
                return false;

            fileItem.ChunksBuffer.TryAdd(chunkNumber, data);
            foreach (KeyValuePair<uint, byte[]> chunk in fileItem.ChunksBuffer.OrderBy(x => x.Key))
            {
                if (
                    chunk.Key != fileItem.CurrentChunk
                    || !fileItem.ChunksBuffer.TryRemove(chunk.Key, out byte[]? bufferedData)
                    || bufferedData is null
                )
                    break;

                byte[] decryptedData = PacketUtilities.DecryptMessage(bufferedData, Identity.NSec, GetEPNPub(receivedFrom));

                fileItem.CurrentChunk++;
                fileItem.Stream.Write(decryptedData, 0, decryptedData.Length);
            }


            // If file ended
            if (fileItem.AllChunksReceived)
            {
                string fileFullPath = fileItem.FileFullPath;
                fileItem.Stream.Dispose();

                // We create a temporary file to write file data to disk as soon as they arrive, to prevent abusing ram
                if (!Directory.Exists(_defaultTempFileFolder))
                    Directory.CreateDirectory(_defaultTempFileFolder);

                string bech32 = "";
                if (_epsInfo.TryGetValue(receivedFrom, out EPInfo? outEP) && outEP is not null)
                    bech32 = outEP.NPubBech32 ?? "";

                OnFileReceived?.Invoke(receivedFrom, bech32, fileFullPath);
                
                if (
                    _receivingFiles.TryRemove(receivedFrom, out ConcurrentDictionary<uint, FileData>? outRecvFileItems)
                    && outRecvFileItems is not null
                    && outRecvFileItems.TryRemove(packetIdentifier, out FileData? fd)
                    && fd is not null
                )
                    fd.Dispose();

                return true;
            }

            return false;
        }


        private void Socket_OnMTUSizeExceed(EndPoint ep, ushort dataSize)
        {
            _epsInfo.AddOrUpdate(
                ep,
                addValue: new(ep),
                updateValueFactory: (endpoint, value) => value.ReduceMTUSize(dataSize)
            );

            foreach (KeyValuePair<string, UnackData> packet in _epsInfo[ep]._unack.Where(x => x.Value.PacketType.HasValue && x.Value.PacketType.Value == PacketType.MTU_DISCOVERY))
            {
                bool removed = _epsInfo[ep]._unack.TryRemove(packet.Value.UID, out UnackData? data);
                data.Dispose();
            }

            if (dataSize < Header._minSize)
                throw new ApplicationException("MTU size is not large enough to contain minimum packet size");
            SendMTUDiscovery(ep, Convert.ToInt32(_epsInfo[ep].MTUSize));
        }
        private void Socket_OnRemoteConnectionReset(EndPoint ep)
        {
            // TODO: found a use case for this event
        }
        private void Socket_OnRateUpdated(Rates totalRates, Dictionary<EndPoint, Rates> epsRates, int sendBufferFillPercentage)
        {
            List<EPInfo> epInfos = new();
            foreach (KeyValuePair<EndPoint, Rates> ep in epsRates)
            {
                if (!_epsInfo.TryGetValue(ep.Key, out EPInfo? outEP) || outEP is null)
                    continue;
                outEP.SetRates(ep.Value);
                if (outEP.IsConnected)
                    epInfos.Add(new EPInfo(outEP));
            }

            OnRateUpdated?.Invoke(totalRates, epInfos, sendBufferFillPercentage);
        }
        private void Socket_OnException(Exception ex) => OnException?.Invoke(ex);


        private void TryUdpHolePunch(EndPoint sigServerEP, EndPoint ep1, EndPoint? ep2, EndPoint? ep3)
        {
            if (
                !_sigServersCoordinatingConnections.TryGetValue(sigServerEP, out ConcurrentDictionary<EndPoint, byte>? connectingPeerInfos)
                || connectingPeerInfos is null
                || !connectingPeerInfos.Any()
            )
                return;

            if (NATUtilities.GuessUserNATPortAlgorithm(ep1, ep2, ep3, out int nextPort, out int skipRandomMaxInterval) == NATPortAlgorithm.Uncatchable)
            {
                connectingPeerInfos.TryRemove(ep1, out _);
                OnConnectionFailed?.Invoke(ep1);
                return;
            }

            // We start from the same ip but with the new port number
            string[] ipParts = ep1.ToIPV4String().Split(':');
            ipParts[1] = nextPort.ToString();
            EndPoint? remoteEP = string.Join(':', ipParts).ToEndPoint();
            if (remoteEP is null)
            {
                connectingPeerInfos.TryRemove(ep1, out _);
                OnConnectionFailed?.Invoke(ep1);
                return;
            }

            Task.Factory.StartNew(() =>
            {
                SendConnectionPossible(remoteEP);
                ThreadUtilities.PauseThread(15000);

                if (!_epsInfo.ContainsKey(remoteEP) && !TryPunchSymmetricNAT(remoteEP, skipRandomMaxInterval))
                    OnConnectionFailed?.Invoke(remoteEP);

                if (
                    _sigServersCoordinatingConnections.TryGetValue(sigServerEP, out ConcurrentDictionary<EndPoint, byte>? outConnectingPeerInfos)
                    && outConnectingPeerInfos is not null
                )
                {
                    // We remove the Signaling Server key here, because we either succeded or not but we can be open to new requests
                    outConnectingPeerInfos.TryRemove(ep1, out _);
                    if (!outConnectingPeerInfos.Any())
                    {
                        _sigServersCoordinatingConnections.TryRemove(sigServerEP, out _);
                        outConnectingPeerInfos.Clear();
                    }
                }
            }, TaskCreationOptions.LongRunning);
        }
        private bool TryPunchSymmetricNAT(EndPoint punchEP, int symmetricNATPortRangeToPunch)
        {
            // First we define the port range we want to check
            int originalPort = ((IPEndPoint)punchEP).Port,
                diff = originalPort - symmetricNATPortRangeToPunch,
                sum = originalPort + symmetricNATPortRangeToPunch,
                minPort = diff > 0 ? diff : 1,
                maxPort = Math.Min(diff > 0 ? sum + 1 : sum + Math.Abs(diff) + 1, Convert.ToInt32(ushort.MaxValue));

            List<EndPoint> eps = new();
            IPAddress ip = ((IPEndPoint)punchEP).Address;


            List<int> portsRange = Enumerable.Range(minPort, maxPort - minPort).ToList();
            portsRange.RemoveAll(x => x == originalPort);
            foreach (int port in portsRange)
            {
                if (_epsInfo.ContainsKey(punchEP) || eps.Any(x => _epsInfo.ContainsKey(x)))
                    return true;

                EndPoint? ep = new IPEndPoint(ip, port).ToIPV4String().ToEndPoint();
                if (ep is null)
                    continue;
                eps.Add(ep);

                SendConnectionPossible(ep);
            }

            bool succeded = false;
            Stopwatch limit = Stopwatch.StartNew();
            while (limit.Elapsed.TotalSeconds < 5)
            {
                if (eps.Any(x => _epsInfo.ContainsKey(x)))
                {
                    succeded = true;
                    break;
                }
                ThreadUtilities.PauseThread(100);
            }
            limit.Stop();
            eps.Clear();
            return succeded;
        }


        private void TryStartBackgroundTasks()
        {
            Task.Factory.StartNew(() =>
            {
                Stopwatch _backgroundTaskTimer = Stopwatch.StartNew();
                while (socket is not null && socket.Status == SocketStatus.Running)
                    try
                    {
                        long now = Stopwatch.GetTimestamp();
                        foreach (KeyValuePair<EndPoint, EPInfo> ep in _epsInfo)
                            // If this endpoint is not properly responding from a lot of time
                            if (ep.Value.NotResponding && ep.Value._rttaBuffer.Any(x => now - x.Value > ep.Value.NotRespondingAutoDisconnectionTime))
                            {
                                // If no collaborative disconnection was initiated we try to start one
                                if (!ep.Value.AmIDisconnecting.HasValue)
                                    DisconnectFrom(ep.Key);
                                // If a collaborative disconnection haas been already started we simply remove the connection
                                else
                                    RemovePeerConnection(ep.Key);
                            }
                            // Else we keep sending RTTAs
                            else if (ep.Value.IsConnected)
                                SendRTTA(ep.Key);

                        // I remove the recently disconnected peers after a certain amount of time they got disconnected
                        foreach (KeyValuePair<EndPoint, long> ep in _recentlyDisconnectedEndpoints)
                            if (now - ep.Value >= TimeSpan.FromSeconds(5).Ticks)
                                _recentlyDisconnectedEndpoints.TryRemove(ep);

                        while (_backgroundTaskTimer.Elapsed.TotalMilliseconds < 1000 && socket is not null && socket.Status == SocketStatus.Running)
                            ThreadUtilities.PauseThread(100);
                        _backgroundTaskTimer.Restart();
                    }
                    catch (Exception ex)
                    {
                        OnException?.Invoke(ex);
                    }
                _backgroundTaskTimer.Stop();
            }, TaskCreationOptions.LongRunning);



            Task.Factory.StartNew(() =>
            {
                Stopwatch _backgroundTaskTimer = Stopwatch.StartNew();
                while (socket is not null && socket.Status == SocketStatus.Running)
                    try
                    {
                        long now = Stopwatch.GetTimestamp();
                        foreach (KeyValuePair<EndPoint, EPInfo> ep in _epsInfo)
                        {
                            if (ep.Value.AmIDisconnecting.HasValue)
                                continue;

                            foreach (KeyValuePair<string, UnackData> unack in ep.Value._unack)
                            {
                                // If too much time has passed since the caching of this packet, we simply drop it as it's not deliverable
                                if (now - unack.Value.Timestamp > ep.Value.UnackDropTime)
                                    _epsInfo[ep.Key]._unack.TryRemove(unack.Key, out _);
                                // But if enough time has passed to make this packet sendable again
                                else if (now - unack.Value.Timestamp > ep.Value.UnackRetryTime && socket is not null)
                                    socket.Send(ep.Key, unack.Value.Packet);
                            }
                        }


                        while (_backgroundTaskTimer.Elapsed.TotalMilliseconds < 1000 && socket is not null && socket.Status == SocketStatus.Running)
                            ThreadUtilities.PauseThread(100);
                        _backgroundTaskTimer.Restart();
                    }
                    catch (Exception ex)
                    {
                        OnException?.Invoke(ex);
                    }
                _backgroundTaskTimer.Stop();
            }, TaskCreationOptions.LongRunning);
        }


        private void BindEvents()
        {
            if (socket is null)
                return;
            socket.OnException += Socket_OnException;
            socket.OnMTUSizeExceed += Socket_OnMTUSizeExceed;
            socket.OnRemoteConnectionReset += Socket_OnRemoteConnectionReset;
            socket.OnReceive += Socket_OnReceive;
            socket.OnRateUpdated += Socket_OnRateUpdated;
        }
        private void UnbindEvents()
        {
            if (socket is null)
                return;
            socket.OnException -= Socket_OnException;
            socket.OnMTUSizeExceed -= Socket_OnMTUSizeExceed;
            socket.OnRemoteConnectionReset -= Socket_OnRemoteConnectionReset;
            socket.OnReceive -= Socket_OnReceive;
            socket.OnRateUpdated -= Socket_OnRateUpdated;
        }
        public void Dispose()
        {
            UnbindEvents();
            if (socket is not null)
                socket.Dispose();
            socket = null;

            foreach (KeyValuePair<EndPoint, EPInfo> ep in _epsInfo)
                ep.Value.Dispose();
            _epsInfo.Clear();
        }
    }
}
