using RUDP;
using RUDP.V2;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
    if (!ok) failures++;
}

// ---------------------------------------------------------------- unit: varint + anti-replay
Console.WriteLine("== primitive interne ==");
{
    bool ok = true;
    foreach (ulong v in new ulong[] { 0, 1, 63, 64, 65, 16383, 16384, 1 << 29, (1UL << 30), ulong.MaxValue >> 2 })
    {
        byte[] buf = new byte[8];
        int n = RUDP.V2.VarInt.Write(buf, v);
        bool read = RUDP.V2.VarInt.TryRead(buf.AsSpan(0, n), out ulong back, out int r);
        ok &= read && back == v && r == n;
    }
    Check(ok, "varint round-trip su tutti i prefissi");

    var w = new AntiReplayWindow();
    Check(w.Check(0) && w.Check(1) && !w.Check(1), "anti-replay: duplicato rifiutato");
    Check(w.Check(100) && w.Check(50) && !w.Check(50), "anti-replay: finestra 64 in avanti");
    Check(!w.Check(10), "anti-replay: troppo vecchio rifiutato");
}

// ---------------------------------------------------------------- setup
string nsecA = "nsec1hr304hv3ck5weqcjc45nj8vyqtrrrww39aymyvgaaxyzed3f0fxs57tjda";
string nsecB = "nsec1cptklu084ypqtkjhgvn6y0da270pd8ta8klevv3hvad4uvnnfzuqk3slhr";

var server = new RudpEndpoint(32001, nsecB, maxMtu: 9000);
var client = new RudpEndpoint(32002, nsecA, maxMtu: 9000);

RudpConnection? srvConn = null;
var accepted = new TaskCompletionSource<RudpConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
server.IncomingConnection += c => { srvConn = c; accepted.TrySetResult(c); };
server.Error += e => Console.WriteLine($"  [srv err] {e.Message}");
client.Error += e => Console.WriteLine($"  [cli err] {e.Message}");

server.Start();
client.Start();

Console.WriteLine();
Console.WriteLine("== 1) handshake firmato + ECDH effimero ==");
var sw = Stopwatch.StartNew();
var cliConn = await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, 32001), server.NPubBech32, 5000);
sw.Stop();
var srvSide = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
Check(cliConn.Established && srvSide.Established, $"connessione stabilita in {sw.Elapsed.TotalMilliseconds:F1} ms");
Check(cliConn.RemoteNPubBech32 == server.NPubBech32, "client vede l'npub del server atteso");
Check(srvSide.RemoteNPubBech32 == client.NPubBech32, "server vede l'npub del client");
await Task.Delay(300);
Console.WriteLine($"  MTU client={cliConn.PathMtu} server={srvSide.PathMtu} (maxMtu 9000)");

// wrong-npub connect must fail
try
{
    await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, 32001), client.NPubBech32, 1500);
    Check(false, "connessione con npub sbagliato deve fallire");
}
catch
{
    Check(true, "connessione con npub sbagliato rifiutata");
}

// ---------------------------------------------------------------- reliable integrity + throughput
Console.WriteLine();
Console.WriteLine("== 2) modalita' ACK: integrita' e throughput ==");

var received = new MemoryStream();
var receivedLen = 0L;
srvSide.DataReceived += e => { lock (received) { received.Write(e.Data); receivedLen += e.Data.Length; } };

async Task<double> Transfer(int bytes, bool lossy = false)
{
    lock (received) { received.SetLength(0); received.Position = 0; }
    Interlocked.Exchange(ref receivedLen, 0);

    byte[] payload = new byte[bytes];
    Random.Shared.NextBytes(payload);

    if (lossy) { srvSide.SimulatedRxLossRate = 0.05; } else { srvSide.SimulatedRxLossRate = 0; }

    uint stream = cliConn.OpenStream(true);
    var swT = Stopwatch.StartNew();
    int off = 0;
    while (off < bytes)
    {
        int take = Math.Min(64 * 1024, bytes - off);
        if (!cliConn.Send(stream, payload.AsSpan(off, take)))
        {
            await Task.Delay(2);
            continue;
        }
        off += take;
    }
    cliConn.CloseStream(stream);

    while (Interlocked.Read(ref receivedLen) < bytes && swT.Elapsed < TimeSpan.FromSeconds(60))
        await Task.Delay(5);
    swT.Stop();

    byte[] got;
    lock (received) got = received.ToArray();
    bool same = got.Length == payload.Length && got.AsSpan().SequenceEqual(payload);
    Check(same, $"{bytes:N0} byte integri (ricevuti {got.Length:N0})");
    return bytes / swT.Elapsed.TotalSeconds;
}

