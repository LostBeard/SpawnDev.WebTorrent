using SpawnDev.UnitTesting;
using SpawnDev.WebTorrent;
using SpawnDev.WebTorrent.Storage;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// Abstract base class for shared WebTorrent tests.
/// Runs identically in browser (Blazor WASM via UnitTestsView) and desktop (via ConsoleRunner).
/// Concrete subclasses provide the WebTorrentClient via DI constructor.
/// All tests use [TestMethod] from SpawnDev.UnitTesting — real data, real hashing, no mocks.
/// </summary>
public abstract partial class WebTorrentTestBase
{
    protected WebTorrentClient Client { get; }

    protected WebTorrentTestBase(WebTorrentClient client)
    {
        Client = client;
    }

    /// <summary>
    /// Whether PlaywrightMultiTest serves this page (always true on desktop), with ServerApp and the desktop seeder beside it. Tools/TestSite.cs serves the same
    /// page for browsers that cannot be started here, such as an iPhone at BrowserStack: the computer is somebody else's then, and the tracker is that server's.
    /// </summary>
    protected static bool AtHome => !OperatingSystem.IsBrowser() || SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Get<string>("location.port") == "5562";

    /// <summary>The tracker of the test run, on no one else's network. The public demo has none beside it (GitHub Pages), so there it is our hub.</summary>
    protected static string TestTracker => AtHome ? "ws://localhost:5561/announce"
        : SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Get<string>("location.host") is var host && host.EndsWith(".github.io") ? "wss://hub.spawndev.com:44365/announce" : $"wss://{host}/announce";

    /// <summary>Whether the browser says it is <paramref name="name"/>, for what a browser does differently from the others. Chrome says it is Safari too.</summary>
    protected static bool BrowserIs(string name) => OperatingSystem.IsBrowser() && SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Get<string>("navigator.userAgent") is { } agent
        && agent.Contains(name) && (name != "Safari" || !agent.Contains("Chrome"));

    /// <summary>Generate deterministic test data with a seeded Random.</summary>
    protected static byte[] MakeDeterministicData(int size, int seed = 42)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Create a fresh client for isolated tests (no OPFS, no peer factory).</summary>
    protected static WebTorrentClient CreateIsolatedClient()
    {
        return new WebTorrentClient();
    }
}
