#:sdk Microsoft.NET.Sdk.Web
#:package SpawnDev.Hive@0.3.17
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
// A real phone in a hive with two devices here, over the internet: how soon do the others notice that it is gone, and how soon is it back? The phone is one of
// BrowserStack's. It loads the page /phone of SpawnDev.Hive.Demo from this computer (through BrowserStack's tunnel), and meets the others through the tracker of the hub.
//   dotnet run Tools/HivePhone.cs <wwwroot of the published demo> [steps=join,tab10,tab60,home60,lock60,offline10,offline40,airplane40] [phone="Samsung Galaxy S25;15.0"]
//   stayN     the page stays in front for N seconds: how often is the phone lost all the same?
//   tabN      another tab is in front for N seconds
//   homeN     the home screen is in front
//   lockN     the screen is off
//   offlineN  the phone has no network
//   commandN  runs the command line in HIVE_COMMAND (such as the restart of the tracker), then waits N seconds until the phone has to be there
//   airplaneN the phone is in airplane mode (not on Galaxy S22, S25, Pixel 8, 9, OnePlus 11R: BrowserStack refuses it. And "offline" stops the page's requests only, not WebRTC.)
// HIVE_RELAY=1: the two here connect through the tracker's TURN server only, so its restart ends every connection.
// Credentials: BROWSERSTACK_USERNAME and BROWSERSTACK_ACCESS_KEY, of this process or of this Windows user. BROWSERSTACK_LOCAL: the program of the tunnel. None of them is ever printed.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using SpawnDev.Hive.Membership;
using SpawnDev.RTC;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

// Notes in the page what .NET does there: the kind of each message with the tracker (never its text, it can carry credentials), the state of each connection, and when the page stood still.
const string Trace = """
    if (window.trace) return; const trace = window.trace = [], note = what => trace.push(Date.now() + ' ' + what);
    const ways = sdp => ' (' + ([...new Set([...(sdp ?? '').matchAll(/ typ (\w+)/g)].map(m => m[1]))].join(' ') || 'no candidates') + ')';
    const kind = d => { try { const m = JSON.parse(typeof d === 'string' ? d : new TextDecoder().decode(d));
        return m.action === 'turn_credentials' ? 'turn' : m.answer ? 'answer' + ways(m.answer.sdp) : m.offer ? 'offer' + ways(m.offer.sdp) : m.offers ? 'announce with ' + m.offers.length + ' offers' + ways(m.offers[0].offer.sdp) : 'announce'; } catch { return 'something'; } };
    let sockets = 0, links = 0;
    window.WebSocket = class extends WebSocket {
        constructor(...a) { super(...a); const n = ++sockets; note('socket ' + n + ' connects'); this.n = n;
            this.addEventListener('open', () => note('socket ' + n + ' open')); this.addEventListener('error', () => note('socket ' + n + ' error'));
            this.addEventListener('close', e => note('socket ' + n + ' closed ' + e.code)); this.addEventListener('message', e => note('socket ' + n + ' < ' + kind(e.data))); }
        send(d) { note('socket ' + this.n + ' > ' + kind(d) + (this.readyState === 1 ? '' : ' (state ' + this.readyState + ')')); super.send(d); } };
    window.RTCPeerConnection = class extends RTCPeerConnection {
        constructor(...a) { super(...a); const n = ++links; let role = '';
            this.addEventListener('connectionstatechange', () => note('link ' + n + ' ' + (this.localDescription?.type ?? '') + ' ' + this.connectionState)); } };
    for (const [on, names] of [[document, ['visibilitychange', 'freeze', 'resume']], [window, ['focus', 'blur', 'pageshow', 'pagehide', 'online', 'offline']]])
        for (const name of names) on.addEventListener(name, () => note('event ' + name + ' (' + document.visibilityState + (document.hasFocus() ? ', focus' : '') + ')'));
    navigator.connection?.addEventListener('change', () => note('event connection ' + navigator.connection.type + ' ' + navigator.connection.effectiveType));
    let last = Date.now(); setInterval(() => { const now = Date.now(); if (now - last > 3000) note('stood still for ' + ((now - last) / 1000).toFixed(1) + ' s, now ' + document.visibilityState); last = now; }, 500);
    """;
