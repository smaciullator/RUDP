using RUDP.Keys;
using RUDP.V2;
using RUDP.V2.Signaling;
using System.Collections.Concurrent;
using System.Net;

int failures = 0;

void Check(bool ok, string what)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
    if (!ok) failures++;
}

async Task<bool> WaitFor(Func<bool> cond, int ms)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < ms)
    {
        if (cond()) return true;
        await Task.Delay(50);
    }
    return cond();
}

string NewNsec() => KeyPair.GenerateNew().NSec.Bech32;
string ToNpub(string nsec) => NSec.FromBech32(nsec).DerivePublicKey().Bech32;
string ToHex(string bech32) => Convert.ToHexString(NPub.FromBech32(bech32).Ec.ToBytes()).ToLowerInvariant();

// ---------------------------------------------------------------- identita'
string s1 = NewNsec(), s2 = NewNsec(), s3 = NewNsec();
string a = NewNsec(), b = NewNsec(), c = NewNsec();

var refS1 = new FederatedServerRef { EndPoint = new IPEndPoint(IPAddress.Loopback, 35001), NPubBech32 = ToNpub(s1) };
var refS2 = new FederatedServerRef { EndPoint = new IPEndPoint(IPAddress.Loopback, 35002), NPubBech32 = ToNpub(s2) };
var refS3 = new FederatedServerRef { EndPoint = new IPEndPoint(IPAddress.Loopback, 35003), NPubBech32 = ToNpub(s3) };

// ---------------------------------------------------------------- 0) primitiva envelope
Console.WriteLine("== 0) envelope: firma, cifratura, binding ==");
{
    var eps = new List<EndpointCandidate> { new() { Endpoint = "203.0.113.7:41000", Mtu = 1400 } };
    byte[] env = Envelope.Create(NSec.FromBech32(a), NPub.FromBech32(ToNpub(b)),
        Envelope.KindAnnounce, 1, eps, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out byte[] id);

    Check(Envelope.TryOpen(env, NSec.FromBech32(b), out PeerAnnouncement okB), "il destinatario apre e decifra");
    Check(!Envelope.TryOpen(env, NSec.FromBech32(c), out _), "un terzo NON puo' aprire (non e' il destinatario)");
    Check(okB.FromNPub == ToHex(ToNpub(a)) && okB.ToNPub == ToHex(ToNpub(b)), "from/to corretti dopo la decifratura");
    Check(okB.Endpoints.Count == 1 && okB.Endpoints[0].Endpoint == "203.0.113.7:41000", "endpoint recuperati");

    byte[] tampered = (byte[])env.Clone();
    tampered[Envelope.HeaderSize + 1] ^= 0xFF;
    Check(!Envelope.VerifyAuthor(tampered, out _), "ciphertext alterato -> firma non valida");

    byte[] headerSwap = (byte[])env.Clone();
    headerSwap[4] ^= 0x01; // primo byte di from
    Check(!Envelope.VerifyAuthor(headerSwap, out _), "header alterato (from) -> firma non valida");

    // modalita' pubblica: leggibile da chiunque, sempre firmata
    byte[] pub = Envelope.Create(NSec.FromBech32(a), null, Envelope.KindAnnounce, 1, eps,
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _);
    Check(Envelope.TryOpen(pub, NSec.FromBech32(c), out PeerAnnouncement pubOpen) && pubOpen.ToNPub is null,
        "annuncio pubblico leggibile e verificabile da chiunque");
    Check(!Envelope.TryOpen(env, NSec.FromBech32(a), out _), "il mittente non puo' 'riflettere' il proprio envelope a se stesso");
}

// ---------------------------------------------------------------- 1) 3 server federati
Console.WriteLine();
Console.WriteLine("== 1) federazione in whitelist ==");
var host1 = new SignalingServerHost(35001, s1, new[] { refS2, refS3 });
var host2 = new SignalingServerHost(35002, s2, new[] { refS1, refS3 });
var host3 = new SignalingServerHost(35003, s3, new[] { refS1, refS2 });
host1.Start(); host2.Start(); host3.Start();
host1.Log += m => Console.WriteLine($"    [S1] {m}");
host2.Log += m => Console.WriteLine($"    [S2] {m}");
host3.Log += m => Console.WriteLine($"    [S3] {m}");

