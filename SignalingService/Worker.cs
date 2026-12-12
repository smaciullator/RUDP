using RUDP.Keys;
using RUDP.V2.Signaling;
using System.Net;

namespace SignalingService
{
    /// <summary>
    /// Signaling server v2 come servizio: tunnel degli annunci firmati/cifrati, federazione in
    /// whitelist. Non vede ne' puo' alterare gli endpoint dei peer.
    /// </summary>
    public class Worker : BackgroundService
    {
        private readonly ILogger<Worker> _logger;
        private readonly int _port;
        private readonly string _bech32Identity;
        private readonly List<FederatedServerRef> _federation = new();
        private SignalingServerHost? _host;

        public Worker(IConfiguration config, ILogger<Worker> logger)
        {
            _logger = logger;
            _port = int.TryParse(config["Port"], out int p) ? p : 40001;
            _bech32Identity = ResolveIdentity(config);

            foreach (string entry in config.GetSection("FederationWhitelist").Get<string[]>() ?? Array.Empty<string>())
            {
                int at = entry.IndexOf('@');
                if (at <= 0)
                {
                    _logger.LogWarning("FederationWhitelist: voce non valida '{Entry}' (atteso npub@host:port)", entry);
                    continue;
                }

                string npub = entry[..at].Trim();
                string hostPort = entry[(at + 1)..].Trim();
                int colon = hostPort.LastIndexOf(':');
                if (colon <= 0 || !int.TryParse(hostPort[(colon + 1)..], out int port) || port <= 0 || port > 65535)
                {
                    _logger.LogWarning("FederationWhitelist: endpoint non valido '{Entry}'", entry);
                    continue;
                }

                string host = hostPort[..colon];
                if (!IPAddress.TryParse(host, out IPAddress? ip))
                {
                    _logger.LogWarning("FederationWhitelist: l'IP deve essere numerico, non '{Host}'", host);
                    continue;
                }

                _federation.Add(new FederatedServerRef { EndPoint = new IPEndPoint(ip, port), NPubBech32 = npub });
            }
        }

        /// <summary>
        /// Identita' del server: Bech32Identity (nsec in configurazione) oppure, se assente, un file
        /// persistente (IdentityFile) generato al primo avvio. Serve un'identita' stabile fra i riavvii,
        /// altrimenti cambia l'npub che i peer hanno in whitelist.
        /// </summary>
        private string ResolveIdentity(IConfiguration config)
        {
            string identity = config["Bech32Identity"] ?? "";
            string file = config["IdentityFile"] ?? "";
            if (!string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(file))
                return identity;

            try
            {
                if (File.Exists(file))
                {
                    string stored = File.ReadAllText(file).Trim();
                    if (stored.StartsWith("nsec1", StringComparison.Ordinal) && stored.Length > 24)
                        return stored;

                    _logger.LogWarning("IdentityFile {File}: contenuto non valido, genero una nuova identita'", file);
                }

                string generated = KeyPair.GenerateNew().NSec.Bech32;
                string fullPath = Path.GetFullPath(file);
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllText(fullPath, generated + Environment.NewLine);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                _logger.LogWarning("IdentityFile {File}: nuova identita' generata e salvata (l'npub cambia)", file);
                return generated;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "IdentityFile {File}: illeggibile, uso un'identita' effimera", file);
                return "";
            }
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _host = new SignalingServerHost(_port, _bech32Identity, _federation);
            _host.Log += m => _logger.LogInformation("{Message}", m);
            _host.Start();

            _logger.LogInformation("RUDP v2 signaling: porta {Port}, npub {NPub}, federazione in whitelist {Count}",
                _port, _host.NPubBech32, _federation.Count);
            foreach (FederatedServerRef f in _federation)
                _logger.LogInformation("  federato ammesso: {EndPoint}", f.EndPoint);

            return Task.Delay(Timeout.Infinite, stoppingToken);
        }

        public override Task StopAsync(CancellationToken cancellationToken)
        {
            _host?.Dispose();
            _host = null;
            return base.StopAsync(cancellationToken);
        }
    }
}
