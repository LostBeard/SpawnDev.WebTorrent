using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// A seeder serves a newly connected, interested peer at once, not at the next rechoke.
/// </summary>
/// <remarks>
/// Found 2026-12-14 (BrowserStack P2P runs and the demo): unchoking only happened in Rechoke on its 10 s timer, so every new
/// downloader waited up to 10 s before its first piece; measured first unchoke at 10.01 s. Real TCP peers, no manual Unchoke.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    [TestMethod(Timeout = 60000)]
    public async Task Seeder_UnchokesANewInterestedPeer_WithoutWaitingForTheRechokeTimer()
    {
        if (OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("TcpPeer is desktop-only (raw TCP sockets)");

        const int pieceLength = 16 * 1024;
        var data = new byte[pieceLength * 4 + 99];
        new Random(4242).NextBytes(data);
        var options = new TorrentCreatorOptions { PieceLength = pieceLength };
        var (_, metadata) = TorrentCreator.CreateFromBytes("unchoke-now.bin", data, options);

        await using var seedClient = new WebTorrentClient();
        await using var leechClient = new WebTorrentClient();
        var seedTorrent = await seedClient.SeedAsync("unchoke-now.bin", data, options);
        var leechTorrent = new Torrent();
        leechTorrent.InitFromMetadata(metadata, leechClient, new AddTorrentOptions());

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

        var sw = Stopwatch.StartNew();
        while (!(seedTorrent.Wires.Count == 1 && leechTorrent.Wires.Count == 1) && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        if (leechTorrent.Wires.Count != 1) throw new Exception("fixture: the TCP peers never connected");
        var connectedAt = sw.Elapsed.TotalSeconds;

        // Comfortably under the 10 s rechoke period, generous for a loaded machine: 4 pieces over loopback take milliseconds.
        while (!leechTorrent.Done && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20);
        var doneAt = sw.Elapsed.TotalSeconds;
        if (!leechTorrent.Done) throw new Exception($"the download did not finish in 30 s ({leechTorrent.CompletedPieces}/{leechTorrent.PieceCount} pieces)");
        if (doneAt - connectedAt > 4)
            throw new Exception($"the download finished {doneAt - connectedAt:0.0} s after the peers connected: the seeder waited for its rechoke timer to unchoke a new interested peer");
        var got = await leechTorrent.ReadFileAsync(0);
        if (!got.AsSpan().SequenceEqual(data)) throw new Exception("the downloaded bytes differ");
    }
}
