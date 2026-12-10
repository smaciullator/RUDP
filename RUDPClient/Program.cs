using RUDP.V2;
using RUDP.Keys;
using RUDP.V2.Signaling;
using System.Net;
using System.Text;

// ---------------------------------------------------------------------------------------------
// RUDP v2 - client console
//
//   RUDPClient --run-server <porta> [--nsec <nsec>]
//   RUDPClient --nsec <nsec> --server <npub@ip:porta> [--peer <npub>] [--grant <npub>]
//              [--port <porta-locale>] [--send "testo"] [--file <path>]
// ---------------------------------------------------------------------------------------------

string? nsec = null, peer = null, grant = null, sendText = null, filePath = null;
int localPort = 0, runServerPort = 0;
List<SignalingServerRef> servers = new();

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--nsec": nsec = args[++i]; break;
        case "--server": servers.Add(ParseServerRef(args[++i])); break;
        case "--peer": peer = args[++i]; break;
        case "--grant": grant = args[++i]; break;
        case "--send": sendText = args[++i]; break;
        case "--file": filePath = args[++i]; break;
        case "--port": localPort = int.Parse(args[++i]); break;
        case "--run-server": runServerPort = int.Parse(args[++i]); break;
        default:
            Console.WriteLine($"argomento sconosciuto: {args[i]}");
            return 2;
    }
}

if (nsec is null)
    nsec = KeyPair.GenerateNew().NSec.Bech32;

// ---------------------------------------------------------------- modalita' signaling server
if (runServerPort > 0)
{
    var host = new SignalingServerHost(runServerPort, nsec);
    host.Log += m => Console.WriteLine($"[server] {m}");
    host.Start();
    Console.WriteLine($"signaling v2 in ascolto su {runServerPort}, npub {host.NPubBech32}");
    await Task.Delay(Timeout.Infinite);
    return 0;
}

if (servers.Count == 0)
{
    Console.WriteLine("serve almeno un --server <npub@ip:porta>");
    return 2;
}

// ---------------------------------------------------------------- peer
var session = new RudpPeerSession(nsec, localPort, servers, maxMtu: 9000);
session.Log += m => Console.WriteLine($"[log] {m}");
session.PeerConnected += c => Console.WriteLine($"[peer] connesso: {c.RemoteNPubBech32} da {c.RemoteEndPoint} mtu={c.PathMtu}");
session.DataReceived += (c, sid, data) =>
{
    string preview = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 200)).Replace('\n', ' ');
    Console.WriteLine($"[data] da {c.RemoteNPubBech32[..12]}.. stream {sid}: {data.Length} byte | {preview}");
};
session.FileReceived += (c, e) =>
    Console.WriteLine($"[file] {e.Path} ({e.Size} byte, hash ok={e.HashVerified})");

Console.WriteLine($"npub locale: {session.NPubBech32}");
await session.StartAsync();
Console.WriteLine($"endpoint locale: {session.Endpoint.LocalEndPoint}");

// contatore di velocita' aggregato su tutte le connessioni
_ = Task.Run(async () =>
{
    RateCounter up = new(), down = new();
    while (true)
    {
        await Task.Delay(1000);
        ulong sent = 0, recv = 0;
        int peers = 0;
        foreach (RudpConnection c in session.Connector.Connections)
        {
            sent += c.BytesSent;
            recv += c.BytesReceived;
            peers++;
        }
        if (peers == 0)
            continue;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double u = up.Sample(sent, 0, now);
        double d = down.Sample(recv, 0, now);
        Console.WriteLine($"[rate] up {RateCounter.Format(u),-10} down {RateCounter.Format(d),-10} | tot up {sent / 1024.0 / 1024.0:F1} MB down {recv / 1024.0:F1} KB | peer {peers}");
    }
});


if (grant is not null)
{
    session.Grant(grant);
    Console.WriteLine($"[grant] connessione concessa a {grant}");
}

if (peer is not null)
{
    try
    {
        RudpConnection conn = await session.ConnectAsync(peer, 20000);
        Console.WriteLine($"[peer] connesso a {peer} ({conn.RemoteEndPoint})");

        if (sendText is not null)
        {
            byte[] payload = Encoding.UTF8.GetBytes(sendText);
            Console.WriteLine(session.Send(conn, payload)
                ? $"[send] {payload.Length} byte inviati"
                : "[send] rifiutato (flow control)");
        }

        if (filePath is not null)
        {
            Console.WriteLine($"[send] file {Path.GetFileName(filePath)}...");
            ulong sent = await session.SendFileAsync(conn, filePath);
            Console.WriteLine($"[send] file completato: {sent} byte");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[peer] connessione fallita: {ex.GetType().Name}: {ex.Message}");
    }
}

Console.WriteLine("in ascolto (Ctrl+C per uscire)");
await Task.Delay(Timeout.Infinite);
return 0;

static SignalingServerRef ParseServerRef(string s)
{
    int at = s.IndexOf('@');
    if (at <= 0)
        throw new ArgumentException($"formato atteso npub@ip:porta, ricevuto '{s}'");
    string npub = s[..at];
    string hostPort = s[(at + 1)..];
    int colon = hostPort.LastIndexOf(':');
    if (colon <= 0)
        throw new ArgumentException($"formato atteso npub@ip:porta, ricevuto '{s}'");
    return new SignalingServerRef
    {
        NPubBech32 = npub,
        EndPoint = new IPEndPoint(IPAddress.Parse(hostPort[..colon]), int.Parse(hostPort[(colon + 1)..]))
    };
}
