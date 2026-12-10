using RUDP.Keys;
using System.Net;

namespace RUDP.V2.Signaling
{
    /// <summary>
    /// Parser del formato di configurazione dei signaling server: <c>npub@ip:porta</c>.
    /// Condiviso fra app e test: la v2 ha bisogno anche dell'identita' del server, non solo
    /// dell'endpoint (l'handshake verifica l'npub atteso).
    /// </summary>
    public static class ServerRefParser
    {
        public const string Format = "npub@ip:porta";

        /// <summary>
        /// True se la stringa e' un riferimento valido. Stringa vuota = voce non configurata
        /// (ritorna false con <paramref name="error"/> null).
        /// </summary>
        public static bool TryParse(string? text, out SignalingServerRef? serverRef, out string? error)
        {
            serverRef = null;
            error = null;

            if (string.IsNullOrWhiteSpace(text))
                return false;

            string s = text.Trim();
            int at = s.IndexOf('@');
            if (at <= 0)
            {
                error = $"manca l'identita': atteso {Format}";
                return false;
            }

            string npubText = s[..at].Trim();
            string hostPort = s[(at + 1)..].Trim();

            NPub npub;
            try
            {
                npub = NPub.FromBech32(npubText);
            }
            catch
            {
                error = "npub non valido (deve iniziare con 'npub1')";
                return false;
            }

            int colon = hostPort.LastIndexOf(':');
            if (colon <= 0 || colon == hostPort.Length - 1)
            {
                error = $"manca la porta: atteso {Format}";
                return false;
            }

            string host = hostPort[..colon].Trim();
            string portText = hostPort[(colon + 1)..].Trim();

            if (!IPAddress.TryParse(host, out IPAddress? ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                error = "indirizzo IP non valido (serve un IPv4 numerico)";
                return false;
            }

            if (!int.TryParse(portText, out int port) || port <= 0 || port > 65535)
            {
                error = "porta non valida (1..65535)";
                return false;
            }

            serverRef = new SignalingServerRef { NPubBech32 = npub.Bech32, EndPoint = new IPEndPoint(ip, port) };
            return true;
        }

        /// <summary>Formato canonico: npub@ip:porta (usato per normalizzare i campi di input).</summary>
        public static string Format0(SignalingServerRef sref) =>
            $"{sref.NPubBech32}@{sref.EndPoint}";
    }
}
