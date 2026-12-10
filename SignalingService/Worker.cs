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
            _bech32Identity = config["Bech32Identity"] ?? "";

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
