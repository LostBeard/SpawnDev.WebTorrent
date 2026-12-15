using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// The rarest-first picker's cost per piece stays flat as a download fills in.
/// </summary>
/// <remarks>
/// Found 2026-12-14 (BrowserStack P2P runs): its filter let verified and fully requested pieces through, so each request pass
/// tried them one at a time, every try a full scan of the piece list: O(pieces^2) per pass, a pass after every block. In
/// interpreted WASM that pass was the download speed; a 4-core BrowserStack VM fell from 3.4 to 0.85 MB/s while the seeder's
/// SCTP sender sat nearly idle (22 ms RTT, 181 KB cwnd, 14-50 KB in flight). Counted, not timed: a scan count does not
/// depend on how fast this machine is.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    [TestMethod(Timeout = 120000)]
    public async Task Picker_RarestScansPerPiece_StayFlat_AsTheDownloadFillsIn()
    {
        if (OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("TcpPeer is desktop-only (raw TCP sockets); the scan count is the same algorithm on every platform");

        const int pieceLength = 16 * 1024, pieceCount = 512;
        var data = new byte[pieceLength * pieceCount];
        new Random(5150).NextBytes(data);
        var options = new TorrentCreatorOptions { PieceLength = pieceLength };
        var (_, metadata) = TorrentCreator.CreateFromBytes("picker-cost.bin", data, options);

        await using var seedClient = new WebTorrentClient();
        await using var leechClient = new WebTorrentClient();
        var seedTorrent = await seedClient.SeedAsync("picker-cost.bin", data, options);
        var leechTorrent = new Torrent();
        leechTorrent.InitFromMetadata(metadata, leechClient, new AddTorrentOptions());
        if (leechTorrent.Strategy != "rarest") throw new Exception($"fixture: expected the default rarest strategy, got {leechTorrent.Strategy}");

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
        while (!leechTorrent.Done && sw.Elapsed < TimeSpan.FromSeconds(90)) await Task.Delay(20);
        if (!leechTorrent.Done) throw new Exception($"the download did not finish in 90 s ({leechTorrent.CompletedPieces}/{leechTorrent.PieceCount} pieces)");
        var got = await leechTorrent.ReadFileAsync(0);
        if (!got.AsSpan().SequenceEqual(data)) throw new Exception("the downloaded bytes differ");

        var scans = leechTorrent.RarestScans;
        var perPiece = scans / (double)pieceCount;
        Console.WriteLine($"rarest scans: {scans} for {pieceCount} pieces ({perPiece:0.0} per piece), {sw.Elapsed.TotalSeconds:0.00} s");
        // A pass costs a few scans with the filter right; with verified pieces let through it costs about one per verified piece,
        // so the total grows with pieces^2 (hundreds per piece at 512).
        if (perPiece > 16)
            throw new Exception($"the picker ran {perPiece:0.0} rarest scans per piece ({scans} for {pieceCount}): it is trying pieces it cannot request");
    }
}