const string Tracker = "wss://hub.spawndev.com:44365/announce";
var root = Path.GetFullPath(args[0]);
SIPSorcery.LogFactory.Set(new RtcLog());   // before the first connection
var steps = (args.Length > 1 ? args[1] : "join,tab10,tab60,home60,lock60,offline10,offline40,airplane40").Split(',');
var phone = (args.Length > 2 ? args[2] : "Samsung Galaxy S25;15.0").Split(';');
if (!File.Exists(Path.Combine(root, "index.html"))) throw new FileNotFoundException("There is no index.html in " + root);

var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using var app = builder.Build();
var files = new PhysicalFileProvider(root);
app.UseStaticFiles(new StaticFileOptions { FileProvider = files, ServeUnknownFileTypes = true });
app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
await app.StartAsync();
var port = new Uri(app.Urls.First()).Port;

using var tunnel = await Tunnel.StartAsync(port);
await using var web = await Phone.StartAsync(phone[0], phone[1], tunnel.Name);
Console.WriteLine($"{phone[0]}, Android {phone[1]}, Hive {typeof(HiveMember).Assembly.GetName().Version}, Swarm {typeof(SwarmSession).Assembly.GetName().Version}, RTC here {typeof(RTCPeerConnectionConfig).Assembly.GetName().Version}");
await web.OpenAsync($"http://localhost:{port}/phone");
var key = "";
for (var i = 0; key.Length != 64; i++)
{
    if (i > 120) throw new TimeoutException("The page on the phone does not start.");
    await Task.Delay(1000);
    key = (await web.RunAsync("return document.querySelector('#key')?.innerText ?? ''")).GetString()!.Trim();
}

await web.RunAsync(Trace);

var crypto = new DotNetCrypto();
var owner = await SwarmKey.GenerateAsync(crypto);
var id = await SwarmKey.HiveIdAsync(crypto, owner.PublicKey);
SwarmKey[] keys = [await SwarmKey.GenerateAsync(crypto), await SwarmKey.GenerateAsync(crypto)];
var phoneKey = Convert.FromHexString(key);
var registry = (await SwarmRegistry.CreateSignedAsync(owner, id, 1, [.. keys.Select((k, i) => new SwarmMember(k.PublicKey, SwarmRole.Coordinator, (ushort)(90 - i * 10), "Here " + i, 1)), new SwarmMember(phoneKey, SwarmRole.Worker, 10, "Phone", 1)],
    [new SwarmOwner(owner.PublicKey, "root", 1)], [])).ToWire();
