#:package Microsoft.Playwright@1.63.0
#:package SpawnDev.WebTorrent@4.2.19
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
// Off-network WebTorrent probe: a DESKTOP SpawnDev.WebTorrent seeder here (our LAN, SipSorcery WebRTC, hub.spawndev.com tracker
// with its TURN credentials) seeds random bytes nobody else has (no web seed), and browsers open the PUBLIC demo with
// ?magnet=... and download it peer to peer. Done = every piece SHA-verified by the downloader.
// Usage: dotnet run Tools/BrowserStackWebTorrentProbe.cs <baseUrl> [remoteCount=2] [sizeMB=16]
//   baseUrl: https://lostbeard.github.io/SpawnDev.WebTorrent/ (BrowserStack browsers) or a local http://127.0.0.1:port/ (remoteCount=0:
//   one local headless Chrome instead, to check a build before it is deployed). Credentials: BROWSERSTACK_USERNAME / _ACCESS_KEY.
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Playwright;
using SpawnDev.WebTorrent;

static string? Env(string n) => Environment.GetEnvironmentVariable(n) ?? Environment.GetEnvironmentVariable(n, EnvironmentVariableTarget.User);
var baseUrl = args[0].EndsWith('/') ? args[0] : args[0] + "/";
int remotes = args.Length > 1 ? int.Parse(args[1]) : 2;
int sizeMb = args.Length > 2 ? int.Parse(args[2]) : 16;
string? user = null, key = null;
if (remotes > 0)
{
    user = Env("BROWSERSTACK_USERNAME") ?? throw new Exception("BROWSERSTACK_USERNAME is not set");
    key = Env("BROWSERSTACK_ACCESS_KEY") ?? throw new Exception("BROWSERSTACK_ACCESS_KEY is not set");
}
const string Hub = "wss://hub.spawndev.com:44365/announce";
var clock = Stopwatch.StartNew();
var timeline = new System.Collections.Concurrent.ConcurrentQueue<string>();
if (remotes == 0)
{
    // Local timeline mode: the seeder's and the browser's logs on one clock.
    WebTorrentClient.VerboseLogging = true;
    var original = Console.Out;
    Console.SetOut(new TimelineWriter(original, clock, timeline));
}

await using var seeder = new WebTorrentClient(new WebTorrentClientOptions
{
    UseTrackerTurnCredentials = true, DefaultTrackers = new[] { Hub }, EnableDht = false, EnableLsd = false,
});
var data = new byte[sizeMb * 1024 * 1024];
Random.Shared.NextBytes(data);
var seed = await seeder.SeedAsync($"p2p-probe-{Guid.NewGuid().ToString("N")[..8]}.bin", data, new TorrentCreatorOptions { Trackers = new[] { Hub }, HashAlgorithm = "SHA-1" });
var magnet = seed.ComputedMagnetUri;
Console.WriteLine($"desktop seeder: {seed.Name}, {sizeMb} MB, {seed.PieceCount} pieces, {seed.InfoHash}");

