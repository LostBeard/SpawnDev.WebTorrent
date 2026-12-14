using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using SpawnDev;
using SpawnDev.AsyncFileSystem;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.WebTorrent;
using SpawnDev.WebTorrent.Demo;

Console.WriteLine($"[SpawnDev.WebTorrent.Demo] Build: {BuildTimestamp.Value}");

var builder = WebAssemblyHostBuilder.CreateDefault(args);

// SpawnJSRuntime handles all JavaScript interop (required for SpawnDev.SpawnJS)
builder.Services.AddSpawnJSRuntime();

// Cross-platform crypto for Ed25519 signing (BEP 44)
builder.Services.AddPlatformCrypto();

// Async file system for persistent storage (OPFS in browser)
builder.Services.AddAsyncFileSystem();

// Service worker stream handler for media streaming (implements IAsyncBackgroundService)
builder.Services.AddSingleton<ServiceWorkerStreamHandler>();

// WebTorrent client - uses RtcPeer (SpawnDev.RTC) for WebRTC, OPFS for persistence, SW streaming
builder.Services.AddSingleton<WebTorrentClient>(sp =>
{
    var asyncFs = sp.GetService<IAsyncFS>();
    var streamHandler = sp.GetService<ServiceWorkerStreamHandler>();
    var client = new WebTorrentClient(new WebTorrentClientOptions
    {
        AsyncFileSystem = asyncFs,
        StreamHandler = streamHandler,
        // 🔴 NO ContentFiles / ResumeRestoredTorrents WHILE THIS SHARES "webtorrent/" WITH THE OTHER DEMOS. Every
        // lostbeard.github.io page is one origin with one OPFS: the ILGPU.ML demo keeps its model torrents under
        // webtorrent/ in the piece layout. Migrating them would delete the pieces that demo reads (it re-downloads
        // GBs), and resuming them would seed its models from this tab. Both come back with a storage root of our own.
    });
    // InitStorageAsync, not RestoreFromStorageAsync: it restores, migrates the layout, and makes every later
    // AddAsync wait for that, so an add that beats the restore cannot re-download a cached torrent.
    _ = client.InitStorageAsync();
    return client;
});

// Register BrowserTests for test discovery via Tests.razor UnitTestsView
builder.Services.AddSingleton<BrowserTests>();

builder.Services.AddSingleton(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

var host = builder.Build();

await host.Services.StartBackgroundServices();

await host.RunAsync();