var here = new List<Here>();
var failed = false;
try
{
    foreach (var k in keys) here.Add(await Here.StartAsync(crypto, k, key, new HiveMembership(k, owner.PublicKey, id, registry, Tracker)));
    await Task.Delay(3000);
    foreach (var step in steps)
    {
        var name = step.TrimEnd("0123456789".ToCharArray());
        var seconds = step.Length > name.Length ? int.Parse(step[name.Length..]) : 0;
        var from = DateTimeOffset.UtcNow;
        try
        {
            if (name == "command")
            {
                var line = Environment.GetEnvironmentVariable("HIVE_COMMAND") ?? throw new InvalidOperationException("HIVE_COMMAND is not set.");
                using (var process = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh", [OperatingSystem.IsWindows() ? "/c" : "-c", line]))!)
                {
                    await process.WaitForExitAsync();
                    if (process.ExitCode != 0) throw new InvalidOperationException("HIVE_COMMAND ended with " + process.ExitCode);
                }
                var done = DateTimeOffset.UtcNow;
                Here.Trace("command done");
                for (var i = 1; i <= seconds; i++) { await Task.Delay(1000); if (i % 30 == 0) await web.AwakeAsync("stay"); }
                var gap = here.Any(h => h.Lost > from);
                Say(step, gap ? (here.Max(h => h.Lost) - from).TotalSeconds : null, gap ? await BackAsync(done, 180) : 0, gap ? "" : "nobody missed it");
                continue;
            }
            if (name == "join")
            {
                await web.RunAsync("const e = document.querySelector('#hive'); e.value = arguments[0]; e.dispatchEvent(new Event('change', { bubbles: true })); setTimeout(() => document.querySelector('#start').click(), 200);",
                    JsonSerializer.Serialize(new { Root = owner.PublicKey, Id = id, Registry = registry, Tracker }));
                Say("join", null, await BackAsync(from, 90), "");
                continue;
            }
            // A phone that is not there cannot be missed. The others look for it at least every two minutes.
            if (await BackAsync(from, 150) is null) throw new InvalidOperationException("the phone was not connected any more before this step");
            from = DateTimeOffset.UtcNow;
            await web.LeaveAsync(name);
            var away = DateTimeOffset.UtcNow;
            double? gone = null;
            while ((DateTimeOffset.UtcNow - away).TotalSeconds < seconds)
            {
                if (gone is null && here.All(h => h.Lost > from)) gone = (here.Max(h => h.Lost) - away).TotalSeconds;
                if ((int)(DateTimeOffset.UtcNow - away).TotalSeconds % 30 == 29) await web.AwakeAsync(name);   // a session with nothing to do ends
                await Task.Delay(100);
            }
            if (name == "stay")
            {
                var lost = here.Sum(h => h.Log.Count(l => l.At > from && l.What.StartsWith("lost")));
                Console.WriteLine($"PHONE {step,-11} lost {lost} times by the {here.Count} here, {(here.All(h => h.Sees > h.Lost) ? "there at the end" : "NOT there at the end")}");
                failed |= lost > 0;
                continue;
            }
            var back = DateTimeOffset.UtcNow;
            await web.ReturnAsync(name);
            var asked = (DateTimeOffset.UtcNow - back).TotalSeconds;
            await web.ShotAsync(step);
            // One that nobody missed is still there: it must be so for longer than the others need to notice.
            if (gone is null) await Task.Delay(8000);
            var missed = here.Any(h => h.Lost > from);
            if (missed && gone is null) gone = (here.Max(h => h.Lost) - away).TotalSeconds;   // by one of the two only, or not before it was back
            Say(step, gone, missed ? await BackAsync(back, 180) : 0, missed ? $"(BrowserStack took {asked:0.0} s to bring it back)" : "nobody missed it");
        }
        catch (Exception ex) { failed = true; Console.WriteLine($"FAILED {step}: {ex.Message}"); }
        finally { await TellAsync(from); }
    }
}
finally { foreach (var h in here) await h.DisposeAsync(); }
return failed ? 1 : 0;

void Say(string step, double? gone, double? back, string more)
{
    if (back is null) failed = true;
    Console.WriteLine(FormattableString.Invariant($"PHONE {step,-11} gone noticed after {(gone is { } g ? g.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s" : "-"),-7} back after {(back is { } b ? b.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s" : "MORE THAN THE LIMIT")}  {more}"));
}

// Seconds until both here have the phone: its last answer is newer than its last loss. One that never lost it has it all the time.
async Task<double?> BackAsync(DateTimeOffset since, int limit)
{
    while (!here.All(h => h.Sees > h.Lost))
    {
        if ((DateTimeOffset.UtcNow - since).TotalSeconds > limit) return null;
        await Task.Delay(50);
    }
    return Math.Max(0, (here.Max(h => h.Sees) - since).TotalSeconds);
}

// What the phone and the two here have noted since then, in seconds from there. The phone has a clock of its own.
async Task TellAsync(DateTimeOffset since)
{
    try
    {
        var text = await web.RunAsync("return [document.querySelector('#log').innerText + '\\n' + (window.trace ?? []).join('\\n'), Date.now()]");
        var off = text[1].GetInt64() - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var line in text[0].GetString()!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ', 2)).OrderBy(l => long.Parse(l[0])))
            if ((long.Parse(line[0]) - off - since.ToUnixTimeMilliseconds()) / 1000.0 is >= -1 and var at) Console.WriteLine(FormattableString.Invariant($"    {at,6:0.0}  phone: {line[1]}"));
    }
    catch (Exception ex) { Console.WriteLine("    the page does not answer: " + ex.Message); }
    foreach (var (at, what) in Here.Traced.Where(l => l.At >= since)) Console.WriteLine(FormattableString.Invariant($"    {(at - since).TotalSeconds,6:0.0}  here  : {what}"));
    for (var i = 0; i < here.Count; i++) foreach (var (at, what) in here[i].Log.Where(l => l.At >= since)) Console.WriteLine(FormattableString.Invariant($"    {(at - since).TotalSeconds,6:0.0}  here {i}: {what}"));
}

/// <summary>A device of the hive in this process: when it last heard from the phone, and when it lost it.</summary>
sealed class Here : IAsyncDisposable
{
    const ushort Ask = 0x600, Offer = 0x601;
    readonly string _phone;
    HiveMember? _member;
    long _sees, _lost;
    public DateTimeOffset Sees => new(Volatile.Read(ref _sees), TimeSpan.Zero);
    public DateTimeOffset Lost => new(Volatile.Read(ref _lost), TimeSpan.Zero);
    public ConcurrentQueue<(DateTimeOffset At, string What)> Log { get; } = new();

    static readonly bool RelayOnly = Environment.GetEnvironmentVariable("HIVE_RELAY") == "1";
    Here(string phone) => _phone = phone;

    void Note(string what) => Log.Enqueue((DateTimeOffset.UtcNow, what));
    /// <summary>What the WebRTC library of this process says, for both devices here. Without addresses.</summary>
    public static ConcurrentQueue<(DateTimeOffset At, string What)> Traced { get; } = new();
    public static void Trace(string what) => Traced.Enqueue((DateTimeOffset.UtcNow, what));

    public static async Task<Here> StartAsync(DotNetCrypto crypto, SwarmKey key, string phone, HiveMembership membership)
    {
        var here = new Here(phone);
        here._member = await HiveMember.StartAsync(crypto, membership, null, new HiveMemberOptions { OnSession = here.Meet, UseTrackerTurn = true, RtcConfig = RelayOnly ? new RTCPeerConnectionConfig { IceTransportPolicy = "relay" } : null, OnTurnWarning = w => here.Note("relay: " + w) });
        here._member.HandshakeFailed += f => here.Note($"connection failed: {f.Failure} {f.Detail}");
        return here;
    }

    void Meet(SwarmSession session)
    {
        var isPhone = Convert.ToHexString(session.PeerDevicePublicKey) == _phone;
        session.ReserveRange(0x600, 0x6FF);
        session.Register(Ask, SwarmRole.Worker, _ => session.SendAsync(Offer, new byte[4096]));
        session.Register(Offer, SwarmRole.Worker, async _ =>
        {
            if (!isPhone) return;
            Volatile.Write(ref _sees, DateTimeOffset.UtcNow.UtcTicks); Log.Enqueue((DateTimeOffset.UtcNow, "sees the phone"));
            var route = await session.GetSelectedRouteAsync(); Log.Enqueue((DateTimeOffset.UtcNow, "route: " + (route?.ToString() ?? "unknown")));   // this side's view: see the phone's own line too
        });
        _ = session.Closed.ContinueWith(reason =>
        {
            if (!isPhone) return;
            Volatile.Write(ref _lost, DateTimeOffset.UtcNow.UtcTicks); Log.Enqueue((DateTimeOffset.UtcNow, $"lost the phone ({reason.Result} {session.CloseDetail})"));
        });
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 500 && !session.Closed.IsCompleted; i++)   // the session starts after this method
            {
                try { await session.SendAsync(Ask, new byte[16]); return; } catch { await Task.Delay(10); }
            }
        });
    }

    public async ValueTask DisposeAsync() { if (_member is not null) await _member.DisposeAsync(); }
}