double rate1 = await Transfer(1024);
double rate2 = await Transfer(100 * 1024);
double rate3 = await Transfer(5 * 1024 * 1024);
Console.WriteLine($"  throughput: 1KB={rate1 / 1024:F1} KB/s, 100KB={rate2 / 1e6:F2} MB/s, 5MB={rate3 / 1e6:F2} MB/s");
Console.WriteLine($"  overhead: payload/on-wire = 5MB inviati, BytesSent={cliConn.BytesSent:N0}, pacchetti={cliConn.PacketsSent}, cwnd={cliConn.Cwnd:N0}, srtt={cliConn.SrttMs:F2} ms");

double rateLossy = await Transfer(2 * 1024 * 1024, lossy: true);
srvSide.SimulatedRxLossRate = 0;
Console.WriteLine($"  con 5% di perdita simulata: {rateLossy / 1e6:F2} MB/s, pacchetti ritrasmessi inclusi (integrita' verificata sopra)");

// ---------------------------------------------------------------- unreliable stream
Console.WriteLine();
Console.WriteLine("== 3) modalita' stream (senza ACK) ==");
{
    long got = 0;
    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    void H(StreamDataEventArgs e)
    {
        if (Interlocked.Add(ref got, e.Data.Length) >= 10 * 1000)
            tcs.TrySetResult(true);
    }
    srvSide.DataReceived += H;
    uint st = cliConn.OpenStream(reliable: true); // id dedicato
    uint ust = cliConn.OpenStream(reliable: true);
    // lo stream unreliable si crea al primo invio
    for (int i = 0; i < 10; i++)
        cliConn.SendUnreliable(7, Encoding.UTF8.GetBytes(new string('s', 1000)));
    bool ok = await Task.WhenAny(tcs.Task, Task.Delay(2000)) == tcs.Task;
    srvSide.DataReceived -= H;
    Check(ok, $"10 KB in modalita' stream ricevuti senza ACK (got={got})");
}

// ---------------------------------------------------------------- file + resume
Console.WriteLine();
Console.WriteLine("== 4) file con hash e resume ==");
{
    string src = Path.Combine(Path.GetTempPath(), "rudp_v2_src.bin");
    byte[] fileBytes = new byte[2 * 1024 * 1024];
    Random.Shared.NextBytes(fileBytes);
    File.WriteAllBytes(src, fileBytes);

    string dl = Path.Combine(Path.GetTempPath(), "RUDP_V2_DOWNLOAD_TEST");
    if (Directory.Exists(dl)) Directory.Delete(dl, true);
    Directory.CreateDirectory(dl);
    srvSide.DownloadFolder = dl;

    // resume: pre-creo un .part con i primi 500 KB
    string part = Path.Combine(dl, "rudp_v2_src.bin.part");
    File.WriteAllBytes(part, fileBytes.AsSpan(0, 500 * 1024).ToArray());
    // il resume vale solo con i metadati coerenti (stesso file): size + sha256
    File.WriteAllText(part + ".meta",
        "size=" + fileBytes.Length + Environment.NewLine +
        "sha256=" + Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant() + Environment.NewLine);

    var fileTcs = new TaskCompletionSource<FileReceivedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    void OnFile(FileReceivedEventArgs e) => fileTcs.TrySetResult(e);
    srvSide.FileReceived += OnFile;

    var swF = Stopwatch.StartNew();
    await cliConn.SendFileAsync(src, "rudp_v2_src.bin");
    var swWait = Stopwatch.StartNew();
    while (!fileTcs.Task.IsCompleted && swWait.Elapsed < TimeSpan.FromSeconds(12))
    {
        await Task.Delay(500);
        Console.WriteLine($"    wait {swWait.Elapsed.TotalSeconds:F1}s cli[{cliConn.DebugState}] srv[{srvSide.DebugState}]");
    }
    if (!fileTcs.Task.IsCompleted)
        throw new TimeoutException("file non completato in 12s");
    var res = fileTcs.Task.Result;
    swF.Stop();

    bool contentOk = res.HashVerified && File.Exists(res.Path) &&
                     File.ReadAllBytes(res.Path).AsSpan().SequenceEqual(fileBytes);
    Check(contentOk, $"file 2MB ricevuto e verificato (sha256 ok={res.HashVerified}, {swF.Elapsed.TotalMilliseconds:F0} ms)");
    Check(File.ReadAllBytes(res.Path).Length == fileBytes.Length, "dimensione finale corretta");
    srvSide.FileReceived -= OnFile;
}

