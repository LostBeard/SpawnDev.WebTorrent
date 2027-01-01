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

    /// <summary>The same from a web seed: with all its requests open the picker has nothing to try, and what one GET reads ahead is used.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task Picker_RarestScansPerPiece_StayFlat_FromAWebSeed()
    {
        if (OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("HttpListener not available in browser; the scan count is the same algorithm on every platform");

        const int pieceLength = 16 * 1024, pieceCount = 512;
        var data = new byte[pieceLength * pieceCount];
        new Random(5151).NextBytes(data);
        using var server = new HttpListener();
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
        server.Prefixes.Add($"http://localhost:{port}/");
        server.Start();
        long asked = 0, sent = 0;
        async Task Answer(HttpListenerContext context)
        {
            Interlocked.Increment(ref asked);
            await Task.Delay(5);   // long enough for the torrent to have all its requests open, as with a real server
            var range = context.Request.Headers["Range"]!.Replace("bytes=", "").Split('-').Select(int.Parse).ToArray();
            context.Response.StatusCode = 206;
            context.Response.Headers["Content-Range"] = $"bytes {range[0]}-{range[1]}/{data.Length}";
            Interlocked.Add(ref sent, range[1] - range[0] + 1);
            await context.Response.OutputStream.WriteAsync(data.AsMemory(range[0], range[1] - range[0] + 1));
            context.Response.Close();
        }
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch { return; }
                _ = Answer(context);
            }
        });
        try
        {
            var options = new TorrentCreatorOptions { PieceLength = pieceLength, WebSeeds = [$"http://localhost:{port}/picker-web.bin"] };
            var (torrentBytes, _) = TorrentCreator.CreateFromBytes("picker-web.bin", data, options);
            await using var client = NewTcpOnlyClient();
            var torrent = client.Add(torrentBytes);
            var sw = Stopwatch.StartNew();
            while (!torrent.Done && sw.Elapsed < TimeSpan.FromSeconds(40)) await Task.Delay(20);
            if (!torrent.Done) throw new Exception($"the download did not finish in 40 s ({torrent.CompletedPieces}/{torrent.PieceCount} pieces)");
            if (!(await torrent.ReadFileAsync(0)).AsSpan().SequenceEqual(data)) throw new Exception("the downloaded bytes differ");
            var perPiece = torrent.RarestScans / (double)pieceCount;
            Console.WriteLine($"web seed: {perPiece:0.0} rarest scans per piece, {asked} requests, {sent / 1024} KiB sent for {data.Length / 1024}, {sw.Elapsed.TotalSeconds:0.00} s");
            if (perPiece > 16) throw new Exception($"the picker ran {perPiece:0.0} rarest scans per piece: it is trying pieces while all requests of the web seed are open");
            if (sent > data.Length * 3 / 2) throw new Exception($"the web seed sent {sent / 1024} KiB for a file of {data.Length / 1024} KiB: what it reads ahead is thrown away");
        }
        finally { server.Stop(); await serving; }
    }

    /// <summary>A web server that answers each GET the way <paramref name="answer"/> says: status, and the bytes of the range. Counts the GETs.</summary>
    private static async Task WithRangeServerAsync(Func<int, int, int, (int status, byte[] body)> answer, int length, Func<string, Func<int>, Task> test)
    {
        using var server = new HttpListener();
        int port, asked = 0;
        using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
        server.Prefixes.Add($"http://localhost:{port}/");
        server.Start();
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch { return; }
                var range = context.Request.Headers["Range"]!.Replace("bytes=", "").Split('-').Select(int.Parse).ToArray();
                var (status, body) = answer(Interlocked.Increment(ref asked), range[0], range[1] - range[0] + 1);
                context.Response.StatusCode = status;
                if (status == 206) context.Response.Headers["Content-Range"] = $"bytes {range[0]}-{range[1]}/{length}";
                context.Response.OutputStream.Write(body);
                context.Response.Close();
            }
        });
        try { await test($"http://localhost:{port}/", () => Volatile.Read(ref asked)); }
        finally { server.Stop(); await serving; }
    }

    /// <summary>A read while the download runs gets a GET that starts at its own piece, also when the pieces before it are asked for too.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task WebSeed_ReadDuringTheDownload_DoesNotWaitForThePiecesBeforeIt()
    {
        if (OperatingSystem.IsBrowser()) throw new UnsupportedTestException("HttpListener not available in browser");
        const int pieceLength = 256 * 1024;
        var data = MakeDeterministicData(3 * pieceLength, 5154);
        var starts = new System.Collections.Concurrent.ConcurrentQueue<int>();
        await WithRangeServerAsync((n, start, count) =>
        {
            starts.Enqueue(start);
            return (206, data.AsSpan(start, count).ToArray());
        }, data.Length, async (url, asked) =>
        {
            for (int round = 0; round < 10; round++)
            {
                starts.Clear();
                var (torrentBytes, _) = TorrentCreator.CreateFromBytes("read.bin", data, new TorrentCreatorOptions { PieceLength = pieceLength, WebSeeds = [url + "read.bin"] });
                await using var client = NewTcpOnlyClient();
                var torrent = client.Add(torrentBytes, new AddTorrentOptions { Paused = true });
                torrent.Critical(2, 2);
                torrent.Resume();
                var got = await torrent.Files[0].ReadAsync(data.Length - 4096, 4096).WaitAsync(TimeSpan.FromSeconds(10));
                if (!got.AsSpan().SequenceEqual(data.AsSpan(data.Length - 4096))) throw new Exception("the bytes read differ");
                if (!starts.Contains(2 * pieceLength)) throw new Exception($"round {round}: no GET starts at the piece that is read, but at {string.Join(", ", starts.Select(s => s / pieceLength))}");
            }
        });
    }

    /// <summary>Wrong bytes once: the piece is fetched again, and not taken from what was read ahead with it.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task WebSeed_WrongBytesOnce_AreFetchedAgain()
    {
        if (OperatingSystem.IsBrowser()) throw new UnsupportedTestException("HttpListener not available in browser");
        var data = MakeDeterministicData(512 * 1024, 5152);
        await WithRangeServerAsync((n, start, count) =>
        {
            var body = data.AsSpan(start, count).ToArray();
            if (n == 1) body[count / 2] ^= 1;
            return (206, body);
        }, data.Length, async (url, asked) =>
        {
            var (torrentBytes, _) = TorrentCreator.CreateFromBytes("once.bin", data, new TorrentCreatorOptions { PieceLength = 16 * 1024, WebSeeds = [url + "once.bin"] });
            await using var client = NewTcpOnlyClient();
            var torrent = client.Add(torrentBytes, new AddTorrentOptions { Strategy = "sequential" });   // one GET for the whole file, so no later one replaces it
            var sw = Stopwatch.StartNew();
            while (!torrent.Done && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
            if (!torrent.Done) throw new Exception($"{torrent.CompletedPieces} of {torrent.PieceCount} pieces after 10 s, {asked()} requests: the wrong bytes are used again");
            if (!(await torrent.ReadFileAsync(0)).AsSpan().SequenceEqual(data)) throw new Exception("the downloaded bytes differ");
        });
    }

    /// <summary>A web server that only fails is asked less and less, not as fast as it answers, and is used again when it works.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task WebSeed_ThatFails_IsAskedLessAndLess()
    {
        if (OperatingSystem.IsBrowser()) throw new UnsupportedTestException("HttpListener not available in browser");
        var data = MakeDeterministicData(256 * 1024, 5153);
        foreach (var wrongBytes in new[] { false, true })
        {
            var works = false;
            await WithRangeServerAsync((n, start, count) =>
                works ? (206, data.AsSpan(start, count).ToArray()) : wrongBytes ? (206, new byte[count]) : (404, []), data.Length, async (url, asked) =>
            {
                var what = wrongBytes ? "wrong bytes" : "404";
                var (torrentBytes, _) = TorrentCreator.CreateFromBytes("fails.bin", data, new TorrentCreatorOptions { PieceLength = 16 * 1024, WebSeeds = [url + "fails.bin"] });
                await using var client = NewTcpOnlyClient();
                var torrent = client.Add(torrentBytes);
                await Task.Delay(3000);
                // 0, 0.25, 0.75, 1.75 s, and up to four requests open each time
                if (asked() is < 2 or > 20) throw new Exception($"{what}: {asked()} requests in 3 s");
                works = true;
                var sw = Stopwatch.StartNew();
                while (!torrent.Done && sw.Elapsed < TimeSpan.FromSeconds(12)) await Task.Delay(20);
                if (!torrent.Done) throw new Exception($"{what}: {torrent.CompletedPieces} of {torrent.PieceCount} pieces 12 s after the server works again");
            });
        }
    }
}
