using RUDP.Keys;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RUDP.V2
{
    /// <summary>
    /// Chiavi di una direzione. Una AesGcm per keyset: istanziarla per pacchetto
    /// costava piu' del cifrato stesso. Accesso serializzato dal lock della connessione.
    /// </summary>
    internal sealed class Keyset : IDisposable
    {
        public byte[] Key = Array.Empty<byte>();
        public byte[] Iv = Array.Empty<byte>(); // 4 byte, prefisso del nonce
        public AesGcm? Gcm;
        public int Epoch;

        public void Set(byte[] key, byte[] iv, int epoch)
        {
            Gcm?.Dispose();
            Key = key;
            Iv = iv;
            Epoch = epoch;
            Gcm = new AesGcm(key, 16);
        }

        /// <summary>Rekey deterministico: entrambi i lati ruotano allo stesso packet number.</summary>
        public void Rekey()
        {
            byte[] okm = new byte[36];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, Key, okm, Array.Empty<byte>(), Encoding.ASCII.GetBytes("rudp1 rekey"));
            byte[] key = okm[..32];
            byte[] iv = okm[32..36];
            Set(key, iv, Epoch + 1);
        }

        public void Dispose() => Gcm?.Dispose();
    }

    /// <summary>Finestra anti-replay della RFC 4303 (64 pacchetti) sopra i packet number.</summary>
    internal sealed class AntiReplayWindow
    {
        private ulong _largest;
        private ulong _bitmap;
        private bool _initialized;

        public void Reset()
        {
            _largest = 0;
            _bitmap = 0;
            _initialized = false;
        }

        /// <summary>True se il pacchetto non e' un replay; aggiorna lo stato.</summary>
        public bool Check(ulong pn)
        {
            if (!_initialized)
            {
                _initialized = true;
                _largest = pn;
                _bitmap = 1UL;
                return true;
            }

            if (pn > _largest)
            {
                ulong shift = pn - _largest;
                _bitmap = shift >= 64 ? 1UL : (_bitmap << (int)shift) | 1UL;
                _largest = pn;
                return true;
            }

            ulong delta = _largest - pn;
            if (delta >= 64)
                return false;

            ulong bit = 1UL << (int)delta;
            if ((_bitmap & bit) != 0)
                return false;

            _bitmap |= bit;
            return true;
        }
    }

    internal static class V2Crypto
    {
        public const int KeySize = 32;
        public const int IvSize = 4;

        /// <summary>Chiave effimera secp256k1 per una sessione (forward secrecy).</summary>
        public static (NSec priv, NPub xonly) NewEphemeral()
        {
            for (int i = 0; i < 16; i++)
            {
                try
                {
                    NSec s = NSec.FromHex(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
                    return (s, s.DerivePublicKey());
                }
                catch
                {
                    // scalare non valido, ritenta
                }
            }
            throw new CryptographicException("Impossibile generare una chiave effimera");
        }

        /// <summary>ECDH sulla sola X: simmetrico anche con ricostruzione 0x02, perche' la X di kA*kB*G e' unica.</summary>
        public static byte[] SharedX(NSec mine, NPub peerXOnly) => mine.DeriveSharedKey(peerXOnly).Ec.ToBytes();

        /// <summary>Deriva le due direzioni da salt pubblico: k_c2s / k_s2c indipendenti.</summary>
        public static (Keyset c2s, Keyset s2c) DeriveSessionKeys(byte[] sharedX, byte[] salt)
        {
            byte[] okm = new byte[72];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedX, okm, salt, Encoding.ASCII.GetBytes("rudp1 session keys"));

            Keyset c2s = new();
            c2s.Set(okm[..32], okm[32..36], 0);
            Keyset s2c = new();
            s2c.Set(okm[36..68], okm[68..72], 0);

            CryptographyHelpers.Zero(okm);
            CryptographyHelpers.Zero(sharedX);
            return (c2s, s2c);
        }

        private static void BuildNonce(Span<byte> nonce, ReadOnlySpan<byte> iv4, ulong pn)
        {
            nonce.Clear();
            iv4.CopyTo(nonce);
            BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(4), pn);
        }

        /// <summary>Cifra in dst (>= plain.Length + 16) e ritorna la lunghezza scritta.</summary>
        public static int Seal(Keyset k, ulong pn, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plain, Span<byte> dst)
        {
            Span<byte> nonce = stackalloc byte[12];
            BuildNonce(nonce, k.Iv, pn);

            Span<byte> tag = stackalloc byte[16];
            k.Gcm!.Encrypt(nonce, plain, dst[..plain.Length], tag, aad);
            tag.CopyTo(dst.Slice(plain.Length));
            return plain.Length + 16;
        }

        /// <summary>Decifra in dst (>= cipher.Length - 16). False = tag non valido / pacchetto manomesso.</summary>
        public static bool Open(Keyset k, ulong pn, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> cipher, Span<byte> dst)
        {
            if (cipher.Length < 16)
                return false;

            Span<byte> nonce = stackalloc byte[12];
            BuildNonce(nonce, k.Iv, pn);

            int len = cipher.Length - 16;
            try
            {
                k.Gcm!.Decrypt(nonce, cipher[..len], cipher[len..], dst[..len], aad);
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        /// <summary>Firma Schnorr sull'handshake: ultima operazione asimmetrica della sessione.</summary>
        public static byte[] SignPayload(NSec key, ReadOnlySpan<byte> payload)
        {
            string? hex = key.SignHex(payload.ToArray());
            if (string.IsNullOrEmpty(hex))
                throw new CryptographicException("Firma fallita");
            return Convert.FromHexString(hex);
        }

        public static bool VerifyPayload(NPub key, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature)
        {
            if (signature.Length != 64)
                return false;
            byte[] hash = SHA256.HashData(payload);
            return key.IsHexSignatureValid(Convert.ToHexString(signature).ToLowerInvariant(), hash);
        }
    }

    internal static class CryptographyHelpers
    {
        public static void Zero(byte[]? b)
        {
            if (b is not null)
                CryptographicOperations.ZeroMemory(b);
        }
    }
}