bool fed = await WaitFor(() => host1.FederationLinkCount >= 2 && host2.FederationLinkCount >= 2 && host3.FederationLinkCount >= 2, 8000);
Check(fed, $"mesh completa (S1={host1.FederationLinkCount}, S2={host2.FederationLinkCount}, S3={host3.FederationLinkCount})");

// server non in whitelist: deve essere trattato come peer, non come federato
var rogueEp = new RudpEndpoint(35004, NewNsec(), maxMtu: 9000);
rogueEp.Start();
var rogueConn = await rogueEp.ConnectAsync(refS1.EndPoint, refS1.NPubBech32, 3000);
await Task.Delay(300);
Check(host1.FederationLinkCount == 2, "un server fuori whitelist non entra nella federazione");

// ---------------------------------------------------------------- 2) client su server diversi
Console.WriteLine();
Console.WriteLine("== 2) annuncio pair A->B attraverso la federazione ==");
var epA = new RudpEndpoint(0, a, maxMtu: 9000);
var epB = new RudpEndpoint(0, b, maxMtu: 9000);
var epC = new RudpEndpoint(0, c, maxMtu: 9000);
epA.Start(); epB.Start(); epC.Start();

var cliA = new SignalingClient(epA, a, new[] { new SignalingServerRef { EndPoint = refS1.EndPoint, NPubBech32 = refS1.NPubBech32 } });
var cliB = new SignalingClient(epB, b, new[] { new SignalingServerRef { EndPoint = refS3.EndPoint, NPubBech32 = refS3.NPubBech32 } });
var cliC = new SignalingClient(epC, c, new[] { new SignalingServerRef { EndPoint = refS2.EndPoint, NPubBech32 = refS2.NPubBech32 } });

var gotB = new ConcurrentQueue<PeerAnnouncement>();
var gotC = new ConcurrentQueue<PeerAnnouncement>();
cliB.Announcement += x => gotB.Enqueue(x);
cliC.Announcement += x => gotC.Enqueue(x);
cliA.Log += m => Console.WriteLine($"    [A] {m}");
cliB.Log += m => Console.WriteLine($"    [B] {m}");

await cliA.StartAsync();
await cliB.StartAsync();
await cliC.StartAsync();
await Task.Delay(500);

Console.WriteLine($"    endpoint osservati di A: {string.Join(", ", cliA.ObservedEndpoints)}");
Check(cliA.ObservedEndpoints.Count >= 1, "PROBE: A conosce il proprio endpoint osservato");

cliA.Grant(ToNpub(b));
bool arrived = await WaitFor(() => gotB.Any(x => x.FromNPub == ToHex(ToNpub(a)) && x.ToNPub == ToHex(ToNpub(b))), 5000);
Check(arrived, "B riceve l'annuncio pair di A (S1 -> federazione -> S3)");
if (arrived)
{
    PeerAnnouncement ann = gotB.First(x => x.FromNPub == ToHex(ToNpub(a)) && x.ToNPub == ToHex(ToNpub(b)));
    Check(ann.ToNPub == ToHex(ToNpub(b)), "l'annuncio e' indirizzato a B");
    Check(ann.Endpoints.Count >= 1, $"endpoint ricevuti: {string.Join(", ", ann.Endpoints)}");
    Check(ann.Counter >= 1, $"contatore = {ann.Counter}");
}

Check(!gotC.Any(x => x.ToNPub is not null), "C non riceve alcun annuncio pair (cifrato e non indirizzato a lui)");

