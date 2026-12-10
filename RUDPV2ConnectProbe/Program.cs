using RUDP.Keys;
using RUDP.V2;
using RUDP.V2.Signaling;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
    if (!ok) failures++;
}
async Task<bool> WaitFor(Func<bool> cond, int ms)
{
    var sw = Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < ms)
    {
        if (cond()) return true;
        await Task.Delay(50);
    }
    return cond();
}

string NewNsec() => KeyPair.GenerateNew().NSec.Bech32;
string ToNpub(string nsec) => NSec.FromBech32(nsec).DerivePublicKey().Bech32;

// ---------------------------------------------------------------- infrastruttura
string s1 = NewNsec(), s2 = NewNsec();
var refS1 = new FederatedServerRef { EndPoint = new IPEndPoint(IPAddress.Loopback, 36001), NPubBech32 = ToNpub(s1) };
var refS2 = new FederatedServerRef { EndPoint = new IPEndPoint(IPAddress.Loopback, 36002), NPubBech32 = ToNpub(s2) };

var host1 = new SignalingServerHost(36001, s1, new[] { refS2 });
var host2 = new SignalingServerHost(36002, s2, new[] { refS1 });
host1.Log += m => Console.WriteLine($"    [S1] {m}");
host2.Log += m => Console.WriteLine($"    [S2] {m}");
host1.Start(); host2.Start();

Console.WriteLine("== 0) signaling pronto ==");
bool fed = await WaitFor(() => host1.FederationLinkCount >= 1 && host2.FederationLinkCount >= 1, 8000);
Check(fed, $"federazione attiva (S1={host1.FederationLinkCount}, S2={host2.FederationLinkCount})");

// ---------------------------------------------------------------- due peer su server diversi
string nsecA = NewNsec(), nsecB = NewNsec();
var sessA = new RudpPeerSession(nsecA, 0, new[] { new SignalingServerRef { EndPoint = refS1.EndPoint, NPubBech32 = refS1.NPubBech32 } }, maxMtu: 9000);
var sessB = new RudpPeerSession(nsecB, 0, new[] { new SignalingServerRef { EndPoint = refS2.EndPoint, NPubBech32 = refS2.NPubBech32 } }, maxMtu: 9000);
sessA.Log += m => Console.WriteLine($"    [A] {m}");
sessB.Log += m => Console.WriteLine($"    [B] {m}");

var dataA = new ConcurrentQueue<byte[]>();
var dataB = new ConcurrentQueue<byte[]>();
sessA.DataReceived += (c, sid, d) => dataA.Enqueue(d);
sessB.DataReceived += (c, sid, d) => dataB.Enqueue(d);

var incomingB = new ConcurrentQueue<RudpConnection>();
sessB.PeerConnected += c => incomingB.Enqueue(c);

await sessA.StartAsync();
await sessB.StartAsync();
await Task.Delay(300);

Console.WriteLine();
Console.WriteLine("== 1) npub -> connessione ==");
sessB.Grant(sessA.NPubBech32);  // B concede ad A
sessA.Grant(sessB.NPubBech32);  // A concede a B (consenso bidirezionale)

var sw = Stopwatch.StartNew();
RudpConnection connAB = await sessA.ConnectAsync(sessB.NPubBech32, 15000);
sw.Stop();
Check(connAB.Established, $"A connesso a B in {sw.ElapsedMilliseconds} ms");
Check(connAB.RemoteNPubBech32 == sessB.NPubBech32, "l'npub del peer corrisponde a quello richiesto");
bool bSeesA = await WaitFor(() => incomingB.Any(c => c.RemoteNPubBech32 == sessA.NPubBech32), 3000);
Check(bSeesA, "B vede la connessione in ingresso da A");

Console.WriteLine();
Console.WriteLine("== 2) la connessione funziona (dati affidabili) ==");
byte[] payload = new byte[512 * 1024];
Random.Shared.NextBytes(payload);
for (int off = 0; off < payload.Length; off += 64 * 1024)
    while (!sessA.Send(connAB, payload.AsSpan(off, Math.Min(64 * 1024, payload.Length - off))))
        await Task.Delay(5);

bool got = await WaitFor(() => dataB.Sum(x => x.Length) >= payload.Length, 15000);
byte[] received = dataB.SelectMany(x => x).ToArray();
Check(got && received.AsSpan().SequenceEqual(payload), $"512 KB integri (ricevuti {received.Length})");

