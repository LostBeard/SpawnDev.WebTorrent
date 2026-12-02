using System.Net;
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

    /// <summary>
    /// Exercises the complete partial-seed lifecycle over real tracker sockets and a real WebRTC peer:
    /// a downloader gets one selected piece, announces paused with the remaining byte count, then serves
    /// that verified piece to a second downloader after the original full seeder has left the swarm.
    /// </summary>
    [Test, CancelAfter(120000)]
    public async Task Bep21_PartialSeed_AnnouncesPausedAndServesARealPeer()
    {
        await using var signalingTracker = await LocalTrackerFixture.StartAsync(
            new TrackerServerOptions { AnnounceIntervalSeconds = 1 });
        await using var httpTracker = await RecordingHttpTracker.StartAsync();

        const int pieceLength = 16 * 1024;
        const int pieceCount = 4;
        var payload = new byte[pieceLength * pieceCount];
        System.Security.Cryptography.RandomNumberGenerator.Fill(payload);
        var trackerUrls = new[] { signalingTracker.WsAnnounceUrl, httpTracker.AnnounceUrl };
        var creatorOptions = new TorrentCreatorOptions
        {
            PieceLength = pieceLength,
            Trackers = trackerUrls
        };
        var (torrentBytes, metadata) = TorrentCreator.CreateFromBytes("bep21-partial-seed.bin", payload, creatorOptions);
        Assert.That(metadata.PieceCount, Is.EqualTo(pieceCount));

        await using var partialClient = new WebTorrentClient(Isolated());
        var partialTorrent = partialClient.Add(torrentBytes, new AddTorrentOptions { DisableWebSeeds = true });
        partialTorrent.Deselect(0, metadata.PieceCount - 1);
        partialTorrent.Select(0, 0);

        async Task WaitForAsync(Func<bool> condition, string failure, int seconds = 45)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(50);
            Assert.That(condition(), Is.True, failure);
        }

        // Start the only full seed after the partial client's selection is constrained.
        await using var seederClient = new WebTorrentClient(Isolated());
        var seederTorrent = await seederClient.SeedAsync("bep21-partial-seed.bin", payload, creatorOptions);
        Assert.That(seederTorrent.Done, Is.True);

        await WaitForAsync(
            () => partialTorrent.Bitfield[0] && partialTorrent.IsPartialSeed,
            "The first selected piece was not downloaded or the client did not enter partial-seed state");
        var expectedLeft = payload.Length - pieceLength;
        // Partial-seed transitions are deliberately debounced to avoid tracker and
        // handshake flapping during streaming. Wait for the stable announce state,
        // rather than asserting immediately on the instantaneous selection state.
        await WaitForAsync(
            () => partialTorrent.CurrentAnnounceOptions().Event == "paused"
                && partialTorrent.CurrentAnnounceOptions().Left == expectedLeft,
            "The partial seed did not settle into a paused announce with torrent-wide remaining bytes");

        // Verify the actual HTTP tracker received the paused announce on the wire, including its left value.
        await WaitForAsync(
            () => httpTracker.Requests.Any(uri =>
                uri.Query.Contains("event=paused", StringComparison.OrdinalIgnoreCase)
                && uri.Query.Contains($"left={expectedLeft}", StringComparison.OrdinalIgnoreCase)),
            $"The HTTP tracker did not receive event=paused with left={expectedLeft}");

        // Remove the original full seed. The partial seed must now be the only source in the signaling swarm.
        await seederClient.DisposeAsync();
        await WaitForAsync(
            () => Counts(signalingTracker).Peers == 1,
            "The original seeder did not leave the signaling tracker");
        Assert.That(partialTorrent.IsPartialSeed, Is.True);

        // Inspect the real WebSocket tracker's own room state. Its protocol model
        // does not retain the raw event/left fields, but a paused partial seed must
        // remain a leecher (never be promoted to seeder by a left=0 announce).
        var partialRoom = signalingTracker.Tracker.Rooms.Values.Single();
        Assert.That(partialRoom.Peers.Count, Is.EqualTo(1));
        Assert.That(partialRoom.SeederCount, Is.Zero,
            "The real tracker must not classify a partial seed as a seeder");
        Assert.That(partialRoom.LeechCount, Is.EqualTo(1));
        Assert.That(partialRoom.Peers.Values.Single().IsSeeder, Is.False,
            "The real tracker's peer state must remain non-seeder after the paused announce");

        // A fresh, real WebTorrent client joins through the WebSocket tracker. With no full seed left,
        // successfully downloading and verifying piece zero proves the partial seed served real data.
        await using var peerClient = new WebTorrentClient(Isolated());
        var peerTorrent = peerClient.Add(torrentBytes, new AddTorrentOptions { DisableWebSeeds = true });
        await WaitForAsync(
            () => peerTorrent.PeerCount > 0 && partialTorrent.PeerCount > 0,
            "The second downloader did not establish a real peer connection to the partial seed");
        await WaitForAsync(
            () => peerTorrent.Bitfield[0],
            "The second downloader did not receive the verified piece from the partial seed");

        var peerFile = peerTorrent.Files?.FirstOrDefault();
        Assert.That(peerFile, Is.Not.Null, "The receiving peer did not expose the torrent file");
        var received = await peerFile!.ReadAsync(0, pieceLength);
        Assert.That(received, Is.EqualTo(payload[..pieceLength]),
            "The bytes served by the partial seed must match the original payload");

        // The second client still wants the other pieces, so it remains a downloader; the original
        // partial seed remains upload-only and its tracker announce remains paused with the same left.
        Assert.That(partialTorrent.IsPartialSeed, Is.True);
        Assert.That(partialTorrent.CurrentAnnounceOptions().Event, Is.EqualTo("paused"));
        Assert.That(partialTorrent.CurrentAnnounceOptions().Left, Is.EqualTo(expectedLeft));
        Assert.That(Counts(signalingTracker).Peers, Is.EqualTo(2));
    }

    private sealed class RecordingHttpTracker : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _serveTask;
        public System.Collections.Concurrent.ConcurrentQueue<Uri> Requests { get; } = new();
        public string AnnounceUrl { get; }

        private RecordingHttpTracker(HttpListener listener, int port)
        {
            _listener = listener;
            AnnounceUrl = $"http://127.0.0.1:{port}/announce";
            _serveTask = ServeAsync();
        }

        public static Task<RecordingHttpTracker> StartAsync()
        {
            if (!HttpListener.IsSupported)
                throw new PlatformNotSupportedException("HttpListener is required for the local HTTP tracker test");

            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            return Task.FromResult(new RecordingHttpTracker(listener, port));
        }

        private async Task ServeAsync()
        {
            var responseBytes = System.Text.Encoding.ASCII.GetBytes("d8:intervali1e5:peers0:e");
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }

                Requests.Enqueue(context.Request.Url!);
                try
                {
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "text/plain";
                    context.Response.ContentLength64 = responseBytes.Length;
                    await context.Response.OutputStream.WriteAsync(responseBytes);
                }
                finally
                {
                    try { context.Response.Close(); } catch { }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { _listener.Stop(); } catch { }
            _listener.Close();
            try { await _serveTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

}
