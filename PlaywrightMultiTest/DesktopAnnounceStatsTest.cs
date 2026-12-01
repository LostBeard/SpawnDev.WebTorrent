using SpawnDev.RTC.Server;
using SpawnDev.WebTorrent;

namespace PlaywrightMultiTest;

/// <summary>
/// What a real tracker (SpawnDev.RTC.Server, the hub's tracker) believes about a client, read from the tracker's own room
/// state. Found reviewing PR #1 (BEP 21): the re-announces went out as <c>new AnnounceOptions { Port }</c>, left=0, so a
/// client still downloading was reported as a seed (and this tracker marks a left=0 peer a seeder for good), and
/// "completed" was never sent, so on WebSocket trackers a finished download kept re-announcing its "started" left forever.
/// </summary>
[TestFixture]
public class DesktopAnnounceStatsTest
{
    private static WebTorrentClientOptions Isolated() => new()
    {
        DefaultTrackers = Array.Empty<string>(),
        EnableDht = false,
        EnableLsd = false,
    };

    private static (int Seeders, int Leechers, int Peers) Counts(LocalTrackerFixture fixture)
    {
        var rooms = fixture.Tracker.Rooms.Values.ToArray();
        return (rooms.Sum(r => r.SeederCount), rooms.Sum(r => r.LeechCount), rooms.Sum(r => r.Peers.Count));
    }

    /// <summary>
    /// A client downloading a torrent nobody seeds must stay a LEECHER on the tracker through its connect-time and
    /// periodic re-announces (announce interval 1 s here, so several happen).
    /// </summary>
    [Test, CancelAfter(30000)]
    public async Task Downloader_StaysALeecherOnTheTracker_ThroughReannounces()
    {
        await using var fixture = await LocalTrackerFixture.StartAsync(new TrackerServerOptions { AnnounceIntervalSeconds = 1 });
        var data = new byte[65536];
        System.Security.Cryptography.RandomNumberGenerator.Fill(data);
        var (torrentBytes, _) = TorrentCreator.CreateFromBytes("nobody-seeds-this.bin", data,
            new TorrentCreatorOptions { PieceLength = 16384, Trackers = new[] { fixture.WsAnnounceUrl } });

        await using var client = new WebTorrentClient(Isolated());
        var torrent = client.Add(torrentBytes, new AddTorrentOptions { DisableWebSeeds = true });

        var until = DateTime.UtcNow.AddSeconds(5);
        while (Counts(fixture).Peers == 0 && DateTime.UtcNow < until) await Task.Delay(50);
        Assert.That(Counts(fixture).Peers, Is.EqualTo(1), "the client never announced to the tracker");

        await Task.Delay(4000);   // the connect-time announce plus several 1 s periodic re-announces
        var (seeders, leechers, _) = Counts(fixture);
        Console.WriteLine($"tracker after 4 s: seeders={seeders} leechers={leechers}, client progress={torrent.Progress:P0}");
        Assert.That(torrent.Done, Is.False, "nobody seeds this torrent; it cannot be done");
        Assert.That(seeders, Is.EqualTo(0), "a client with nothing downloaded was reported to the tracker as a seed (left=0)");
        Assert.That(leechers, Is.EqualTo(1));
    }

    /// <summary>
    /// When a download completes, the tracker must learn it: both the original seeder and the finished downloader are
    /// seeders in the tracker's room.
    /// </summary>
    [Test, CancelAfter(90000)]
    public async Task Downloader_IsASeederOnTheTracker_AfterItCompletes()
    {
        await using var fixture = await LocalTrackerFixture.StartAsync(new TrackerServerOptions { AnnounceIntervalSeconds = 1 });
        var data = new byte[131072];
        System.Security.Cryptography.RandomNumberGenerator.Fill(data);

        await using var seeder = new WebTorrentClient(Isolated());
        await using var downloader = new WebTorrentClient(Isolated());
        var seed = await seeder.SeedAsync("completes.bin", data,
            new TorrentCreatorOptions { PieceLength = 16384, Trackers = new[] { fixture.WsAnnounceUrl } });
        var dl = downloader.Add(seed.ComputedMagnetUri, new AddTorrentOptions { DisableWebSeeds = true });

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!dl.Done && DateTime.UtcNow < deadline) await Task.Delay(250);
        Assert.That(dl.Done, Is.True, $"the download did not complete (progress {dl.Progress:P0})");

        // Several periodic re-announces later, the tracker must count BOTH as seeders.
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Counts(fixture).Seeders < 2 && DateTime.UtcNow < until) await Task.Delay(100);
        var (seeders, leechers, _) = Counts(fixture);
        Console.WriteLine($"tracker after completion: seeders={seeders} leechers={leechers}");
        Assert.That(seeders, Is.EqualTo(2), "the finished downloader is still a leecher on the tracker");
        Assert.That(leechers, Is.EqualTo(0));
    }
}
