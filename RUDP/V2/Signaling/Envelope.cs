using RUDP.Keys;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RUDP.V2.Signaling
{
    public sealed class EndpointCandidate
    {
        public string Endpoint = "";
        public int Mtu = 1400;
        /// <summary>True se e' un indirizzo locale/privato (candidato per la LAN).</summary>
        public bool Local;
        public override string ToString() => $"{Endpoint} (mtu {Mtu}{(Local ? ", local" : "")})";
    }

    public sealed class PeerAnnouncement
    {
        public string FromNPub = "";
        /// <summary>null = annuncio pubblico.</summary>
        public string? ToNPub;
        public bool Revoked;
        public ulong Counter;
        public long CreatedAtMs;
        public List<EndpointCandidate> Endpoints = new();
    }

    public readonly struct EnvelopeHeader
    {
        public readonly byte Kind;
        public readonly byte[] From;
        public readonly byte[] To;
        public readonly ulong CreatedAtMs;
        public readonly int PayloadLength;
        public readonly int Size;

        public EnvelopeHeader(byte kind, byte[] from, byte[] to, ulong createdAtMs, int payloadLength, int size)
        {
            Kind = kind;
            From = from;
            To = to;
            CreatedAtMs = createdAtMs;
            PayloadLength = payloadLength;
            Size = size;
        }

        public bool IsPublic => To.All(b => b == 0);
        public string FromHex => Convert.ToHexString(From).ToLowerInvariant();
        public string ToHex => Convert.ToHexString(To).ToLowerInvariant();
    }

    /// <summary>
    /// Envelope di signaling: firma Schnorr dell'autore su tutto (header + ciphertext) e, se il
    /// destinatario e' specificato, payload AEAD con chiave ECDH della coppia.
    /// Il server puo' verificare la firma ma non leggere gli endpoint.
    /// </summary>
    public static class Envelope
    {
        public const byte Version = 2;
        public const byte KindAnnounce = 0;
        public const byte KindRevoke = 1;
        public const int NonceSize = 12;
        public const int SigSize = 64;
        public const int HeaderSize = 1 + 1 + 2 + 32 + 32 + 12 + 8 + 2; // 90
        public const int MaxSize = 4096;

        private const string KdfLabel = "rudp/v2/signaling/announce";
        private const int PayloadFixed = 1 + 32 + 32 + 1 + 8 + 8 + 1; // 83

        // ------------------------------------------------------------ creazione

        public static byte[] Create(NSec from, NPub? to, byte kind, ulong counter,
            IReadOnlyList<EndpointCandidate> endpoints, long createdAtMs, out byte[] id)
        {
            byte[] fromBytes = from.DerivePublicKey().Ec.ToBytes();
            byte[] toBytes = to?.Ec.ToBytes() ?? new byte[32];

            byte[] payload = BuildPayload(fromBytes, toBytes, kind, counter, createdAtMs, endpoints);
            bool encrypted = to is not null;
            int ctLen = payload.Length + (encrypted ? 16 : 0);
            if (HeaderSize + ctLen + SigSize > MaxSize)
                throw new InvalidOperationException("Envelope troppo grande");

            byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
            byte[] env = new byte[HeaderSize + ctLen + SigSize];

            int o = 0;
            env[o++] = Version;
            env[o++] = kind;
            BinaryPrimitives.WriteUInt16LittleEndian(env.AsSpan(o), 0);
            o += 2;
            fromBytes.CopyTo(env, o);
            o += 32;
            toBytes.CopyTo(env, o);
            o += 32;
            nonce.CopyTo(env, o);
            o += 12;
            BinaryPrimitives.WriteUInt64LittleEndian(env.AsSpan(o), (ulong)createdAtMs);
            o += 8;
            BinaryPrimitives.WriteUInt16LittleEndian(env.AsSpan(o), (ushort)ctLen);
            o += 2;

            if (!encrypted)
            {
                payload.CopyTo(env, HeaderSize);
            }
            else
            {
                byte[] key = DeriveKey(from, to!, fromBytes, toBytes);
                using AesGcm gcm = new(key, 16);
                Span<byte> tag = stackalloc byte[16];
                gcm.Encrypt(nonce, payload, env.AsSpan(HeaderSize, payload.Length), tag, env.AsSpan(0, HeaderSize));
                tag.CopyTo(env.AsSpan(HeaderSize + payload.Length));
                CryptographyHelpers.Zero(key);
            }

            byte[] sig = V2Crypto.SignPayload(from, env.AsSpan(0, HeaderSize + ctLen));
            sig.CopyTo(env, HeaderSize + ctLen);
            id = SHA256.HashData(env.AsSpan(0, HeaderSize + ctLen));
            return env;
        }

        private static byte[] BuildPayload(byte[] from, byte[] to, byte kind, ulong counter,
            long createdAtMs, IReadOnlyList<EndpointCandidate> eps)
        {
            using MemoryStream ms = new(256);
            ms.WriteByte(1);              // versione payload
            ms.Write(from);
            ms.Write(to);
            ms.WriteByte(kind);
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, counter);
            ms.Write(tmp);
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, (ulong)createdAtMs);
            ms.Write(tmp);

            int count = Math.Min(eps.Count, 8);
            ms.WriteByte((byte)count);
            for (int i = 0; i < count; i++)
            {
                byte[] ep = Encoding.ASCII.GetBytes(eps[i].Endpoint);
                ms.WriteByte((byte)(eps[i].Local ? 1 : 0));
                Span<byte> hdr = stackalloc byte[4];
                BinaryPrimitives.WriteUInt16LittleEndian(hdr, (ushort)Math.Clamp(eps[i].Mtu, 0, 65535));
                BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..], (ushort)ep.Length);
                ms.Write(hdr);
                ms.Write(ep);
            }
            return ms.ToArray();
        }

        // ------------------------------------------------------------ lettura / verifica

        public static bool TryReadHeader(byte[] env, out EnvelopeHeader header, out byte[] nonce)
        {
            header = default;
            nonce = Array.Empty<byte>();
            if (env.Length < HeaderSize + SigSize || env.Length > MaxSize)
                return false;
            if (env[0] != Version)
                return false;

            int ctLen = BinaryPrimitives.ReadUInt16LittleEndian(env.AsSpan(88));
            if (ctLen <= 0 || HeaderSize + ctLen + SigSize != env.Length)
                return false;

            byte kind = env[1];
            byte[] from = env.AsSpan(4, 32).ToArray();
            byte[] to = env.AsSpan(36, 32).ToArray();
            ulong ts = BinaryPrimitives.ReadUInt64LittleEndian(env.AsSpan(80));
            nonce = env.AsSpan(68, NonceSize).ToArray();
            header = new EnvelopeHeader(kind, from, to, ts, ctLen, env.Length);
            return true;
        }

        /// <summary>Solo autenticita': usata dal server, che non deve (e non puo') leggere il payload.</summary>
        public static bool VerifyAuthor(byte[] env, out EnvelopeHeader header)
        {
            if (!TryReadHeader(env, out header, out _))
                return false;

            NPub author;
            try { author = NPub.FromHex(header.FromHex); }
            catch { return false; }

            int sigOffset = HeaderSize + header.PayloadLength;
            return V2Crypto.VerifyPayload(author, env.AsSpan(0, sigOffset), env.AsSpan(sigOffset, SigSize));
        }

        /// <summary>Verifica firma, autentica il destinatario e decifra.</summary>
        public static bool TryOpen(byte[] env, NSec me, out PeerAnnouncement announcement)
        {
            announcement = new PeerAnnouncement();
            if (!VerifyAuthor(env, out EnvelopeHeader header))
                return false;

            byte[] myPub = me.DerivePublicKey().Ec.ToBytes();
            if (!header.IsPublic && !header.To.AsSpan().SequenceEqual(myPub))
                return false; // non e' per me

            byte[] plain;
            if (header.IsPublic)
            {
                if (header.PayloadLength < PayloadFixed)
                    return false;
                plain = env.AsSpan(HeaderSize, header.PayloadLength).ToArray();
            }
            else
            {
                if (header.PayloadLength <= 16)
                    return false;

                NPub peer;
                try { peer = NPub.FromHex(header.FromHex); }
                catch { return false; }

                byte[] key = DeriveKey(me, peer, header.From, header.To);
                plain = new byte[header.PayloadLength - 16];
                using AesGcm gcm = new(key, 16);
                try
                {
                    gcm.Decrypt(env.AsSpan(68, NonceSize), env.AsSpan(HeaderSize, plain.Length),
                        env.AsSpan(HeaderSize + plain.Length, 16), plain, env.AsSpan(0, HeaderSize));
                }
                catch (CryptographicException)
                {
                    return false;
                }
                finally
                {
                    CryptographyHelpers.Zero(key);
                }
            }

            if (!TryParsePayload(plain, out announcement, out byte[] payloadFrom, out byte[] payloadTo))
                return false;

            // Binding: anti-riflessione e anti-sostituzione dell'header.
            if (!payloadFrom.AsSpan().SequenceEqual(header.From))
                return false;
            if (header.IsPublic)
            {
                if (payloadTo.Any(b => b != 0))
                    return false;
            }
            else if (!payloadTo.AsSpan().SequenceEqual(header.To))
            {
                return false;
            }

            return true;
        }

        private static bool TryParsePayload(byte[] p, out PeerAnnouncement a, out byte[] from, out byte[] to)
        {
            a = new PeerAnnouncement();
            from = Array.Empty<byte>();
            to = Array.Empty<byte>();
            if (p.Length < PayloadFixed)
                return false;
            if (p[0] != 1)
                return false;

            int o = 1;
            from = p.AsSpan(o, 32).ToArray();
            o += 32;
            to = p.AsSpan(o, 32).ToArray();
            o += 32;
            a.Revoked = p[o++] == KindRevoke;
            a.Counter = BinaryPrimitives.ReadUInt64LittleEndian(p.AsSpan(o));
            o += 8;
            a.CreatedAtMs = (long)BinaryPrimitives.ReadUInt64LittleEndian(p.AsSpan(o));
            o += 8;
            int count = p[o++];
            if (o + count * 5 > p.Length)
                return false;

            for (int i = 0; i < count; i++)
            {
                byte flags = p[o++];
                int mtu = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(o));
                int len = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(o + 2));
                o += 4;
                if (len == 0 || o + len > p.Length)
                    return false;
                a.Endpoints.Add(new EndpointCandidate
                {
                    Endpoint = Encoding.ASCII.GetString(p, o, len),
                    Mtu = mtu,
                    Local = (flags & 1) != 0
                });
                o += len;
            }

            a.FromNPub = Convert.ToHexString(from).ToLowerInvariant();
            a.ToNPub = to.All(b => b == 0) ? null : Convert.ToHexString(to).ToLowerInvariant();
            return true;
        }

        // ------------------------------------------------------------ chiavi

        private static byte[] DeriveKey(NSec mine, NPub peer, byte[] fromBytes, byte[] toBytes)
        {
            byte[] ikm = mine.DeriveSharedKey(peer).Ec.ToBytes();

            // Il salt deve essere identico nei due sensi: ordino le due chiavi pubbliche.
            byte[] a = fromBytes, b = toBytes;
            if (Compare(a, b) > 0)
                (a, b) = (b, a);

            byte[] salt = new byte[64];
            a.CopyTo(salt, 0);
            b.CopyTo(salt, 32);

            byte[] okm = new byte[32];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, okm, salt, Encoding.ASCII.GetBytes(KdfLabel));
            CryptographyHelpers.Zero(ikm);
            return okm;
        }

        private static int Compare(byte[] x, byte[] y)
        {
            for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
                if (x[i] != y[i])
                    return x[i] < y[i] ? -1 : 1;
            return 0;
        }
    }
}