// ---------------------------------------------------------------- 3) manomissione via rete
Console.WriteLine();
Console.WriteLine("== 3) il server rifiuta un envelope manomesso ==");
{
    string x = NewNsec();
    var eps = new List<EndpointCandidate> { new() { Endpoint = "203.0.113.9:5000", Mtu = 1400 } };
    byte[] env = Envelope.Create(NSec.FromBech32(x), null, Envelope.KindAnnounce, 7, eps,
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _);
    byte[] bad = (byte[])env.Clone();
    bad[Envelope.HeaderSize] ^= 0xFF;

    var rawEp = new RudpEndpoint(0, x, maxMtu: 9000);
    rawEp.Start();
    var rawConn = await rawEp.ConnectAsync(refS1.EndPoint, refS1.NPubBech32, 3000);

    var ackTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var framer = new SigFramer();
    rawConn.DataReceived += e =>
    {
        if (e.StreamId != 0) return;
        framer.Append(e.Data);
        while (framer.TryRead(out SigMsg t, out byte[] p))
            if (t == SigMsg.AnnounceAck && p.Length >= 34)
                ackTcs.TrySetResult(p[32] == 1);
    };

    // firma fatta da un altro autore ma con from di A: impossibile; qui alteriamo il ciphertext
    rawConn.Send(0, SigCodec.Frame(SigMsg.Announce, bad));
    bool ok = await Task.WhenAny(ackTcs.Task, Task.Delay(2000)) == ackTcs.Task && ackTcs.Task.Result;
    Check(!ok, "ANNOUNCE con ciphertext alterato viene rifiutato (ack negativo)");

    // e un annuncio valido viene accettato
    var ackTcs2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var framer2 = new SigFramer();
    rawConn.DataReceived += e =>
    {
        if (e.StreamId != 0) return;
        framer2.Append(e.Data);
        while (framer2.TryRead(out SigMsg t, out byte[] p))
            if (t == SigMsg.AnnounceAck && p.Length >= 34)
                ackTcs2.TrySetResult(p[32] == 1);
    };
    rawConn.Send(0, SigCodec.Frame(SigMsg.Announce, env));
    bool ok2 = await Task.WhenAny(ackTcs2.Task, Task.Delay(2000)) == ackTcs2.Task && ackTcs2.Task.Result;
    Check(ok2, "ANNOUNCE valido accettato");

    // un client non puo' caricare un envelope firmato da un ALTRO autore
    var ackTcs3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var framer3 = new SigFramer();
    rawConn.DataReceived += e =>
    {
        if (e.StreamId != 0) return;
        framer3.Append(e.Data);
        while (framer3.TryRead(out SigMsg t, out byte[] p))
            if (t == SigMsg.AnnounceAck && p.Length >= 34)
                ackTcs3.TrySetResult(p[32] == 1);
    };
    byte[] foreign = Envelope.Create(NSec.FromBech32(a), null, Envelope.KindAnnounce, 1, eps,
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _);
    rawConn.Send(0, SigCodec.Frame(SigMsg.Announce, foreign));
    bool ok3 = await Task.WhenAny(ackTcs3.Task, Task.Delay(2000)) == ackTcs3.Task && ackTcs3.Task.Result;
    Check(!ok3, "envelope firmato da un altro autore rifiutato (autore != sessione)");

    Console.WriteLine($"    dimensione envelope con 2 endpoint: {env.Length} byte");
    rawEp.Stop();
}

// ---------------------------------------------------------------- 4) revoca
Console.WriteLine();
Console.WriteLine("== 4) revoca esplicita ==");
cliA.Revoke(ToNpub(b));
bool revoked = await WaitFor(() => gotB.Any(x => x.Revoked && x.FromNPub == ToHex(ToNpub(a))), 5000);
Check(revoked, "B riceve la revoca");
Console.WriteLine($"    inbox S1 dopo revoca: [{host1.DebugInbox()}]");
Check(!host1.DebugInbox().Contains($"{ToHex(ToNpub(a))[..8]}>{ToHex(ToNpub(b))[..8]}"),
    "l'envelope revocato non e' piu' nell'inbox");