// ---------------------------------------------------------------- 4b) resume non valido
Console.WriteLine();
Console.WriteLine("== 4b) .part di un altro file: va scartato, non ripreso ==");
{
    string src2 = Path.Combine(Path.GetTempPath(), "rudp_v2_src2.bin");
    byte[] fileBytes2 = new byte[1024 * 1024];
    Random.Shared.NextBytes(fileBytes2);
    File.WriteAllBytes(src2, fileBytes2);

    string dl2 = Path.Combine(Path.GetTempPath(), "RUDP_V2_DOWNLOAD_TEST2");
    if (Directory.Exists(dl2)) Directory.Delete(dl2, true);
    Directory.CreateDirectory(dl2);
    srvSide.DownloadFolder = dl2;

    // .part spazzatura con la lunghezza giusta e metadati di un ALTRO file
    string part2 = Path.Combine(dl2, "rudp_v2_src2.bin.part");
    byte[] garbage = new byte[300 * 1024];
    Random.Shared.NextBytes(garbage);
    File.WriteAllBytes(part2, garbage);
    File.WriteAllText(part2 + ".meta",
        "size=" + fileBytes2.Length + Environment.NewLine +
        "sha256=" + new string('0', 64) + Environment.NewLine);

    var tcs2 = new TaskCompletionSource<FileReceivedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    void OnFile2(FileReceivedEventArgs e) => tcs2.TrySetResult(e);
    srvSide.FileReceived += OnFile2;

    await cliConn.SendFileAsync(src2, "rudp_v2_src2.bin");
    bool ok2 = await Task.WhenAny(tcs2.Task, Task.Delay(15000)) == tcs2.Task;
    if (ok2)
    {
        FileReceivedEventArgs e2 = tcs2.Task.Result;
        bool contentOk2 = e2.HashVerified && File.Exists(e2.Path) &&
                          File.ReadAllBytes(e2.Path).AsSpan().SequenceEqual(fileBytes2);
        Check(contentOk2, $".part estraneo scartato, file {fileBytes2.Length:N0} byte integro");
    }
    else
    {
        Check(false, "file con .part estraneo non completato");
    }
    srvSide.FileReceived -= OnFile2;
    Check(!File.Exists(part2) && !File.Exists(part2 + ".meta"), "nessun residuo .part/.meta dopo il completamento");
}

// ---------------------------------------------------------------- report
Console.WriteLine();
Console.WriteLine($"== riepilogo ==");
Console.WriteLine($"  pacchetti inviati={cliConn.PacketsSent:N0}, ricevuti={cliConn.PacketsReceived:N0}");
Console.WriteLine($"  byte inviati={cliConn.BytesSent:N0}, ricevuti={cliConn.BytesReceived:N0}");
Console.WriteLine($"  cwnd finale={cliConn.Cwnd:N0} B, srtt={cliConn.SrttMs:F2} ms, in flight={cliConn.BytesInFlight:N0}");
Console.WriteLine($"  errori registrati: {(failures == 0 ? "nessuno" : failures.ToString())}");

cliConn.Close("test done");
server.Stop();
client.Stop();

Console.WriteLine();
Console.WriteLine(failures == 0 ? "TUTTI I TEST PASSATI" : $"{failures} TEST FALLITI");
Environment.Exit(failures == 0 ? 0 : 1);
