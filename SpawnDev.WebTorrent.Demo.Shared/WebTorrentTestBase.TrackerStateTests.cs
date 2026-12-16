using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>A tracker that cannot be reached is told apart from one that has not answered yet.</summary>
/// <remarks>
/// Found 2026-12-15: in a BrowserStack Live session whose proxy stripped WebSocket upgrades, the demo showed "---" for every tracker,
/// the same as while connecting, so a blocked network looked like a torrent with no peers.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    [TestMethod(Timeout = 60000)]
    public async Task Torrent_TrackerConnectionState_UnreachableTrackerIsReported()
    {
        // Port 9 (discard) on loopback: nothing listens, so the WebSocket cannot open.
        const string dead = "ws://127.0.0.1:9/announce";
        const string http = "http://127.0.0.1:9/announce";
        await using var client = new WebTorrentClient();
        var torrent = await client.SeedAsync("tracker-state.bin", new byte[1024], new TorrentCreatorOptions { Trackers = new[] { dead, http } });

        var state = TrackerConnectionState.Unknown;
        var until = DateTime.UtcNow.AddSeconds(30);
        while ((state = torrent.GetTrackerConnectionState(dead)) != TrackerConnectionState.Unreachable && DateTime.UtcNow < until)
        {
            if (state == TrackerConnectionState.Connected) throw new Exception("fixture: something answered on ws://127.0.0.1:9");
            await Task.Delay(50);
        }
        if (state != TrackerConnectionState.Unreachable) throw new Exception($"a tracker nothing listens on reads {state} after 30 s, expected Unreachable");
        if (torrent.TrackerStats.ContainsKey(dead)) throw new Exception("fixture: the dead tracker reported stats");
        if (torrent.GetTrackerConnectionState(http) != TrackerConnectionState.Unknown) throw new Exception("an HTTP tracker holds no connection: expected Unknown");
    }
}