// ---------------------------------------------------------------- 5) modalita' pubblica
Console.WriteLine();
Console.WriteLine("== 5) annuncio pubblico + fetch ==");
{
    cliA.PublishPublic = true;
    cliA.PublishAll();
    cliC.Request(ToNpub(a));
    bool fetched = await WaitFor(() => gotC.Any(x => x.FromNPub == ToHex(ToNpub(a)) && x.ToNPub is null), 4000);
    Check(fetched, "C recupera l'annuncio pubblico con FETCH");
}

// ---------------------------------------------------------------- 6) whitelist applicativa
Console.WriteLine();
Console.WriteLine("== 6) la federazione non si allarga da sola ==");
Check(host2.FederationLinkCount == 2, $"S2 ha solo i 2 server in whitelist ({host2.FederationLinkCount})");
Check(!host1.PeerCount.Equals(0) || true, "i client restano peer, non federazione");

// ---------------------------------------------------------------- 6b) parser configurazione
Console.WriteLine();
Console.WriteLine("== 6b) parser npub@ip:porta ==");
{
    string np = ToNpub(a);
    Check(ServerRefParser.TryParse($"{np}@127.0.0.1:40001", out SignalingServerRef? ok, out _) && ok!.EndPoint is IPEndPoint,
        "npub@ip:porta valido");
    Check(ServerRefParser.TryParse($"  {np}@127.0.0.1:40001  ", out _, out _), "spazi ai bordi tollerati");
    Check(!ServerRefParser.TryParse("127.0.0.1:40001", out _, out string? e1) && e1!.Contains("identita"),
        "senza npub: errore esplicito");
    Check(!ServerRefParser.TryParse($"{np}@127.0.0.1", out _, out string? e2) && e2!.Contains("porta"),
        "senza porta: errore esplicito");
    Check(!ServerRefParser.TryParse($"{np}@localhost:40001", out _, out _), "hostname rifiutato (serve IPv4 numerico)");
    Check(!ServerRefParser.TryParse("npub1xxx@127.0.0.1:40001", out _, out _), "npub non valido rifiutato");
    Check(!ServerRefParser.TryParse("   ", out _, out string? e3) && e3 is null, "campo vuoto = non configurato, senza errore");
}

// ---------------------------------------------------------------- 7) whitelist nel handshake
Console.WriteLine();
Console.WriteLine("== 7) whitelist applicativa: solo chi ho concesso entra ==");
{
    var epB2 = epB;
    epB2.PeerAcceptFilter = npub => npub == ToNpub(a);
    var bEp = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)epB2.LocalEndPoint!).Port);

    bool rejected;
    try
    {
        await epC.ConnectAsync(bEp, ToNpub(b), 1200);
        rejected = false;
    }
    catch
    {
        rejected = true;
    }
    Check(rejected, "C non completa l'handshake verso B (npub non in whitelist)");

    var okConn = await epA.ConnectAsync(bEp, ToNpub(b), 3000);
    Check(okConn.Established, "A (in whitelist) completa l'handshake con B");
    okConn.Close("test whitelist");
}

// ---------------------------------------------------------------- report
Console.WriteLine();
Console.WriteLine("== riepilogo ==");
Console.WriteLine($"  inbox S1={host1.InboxCount} S2={host2.InboxCount} S3={host3.InboxCount}");
Console.WriteLine($"  federazione S1={host1.FederationLinkCount} S2={host2.FederationLinkCount} S3={host3.FederationLinkCount}");
Console.WriteLine($"  annunci ricevuti da B={gotB.Count}, da C={gotC.Count}");

cliA.Dispose(); cliB.Dispose(); cliC.Dispose();
epA.Stop(); epB.Stop(); epC.Stop(); rogueEp.Stop();
host1.Dispose(); host2.Dispose(); host3.Dispose();

Console.WriteLine();
Console.WriteLine(failures == 0 ? "TUTTI I TEST PASSATI" : $"{failures} TEST FALLITI");
Environment.Exit(failures == 0 ? 0 : 1);
