using System.Buffers.Binary;

namespace RUDP.V2
{
    /// <summary>
    /// Formato sul filo del protocollo v2.
    /// Header in chiaro, minimo e fisso (16 B); i frame stanno DENTRO il ciphertext AEAD.
    /// </summary>
    internal static class Wire
    {
        // "RP"
        public const ushort Magic = 0x5052;
        public const byte Version = 1;
        public const int HeaderSize = 16;
        public const int TagSize = 16;
        public const int DefaultMtu = 1400;
        public const int MaxMtu = 9000;
        public const int Overhead = HeaderSize + TagSize;

        public const byte TypeHandshake = 0;
        public const byte TypeData = 1;
        public const byte TypeVersionNegotiation = 2;
        public const byte TypePunch = 3;

        public const byte FlagKeyPhase = 0x01;

        public const byte HsHello = 1;
        public const byte HsAccept = 2;

        public static void WriteHeader(Span<byte> dst, byte type, byte flags, ulong connId, uint pn)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst, Magic);
            dst[2] = Version;
            dst[3] = (byte)((type & 0x0F) | ((flags & 0x0F) << 4));
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(4), connId);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(12), pn);
        }

        public static bool TryReadHeader(ReadOnlySpan<byte> src, out byte type, out byte flags, out ulong connId, out uint pn, out byte version)
        {
            type = 0;
            flags = 0;
            connId = 0;
            pn = 0;
            version = 0;
            if (src.Length < HeaderSize)
                return false;
            if (BinaryPrimitives.ReadUInt16LittleEndian(src) != Magic)
                return false;

            version = src[2];
            type = (byte)(src[3] & 0x0F);
            flags = (byte)(src[3] >> 4);
            connId = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(4));
            pn = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(12));
            return true;
        }
    }

    /// <summary>Varint compatto QUIC-like: 1, 2, 4 o 8 byte.</summary>
    internal static class VarInt
    {
        public static int Size(ulong v)
        {
            if (v < 1UL << 6) return 1;
            if (v < 1UL << 14) return 2;
            if (v < 1UL << 30) return 4;
            return 8;
        }

        public static int Write(Span<byte> dst, ulong v)
        {
            if (v < 1UL << 6)
            {
                dst[0] = (byte)v;
                return 1;
            }
            if (v < 1UL << 14)
            {
                BinaryPrimitives.WriteUInt16BigEndian(dst, (ushort)(v | (1UL << 14)));
                return 2;
            }
            if (v < 1UL << 30)
            {
                BinaryPrimitives.WriteUInt32BigEndian(dst, (uint)(v | (2UL << 30)));
                return 4;
            }
            BinaryPrimitives.WriteUInt64BigEndian(dst, v | (3UL << 62));
            return 8;
        }

        public static bool TryRead(ReadOnlySpan<byte> src, out ulong value, out int read)
        {
            value = 0;
            read = 0;
            if (src.Length < 1)
                return false;

            int len = 1 << (src[0] >> 6);
            if (src.Length < len)
                return false;

            ulong raw = len switch
            {
                1 => src[0],
                2 => BinaryPrimitives.ReadUInt16BigEndian(src),
                4 => BinaryPrimitives.ReadUInt32BigEndian(src),
                _ => BinaryPrimitives.ReadUInt64BigEndian(src)
            };
            value = len == 8 ? raw & ((1UL << 62) - 1) : raw & ((1UL << (len * 8 - 2)) - 1);
            read = len;
            return true;
        }
    }

    internal enum FrameType : byte
    {
        Pad = 0,
        StreamData = 1,
        StreamFin = 2,
        StreamReset = 3,
        Ack = 4,
        MaxStreamData = 5,
        Ping = 6,
        PingAck = 7,
        HandshakeDone = 8,
        FileOffer = 9,
        FileAccept = 10,
        Close = 11
    }

    internal sealed class FrameWriter
    {
        private byte[] _buf;
        private int _pos;

        public FrameWriter(int capacity = 2048) => _buf = new byte[capacity];

        public int Length => _pos;
        public ReadOnlySpan<byte> Span => _buf.AsSpan(0, _pos);

        public void Clear() => _pos = 0;

        public byte[] ToArray() => _buf.AsSpan(0, _pos).ToArray();

        private void Ensure(int n)
        {
            if (_pos + n <= _buf.Length)
                return;
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _pos + n));
        }

        public void Byte(byte b)
        {
            Ensure(1);
            _buf[_pos++] = b;
        }

        public void Var(ulong v)
        {
            Ensure(8);
            _pos += VarInt.Write(_buf.AsSpan(_pos), v);
        }

        public void Bytes(ReadOnlySpan<byte> b)
        {
            Ensure(b.Length);
            b.CopyTo(_buf.AsSpan(_pos));
            _pos += b.Length;
        }
    }

    internal ref struct FrameCursor
    {
        private readonly ReadOnlySpan<byte> _span;
        private int _pos;

        public FrameCursor(ReadOnlySpan<byte> span)
        {
            _span = span;
            _pos = 0;
        }

        public bool End => _pos >= _span.Length;

        public bool TryByte(out byte b)
        {
            b = 0;
            if (_pos >= _span.Length)
                return false;
            b = _span[_pos++];
            return true;
        }

        public bool TryVar(out ulong v)
        {
            v = 0;
            if (!VarInt.TryRead(_span.Slice(_pos), out v, out int read))
                return false;
            _pos += read;
            return true;
        }

        public bool TrySlice(int len, out ReadOnlySpan<byte> slice)
        {
            slice = default;
            if (len < 0 || _pos + len > _span.Length)
                return false;
            slice = _span.Slice(_pos, len);
            _pos += len;
            return true;
        }

        public bool TryRest(out ReadOnlySpan<byte> rest)
        {
            rest = _pos >= _span.Length ? ReadOnlySpan<byte>.Empty : _span.Slice(_pos);
            _pos = _span.Length;
            return true;
        }
    }
}
