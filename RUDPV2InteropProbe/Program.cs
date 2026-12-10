// Probe di interoperabilità C# <-> Rust sullo stesso protocollo (RUDP v2).
//
// Serve come "peer di riferimento" contro `rust/rudp-core/examples/interop_peer.rs`: i due si
// parlano sullo stesso filo e stampano righe chiave=valore facili da confrontare (sha256 dei byte
// ricevuti e verifica del file), così la compatibilità è verificabile con un diff.
//
//   dotnet run --project RUDPV2InteropProbe -c Release -- serve <porta> [cartellaDownload] [byteAttesi]
//   dotnet run --project RUDPV2InteropProbe -c Release -- connect <ip:porta> <npubAtteso> <byte> [file]
//
// Dall'altro lato:
//   cargo run --release --example interop_peer -- connect <ip:porta> <npub> <byte> [file]
//   cargo run --release --example interop_peer -- serve <porta> [cartella] [byteAttesi]

using RUDP.V2;
using System.Net;
using System.Security.Cryptography;

static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

var mode = args.Length > 0 ? args[0] : "serve";

if (mode == "serve")
{
    int port = int.Parse(args[1]);
    string download = args.Length > 2 ? args[2] : Path.Combine(Path.GetTempPath(), "rudp_interop_dl");
    int expectedBytes = args.Length > 3 ? int.Parse(args[3]) : 2 * 1024 * 1024;
    Directory.CreateDirectory(download);

    var server = new RudpEndpoint(port, null, 1500);
    server.Start();
    Console.WriteLine($"NPUB={server.NPubBech32}");
    Console.WriteLine($"ADDR={server.LocalEndPoint}");
    Console.Out.Flush();

    var done = new TaskCompletionSource<bool>();
    long expected = expectedBytes;
    var buffer = new MemoryStream();

    server.IncomingConnection += conn =>
    {
        Console.WriteLine($"CONNECTED remote={conn.RemoteNPubBech32} id={conn.ConnectionId:x}");
        Console.Out.Flush();
        conn.DownloadFolder = download;

        conn.DataReceived += e =>
        {
            lock (buffer)
            {
                buffer.Write(e.Data);
                if (expected > 0 && buffer.Length >= expected)
                {
                    Console.WriteLine($"RESULT_DATA bytes={buffer.Length} sha256={Hex(SHA256.HashData(buffer.ToArray()))}");
                    Console.Out.Flush();
                    buffer.SetLength(0);
                    expected = -1;
                }
            }
        };

        conn.FileReceived += e =>
        {
            Console.WriteLine($"RESULT_FILE path={e.Path} size={e.Size} verified={e.HashVerified} exists={File.Exists(e.Path)}");
            Console.Out.Flush();
            done.TrySetResult(true);
        };

        conn.ConnectionClosed += (_, reason) => Console.WriteLine($"CLOSED reason={reason}");
    };
    server.Error += e => Console.WriteLine($"ERROR {e.Message}");

    await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(90)));
    Console.WriteLine("SERVER_STOP");
    server.Stop();
    return 0;
}

if (mode == "connect")
{
    string target = args[1];
    string expected = args[2];
    int bytes = int.Parse(args[3]);
    string? file = args.Length > 4 ? args[4] : null;

    int colon = target.LastIndexOf(':');
    var addr = new IPEndPoint(IPAddress.Parse(target[..colon]), int.Parse(target[(colon + 1)..]));

    var client = new RudpEndpoint(0, null, 1500);
    client.Start();
    Console.WriteLine($"NPUB={client.NPubBech32}");

    var conn = await client.ConnectAsync(addr, expected, 8000);
    Console.WriteLine($"CONNECTED mtu={conn.PathMtu} remote={conn.RemoteNPubBech32}");

    var payload = new byte[bytes];
    Random.Shared.NextBytes(payload);
    Console.WriteLine($"PAYLOAD_SHA={Hex(SHA256.HashData(payload))}");

    uint stream = conn.OpenStream(true);
    int offset = 0;
    var started = System.Diagnostics.Stopwatch.StartNew();
    while (offset < bytes)
    {
        int take = Math.Min(64 * 1024, bytes - offset);
        if (!conn.Send(stream, payload.AsSpan(offset, take)))
        {
            await Task.Delay(2);
            continue;
        }
        offset += take;
    }
    conn.CloseStream(stream);

    if (file is not null)
    {
        ulong queued = await conn.SendFileAsync(file, Path.GetFileName(file));
        Console.WriteLine($"FILE_QUEUED bytes={queued} sha={Hex(SHA256.HashData(File.ReadAllBytes(file)))}");
    }

    while (conn.BytesInFlight > 0 && started.Elapsed < TimeSpan.FromSeconds(40))
        await Task.Delay(20);
    if (file is not null)
        await Task.Delay(1500);

    Console.WriteLine($"SENT packets={conn.PacketsSent} bytes={conn.BytesSent}");
    conn.Close("interop done");
    await Task.Delay(300);
    client.Stop();
    return 0;
}

Console.WriteLine("uso: serve <porta> [cartella] [byteAttesi] | connect <ip:porta> <npub> <byte> [file]");
return 2;
