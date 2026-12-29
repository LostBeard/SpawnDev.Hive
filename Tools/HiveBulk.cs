#:sdk Microsoft.NET.Sdk.Web
#:package SpawnDev.Hive@0.3.18-local.4
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
// How fast two computers of a hive give each other data over a real network, and what a short message feels of it (a chat beside a transfer).
//   first computer:   dotnet run -c Release Tools/HiveBulk.cs make bulk.json      then copy bulk.json to the second one
//   first computer:   dotnet run -c Release Tools/HiveBulk.cs a bulk.json [MB per transfer = 256] [rounds = 3]
//   second computer:  dotnet run -c Release Tools/HiveBulk.cs b bulk.json         ends when the first one is done
// They meet through the hub's tracker, the data goes directly: no port to open, and without a direct way there is no connection. bulk.json holds the keys of a
// hive that exists for this measurement only: make a new one each time and delete it afterwards.
// "receive" is the connection alone; "file-receive" is the same amount as a file through HiveMember.Files, from memory to memory: no disk and no sha256 in it.
// Output of a: "BULK <name> <median> <unit>". ping-idle, ping-send and ping-receive are round trips of 16 bytes on the control channel: median and the slowest of 20.
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;
using SpawnDev.Hive.Files;
using SpawnDev.Hive.Membership;
using SpawnDev.RTC;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

const string Tracker = "wss://hub.spawndev.com:44365/announce";
const ushort Ping = 0x600, Pong = 0x601, Data = 0x602, Got = 0x603, Send = 0x604, End = 0x605;
const int Piece = 256 * 1024;
var crypto = new DotNetCrypto();
if (args.Length < 2 || args[0] is not ("make" or "a" or "b")) { Console.WriteLine("HiveBulk.cs make|a|b <file> [MB] [rounds]"); return 2; }

if (args[0] == "make")
{
    var owner = await SwarmKey.GenerateAsync(crypto);
    var id = await SwarmKey.HiveIdAsync(crypto, owner.PublicKey);
    SwarmKey[] keys = [await SwarmKey.GenerateAsync(crypto, true), await SwarmKey.GenerateAsync(crypto, true)];
    var registry = await SwarmRegistry.CreateSignedAsync(owner, id, 1, [.. keys.Select((k, i) => new SwarmMember(k.PublicKey, SwarmRole.Coordinator, (ushort)(90 - i * 10), "PC " + "ab"[i], 1))],
        [new SwarmOwner(owner.PublicKey, "root", 1)], []);
    var pcs = new List<Pc>();
    foreach (var k in keys) pcs.Add(new Pc(k.PublicKey, await k.ExportPrivateKeyAsync()));
    await File.WriteAllTextAsync(args[1], JsonSerializer.Serialize(new Bench(owner.PublicKey, id, registry.ToWire(), [.. pcs])));
    Console.WriteLine("Copy " + Path.GetFullPath(args[1]) + " to the other computer.");
    return 0;
}

var isA = args[0] == "a";
var bench = JsonSerializer.Deserialize<Bench>(await File.ReadAllTextAsync(args[1]))!;
var size = (args.Length > 2 ? long.Parse(args[2]) : 256) * 1_000_000;
var rounds = args.Length > 3 ? int.Parse(args[3]) : 3;
var mine = bench.Pcs[isA ? 0 : 1];
var me = await SwarmKey.FromPrivateKeyAsync(crypto, mine.Private, mine.Public);

var met = new TaskCompletionSource<SwarmSession>(TaskCreationOptions.RunContinuationsAsynchronously);
var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
TaskCompletionSource? pong = null, got = null;
long received = 0, expected = 0;

foreach (var n in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Count > 0))
    Console.WriteLine($"network: {n.NetworkInterfaceType}, {n.Speed / 1_000_000} Mbit/s, {n.Description}");
Console.WriteLine($"Hive {typeof(HiveMember).Assembly.GetName().Version}, Swarm {typeof(SwarmSession).Assembly.GetName().Version}, RTC {typeof(RTCPeerConnectionConfig).Assembly.GetName().Version}, {Environment.ProcessorCount} threads. Waiting for the other computer ...");
await using var member = await HiveMember.StartAsync(crypto, new HiveMembership(me, bench.Root, bench.Id, bench.Registry, Tracker), null,
    new HiveMemberOptions { OfferFile = isA ? null : (file, _) => Task.FromResult<HiveFileReader?>(new FromMemory(file.Size)), OnSession = Meet, RtcConfig = new RTCPeerConnectionConfig { IceServers = [] } });

var session = await met.Task.WaitAsync(TimeSpan.FromMinutes(10));
_ = session.Closed.ContinueWith(_ =>
{
    var lost = new IOException("The connection is gone: " + session.CloseDetail);
    ended.TrySetException(lost); Volatile.Read(ref pong)?.TrySetException(lost); Volatile.Read(ref got)?.TrySetException(lost);
});
Console.WriteLine($"connected {(await session.GetSelectedRouteAsync() is { IsRelayed: false } ? "directly" : "NOT directly")}");
if (!isA)
{
    try { await ended.Task; Console.WriteLine("done"); await Task.Delay(500); return 0; }
    catch (IOException ex) { Console.WriteLine("FAILED " + ex.Message); return 1; }
}

