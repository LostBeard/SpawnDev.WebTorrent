using System.Net;
using System.Net.Sockets;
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
    /// A seed's FIRST announce must say it is a seed: <c>event=started</c> with <c>left=0</c>, on the tracker's wire.
    /// Seeding used to start discovery before the pieces were stored, so the first announce carried left = the whole
    /// length (a leecher), and over WebSocket only a lucky connect-time re-announce corrected it.
    /// </summary>
    [Test, CancelAfter(30000)]
    public async Task Seeder_FirstAnnounce_IsStartedWithLeftZero()
    {
        await using var httpTracker = await RecordingHttpTracker.StartAsync();
        var data = new byte[65536];
        System.Security.Cryptography.RandomNumberGenerator.Fill(data);
        await using var client = new WebTorrentClient(Isolated());
        await client.SeedAsync("seed-first-announce.bin", data,
            new TorrentCreatorOptions { PieceLength = 16384, Trackers = new[] { httpTracker.AnnounceUrl } });

        var until = DateTime.UtcNow.AddSeconds(10);
        while (httpTracker.Requests.IsEmpty && DateTime.UtcNow < until) await Task.Delay(25);
        Assert.That(httpTracker.Requests.TryPeek(out var first), Is.True, "the seed never announced to the tracker");
        Console.WriteLine($"first announce: {first!.Query}");
        Assert.That(first.Query, Does.Contain("event=started"));
        Assert.That(first.Query, Does.Match("[?&]left=0(&|$)"),
            "the seed's first announce did not report left=0: the tracker registered a seed as a leecher");
    }

    [Test]
    public async Task Bep21_StreamSelectionAccountingIsIncremental()
    {
        var torrent = new Torrent { Bitfield = new bool[100_000] };
        var rebuild = typeof(Torrent).GetMethod(
            "RebuildCompletionAccounting",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        rebuild.Invoke(torrent, null);
        var field = typeof(Torrent).GetField(
            "_selectedPieceRefCounts",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var initial = field.GetValue(torrent);

        torrent.Select(100, 120, isStreamSelection: true);
        Assert.That(field.GetValue(torrent), Is.SameAs(initial));
        torrent.Select(50_000, 50_020, isStreamSelection: true);
        Assert.That(field.GetValue(torrent), Is.SameAs(initial));
        torrent.Deselect(100, 120, isStreamSelection: true);
        Assert.That(field.GetValue(torrent), Is.SameAs(initial));
    }

    [Test, CancelAfter(60000)]
    public async Task Bep21_SelectionCompletionCanFireAgain()
    {
        const int pieceLength = 16 * 1024;
        byte[] data = new byte[pieceLength * 2 + 731];
        new Random(821).NextBytes(data);
        var options = new TorrentCreatorOptions { PieceLength = pieceLength };
        var (_, metadata) = TorrentCreator.CreateFromBytes("bep21-done-again.bin", data, options);

        await using var seedClient = new WebTorrentClient(Isolated());
        await using var leechClient = new WebTorrentClient(Isolated());
        var seedTorrent = await seedClient.SeedAsync("bep21-done-again.bin", data, options);
        var leechTorrent = new Torrent();
        leechTorrent.InitFromMetadata(metadata, leechClient, new AddTorrentOptions());
        int doneEvents = 0;
        leechTorrent.OnDone += () => Interlocked.Increment(ref doneEvents);
        leechTorrent.Deselect(0, metadata.PieceCount - 1);
        leechTorrent.Select(0, 0);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync();
        await using var outgoing = new TcpPeer(initiator: true);
        await outgoing.ConnectAsync($"127.0.0.1:{port}");
        using var accepted = await accept.WaitAsync(TimeSpan.FromSeconds(10));
        await using var incoming = new TcpPeer(initiator: false);
        await incoming.AttachAsync(accepted);
        leechTorrent.AddPeer(outgoing);
        seedTorrent.AddPeer(incoming);
        incoming.StartReadLoop();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        async Task WaitUntilAsync(Func<bool> condition, string failure)
        {
            while (!condition())
            {
                timeout.Token.ThrowIfCancellationRequested();
                await Task.Delay(50, timeout.Token);
            }
        }

        await WaitUntilAsync(
            () => seedTorrent.Wires.Count == 1 && leechTorrent.Wires.Count == 1
                && seedTorrent.Wires[0].PeerExtendedHandshake != null
                && leechTorrent.Wires[0].PeerExtendedHandshake != null,
            "The real TCP handshakes did not complete");
        await seedTorrent.Wires[0].Unchoke();
        await WaitUntilAsync(() => leechTorrent.Bitfield[0] && Volatile.Read(ref doneEvents) == 1,
            "The first selected piece did not complete and raise OnDone");

        leechTorrent.Select(1, metadata.PieceCount - 1);
        await WaitUntilAsync(
            () => leechTorrent.Bitfield.All(have => have) && Volatile.Read(ref doneEvents) == 2,
            "Completing a later selection did not raise OnDone again");
        Assert.That(await leechTorrent.ReadFileAsync(0, timeout.Token), Is.EqualTo(data));
    }

    [Test, CancelAfter(30000)]
    public async Task Bep21_UdpPausedCompletedAndStoppedEventsAreSentOnce()
    {
        await using var tracker = await LocalUdpTrackerFixture.StartAsync();
        using var http = new HttpClient();
        await using var discovery = new Discovery(
            new byte[20], new byte[20], new[] { tracker.AnnounceUrl },
            _ => throw new InvalidOperationException("No WebRTC tracker in this test"),
            http);

        await discovery.AnnounceAsync(new AnnounceOptions { Event = "started", Left = 100, Port = 6881 });
        var startDeadline = DateTime.UtcNow.AddSeconds(10);
        while (!tracker.Events.Contains(2) && DateTime.UtcNow < startDeadline) await Task.Delay(25);
        Assert.That(tracker.Events.Count(code => code == 2), Is.EqualTo(1));

        await discovery.AnnounceAsync(new AnnounceOptions { Event = "paused", Left = 100, Port = 6881 });
        var pausedDeadline = DateTime.UtcNow.AddSeconds(10);
        while (!tracker.Events.Contains(4) && DateTime.UtcNow < pausedDeadline) await Task.Delay(25);
        Assert.That(tracker.Events.Count(code => code == 4), Is.EqualTo(1));

        await discovery.AnnounceAsync(new AnnounceOptions { Event = "completed", Left = 0, Port = 6881 });
        var completedDeadline = DateTime.UtcNow.AddSeconds(10);
        while (!tracker.Events.Contains(1) && DateTime.UtcNow < completedDeadline) await Task.Delay(25);
        Assert.That(tracker.Events.Count(code => code == 1), Is.EqualTo(1),
            "A connected UDP tracker must receive exactly one completed announce");

        await discovery.StopAsync();
        await discovery.DisposeAsync();
        Assert.That(tracker.Events.Count(code => code == 3), Is.EqualTo(1),
            "The UDP tracker must receive exactly one stopped announce");
    }

    [Test, CancelAfter(30000)]
    public async Task Bep21_UdpCompletedEventIsSentWhenTrackerIsNotConnected()
    {
        await using var tracker = await LocalUdpTrackerFixture.StartAsync();
        using var http = new HttpClient();
        await using var discovery = new Discovery(
            new byte[20], new byte[20], new[] { tracker.AnnounceUrl },
            _ => throw new InvalidOperationException("No WebRTC tracker in this test"),
            http);

        // Completion can race tracker startup or a connection-id expiry. The
        // first UDP announce must preserve "completed", not downgrade it to
        // "started" merely because the tracker was not connected yet.
        await discovery.AnnounceAsync(new AnnounceOptions
        {
            Event = "completed",
            Uploaded = 123,
            Downloaded = 456,
            Left = 0,
            Port = 6881
        });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!tracker.Events.Contains(1) && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.That(tracker.Events.Count(code => code == 1), Is.EqualTo(1),
            "A disconnected UDP tracker must receive exactly one completed announce");
        Assert.That(tracker.Events.Contains(2), Is.False,
            "The initial announce must not incorrectly report started instead of completed");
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

        async Task WaitForAsync(Func<bool> condition, string failure, int seconds = 45, Func<string>? diagnostics = null)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(50);
            var passed = condition();
            if (!passed && diagnostics != null)
                Console.Error.WriteLine($"[PartialSeedTestTrace] {diagnostics()}");
            Assert.That(passed, Is.True, failure);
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
            "The partial seed did not settle into a paused announce with torrent-wide remaining bytes",
            diagnostics: () =>
            {
                var options = partialTorrent.CurrentAnnounceOptions();
                var recent = string.Join(";", httpTracker.Requests.TakeLast(8).Select(uri => uri.Query));
                return $"instantPartial={partialTorrent.IsPartialSeed} announceEvent={options.Event ?? "none"} left={options.Left} expectedLeft={expectedLeft} bitfield={string.Join("", partialTorrent.Bitfield.Select(b => b ? "1" : "0"))} requests={recent}";
            });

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

        await WaitForAsync(
            () => httpTracker.Requests.Any(uri =>
                uri.Query.Contains("event=paused", StringComparison.OrdinalIgnoreCase)
                && !uri.Query.Contains("uploaded=0", StringComparison.OrdinalIgnoreCase)),
            "A real periodic HTTP reannounce did not retain paused state and current upload statistics");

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


    private sealed class LocalUdpTrackerFixture : IAsyncDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serveTask;
        public System.Collections.Concurrent.ConcurrentQueue<int> Events { get; } = new();
        public string AnnounceUrl { get; }

        private LocalUdpTrackerFixture()
        {
            int port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            AnnounceUrl = $"udp://127.0.0.1:{port}/announce";
            _serveTask = ServeAsync();
        }

        public static Task<LocalUdpTrackerFixture> StartAsync()
            => Task.FromResult(new LocalUdpTrackerFixture());

        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var packet = await _udp.ReceiveAsync(_stop.Token);
                    var request = packet.Buffer;
                    if (request.Length < 16) continue;
                    int action = UdpTrackerClient.ReadInt32BE(request, 8);
                    int transactionId = UdpTrackerClient.ReadInt32BE(request, 12);
                    byte[] response;
                    if (action == 0)
                    {
                        response = new byte[16];
                        UdpTrackerClient.WriteInt32BE(response, 0, 0);
                        UdpTrackerClient.WriteInt32BE(response, 4, transactionId);
                        UdpTrackerClient.WriteInt64BE(response, 8, 0x41727101980L);
                    }
                    else if (action == 1 && request.Length >= 98)
                    {
                        Events.Enqueue(UdpTrackerClient.ReadInt32BE(request, 80));
                        response = new byte[20];
                        UdpTrackerClient.WriteInt32BE(response, 0, 1);
                        UdpTrackerClient.WriteInt32BE(response, 4, transactionId);
                        UdpTrackerClient.WriteInt32BE(response, 8, 1);
                        UdpTrackerClient.WriteInt32BE(response, 12, 0);
                        UdpTrackerClient.WriteInt32BE(response, 16, 0);
                    }
                    else continue;
                    await _udp.SendAsync(response, response.Length, packet.RemoteEndPoint);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _udp.Dispose();
            try { await _serveTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _stop.Dispose();
        }
    }

}