/// <summary>Takes what the WebRTC library here says about its connections. Addresses are cut: they are somebody's.</summary>
sealed partial class RtcLog : ILoggerFactory, ILogger
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\[?[0-9a-fA-F]*:[0-9a-fA-F:.]*:[0-9a-fA-F.]+\]?|\d+\.\d+\.\d+\.\d+")] private static partial System.Text.RegularExpressions.Regex Address();
    static readonly string[] Wanted = ["connected", "failed", "timed out", "disconnected", "nominated", "DTLS", "SCTP transport", "Create Permissions", "closed", "rejected"];
    public ILogger CreateLogger(string name) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
    public IDisposable? BeginScope<T>(T state) where T : notnull => null;
    public bool IsEnabled(LogLevel level) => level >= LogLevel.Debug;
    public void Log<T>(LogLevel level, EventId id, T state, Exception? error, Func<T, Exception?, string> format)
    {
        if (level < LogLevel.Debug) return;
        var text = format(state, error);
        if (level >= LogLevel.Warning || Wanted.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase))) Here.Trace(Address().Replace(text, "ADDRESS"));
    }
}

static class Secret
{
    public static string Of(string name) => (Environment.GetEnvironmentVariable(name) ?? (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null)) is { Length: > 0 } value
        ? value : throw new InvalidOperationException(name + " is not set.");
}