using var pw = await Playwright.CreateAsync();
var browsers = new List<IBrowser>();
var pages = new List<(string Name, IPage Page)>();
var sw = Stopwatch.StartNew();
try
{
    var url = $"{baseUrl}torrents?magnet={Uri.EscapeDataString(magnet)}" + (remotes == 0 ? "&verbose=1" : "");
    if (remotes == 0)
    {
        var b = await pw.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = "chrome", Headless = true });
        browsers.Add(b);
        var p = await b.NewPageAsync();
        p.Console += (_, m) => timeline.Enqueue($"{clock.Elapsed.TotalSeconds,7:0.000} [browser] {m.Text}");
        timeline.Enqueue($"{clock.Elapsed.TotalSeconds,7:0.000} [probe] page open");
        await p.GotoAsync(url);
        pages.Add(("local Chrome", p));
    }
    var v = typeof(IPlaywright).Assembly.GetName().Version!;
    foreach (var (os, ver) in new[] { ("OS X", "Golden Gate"), ("Windows", "11"), ("OS X", "Sonoma"), ("Windows", "10") }.Take(remotes))
    {
        var caps = new Dictionary<string, object?>
        {
            ["browser"] = "chrome", ["browser_version"] = "latest", ["os"] = os, ["os_version"] = ver,
            ["name"] = $"SpawnDev.WebTorrent off-network P2P {os} {ver}", ["build"] = "WebTorrent P2P " + DateTime.Now.ToString("yyyy-MM-dd"),
            ["browserstack.username"] = user, ["browserstack.accessKey"] = key,
            ["client.playwrightVersion"] = $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}",
        };
        var endpoint = "wss://cdp.browserstack.com/playwright?caps=" + Uri.EscapeDataString(JsonSerializer.Serialize(caps));
        Console.WriteLine($"connecting BrowserStack {os} {ver}...");
        var b = await pw.Chromium.ConnectAsync(endpoint, new BrowserTypeConnectOptions { Timeout = 180000 });
        browsers.Add(b);
        var p = await (await b.NewContextAsync()).NewPageAsync();
        await p.GotoAsync(url, new PageGotoOptions { Timeout = 120000 });
        pages.Add(($"BrowserStack {os} {ver} (Chrome {b.Version})", p));
    }

    var done = new Dictionary<string, double>();
    var firstByte = new Dictionary<string, double>();
    var last = new Dictionary<string, string>();
    var until = DateTime.UtcNow.AddSeconds(240);
    while (done.Count < pages.Count && DateTime.UtcNow < until)
    {
        foreach (var (n, p) in pages)
        {
            if (done.ContainsKey(n)) continue;
            string json;
            try { json = await p.EvaluateAsync<string>("() => JSON.stringify(window.webTorrentDemoState ?? null)") ?? "null"; }
            catch (PlaywrightException) { continue; } // first visit reloads once for the service worker
            var st = JsonDocument.Parse(json).RootElement;
            if (st.ValueKind != JsonValueKind.Object) { last[n] = "no state yet"; continue; }
            var t = st.GetProperty("torrents").EnumerateArray().FirstOrDefault(x => x.GetProperty("infoHash").GetString() == seed.WireInfoHashHex);
            if (t.ValueKind != JsonValueKind.Object) { last[n] = "torrent not added yet"; continue; }
            last[n] = $"{t.GetProperty("progress").GetDouble():P0}, peers {t.GetProperty("peers").GetInt32()}, v{st.GetProperty("version").GetString()}";
            if (t.GetProperty("downloaded").GetInt64() > 0 && !firstByte.ContainsKey(n)) firstByte[n] = sw.Elapsed.TotalSeconds;
            if (t.GetProperty("done").GetBoolean()) done[n] = sw.Elapsed.TotalSeconds;
        }
        await Task.Delay(1000);
    }
    Console.WriteLine();
    foreach (var (n, _) in pages)
        Console.WriteLine(done.TryGetValue(n, out var s)
            ? $"{n}: DONE, {sizeMb} MB verified; first byte at {firstByte.GetValueOrDefault(n):0.0} s, done at {s:0.0} s: transfer {sizeMb / Math.Max(0.1, s - firstByte.GetValueOrDefault(n)):0.0} MB/s"
            : $"{n}: NOT DONE after 240 s ({(last.TryGetValue(n, out var l) ? l : "nothing")})");
    Console.WriteLine($"desktop seeder: uploaded {seed.Uploaded / 1048576.0:0.0} MB, {seed.NumPeers} peer(s) connected");
    if (done.Count < pages.Count) Environment.ExitCode = 1;
}
catch (Exception ex)
{
    var msg = ex.ToString();
    if (key != null) msg = msg.Replace(key, "***").Replace(Uri.EscapeDataString(key), "***");
    if (user != null) msg = msg.Replace(user, "<user>").Replace(Uri.EscapeDataString(user), "<user>");
    Console.WriteLine("PROBE FAILED: " + msg);
    Environment.ExitCode = 1;
}
finally
{
    foreach (var b in browsers) { try { await b.CloseAsync(); } catch { } }
    if (remotes == 0)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "timeline.log");
        File.WriteAllLines("timeline.log", timeline.OrderBy(l => l));
        Console.Error.WriteLine($"timeline: {Path.GetFullPath("timeline.log")} ({timeline.Count} lines)");
    }
}

sealed class TimelineWriter(TextWriter inner, Stopwatch clock, System.Collections.Concurrent.ConcurrentQueue<string> sink) : TextWriter
{
    public override System.Text.Encoding Encoding => inner.Encoding;
    public override void WriteLine(string? value) { sink.Enqueue($"{clock.Elapsed.TotalSeconds,7:0.000} [seeder] {value}"); inner.WriteLine(value); }
    public override void Write(char value) => inner.Write(value);
}
