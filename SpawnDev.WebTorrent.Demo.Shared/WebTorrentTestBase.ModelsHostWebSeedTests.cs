using System.Net;
using System.Net.Sockets;
using System.Text;
using SpawnDev.UnitTesting;
using SpawnDev.WebTorrent;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// Live web-seed integration against models.spawndev.com, the R2 CDN our projects load models from. A torrent is built from a
/// mirrored model file (the file URL is its BEP 19 web seed) and downloaded with zero peers, so every byte comes over HTTP ranges.
/// </summary>
/// <remarks>
/// Until 2026-12-15 these tests asked the hub's Hugging Face proxy (<c>hub.spawndev.com:44365/magnet/...</c>) for a magnet and
/// downloaded through its <c>/hf/</c> web seed. The hub is (almost) only a tracker now and models come from R2, so the tests build
/// their own torrent from the R2 file: same model, same shape (BEP 52 v2, 1 MiB pieces) as the hub produced. Requires internet.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    // A small, real ONNX model file (10.2 MB) mirrored on models.spawndev.com ({repo}/resolve/main/{path}).
    const string ModelsTestRepo = "onnx-community/mobilenetv3_small_100.lamb_in1k";
    const string ModelsTestPath = "onnx/model.onnx";

    private static string ModelsFileUrl(string repo, string path) => $"https://models.spawndev.com/{repo}/resolve/main/{path}";
    private static string ModelsTestUrl => ModelsFileUrl(ModelsTestRepo, ModelsTestPath);

    private static byte[]? _modelsTestTorrent;
    private static readonly SemaphoreSlim _modelsTestTorrentGate = new(1, 1);

    /// <summary>
    /// The test model as a .torrent: v2, 1 MiB pieces, the R2 file URL as its only web seed, no trackers. Built once per run
    /// (it streams and hashes the whole 10 MB file).
    /// </summary>
    private static async Task<byte[]> GetModelsTestTorrentAsync()
    {
        if (_modelsTestTorrent != null) return _modelsTestTorrent;
        await _modelsTestTorrentGate.WaitAsync();
        try
        {
            if (_modelsTestTorrent != null) return _modelsTestTorrent;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var (bytes, _) = await TorrentCreator.CreateFromUrlAsync(ModelsTestUrl, new TorrentCreatorOptions
            {
                MetaVersion = 2,
                PieceLength = 1 << 20,
                WebSeeds = new[] { ModelsTestUrl },
            }, cts.Token);
            return _modelsTestTorrent = bytes;
        }
        finally { _modelsTestTorrentGate.Release(); }
    }

    /// <summary>
    /// A torrent made by <see cref="TorrentCreator.CreateFromUrlAsync"/> with NO web seeds of its own must download from the URL it
    /// was made from. Until 4.2.22 the default web seed was the file's parent directory without a trailing slash, which a BEP 19
    /// client fetches verbatim (404), so such a torrent had a web seed that could serve nothing.
    /// </summary>
    [TestMethod(Timeout = 120000, RetryCount = 1)]
    public async Task TorrentCreator_CreateFromUrl_DefaultWebSeedServesTheFile()
    {
        var url = ModelsFileUrl("LostBeard/spawnscene-models", "README.md");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (bytes, meta) = await TorrentCreator.CreateFromUrlAsync(url, ct: cts.Token);
        var seeds = meta.UrlList ?? Array.Empty<string>();
        if (!seeds.Contains(url))
            throw new Exception($"the default web seed is not the file URL: [{string.Join(", ", seeds)}], expected {url}");

        var client = new WebTorrentClient();
        try
        {
            var torrent = client.Add(bytes);
            var data = await torrent.Files[0].ReadAsync(0, (int)torrent.Files[0].Length, cts.Token);
            if (data.Length != torrent.Files[0].Length || data.Length == 0)
                throw new Exception($"read {data.Length} of {torrent.Files[0].Length} bytes from the default web seed");
        }
        finally { await client.DisposeAsync(); }
    }

    /// <summary>
    /// A magnet with an HTTP exact source (<c>xs=</c>) pointing at the .torrent resolves metadata with ZERO peers. Without the
    /// <c>xs=</c> fetch, the first client of a web-seed-only torrent had no ut_metadata source and stalled forever. The .torrent is
    /// served from a loopback HTTP listener, so this runs on desktop only (a browser cannot listen).
    /// </summary>
    [TestMethod(Timeout = 240000, RetryCount = 2)]
    public async Task WebSeed_ExactSourceMagnet_ResolvesMetadataPeerFree()
    {
        if (OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("the .torrent is served from a loopback listener; a browser cannot listen on a port");

        var torrentBytes = await GetModelsTestTorrentAsync();
        string baseMagnet;
        await using (var probe = new WebTorrentClient())
            baseMagnet = probe.Add(torrentBytes).ComputedMagnetUri;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serveCts = new CancellationTokenSource();
        int served = 0;
        var serve = Task.Run(async () =>
        {
            while (!serveCts.IsCancellationRequested)
            {
                TcpClient conn;
                try { conn = await listener.AcceptTcpClientAsync(serveCts.Token); } catch { return; }
                using (conn)
                {
                    var stream = conn.GetStream();
                    var buf = new byte[4096];
                    try { await stream.ReadAsync(buf, serveCts.Token); } catch { continue; }
                    var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/x-bittorrent\r\nContent-Length: {torrentBytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header);
                    await stream.WriteAsync(torrentBytes);
                    Interlocked.Increment(ref served);
                }
            }
        });

        var magnet = baseMagnet + "&xs=" + Uri.EscapeDataString($"http://127.0.0.1:{port}/model.torrent");
        var client = new WebTorrentClient();
        try
        {
            var torrent = client.Add(magnet);
            if (string.IsNullOrEmpty(torrent.ExactSourceUrl))
                throw new Exception($"the magnet's xs= was not parsed into ExactSourceUrl: {magnet}");

            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (!torrent.HasMetadata && DateTime.UtcNow < deadline)
                await Task.Delay(200);

            if (!torrent.HasMetadata)
                throw new Exception($"no metadata after 45 s with zero peers (peers={torrent.NumPeers}, .torrent served {served}x): the xs= fetch did not resolve metadata");
            if (served < 1)
                throw new Exception("metadata resolved but the exact source was never fetched: it came from somewhere else");
            if (torrent.Files == null || torrent.Files.Length < 1 || torrent.Files[0].Length <= 0)
                throw new Exception("metadata resolved but Files is empty or zero-length");
        }
        finally
        {
            serveCts.Cancel();
            listener.Stop();
            await client.DisposeAsync();
            try { await serve; } catch { }
        }
    }

    /// <summary>
    /// ZERO-COPY browser web-seed download: on an OPFS-backed store (browser), a single-file models.spawndev.com torrent
    /// downloads with each piece's bytes staying in JS end to end (browser fetch -> SubtleCrypto 16 KiB-leaf
    /// hashes -> .NET Merkle tree over only the 32-byte hashes -> OPFS write) — the piece data NEVER enters
    /// the .NET/WASM heap. Asserts the zero-copy path actually fired (ZeroCopyPiecesVerified > 0) and the
    /// download completed (so every piece passed SubtleCrypto+Merkle verification). Browser/OPFS-only;
    /// desktop uses the byte[] path (covered by the other web-seed tests).
    /// </summary>
    [TestMethod(Timeout = 240000, RetryCount = 1)]
    public async Task WebSeed_ZeroCopy_BrowserOpfsDownload()
    {
        if (!OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("Zero-copy web-seed download is browser/OPFS-only");
        if (Client.AsyncFileSystem == null) throw new UnsupportedTestException("no AsyncFileSystem on the shared client");

        var torrentBytes = await GetModelsTestTorrentAsync();

        // The shared Client has an OPFS AsyncFileSystem in the browser -> AsyncFSChunkStore
        // (SupportsUint8Array) -> the zero-copy web-seed path fires for this single-file torrent.
        var torrent = Client.Add(torrentBytes);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (!torrent.Done && DateTime.UtcNow < deadline)
                await Task.Delay(200);

            if (!torrent.Done)
                throw new Exception(
                    $"zero-copy download did not complete in 120s: Done={torrent.Done} " +
                    $"progress={torrent.Progress:F3} zeroCopyVerified={torrent.ZeroCopyPiecesVerified} " +
                    $"peers={torrent.NumPeers} hasMetadata={torrent.HasMetadata}");

            if (torrent.ZeroCopyPiecesVerified <= 0)
                throw new Exception(
                    "zero-copy path did not fire (ZeroCopyPiecesVerified=0) — store was not OPFS-backed");

            if (torrent.Files == null || torrent.Files.Length != 1 || torrent.Files[0].Length <= 0)
                throw new Exception("expected a single non-empty file");

            // Done == true means every piece passed SubtleCrypto+Merkle verification on the zero-copy path.
            // Read the head back to confirm real content is retrievable from the OPFS store.
            var head = await torrent.Files[0].ReadAsync(0, 64);
            if (head.Length != 64)
                throw new Exception($"head read returned {head.Length} bytes, expected 64");
        }
        finally
        {
            await Client.RemoveAsync(torrent);
        }
    }

    /// <summary>
    /// A web seed whose URL redirects gives a torrent its pieces, and never the whole file for a piece. Safari drops the Range header at a
    /// redirect, so until 4.2.33 every request got the whole file there, and only the pieces at its beginning were right.
    /// </summary>
    [TestMethod(Timeout = 240000, RetryCount = 1)]
    public async Task WebSeed_UrlThatRedirects_GivesRangesInEveryBrowser()
    {
        using (await RequireModelsRedirectAsync()) { }
        var url = $"{RedirectHubBase()}/hf/{ModelsTestRepo}/{ModelsTestPath}";
        var (bytes, _) = await TorrentCreator.CreateFromUrlAsync(ModelsTestUrl, new TorrentCreatorOptions { MetaVersion = 2, PieceLength = 1 << 20, WebSeeds = new[] { url } });
        var client = new WebTorrentClient(new WebTorrentClientOptions { DefaultTrackers = Array.Empty<string>(), EnableDht = false });
        using var http = new HttpClient();
        try
        {
            var torrent = client.Add(bytes);
            for (int i = 0; i < 1200 && !torrent.Done; i++) await Task.Delay(100);
            if (!torrent.Done) throw new Exception($"not complete after two minutes: progress={torrent.Progress:F3}, paused={torrent.Paused}");

            await using var seed = new WebConn(url, torrent, http);
            long length = torrent.Length, start = length - 5000;
            var want = await torrent.Files![0].ReadAsync(start, 3000);
            for (int i = 0; i < 2; i++)       // the first request meets the redirect, the second knows where it leads
            {
                var got = await seed.FetchRangeAsync(url, start, start + 2999, length);
                if (!got.AsSpan().SequenceEqual(want)) throw new Exception($"request {i}: {got.Length} bytes, expected 3000, or other content");
                if (!OperatingSystem.IsBrowser()) continue;
                using var inJavaScript = await seed.FetchPieceUint8ArrayAsync(start, start + 2999);
                if (!inJavaScript.ReadBytes().AsSpan().SequenceEqual(want)) throw new Exception($"request {i} in JavaScript: {inJavaScript.Length} bytes, expected 3000, or other content");
            }
        }
        finally { await client.DisposeAsync(); }
    }

    /// <summary>
    /// A server that cannot send a part of a file answers with all of it. The part is taken out of a small file. A big one is refused with a clear
    /// error, before its content is read: it would be loaded for every piece.
    /// </summary>
    [TestMethod(Timeout = 60000)]
    public async Task WebSeed_ServerWithoutRanges_SmallFileWorks_BigOneIsRefused()
    {
        if (OperatingSystem.IsBrowser()) throw new UnsupportedTestException("needs a server of its own; a browser cannot listen on a port");
        var small = MakeDeterministicData(100_000, 12);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serve = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient connection;
                try { connection = await listener.AcceptTcpClientAsync(); } catch { return; }
                using (connection)
                {
                    try
                    {
                        var stream = connection.GetStream();
                        var request = new byte[4096];
                        int read = await stream.ReadAsync(request);
                        bool big = Encoding.ASCII.GetString(request, 0, read).StartsWith("GET /big");
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {(big ? WebConn.MaxWholeFile + 1 : small.Length)}\r\nConnection: close\r\n\r\n"));
                        if (!big) await stream.WriteAsync(small);
                        else await stream.ReadAsync(request);       // nothing of the big file is sent: whoever waits for it waits until the test ends
                    }
                    catch (IOException) { }                         // the client has hung up
                }
            }
        });
        var client = new WebTorrentClient(new WebTorrentClientOptions { DefaultTrackers = Array.Empty<string>(), EnableDht = false });
        using var http = new HttpClient();
        try
        {
            var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
            var torrent = await client.SeedAsync("any.bin", small);
            await using var seed = new WebConn(url, torrent, http);
            foreach (var (start, length) in new[] { (0, 1000), (50_000, 20_000), (99_990, 10), (0, 100_000) })
                if (await seed.FetchRangeAsync(url + "/small", start, start + length - 1, small.Length) is var got && !got.AsSpan().SequenceEqual(small.AsSpan(start, length)))
                    throw new Exception($"{length} bytes from {start}: {got.Length} bytes, or other content");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string? error = null;
            try { await seed.FetchRangeAsync(url + "/big", 5000, 5999, WebConn.MaxWholeFile + 1); }
            catch (HttpRequestException ex) { error = ex.Message; }
            if (error?.Contains("whole file") != true) throw new Exception($"the big file: {error ?? "no error"}");
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new Exception($"the big file was refused only after {clock.Elapsed.TotalSeconds:0} s");
        }
        finally { listener.Stop(); await serve; await client.DisposeAsync(); }
    }

    /// <summary>
    /// Keeps the zero-copy verify profiler ALIVE and honest, and records what it measured.
    /// </summary>
    /// <remarks>
    /// 🔴 THIS PROFILER WAS DEAD FOR MONTHS. <c>EnableZcProfiling</c> was hardcoded false and its counters
    /// were accumulated and read NOWHERE, so the "BIG-ARRAY read experiment" it was added to settle could
    /// never be settled. Worse, it could not have answered the question anyway: <c>ZcReadMs</c> summed the
    /// per-leaf <c>Set</c> loop AND the single big <c>ReadBytes</c>, which are exactly the two terms being
    /// compared. This test exists so that never silently happens again.
    /// <para>
    /// ⭐ MEASURED 2026-09-14, mobilenetv3 model (then from the hub, now models.spawndev.com), 1 MiB pieces (64 leaves), 10 pieces, browser:
    /// </para>
    /// <code>
    ///   v2Wall 82.2 ms | digestFire 45.6 (55.5%) digestWait 10.5 (12.8%) leafSet 16.3 (19.8%)
    ///                  | tree 8.0 (9.7%) marshal 1.5 (1.8%) split 0.1 (0.12%)
    ///                  | remainder 0.1 ms (0.1%)
    /// </code>
    /// <para>
    /// ⭐⭐ THE EXPERIMENT'S ANSWER: the big-array read WORKS - one marshal of the whole hash block costs
    /// 1.5 ms - but the per-leaf <c>allHashes.Set(...)</c> loop costs 16.3 ms, 11x that. The cost is the
    /// CROSSING COUNT, not the per-call marshal. Any further work belongs on the ~64 per-leaf crossings
    /// (digestFire + leafSet = 75% of verify), never on the .NET side.
    /// </para>
    /// <para>
    /// ⚠️ AND IT KILLED A "FIX" I WAS ABOUT TO MAKE. The jagged <c>byte[32]</c> split before the Merkle
    /// tree is real redundant copying, and it is 0.12% of verify. Rewriting a BEP 52 hash path for that
    /// would have been risk for nothing. An operation count is not a cost.
    /// </para>
    /// </remarks>
    [TestMethod(Timeout = 240000, RetryCount = 1)]
    public async Task ZcProfile_RecordsVerifyPhaseSplit_AndAccountsForItsOwnWall()
    {
        if (!OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("Zero-copy verify is browser/OPFS-only");
        if (Client.AsyncFileSystem == null) throw new UnsupportedTestException("no AsyncFileSystem on the shared client");

        var torrentBytes = await GetModelsTestTorrentAsync();

        Torrent.EnableZcProfiling = true;
        Torrent.ResetZcProfile();
        var torrent = Client.Add(torrentBytes);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (!torrent.Done && DateTime.UtcNow < deadline)
                await Task.Delay(200);

            var report = Torrent.ZcProfileReport();
            if (!torrent.Done)
                throw new Exception($"download did not complete in 120s: progress={torrent.Progress:F3} || {report}");

            // The profiler must have SEEN something. A green run on an all-zero profile would mean the
            // counters had quietly stopped being written - which is the state this test exists to prevent.
            if (Torrent.ZcV2Pieces == 0 && Torrent.ZcV1Pieces == 0)
                throw new Exception($"the zero-copy verify profiler recorded NOTHING || {report}");

            // This torrent is v2, so the Merkle leaf path is the one that must have run. Asserting the
            // BRANCH (not just "some pieces") stops a v1 fallback from reading as a healthy v2 profile.
            if (torrent.MetaVersion == 2 && Torrent.ZcV2Pieces == 0)
                throw new Exception($"MetaVersion=2 but no piece took the v2 Merkle branch || {report}");

            // An accounting check on the instrument itself: if the phases do not add up to the wall they
            // claim to describe, the split is measuring something other than what ran and every number
            // above it is untrustworthy. 0.1% when this was written; 25% is a loose guard against drift.
            var accounted = Torrent.ZcDigestFireMs + Torrent.ZcDigestWaitMs + Torrent.ZcLeafSetMs
                          + Torrent.ZcMarshalMs + Torrent.ZcSplitMs + Torrent.ZcTreeMs;
            var remainder = Torrent.ZcV2WallMs - accounted;
            if (Torrent.ZcV2WallMs > 0 && Math.Abs(remainder) / Torrent.ZcV2WallMs > 0.25)
                throw new Exception($"verify phase split does not account for its own wall time || {report}");
        }
        finally
        {
            Torrent.EnableZcProfiling = false;
            await Client.RemoveAsync(torrent);
        }
    }

    /// <summary>
    /// A torrent added with zero peers must read real bytes from its HTTP web seed (range requests to models.spawndev.com).
    /// </summary>
    [TestMethod(Timeout = 240000, RetryCount = 2)]
    public async Task WebSeed_Add_ReadsBytesFromWebSeed()
    {
        var torrentBytes = await GetModelsTestTorrentAsync();

        var client = new WebTorrentClient();
        try
        {
            using var addCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var torrent = client.Add(torrentBytes);

            if (!torrent.HasMetadata)
                throw new Exception("Add returned but torrent has no metadata");
            if (torrent.Files == null || torrent.Files.Length < 1)
                throw new Exception("Add returned but Files is empty");

            // Read the first 4 KiB, served by the web seed (zero peers in the swarm).
            var head = await torrent.Files[0].ReadAsync(0, 4096, addCts.Token);
            if (head == null || head.Length == 0)
                throw new Exception("read 0 bytes from web seed");

            // A real ONNX file is non-zero protobuf at offset 0 — guard against a zero-fill read.
            bool anyNonZero = false;
            foreach (var b in head) { if (b != 0) { anyNonZero = true; break; } }
            if (!anyNonZero)
                throw new Exception($"first {head.Length} bytes were all zero — web-seed read returned a hole");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    /// <summary>
    /// Critical-piece prioritization guard. A read marks its pieces <c>Critical()</c>; the picker
    /// must fetch those AHEAD of the normal rarest/sequential walk, and <c>Critical()</c> must kick
    /// the request loop immediately. A TAIL-seek read (last piece = last in sequential order) is the
    /// worst case: before the fix, the read stalled ~21s (browser) because nothing kicked requests
    /// and the walk hadn't reached the tail. After the fix it resolves the tail piece directly, so
    /// even over the network + a fresh client it returns well under the old stall. Threshold is
    /// generous (network) but far below the broken behavior.
    /// </summary>
    [TestMethod(Timeout = 240000, RetryCount = 2)]
    public async Task WebSeed_TailSeekRead_IsPrioritized()
    {
        var torrentBytes = await GetModelsTestTorrentAsync();

        var client = new WebTorrentClient();
        try
        {
            using var addCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var torrent = client.Add(torrentBytes);

            if (torrent.Files == null || torrent.Files.Length < 1 || torrent.Files[0].Length <= 0)
                throw new Exception("Add returned but Files is empty or zero-length");

            var file = torrent.Files[0];
            int chunk = (int)Math.Min(4096, file.Length);
            long tailOffset = file.Length - chunk;

            // Time ONLY the tail read (not the torrent build / add).
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var startUtc = DateTime.UtcNow;
            var tail = await file.ReadAsync(tailOffset, chunk, readCts.Token);
            var elapsed = DateTime.UtcNow - startUtc;

            if (tail == null || tail.Length != chunk)
                throw new Exception($"tail read returned {tail?.Length ?? 0} bytes; expected {chunk}");

            bool anyNonZero = false;
            foreach (var b in tail) { if (b != 0) { anyNonZero = true; break; } }
            if (!anyNonZero)
                throw new Exception($"tail {tail.Length} bytes all zero — read returned a hole, not the prioritized tail piece");

            // Before critical-first prioritization, a cold tail read stalled ~21s+ (browser).
            if (elapsed > TimeSpan.FromSeconds(15))
                throw new Exception(
                    $"tail-seek read took {elapsed.TotalSeconds:F1}s (> 15s) — critical-piece prioritization did not fetch the tail piece ahead of the sequential walk");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    /// <summary>
    /// On-demand inspect guard. Adding a model DESELECTED + a small range read must download
    /// ONLY the touched pieces, not the whole file — this is what lets the Model Inspector read
    /// graph structure from a multi-GB checkpoint without pulling weights. Without the fix,
    /// ReadFileAsync auto-selected the entire file (it saw no selections) and downloaded everything.
    /// Reads the ONNX header and asserts <c>torrent.Downloaded</c> is ~one piece, far below the file.
    /// </summary>
    [TestMethod(Timeout = 240000, RetryCount = 2)]
    public async Task WebSeed_DeselectedRead_DownloadsOnlyTouchedPieces()
    {
        var torrentBytes = await GetModelsTestTorrentAsync();

        var client = new WebTorrentClient();
        try
        {
            using var addCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var torrent = client.Add(torrentBytes, new AddTorrentOptions { Deselect = true });

            if (torrent.Files == null || torrent.Files.Length < 1 || torrent.Files[0].Length <= 0)
                throw new Exception("Add returned but Files is empty or zero-length");

            var file = torrent.Files[0];
            int chunk = (int)Math.Min(4096, file.Length);

            // Read the first 4 KiB (ONNX protobuf header). Deselected, so on-demand picking should
            // fetch only the head piece(s) via Critical(), not auto-select + download the whole file.
            var head = await file.ReadAsync(0, chunk, addCts.Token);
            if (head == null || head.Length != chunk)
                throw new Exception($"deselected read returned {head?.Length ?? 0} bytes; expected {chunk}");

            bool anyNonZero = false;
            foreach (var b in head) { if (b != 0) { anyNonZero = true; break; } }
            if (!anyNonZero)
                throw new Exception("deselected read returned an all-zero head — not a real on-demand fetch");

            // The whole point of deselect: do NOT download the whole file. A 4 KiB read at offset 0
            // touches ~1 piece; allow generous slack (3 pieces) for boundary/endgame. This is robust
            // to model size — a multi-MB model is many pieces, so 3 pieces is a tiny fraction.
            long downloaded = torrent.Downloaded;
            long budget = 3L * torrent.PieceLength;
            if (downloaded > budget)
                throw new Exception(
                    $"deselected read downloaded {downloaded} bytes (> {budget} = 3 pieces) of a {file.Length}-byte file " +
                    "— the whole-file auto-select was not suppressed; on-demand inspect would pull weights");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }
}