Console.WriteLine();
Console.WriteLine("== 3) modalita' stream (senza ack) ==");
long streamBytes = 0;
var streamTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
void OnStream(RudpConnection c, uint sid, byte[] d)
{
    if (sid == RudpPeerSession.UnreliableStream && Interlocked.Add(ref streamBytes, d.Length) >= 20_000)
        streamTcs.TrySetResult(true);
}
sessB.DataReceived += OnStream;
for (int i = 0; i < 20; i++)
    sessA.SendUnreliable(connAB, new byte[1000]);
bool streamOk = await Task.WhenAny(streamTcs.Task, Task.Delay(4000)) == streamTcs.Task;
sessB.DataReceived -= OnStream;
Check(streamOk, $"20 KB in modalita' stream ricevuti (got={streamBytes})");

Console.WriteLine();
Console.WriteLine("== 4) file con hash sopra la connessione ==");
string src = Path.Combine(Path.GetTempPath(), "rudp_v2_connect_file.bin");
byte[] fileBytes = new byte[3 * 1024 * 1024];
Random.Shared.NextBytes(fileBytes);
File.WriteAllBytes(src, fileBytes);
string dl = Path.Combine(Path.GetTempPath(), "RUDP_V2_CONNECT_DL");
if (Directory.Exists(dl)) Directory.Delete(dl, true);
Directory.CreateDirectory(dl);

var fileTcs = new TaskCompletionSource<FileReceivedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
sessB.FileReceived += (c, e) => fileTcs.TrySetResult(e);
foreach (RudpConnection c in incomingB) c.DownloadFolder = dl;
sessB.PeerConnected += c => c.DownloadFolder = dl;

// il peer B riceve la connessione in ingresso: impostiamo la cartella anche li'
foreach (RudpConnection c in sessB.Connector.Connections) c.DownloadFolder = dl;

var sendTask = sessA.SendFileAsync(connAB, src, "prova.bin");
var completed = await Task.WhenAny(fileTcs.Task, Task.Delay(20000));
if (completed == fileTcs.Task)
{
    FileReceivedEventArgs e = fileTcs.Task.Result;
    bool contentOk = e.HashVerified && File.Exists(e.Path) && File.ReadAllBytes(e.Path).AsSpan().SequenceEqual(fileBytes);
    Check(contentOk, $"file 3 MB ricevuto e verificato (sha256 ok={e.HashVerified})");
}
else
{
    Check(false, "file non completato in 20 s");
}

Console.WriteLine();
Console.WriteLine("== 5) casi negativi ==");
{
    string nsecC = NewNsec();
    var sessC = new RudpPeerSession(nsecC, 0, new[] { new SignalingServerRef { EndPoint = refS2.EndPoint, NPubBech32 = refS2.NPubBech32 } }, maxMtu: 9000);
    await sessC.StartAsync();
    await Task.Delay(300);

    // npub inesistente sul signaling -> timeout
    bool timedOut;
    var swT = Stopwatch.StartNew();
    try
    {
        await sessC.ConnectAsync(ToNpub(NewNsec()), 2500);
        timedOut = false;
    }
    catch (TimeoutException)
    {
        timedOut = true;
    }
    Check(timedOut, $"npub sconosciuto -> timeout in {swT.ElapsedMilliseconds} ms");

    // C non ha il grant di B: il suo handshake viene rifiutato
    sessB.AutoAcceptPeers = false;
    bool rejected;
    try
    {
        await sessC.ConnectAsync(sessB.NPubBech32, 6000);
        rejected = false;
    }
    catch
    {
        rejected = true;
    }
    Check(rejected, "peer non autorizzato non completa la connessione (whitelist nel handshake)");
    sessB.AutoAcceptPeers = true;
    sessC.Dispose();
}

Console.WriteLine();
Console.WriteLine("== riepilogo ==");
Console.WriteLine($"  connessioni attive A={sessA.Connector.Connections.Count} B={sessB.Connector.Connections.Count}");
Console.WriteLine($"  peer noti A={sessA.Connector.KnownPeers.Count} B={sessB.Connector.KnownPeers.Count}");
Console.WriteLine($"  cwnd={connAB.Cwnd:N0} srtt={connAB.SrttMs:F2} ms pacchetti={connAB.PacketsSent}");

sessA.Dispose(); sessB.Dispose();
host1.Dispose(); host2.Dispose();

Console.WriteLine();
Console.WriteLine(failures == 0 ? "TUTTI I TEST PASSATI" : $"{failures} TEST FALLITI");
Environment.Exit(failures == 0 ? 0 : 1);
