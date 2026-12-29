#:sdk Microsoft.NET.Sdk.Web
#:package SpawnDev.Hive@0.3.15
#:package SpawnDev.RTC.Server@2.5.26
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property AllowUnsafeBlocks=true
// How a hive feels: the time until devices see each other, and how fast data moves. Each device is a process of its own, connected over real WebRTC.
// "Sees" = the connection is up AND the other one has answered a question over it (4 KB, as an app asks for the other device's offers).
//   dotnet run Tools/HiveBench.cs [rounds=3] [tracker url = one in this process] [seconds a device is frozen = 40]
// Output: lines "BENCH <name> <value> <unit>". To measure other versions change the package lines above (_shards/tools/hivebench.sh does it on a copy).
//   connect-2    a second device starts while the first is there: until both see each other
//   start-5      five devices start in the same moment: until everybody sees everybody
//   join-5th     a fifth device starts while four are there: until it sees all, and all see it
//   restart-5th  it is closed (says goodbye) and started again: the same
//   frozen-gone  it is stopped by the system, as a phone stops a page in the background: until all others have noticed
//   frozen-back  it is let go on: until it sees all, and all see it
//   dead-line    frozen again, and its line to the tracker dies meanwhile without a word, as after a change of the network: until it is let go on and all is as before
//   bulk         64 MB from one device to another
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using SpawnDev.Hive.Membership;
using SpawnDev.RTC;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

const int Devices = 5, Bulk = 64_000_000, Piece = 256 * 1024;
var crypto = new DotNetCrypto();
if (args is ["member"]) { await MemberAsync(); return 0; }

var rounds = args.Length > 0 ? int.Parse(args[0]) : 3;
var frozen = args.Length > 2 ? int.Parse(args[2]) : 40;
WebApplication? app = null;
var tracker = args.Length > 1 && args[1].StartsWith("ws") ? args[1] : null;
if (tracker is null)
{
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    app = builder.Build();
    app.UseWebSockets();
    app.UseRtcSignaling("/announce");
    await app.StartAsync();
    tracker = app.Urls.First().Replace("http", "ws") + "/announce";
}
using var way = app is null ? null : new Way(new Uri(tracker).Port);   // the last device goes through it to the tracker
Console.WriteLine($"Hive {typeof(HiveMember).Assembly.GetName().Version}, Swarm {typeof(SwarmSession).Assembly.GetName().Version}, RTC {typeof(RTCPeerConnectionConfig).Assembly.GetName().Version}, tracker {tracker}");

var devices = new List<Device>();
var values = new Dictionary<string, List<double>>();
var failed = 0;
try
{
    for (var i = 0; i < Devices; i++) devices.Add(await Device.StartAsync());
    for (var round = 0; round < rounds; round++)
    {
        // A new hive each round: another room, no memory of the one before.
        var root = await SwarmKey.GenerateAsync(crypto);
        var id = await SwarmKey.HiveIdAsync(crypto, root.PublicKey);
        var registry = await SwarmRegistry.CreateSignedAsync(root, id, 1, [.. devices.Select((d, i) => new SwarmMember(d.Key, SwarmRole.Coordinator, (ushort)(90 - i * 10), "Device " + i, 1))],
            [new SwarmOwner(root.PublicKey, "root", 1)], []);
        var (first, second, last) = (devices[0], devices[1], devices[^1]);
        foreach (var d in devices) d.Say("hive " + JsonSerializer.Serialize(new Hive(root.PublicKey, id, registry.ToWire(), d == last && way is not null ? way.Url : tracker)));

        first.Say("start"); await Task.Delay(2000);
        await MeasureAsync("connect-2", () => second.Say("start"), since => first.Sees(second, since) && second.Sees(first, since));
        await MeasureAsync("bulk", () => first.Say($"send {second.Id} {Bulk}"), since => second.Got(since), seconds => (Bulk / 1e6 / seconds, "MB/s"));
        await AllStopAsync();
        await MeasureAsync("start-5", () => devices.ForEach(d => d.Say("start")), since => devices.All(a => devices.All(b => a == b || a.Sees(b, since))));
        last.Say("stop"); await last.StoppedAsync(); await Task.Delay(3000);
        await MeasureAsync("join-5th", () => last.Say("start"), since => Around(last, since));
        last.Say("stop"); await last.StoppedAsync();
        await MeasureAsync("restart-5th", () => last.Say("start"), since => Around(last, since));
        if (round == 0)   // it takes a minute, and hardly differs from one time to the next
        {
            var from = Stopwatch.StartNew();
            await MeasureAsync("frozen-gone", last.Freeze, since => devices.All(d => d == last || d.Lost(last, since)));
            if (TimeSpan.FromSeconds(frozen) - from.Elapsed is { Ticks: > 0 } rest) await Task.Delay(rest);
            await MeasureAsync("frozen-back", last.GoOn, since => Around(last, since), limit: 200);
            if (way is not null)
            {
                last.Freeze(); way.Swallow();
                await Task.Delay(TimeSpan.FromSeconds(frozen));
                await MeasureAsync("dead-line", last.GoOn, since => Around(last, since), limit: 120, atLeast: true);
            }
        }
        await AllStopAsync();
    }
}
finally
{
    foreach (var d in devices) d.Dispose();
    if (app is not null) await app.DisposeAsync();
}
foreach (var (name, all) in values) Console.WriteLine(FormattableString.Invariant($"BENCH {name} {all.Order().ElementAt(all.Count / 2):0.00} {(name == "bulk" ? "MB/s" : "s")}   (of {all.Count}: {string.Join(" ", all.Select(v => v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))})"));
return failed == 0 ? 0 : 1;

