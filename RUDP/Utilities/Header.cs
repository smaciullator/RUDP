using RUDP.Enums;
using RUDP.Extensions;
using System.Text;

namespace RUDP.Utilities
{
    public class Header
    {
        public const int _sigSize = 128;
        public const int _sessionIdSize = 4;
        public const int _packetIdentifierSize = 4;
        public const int _chunkNumberSize = 4;
        public static int _minSize => 1/*Type*/ + _sessionIdSize + _sigSize;
        public static int _minFileContentSize => _minSize + _packetIdentifierSize + _chunkNumberSize;


        public PacketType? Type { get; set; } = null;
        public string? Signature { get; set; } = null;
        public byte[]? SessionId { get; set; } = null;
        public uint? PacketIdentifier { get; set; } = null;
        public uint? ChunkNumber { get; set; } = null;
        public int Length => (Type.HasValue ? 1 : 0)
            + _sigSize
            + (SessionId is not null ? _sessionIdSize : 0)
            + (PacketIdentifier.HasValue ? _packetIdentifierSize : 0)
            + (ChunkNumber.HasValue ? _chunkNumberSize : 0);


        public static Header RTTA(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.RTTA,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header RTTB(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.RTTB,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header ACKNOWLEDGEMENT(string? sig, byte[] sessionId, uint uniqueIdentifier, uint? chunkNumber)
        {
            return new()
            {
                Type = PacketType.ACKNOWLEDGEMENT,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier,
                ChunkNumber = chunkNumber
            };
        }


        public static Header SESSION_ID_UPDATE(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.SESSION_ID_UPDATE,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header MTU_DISCOVERY(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.MTU_DISCOVERY,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header MTU_FOUND(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.MTU_FOUND,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header DISCONNECTION(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.DISCONNECTION,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }


        public static Header P2P_COORDINATION_REQUEST(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.P2P_COORDINATION_REQUEST,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header UNKNOWN_IDENTITY(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.UNKNOWN_IDENTITY,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header P2P_CONNECTION_COORDINATION(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.P2P_CONNECTION_COORDINATION,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header CONNECTION_POSSIBLE(string? sig)
        {
            return new()
            {
                Type = PacketType.CONNECTION_POSSIBLE,
                Signature = sig
            };
        }


        public static Header SIGNALING_PROPAGATION(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.SIGNALING_PROPAGATION,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }


        public static Header CHUNKS_PRESENTATION(string? sig, byte[] sessionId, uint uniqueIdentifier, uint chunkNumber)
        {
            return new()
            {
                Type = PacketType.CHUNKS_PRESENTATION,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier,
                ChunkNumber = chunkNumber
            };
        }
        public static Header DATA(string? sig, byte[] sessionId, uint uniqueIdentifier, uint chunkNumber)
        {
            return new()
            {
                Type = PacketType.DATA,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier,
                ChunkNumber = chunkNumber
            };
        }
        public static Header STREAM(string? sig, byte[] sessionId)
        {
            return new()
            {
                Type = PacketType.STREAM,
                Signature = sig,
                SessionId = sessionId,
            };
        }
        public static Header FILE_PRESENTATION(string? sig, byte[] sessionId, uint uniqueIdentifier, uint chunkNumber)
        {
            return new()
            {
                Type = PacketType.FILE_PRESENTATION,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier,
                ChunkNumber = chunkNumber
            };
        }
        public static Header FILE_PRESENTATION_CONFIRM(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.FILE_PRESENTATION_CONFIRM,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }
        public static Header FILE_CONTENT(string? sig, byte[] sessionId, uint uniqueIdentifier, uint chunkNumber)
        {
            return new()
            {
                Type = PacketType.FILE_CONTENT,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier,
                ChunkNumber = chunkNumber
            };
        }
        public static Header FILE_CONTENT_CONFIRM(string? sig, byte[] sessionId, uint uniqueIdentifier)
        {
            return new()
            {
                Type = PacketType.FILE_CONTENT_CONFIRM,
                Signature = sig,
                SessionId = sessionId,
                PacketIdentifier = uniqueIdentifier
            };
        }


        public byte[] Serialize()
        {
            if (Type is null)
                throw new ApplicationException("Type missing from header");

            byte[] sg = !string.IsNullOrEmpty(Signature) ? Signature.UTF8AsByteArray() : new byte[0];
            byte[] id = SessionId is not null ? SessionId : new byte[0];
            byte[] pi = PacketIdentifier.HasValue ? BitConverter.GetBytes(PacketIdentifier.Value) : new byte[0];
            byte[] cn = ChunkNumber.HasValue ? BitConverter.GetBytes(ChunkNumber.Value) : new byte[0];

            byte[] header = new byte[1 + sg.Length + id.Length + pi.Length + cn.Length];
            header[0] = (byte)Type;
            Array.Copy(sg, 0, header, 1, sg.Length);
            Array.Copy(id, 0, header, 1 + sg.Length, id.Length);
            Array.Copy(pi, 0, header, 1 + sg.Length + id.Length, pi.Length);
            Array.Copy(cn, 0, header, 1 + sg.Length + id.Length + pi.Length, cn.Length);

            sg = new byte[0];
            id = new byte[0];
            pi = new byte[0];
            cn = new byte[0];

            return header;
        }
        /// <summary>
        /// Takes the packet as parameter and return a deserialized instance of the header section
        /// </summary>
        /// <param name="packet"></param>
        /// <returns></returns>
        public static Header Deserialize(byte[] packet)
        {
            Span<byte> span = new Span<byte>(packet);

            Header header = new Header();
            header.Type = (PacketType)span[0];
            switch (header.Type)
            {
                case PacketType.CONNECTION_POSSIBLE:
                    header.Signature = Encoding.UTF8.GetString(span.Slice(1, _sigSize));
                    break;
                case PacketType.STREAM:
                    header.Signature = Encoding.UTF8.GetString(span.Slice(1, _sigSize));
                    header.SessionId = span.Slice(1 + _sigSize, _sessionIdSize).ToArray();
                    break;
                case PacketType.SESSION_ID_UPDATE:
                case PacketType.MTU_DISCOVERY:
                case PacketType.MTU_FOUND:
                case PacketType.P2P_CONNECTION_COORDINATION:
                case PacketType.P2P_COORDINATION_REQUEST:
                case PacketType.UNKNOWN_IDENTITY:
                case PacketType.SIGNALING_PROPAGATION:
                case PacketType.DISCONNECTION:
                case PacketType.RTTA:
                case PacketType.RTTB:
                case PacketType.FILE_PRESENTATION_CONFIRM:
                case PacketType.FILE_CONTENT_CONFIRM:
                    header.Signature = Encoding.UTF8.GetString(span.Slice(1, _sigSize));
                    header.SessionId = span.Slice(1 + _sigSize, _sessionIdSize).ToArray();
                    header.PacketIdentifier = BitConverter.ToUInt16(span.Slice(1 + _sigSize + _sessionIdSize, _packetIdentifierSize));
                    break;
                case PacketType.ACKNOWLEDGEMENT:
                    header.Signature = Encoding.UTF8.GetString(span.Slice(1, _sigSize));
                    header.SessionId = span.Slice(1 + _sigSize, _sessionIdSize).ToArray();
                    header.PacketIdentifier = BitConverter.ToUInt16(span.Slice(1 + _sigSize + _sessionIdSize, _packetIdentifierSize));
                    if (span.Length > 1 + _sigSize + _sessionIdSize + _packetIdentifierSize)
                        header.ChunkNumber = BitConverter.ToUInt32(span.Slice(1 + _sigSize + _sessionIdSize + _packetIdentifierSize, _chunkNumberSize));
                    break;
                case PacketType.CHUNKS_PRESENTATION:
                case PacketType.DATA:
                case PacketType.FILE_PRESENTATION:
                case PacketType.FILE_CONTENT:
                    header.Signature = Encoding.UTF8.GetString(span.Slice(1, _sigSize));
                    header.SessionId = span.Slice(1 + _sigSize, _sessionIdSize).ToArray();
                    header.PacketIdentifier = BitConverter.ToUInt16(span.Slice(1 + _sigSize + _sessionIdSize, _packetIdentifierSize));
                    header.ChunkNumber = BitConverter.ToUInt32(span.Slice(1 + _sigSize + _sessionIdSize + _packetIdentifierSize, _chunkNumberSize));
                    break;
                default:
                    break;
            }
            return header;
        }
    }
}