/// <summary>Chrome on a real phone at BrowserStack, driven over WebDriver.</summary>
sealed class Phone : IAsyncDisposable
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(4) };
    string? _session, _page, _other;

    public static async Task<Phone> StartAsync(string device, string version, string tunnel)
    {
        var phone = new Phone();
        phone._http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Secret.Of("BROWSERSTACK_USERNAME")}:{Secret.Of("BROWSERSTACK_ACCESS_KEY")}")));
        try
        {
            var options = new Dictionary<string, object>
            {
                ["deviceName"] = device, ["osVersion"] = version, ["realMobile"] = "true", ["local"] = "true", ["localIdentifier"] = tunnel,
                ["buildName"] = "WebRTC", ["sessionName"] = "Phone in the background", ["idleTimeout"] = 300,
            };
            var answer = await phone.HubAsync(HttpMethod.Post, "session", new { capabilities = new { alwaysMatch = new Dictionary<string, object> { ["browserName"] = "chrome", ["bstack:options"] = options } } });
            phone._session = answer.GetProperty("sessionId").GetString();
            await phone.PostAsync("timeouts", new { script = 60_000, pageLoad = 180_000 });
            return phone;
        }
        catch { await phone.DisposeAsync(); throw; }
    }

    Task<JsonElement> HubAsync(HttpMethod method, string path, object? body) => SendAsync(method, "https://hub-cloud.browserstack.com/wd/hub/" + path, body);
    Task<JsonElement> PostAsync(string path, object body) => HubAsync(HttpMethod.Post, $"session/{_session}/{path}", body);

    async Task<JsonElement> SendAsync(HttpMethod method, string address, object? body)
    {
        using var request = new HttpRequestMessage(method, address) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var what = address.Split('/')[^1];
        JsonElement all;
        try { all = JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { throw new InvalidOperationException($"BrowserStack answered {(int)response.StatusCode} to {what}: {text[..Math.Min(text.Length, 300)]}"); }
        var value = all.ValueKind == JsonValueKind.Object && all.TryGetProperty("value", out var v) ? v : all;
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{what}: {(value.ValueKind == JsonValueKind.Object && value.TryGetProperty("message", out var m) ? m.GetString()!.Split('\n')[0] : text[..Math.Min(text.Length, 300)])}");
        return value;
    }

    public async Task OpenAsync(string address) { await PostAsync("url", new { url = address }); _page = (await HubAsync(HttpMethod.Get, $"session/{_session}/window", null)).GetString(); }
    public Task<JsonElement> RunAsync(string script, params object[] arguments) => PostAsync("execute/sync", new { script, args = arguments });
    Task KeyAsync(int code) => PostAsync("appium/device/press_keycode", new { keycode = code });
    Task NetworkAsync(string profile) => SendAsync(HttpMethod.Put, $"https://api.browserstack.com/automate/sessions/{_session}/update_network.json", new { networkProfile = profile });

    public async Task LeaveAsync(string how)
    {
        switch (how)
        {
            case "stay": break;
            case "tab":
                _other = (await PostAsync("window/new", new { type = "tab" })).GetProperty("handle").GetString();
                await PostAsync("window", new { handle = _other });
                break;
            case "home": await KeyAsync(3); break;
            case "lock": await KeyAsync(26); break;   // the power key: "lock" itself wakes the phone again at once
            case "offline": await NetworkAsync("no-network"); break;
            case "airplane": await NetworkAsync("airplane-mode"); break;
            default: throw new ArgumentException("There is no step " + how);
        }
    }

    public async Task ReturnAsync(string how)
    {
        switch (how)
        {
            case "tab":
                await HubAsync(HttpMethod.Delete, $"session/{_session}/window", null);
                await PostAsync("window", new { handle = _page });
                break;
            case "home" or "lock":
                await KeyAsync(224);   // wake: the screen goes off by itself after a while
                if (how == "lock") await PostAsync("appium/device/unlock", new { });
                await PostAsync("appium/device/activate_app", new { appId = "com.android.chrome" });
                break;
            default: await NetworkAsync("reset"); break;
        }
    }

    /// <summary>A picture of the screen, in the folder HIVE_SHOTS.</summary>
    public async Task ShotAsync(string name)
    {
        if (Environment.GetEnvironmentVariable("HIVE_SHOTS") is not { Length: > 0 } folder) return;
        var picture = await HubAsync(HttpMethod.Get, $"session/{_session}/screenshot", null);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}-{DateTime.Now:HHmmss}.png"), Convert.FromBase64String(picture.GetString()!));
    }

    /// <summary>Says something to the session without touching the page.</summary>
    public async Task AwakeAsync(string how)
    {
        // "stay" is somebody who uses the phone: its screen stays on. One request that fails does not end a run of an hour.
        try { if (how == "stay") await KeyAsync(224); else await HubAsync(HttpMethod.Get, $"session/{_session}/timeouts", null); }
        catch (Exception ex) when (how == "stay") { Console.WriteLine($"    {DateTime.Now:HH:mm:ss} BrowserStack: {ex.Message}"); }
        await Task.Delay(1000);
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null) try { await HubAsync(HttpMethod.Delete, "session/" + _session, null); } catch (Exception) { }   // it ends by itself after five idle minutes
        _http.Dispose();
    }
}