bool Around(Device x, long since) => devices.All(d => d == x || d.Sees(x, since) && x.Sees(d, since));

async Task AllStopAsync() { foreach (var d in devices) d.Say("stop"); foreach (var d in devices) await d.StoppedAsync(); }

async Task MeasureAsync(string name, Action begin, Func<long, bool> done, Func<double, (double, string)>? value = null, int limit = 90, bool atLeast = false)
{
    var since = DateTime.UtcNow.Ticks; var watch = Stopwatch.StartNew();
    begin();
    while (!done(since))
    {
        if (watch.Elapsed.TotalSeconds > limit && atLeast) { Console.WriteLine($"  {name}: NOT within {limit} s, counted as {limit}"); break; }
        if (watch.Elapsed.TotalSeconds > limit) { Console.WriteLine($"FAILED {name}: not within {limit} s"); failed++; return; }
        await Task.Delay(5);
    }
    var seconds = watch.Elapsed.TotalSeconds;
    var (v, unit) = value?.Invoke(seconds) ?? (seconds, "s");
    Console.WriteLine(FormattableString.Invariant($"  {name} {v:0.00} {unit}"));
    if (!values.TryGetValue(name, out var list)) values[name] = list = [];
    list.Add(v);
}

// One device: takes commands on its input, and says on its output what it sees.
async Task MemberAsync()
{
    var key = await SwarmKey.GenerateAsync(crypto);
    var gate = new object();
    void Tell(string line) { lock (gate) Console.WriteLine("@" + line); }
    Tell("key " + Convert.ToHexString(key.PublicKey));
    HiveMember? member = null; Hive? hive = null;
    var sessions = new ConcurrentDictionary<string, SwarmSession>();
    const ushort Ask = 0x600, Offer = 0x601, Data = 0x602;

    void Meet(SwarmSession session)
    {
        var peer = Convert.ToHexString(session.PeerDevicePublicKey);
        long got = 0;
        session.ReserveRange(0x600, 0x6FF);
        session.Register(Ask, SwarmRole.Worker, _ => session.SendAsync(Offer, new byte[4096]));
        session.Register(Offer, SwarmRole.Worker, _ => { sessions[peer] = session; Tell("sees " + peer); return Task.CompletedTask; });
        session.Register(Data, SwarmRole.Worker, m => { if ((got += m.Payload.Length) >= Bulk) { got = 0; Tell("got"); } return Task.CompletedTask; });
        _ = session.Closed.ContinueWith(_ => { if (sessions.TryRemove(new(peer, session))) Tell("lost " + peer); });
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 500 && !session.Closed.IsCompleted; i++)   // the session starts after this method
            {
                try { await session.SendAsync(Ask, new byte[16]); return; } catch { await Task.Delay(10); }
            }
        });
    }

    while (await Console.In.ReadLineAsync() is { } line)
    {
        var word = line.Split(' ', 2);
        try
        {
            switch (word[0])
            {
                case "hive": hive = JsonSerializer.Deserialize<Hive>(word[1]); break;
                case "start":
                    member = await HiveMember.StartAsync(crypto, new HiveMembership(key, hive!.Root, hive.Id, hive.Registry, hive.Tracker), null,
                        new HiveMemberOptions { OnSession = Meet, RtcConfig = new RTCPeerConnectionConfig { IceServers = [] } });
                    break;
                case "stop":
                    if (member is not null) await member.DisposeAsync();
                    member = null; sessions.Clear(); Tell("stopped");
                    break;
                case "send":
                    var to = word[1].Split(' '); var piece = new byte[Piece];
                    var session = sessions[to[0]];
                    _ = Task.Run(async () => { for (var left = long.Parse(to[1]); left > 0; left -= piece.Length) await session.SendAsync(Data, left < piece.Length ? new byte[left] : piece, SwarmChannelKind.Bulk); });
                    break;
            }
        }
        catch (Exception ex) { Tell("error " + ex.Message.ReplaceLineEndings(" ")); }
    }
    if (member is not null) await member.DisposeAsync();
}