var values = new Dictionary<string, List<double>>();
try
{
    await TransferAsync(true, 16_000_000); await TransferAsync(false, 16_000_000);   // both ends warm, not counted
    await PingsAsync("ping-idle", Task.Delay(3000));
    for (var i = 0; i < rounds; i++)
    {
        foreach (var send in new[] { true, false })
        {
            var transfer = TransferAsync(send, size);
            await PingsAsync(send ? "ping-send" : "ping-receive", transfer);
            Note(send ? "send" : "receive", size / 1e6 / await transfer);
        }
        var file = FileAsync(size);
        await PingsAsync("ping-file", file);
        Note("file-receive", size / 1e6 / await file);
    }
    await session.SendAsync(End, new byte[1]);
}
catch (Exception ex) when (ex is IOException or TimeoutException) { Console.WriteLine("FAILED " + ex.Message); return 1; }

foreach (var (name, all) in values)
{
    all.Sort();
    Console.WriteLine(name.StartsWith("ping")
        ? FormattableString.Invariant($"BULK {name} {all[all.Count / 2]:0.0} ms, slowest of 20: {all[all.Count * 95 / 100]:0.0} ms   (of {all.Count})")
        : FormattableString.Invariant($"BULK {name} {all[all.Count / 2]:0.0} MB/s   (of {all.Count}: {string.Join(' ', all.Select(v => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)))})"));
}
await Task.Delay(500);
return 0;

void Note(string name, double value) { if (!values.TryGetValue(name, out var all)) values[name] = all = []; all.Add(value); }

// Seconds for this many bytes, from here or to here, until the receiver has them all.
async Task<double> TransferAsync(bool send, long bytes)
{
    var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Volatile.Write(ref got, all);
    var watch = Stopwatch.StartNew();
    if (!send) Interlocked.Exchange(ref expected, bytes);
    await session.SendAsync(send ? Got : Send, BitConverter.GetBytes(bytes));   // "Got" from a says how much is coming; from b that it is there
    if (send) await PourAsync(session, bytes);
    await all.Task.WaitAsync(TimeSpan.FromMinutes(5));
    return watch.Elapsed.TotalSeconds;
}

// Seconds from the question who has the file until its last byte is here.
async Task<double> FileAsync(long bytes)
{
    var watch = Stopwatch.StartNew();
    await using var file = await member.Files.OpenAsync(new HiveFileId("sha256:" + new string('0', 64), bytes)) ?? throw new IOException("The other computer did not give the file.");
    var buffer = new byte[Piece];
    while (await file.ReadAsync(buffer) > 0) { }
    return watch.Elapsed.TotalSeconds;
}

async Task PingsAsync(string name, Task until)
{
    while (!until.IsCompleted)
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref pong, answer);
        var watch = Stopwatch.StartNew();
        await session.SendAsync(Ping, new byte[16]);
        await answer.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Note(name, watch.Elapsed.TotalMilliseconds);
        await Task.Delay(20);
    }
    await until;
}

static async Task PourAsync(SwarmSession to, long bytes)
{
    var piece = new byte[Piece];
    Random.Shared.NextBytes(piece);
    for (var left = bytes; left > 0; left -= Piece) await to.SendAsync(Data, piece.AsMemory(0, (int)Math.Min(left, Piece)), SwarmChannelKind.Bulk);
}

void Meet(SwarmSession s)
{
    s.ReserveRange(0x600, 0x6FF);
    s.Register(Ping, SwarmRole.Worker, m => s.SendAsync(Pong, m.Payload));
    s.Register(Pong, SwarmRole.Worker, _ => { met.TrySetResult(s); Volatile.Read(ref pong)?.TrySetResult(); return Task.CompletedTask; });
    s.Register(Data, SwarmRole.Worker, m =>
    {
        // The data can overtake the message that says how much comes: they use two channels. So both look at the sum, and one of them says so.
        Interlocked.Add(ref received, m.Payload.Length);
        return AllHereAsync(s);
    });
    s.Register(Got, SwarmRole.Worker, m =>
    {
        if (isA) { Volatile.Read(ref got)?.TrySetResult(); return Task.CompletedTask; }
        Interlocked.Exchange(ref expected, BitConverter.ToInt64(m.Payload));
        return AllHereAsync(s);
    });
    s.Register(Send, SwarmRole.Worker, m => { var bytes = BitConverter.ToInt64(m.Payload); _ = Task.Run(() => PourAsync(s, bytes)); return Task.CompletedTask; });
    s.Register(End, SwarmRole.Worker, _ => { ended.TrySetResult(); return Task.CompletedTask; });
    _ = Task.Run(async () =>
    {
        for (var i = 0; i < 500 && !s.Closed.IsCompleted; i++)   // the session starts after this method
        {
            try { await s.SendAsync(Ping, new byte[16]); return; } catch { await Task.Delay(10); }
        }
    });
}

Task AllHereAsync(SwarmSession s)
{
    var sum = Interlocked.Read(ref received);
    if (sum == 0 || Interlocked.CompareExchange(ref expected, 0, sum) != sum) return Task.CompletedTask;
    Interlocked.Exchange(ref received, 0);   // the next transfer begins after this one is reported
    if (isA) { Volatile.Read(ref got)?.TrySetResult(); return Task.CompletedTask; }
    return s.SendAsync(Got, new byte[8]);
}

sealed class FromMemory(long size) : HiveFileReader
{
    public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var n = (int)Math.Min(buffer.Length, size - offset);
        buffer.Span[..n].Fill((byte)(offset >> 18));
        return ValueTask.FromResult(n);
    }
}

record Pc(byte[] Public, byte[] Private);
record Bench(byte[] Root, byte[] Id, byte[] Registry, Pc[] Pcs);
