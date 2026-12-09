using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using SpawnDev.UnitTesting;
using SpawnDev.WebTorrent;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>BEP 21 partial seed tests; run in the existing shared desktop and browser test suites.
/// https://www.bittorrent.org/beps/bep_0021.html</summary>
public abstract partial class WebTorrentTestBase
{
    [TestMethod]
    public async Task Bep21_MagnetWithoutMetadataAnnouncesUnknownRemainingBytes()
    {
        var torrent = new Torrent { InfoHash = new string('a', 40) };
        if (torrent.CurrentAnnounceOptions().Left != -1)
            throw new Exception("A magnet without metadata must announce left=-1 until metadata arrives");
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task Bep21_MigratedPiecesUpdateCompletionAccounting()
    {
        var torrent = new Torrent
        {
            Bitfield = new[] { false, false },
            Pieces = new[] { new Piece(1), new Piece(1) }
        };
        int doneEvents = 0;
        torrent.OnDone += () => doneEvents++;

        var markMigrated = typeof(Torrent).GetMethod(
            "MarkMigratedPiece",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception("Migration bookkeeping method was not found");
        markMigrated.Invoke(torrent, new object[] { 0 });
        markMigrated.Invoke(torrent, new object[] { 1 });

        var checkDone = typeof(Torrent).GetMethod(
            "CheckDone",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception("Completion check was not found");
        checkDone.Invoke(torrent, null);

        if (!torrent.Done || doneEvents != 1)
            throw new Exception("Migrated pieces must update completion counters and complete the torrent");
    }

    [TestMethod]
    public async Task Bep21_TrackerResponse_DownloadersOptional()
    {
        var resp = new TrackerAnnounceResponse { Complete = 2, Incomplete = 4 };
        if (JsonSerializer.Serialize(resp).Contains("\"downloaders\""))
            throw new Exception("Absent downloaders must be omitted");
        resp.Downloaders = 3;
        if (!JsonSerializer.Serialize(resp).Contains("\"downloaders\":3"))
            throw new Exception("Present downloaders must serialize");
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task Bep21_RealTcpPeers_TransferDataAndToggleUploadOnly()
    {
        // TcpPeer is desktop-only. The same shared suite runs in the browser,
        // where WebRTC is covered by the browser-specific peer tests.
        if (OperatingSystem.IsBrowser()) return;

        const int pieceLength = 16 * 1024;
        byte[] data = new byte[pieceLength * 2 + 731];
        new Random(821).NextBytes(data);
        var options = new TorrentCreatorOptions { PieceLength = pieceLength };
        var (_, metadata) = TorrentCreator.CreateFromBytes("bep21-real-data.bin", data, options);

        await using var seedClient = new WebTorrentClient();
        await using var leechClient = new WebTorrentClient();
        var seedTorrent = await seedClient.SeedAsync("bep21-real-data.bin", data, options);
        var leechTorrent = new Torrent();
        leechTorrent.InitFromMetadata(metadata, leechClient, new AddTorrentOptions());
        int doneEvents = 0;
        leechTorrent.OnDone += () => Interlocked.Increment(ref doneEvents);

        // Restrict the downloader to its first piece. Once that piece arrives,
        // it must remain connected and advertise upload_only=1 while retaining
        // the other pieces as missing torrent-wide data.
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

        // Wire up the initiating side before the seed sends its handshake.
        leechTorrent.AddPeer(outgoing);
        seedTorrent.AddPeer(incoming);
        incoming.StartReadLoop();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task WaitUntilAsync(Func<bool> condition, string failure)
        {
            while (!condition())
            {
                timeout.Token.ThrowIfCancellationRequested();
                await Task.Delay(50, timeout.Token);
            }
            if (!condition()) throw new Exception(failure);
        }

        await WaitUntilAsync(
            () => seedTorrent.Wires.Count == 1 && leechTorrent.Wires.Count == 1
                && seedTorrent.Wires[0].PeerExtendedHandshake != null
                && leechTorrent.Wires[0].PeerExtendedHandshake != null,
            "The real TCP peer handshakes did not complete");

        await seedTorrent.Wires[0].Unchoke();
        await WaitUntilAsync(() => leechTorrent.Bitfield[0],
            "The downloader did not receive and verify the first real data piece");
        await WaitUntilAsync(() => Volatile.Read(ref doneEvents) == 1,
            "OnDone did not fire for the first completed selection");

        if (!leechTorrent.IsPartialSeed)
            throw new Exception("A verified selected piece with remaining torrent data must become a partial seed");

        await WaitUntilAsync(
            () => seedTorrent.Wires[0].PeerExtendedHandshake != null
                && seedTorrent.Wires[0].PeerExtendedHandshake.TryGetValue("upload_only", out var value)
                && Convert.ToInt64(value) == 1,
            "The remote peer did not receive upload_only=1");

        // Selecting the remaining pieces must resume downloading and send the
        // live upload_only=0 update on the already-established connection.
        leechTorrent.Select(1, metadata.PieceCount - 1);
        await WaitUntilAsync(() => leechTorrent.Bitfield.All(have => have),
            "The downloader did not receive all remaining real data pieces");
        await WaitUntilAsync(() => Volatile.Read(ref doneEvents) == 2,
            "OnDone did not fire again after the later selection completed");
        if (leechTorrent.IsPartialSeed)
            throw new Exception("A complete torrent must not remain classified as a partial seed");

        await WaitUntilAsync(
            () => seedTorrent.Wires[0].PeerExtendedHandshake != null
                && seedTorrent.Wires[0].PeerExtendedHandshake.TryGetValue("upload_only", out var value)
                && Convert.ToInt64(value) == 0,
            "The remote peer did not receive upload_only=0 after downloading resumed");

        var downloaded = await leechTorrent.ReadFileAsync(0, timeout.Token);
        if (!downloaded.SequenceEqual(data))
            throw new Exception("The real TCP transfer did not reproduce the original file bytes");
    }

    [TestMethod]
    public async Task Bep21_Selections_ConcurrentUpdatesRemainConsistent()
    {
        var selections = new Selections();
        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                var from = worker * 1000 + i * 2;
                selections.Insert(new SelectionItem { From = from, To = from + 1, Priority = worker });
                selections.Remove(new SelectionItem { From = from, To = from });
                _ = selections.Length;
                _ = selections.Get(0);
                _ = selections.ToArray();
            }
        })).ToArray();

        await Task.WhenAll(workers);
        if (selections.Any(item => item == null || item.From > item.To))
            throw new Exception("Concurrent selection updates left an invalid selection entry");
    }
}