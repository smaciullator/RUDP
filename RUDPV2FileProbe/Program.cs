using RUDP.V2;
using System.Diagnostics;
using System.Net;

string nsecA = "nsec1hr304hv3ck5weqcjc45nj8vyqtrrrww39aymyvgaaxyzed3f0fxs57tjda";
string nsecB = "nsec1cptklu084ypqtkjhgvn6y0da270pd8ta8klevv3hvad4uvnnfzuqk3slhr";

int sizeMb = args.Length > 0 ? int.Parse(args[0]) : 2;
ulong resumeOffset = args.Length > 1 ? ulong.Parse(args[1]) : 0;

var server = new RudpEndpoint(33001, nsecB, maxMtu: 9000);
var client = new RudpEndpoint(33002, nsecA, maxMtu: 9000);

RudpConnection? srvConn = null;
var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
server.IncomingConnection += c => { srvConn = c; accepted.TrySetResult(true); };
server.Error += e => Console.WriteLine($"[srv err] {e.Message}");
client.Error += e => Console.WriteLine($"[cli err] {e.Message}");

server.Start();
client.Start();

var conn = await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, 33001), server.NPubBech32, 5000);
await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
await Task.Delay(200);

string src = Path.Combine(Path.GetTempPath(), "rudp_v2_file.bin");
byte[] bytes = new byte[sizeMb * 1024 * 1024];
Random.Shared.NextBytes(bytes);
File.WriteAllBytes(src, bytes);

string dl = Path.Combine(Path.GetTempPath(), "RUDP_V2_FILEPROBE");
if (Directory.Exists(dl)) Directory.Delete(dl, true);
Directory.CreateDirectory(dl);
srvConn!.DownloadFolder = dl;
if (resumeOffset > 0)
{
    string p0 = Path.Combine(dl, "rudp_v2_file.bin.part");
    File.WriteAllBytes(p0, bytes.AsSpan(0, (int)resumeOffset).ToArray());
    File.WriteAllText(p0 + ".meta",
        "size=" + bytes.Length + Environment.NewLine +
        "sha256=" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant() + Environment.NewLine);
}

var done = new TaskCompletionSource<FileReceivedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
srvConn.FileReceived += e => done.TrySetResult(e);
srvConn.DataReceived += e => Console.WriteLine($"[data] stream {e.StreamId} {e.Data.Length} byte @ {e.Offset} (file non instradato!)");

Console.WriteLine($"file {sizeMb} MB, resume={resumeOffset}, mtu cli={conn.PathMtu} srv={srvConn.PathMtu}");

ulong lastPkts = 0;
var sw = Stopwatch.StartNew();
var sendTask = conn.SendFileAsync(src, "rudp_v2_file.bin");
while (sw.Elapsed < TimeSpan.FromSeconds(20))
{
    if (done.Task.IsCompleted)
        break;
    await Task.Delay(100);
    if (sw.Elapsed.TotalMilliseconds < 1500 || (int)(sw.Elapsed.TotalMilliseconds/500) % 2 == 0)
    {
        ulong s0 = conn.PacketsSent;
        double f0 = conn.BytesInFlight;
        int mem = conn.SentPacketsInMemory;
        Console.WriteLine($"    dt: +{(long)(s0 - lastPkts)} if={f0:N0} mem={mem} cwnd={conn.Cwnd:N0} srtt={conn.SrttMs:F1} | C[{conn.DebugState}] | S[{srvConn.DebugState}]");
        lastPkts = s0;
    }
    continue;
    Console.WriteLine($"  t={sw.Elapsed.TotalSeconds:F2}s cli[{conn.DebugState}] srv[{srvConn.DebugState}] sendDone={sendTask.IsCompleted}/{sendTask.IsCanceled}");
}

if (done.Task.IsCompleted)
{
    var r = done.Task.Result;
    Console.WriteLine($"RISULTATO: path={r.Path} size={r.Size} hashOk={r.HashVerified} in {sw.Elapsed.TotalSeconds:F2}s");
    if (r.HashVerified)
        Console.WriteLine($"contenuto identico: {File.ReadAllBytes(r.Path).AsSpan().SequenceEqual(bytes)}");
}
else
{
    Console.WriteLine("TIMEOUT: file mai completato");
    Console.WriteLine($"  sendTask completed={sendTask.IsCompleted}, faulted={sendTask.IsFaulted}");
    string part = Path.Combine(dl, "rudp_v2_file.bin.part");
    Console.WriteLine($"  .part esiste={File.Exists(part)} size={(File.Exists(part) ? new FileInfo(part).Length : 0)}");
}

server.Stop();
client.Stop();
Environment.Exit(0);