record Hive(byte[] Root, byte[] Id, byte[] Registry, string Tracker);

/// <summary>The process of one device, seen from here.</summary>
sealed class Device : IDisposable
{
    readonly Process _process;
    readonly ConcurrentDictionary<string, long> _sees = new(), _lost = new();
    readonly TaskCompletionSource<byte[]> _key = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly SemaphoreSlim _stopped = new(0);
    long _got;
    bool _isFrozen;

    public byte[] Key { get; private set; } = [];
    public string Id => Convert.ToHexString(Key);

    Device()
    {
        _process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "member") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false })!;
        _process.OutputDataReceived += (_, e) => { if (e.Data is ['@', ..] line) Heard(line[1..].Split(' ', 2)); };
        _process.BeginOutputReadLine();
    }

    public static async Task<Device> StartAsync() { var d = new Device(); d.Key = await d._key.Task.WaitAsync(TimeSpan.FromSeconds(30)); return d; }

    void Heard(string[] word)
    {
        var now = DateTime.UtcNow.Ticks;
        switch (word[0])
        {
            case "key": _key.TrySetResult(Convert.FromHexString(word[1])); break;
            case "sees": _sees[word[1]] = now; break;
            case "lost": _lost[word[1]] = now; break;
            case "got": Volatile.Write(ref _got, now); break;
            case "stopped": _stopped.Release(); break;
            case "error": Console.WriteLine("  a device says: " + word[1]); break;
        }
    }

    public void Say(string line) { _process.StandardInput.WriteLine(line); _process.StandardInput.Flush(); }
    /// <summary>Since then the other one has answered, and was not lost again.</summary>
    public bool Sees(Device other, long since) => _sees.TryGetValue(other.Id, out var at) && at >= since && !(_lost.TryGetValue(other.Id, out var lost) && lost > at);
    public bool Lost(Device other, long since) => _lost.TryGetValue(other.Id, out var at) && at >= since;
    public bool Got(long since) => Volatile.Read(ref _got) >= since;
    public async Task StoppedAsync() { if (!await _stopped.WaitAsync(TimeSpan.FromSeconds(30))) throw new TimeoutException("a device does not stop"); while (_stopped.Wait(0)) { } }

    public void Freeze() { _isFrozen = true; Signal(true); }
    public void GoOn() { _isFrozen = false; Signal(false); }
    void Signal(bool stop)
    {
        if (OperatingSystem.IsWindows()) { var status = stop ? NtSuspendProcess(_process.Handle) : NtResumeProcess(_process.Handle); if (status != 0) throw new InvalidOperationException($"status {status:X}"); }
        else Process.Start("kill", $"-{(stop ? "STOP" : "CONT")} {_process.Id}")!.WaitForExit();
    }
    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(nint process);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(nint process);

    public void Dispose()
    {
        try { if (_isFrozen) GoOn(); _process.StandardInput.Close(); if (!_process.WaitForExit(5000)) _process.Kill(); } catch { }
        _process.Dispose();
    }
}

/// <summary>A way to the tracker that can go dead: nothing passes any more on the connections there are, and nobody is told. New ones work.</summary>
sealed class Way : IDisposable
{
    sealed class Line { public volatile bool Dead; }
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly ConcurrentBag<Line> _lines = [];
    readonly int _port;
    public string Url { get; }

    public Way(int port)
    {
        _port = port; _listener.Start();
        Url = $"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/announce";
        _ = Task.Run(async () => { try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { } });
    }

    public void Swallow() { foreach (var line in _lines) line.Dead = true; }

    async Task ServeAsync(TcpClient near)
    {
        var line = new Line(); _lines.Add(line);
        var far = new TcpClient();
        try { await far.ConnectAsync(IPAddress.Loopback, _port); } catch (SocketException) { near.Dispose(); return; }
        await Task.WhenAny(PumpAsync(near, far), PumpAsync(far, near));
        if (line.Dead) return;   // whoever still holds it is not told
        near.Dispose(); far.Dispose();

        async Task PumpAsync(TcpClient from, TcpClient to)
        {
            try { var buffer = new byte[16384]; int n; while ((n = await from.GetStream().ReadAsync(buffer)) > 0) if (!line.Dead) await to.GetStream().WriteAsync(buffer.AsMemory(0, n)); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    public void Dispose() => _listener.Dispose();
}
