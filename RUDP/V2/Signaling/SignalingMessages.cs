using System.Buffers.Binary;
using System.Text;

namespace RUDP.V2.Signaling
{
    internal enum SigMsg : byte
    {
        Probe = 1,
        ProbeAck = 2,
        Announce = 3,
        AnnounceAck = 4,
        Fetch = 5,
        Deliver = 6,
        Fwd = 7
    }

    /// <summary>
    /// Protocollo di signaling come messaggi lunghezza-prefissata su uno stream affidabile v2.
    /// Nessuna modifica al trasporto: sono byte applicativi.
    /// </summary>
    internal static class SigCodec
    {
        public const int HeaderLen = 5; // u8 tipo + u32 lunghezza

        public static byte[] Frame(SigMsg type, ReadOnlySpan<byte> payload)
        {
            byte[] buf = new byte[HeaderLen + payload.Length];
            buf[0] = (byte)type;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1), (uint)payload.Length);
            payload.CopyTo(buf.AsSpan(HeaderLen));
            return buf;
        }

        public static byte[] Probe(ulong nonce) => Frame(SigMsg.Probe, BitConverter.GetBytes(nonce));

        public static byte[] ProbeAck(ulong nonce, string endpoint, ushort ttlSeconds)
        {
            byte[] ep = Encoding.ASCII.GetBytes(endpoint);
            byte[] p = new byte[8 + 2 + 2 + ep.Length];
            BitConverter.GetBytes(nonce).CopyTo(p, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(8), ttlSeconds);
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(10), (ushort)ep.Length);
            ep.CopyTo(p, 12);
            return Frame(SigMsg.ProbeAck, p);
        }

        public static byte[] Announce(byte[] envelope) => Frame(SigMsg.Announce, envelope);

        public static byte[] AnnounceAck(byte[] envelopeId, bool ok, byte reason)
        {
            byte[] p = new byte[34];
            envelopeId.CopyTo(p, 0);
            p[32] = ok ? (byte)1 : (byte)0;
            p[33] = ok ? (byte)0 : reason;
            return Frame(SigMsg.AnnounceAck, p);
        }

        public static byte[] Fetch(IReadOnlyList<string> authors)
        {
            using MemoryStream ms = new();
            ms.WriteByte((byte)Math.Min(authors.Count, 8));
            foreach (string a in authors.Take(8))
            {
                byte[] b = Convert.FromHexString(a.Length == 64 ? a : "00".PadLeft(64, '0'));
                ms.Write(b);
            }
            return Frame(SigMsg.Fetch, ms.ToArray());
        }

        public static byte[] Deliver(byte[] envelope) => Frame(SigMsg.Deliver, envelope);

        public static byte[] Fwd(byte[] envelope) => Frame(SigMsg.Fwd, envelope);
    }

    /// <summary>Riassembla i messaggi da chunk arbitrari dello stream.</summary>
    internal sealed class SigFramer
    {
        private byte[] _buf = new byte[8192];
        private int _len;

        public void Append(ReadOnlySpan<byte> data)
        {
            if (_len + data.Length > _buf.Length)
                Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + data.Length));
            data.CopyTo(_buf.AsSpan(_len));
            _len += data.Length;
        }

        public bool TryRead(out SigMsg type, out byte[] payload)
        {
            type = 0;
            payload = Array.Empty<byte>();
            if (_len < SigCodec.HeaderLen)
                return false;

            type = (SigMsg)_buf[0];
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(1));
            if (len < 0 || len > 1 << 20)
            {
                _len = 0; // stream desincronizzato: si riparte
                return false;
            }
            if (_len < SigCodec.HeaderLen + len)
                return false;

            payload = _buf.AsSpan(SigCodec.HeaderLen, len).ToArray();
            int consumed = SigCodec.HeaderLen + len;
            Buffer.BlockCopy(_buf, consumed, _buf, 0, _len - consumed);
            _len -= consumed;
            return true;
        }
    }
}