/// <summary>BrowserStack's tunnel: the phone sees one port of this computer as its own localhost, and nothing else of it.</summary>
sealed class Tunnel : IDisposable
{
    readonly Process _process;
    public string Name { get; } = "hive-" + Guid.NewGuid().ToString("N")[..8];

    Tunnel(int port, TaskCompletionSource ready)
    {
        var key = Secret.Of("BROWSERSTACK_ACCESS_KEY");
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("BROWSERSTACK_LOCAL") ?? @"D:\users\tj\Tools\BrowserStackLocal\BrowserStackLocal.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "--key", key, "--local-identifier", Name, "--only-automate", "--only", $"localhost,{port},0" }) info.ArgumentList.Add(argument);
        var said = new StringBuilder();
        _process = new Process { StartInfo = info, EnableRaisingEvents = true };
        void Hear(string? line) { if (line is null) return; lock (said) said.AppendLine(line); if (line.Contains("You can now access your local server")) ready.TrySetResult(); }
        _process.OutputDataReceived += (_, e) => Hear(e.Data);
        _process.ErrorDataReceived += (_, e) => Hear(e.Data);
        _process.Exited += (_, _) => { lock (said) ready.TrySetException(new InvalidOperationException("The tunnel has ended: " + said.ToString().Replace(key, "***"))); };
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public static async Task<Tunnel> StartAsync(int port)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tunnel = new Tunnel(port, ready);
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(60)); return tunnel; }
        catch { tunnel.Dispose(); throw; }
    }

    public void Dispose() { if (!_process.HasExited) _process.Kill(entireProcessTree: true); _process.Dispose(); }
}
