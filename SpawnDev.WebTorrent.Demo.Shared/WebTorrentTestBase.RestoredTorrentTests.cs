using SpawnDev.SpawnJS.JSObjects;
using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// A torrent that comes back after a page reload must do what it did before it: announce to its trackers and serve its files.
/// </summary>
/// <remarks>
/// Found by TJ on the live demo (2026-12-16) with a two-file torrent: the computer that had downloaded it never contacted a tracker again after
/// a reload, and the one that had created it said "seeding" while every newcomer stalled at 0%.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    private static readonly string[] RestoreTrackers = { "wss://tracker-one.invalid/announce", "wss://tracker-two.invalid/announce" };
    private const string RestoreWebSeed = "https://seed.invalid/files/";

    private static (string path, byte[] data)[] RestoreFiles() => new[]
    {
        ("one.mp4", MakeDeterministicData(70_001, 91)),
        ("more/two.mp4", MakeDeterministicData(90_002, 92)),
    };

    /// <summary>
    /// A real WebRTC pair inside this page: host candidates only, signalled directly. Returns how to say how far the two have got: twice in
    /// some 3,700 pairs (12-25, Chrome; cause not found) both took offer and answer and never connected. An app gets over that, since the torrent drops such a peer after 25 s
    /// and takes another; a test has only this one.
    /// </summary>
    private static async Task<Func<string>> ConnectInPage(Torrent leech, Torrent seed)
    {
        var a = new RtcPeer(initiator: true, iceServers: System.Array.Empty<string>());
        var b = new RtcPeer(initiator: false, iceServers: System.Array.Empty<string>());
        var log = new List<string>();
        async Task Pass(SignalData d, RtcPeer to)
        {
            var addresses = (d.Sdp ?? "").Split('\n').Count(l => l.StartsWith("a=candidate:"));
            try { await to.Signal(d); log.Add($"{d.Type} with {addresses} addresses taken"); }
            catch (Exception ex) { log.Add($"{d.Type} refused: {ex.Message}"); }
        }
        a.OnSignal += d => _ = Pass(d, b);
        b.OnSignal += d => _ = Pass(d, a);
        foreach (var (peer, name) in new[] { (a, "leech"), (b, "seed") })
        {
            peer.OnConnect += () => log.Add($"{name} connected");
            peer.OnDisconnect += () => log.Add($"{name} disconnected");
            peer.OnError += ex => log.Add($"{name}: {ex.Message}");
        }
        leech.AddPeer(a);
        seed.AddPeer(b);
        await b.InitAsync();
        await a.InitAsync();
        var (pa, pb) = (a.PeerConnection, b.PeerConnection);
        static string State(SpawnDev.RTC.IRTCPeerConnection? pc)
        {
            try { return pc == null ? "gone" : $"{pc.ConnectionState}, ice {pc.IceConnectionState}, gathering {pc.IceGatheringState}, signaling {pc.SignalingState}"; }
            catch (Exception ex) { return ex.Message; } // disposed meanwhile
        }
        static string Wires(Torrent t) => string.Join(" ", t.GetWires().Select(w =>
            $"[interested {w.AmInterested}/{w.PeerInterested}, choked {w.PeerChoking}/{w.AmChoking}, peer has {(w.PeerHasAll ? "all" : w.PeerPieces?.Count(p => p).ToString() ?? "unknown")}]"));
        return () => $"{string.Join(", ", log)}; leech {State(pa)}; seed {State(pb)}; leech {leech.CompletedPieces}/{leech.PieceCount} {Wires(leech)}; seed {seed.CompletedPieces}/{seed.PieceCount} {Wires(seed)}";
    }

    private static async Task<Torrent> SeedRestoreFilesAsync(WebTorrentClient client, string name)
    {
        var blobs = RestoreFiles().Select(f => (f.path, blob: new Blob(new[] { f.data }))).ToArray();
        try { return await client.SeedAsync(name, blobs, new TorrentCreatorOptions { PieceLength = 16384, HashAlgorithm = "SHA-1" }); }
        finally { foreach (var (_, blob) in blobs) blob.Dispose(); }
    }

    private static async Task AssertServesANewcomer(Torrent seed, string what)
    {
        await using var newcomer = new WebTorrentClient(new WebTorrentClientOptions
        {
            EnableTrackers = false, EnableDht = false, EnableLsd = false, EnableUtPex = false, EnableWebSeeds = false,
            DefaultTrackers = System.Array.Empty<string>(),
        });
        var leech = newcomer.Add($"magnet:?xt=urn:btih:{seed.InfoHash}");
        var state = await ConnectInPage(leech, seed);
        var until = DateTime.UtcNow.AddSeconds(45);
        while (!leech.Done && DateTime.UtcNow < until) await Task.Delay(50);
        if (!leech.Done) throw new Exception($"{what}: a newcomer got {leech.CompletedPieces}/{leech.PieceCount} pieces in 45 s from a seeder that says Done={seed.Done} ({state()})");
        var expected = RestoreFiles();
        for (int i = 0; i < expected.Length; i++)
        {
            if (!(await leech.ReadFileAsync(i)).AsSpan().SequenceEqual(expected[i].data))
                throw new Exception($"{what}: the newcomer got different bytes for {expected[i].path}");
        }
    }

    /// <summary>Storage keys files by Path, so the creator and the parser must agree on it, on every platform.</summary>
    [TestMethod]
    public async Task CreatedMetadata_NamesFilesExactlyAsTheParserDoes()
    {
        await Task.CompletedTask;
        var v1 = new TorrentCreatorOptions { PieceLength = 16384, HashAlgorithm = "SHA-1" };
        var v2 = new TorrentCreatorOptions { PieceLength = 16384, MetaVersion = 2 };
        var hybrid = new TorrentCreatorOptions { PieceLength = 16384, MetaVersion = 2, Hybrid = true };
        var several = RestoreFiles();
        // As whole strings "data-1.bin" sorts before "data/x.bin"; in the file tree it comes after.
        var mixed = new[] { ("data-1.bin", several[0].data), ("data/x.bin", several[1].data), ("a.bin", several[0].data) };
        var cases = new (string what, (byte[] bytes, TorrentMetadata meta) made)[]
        {
            ("v1, several files", TorrentCreator.CreateFromMultipleFiles("SomeVideos", several, v1)),
            ("v1, one file under another torrent name", TorrentCreator.CreateFromMultipleFiles("SomeVideos", several[..1], v1)),
            ("v1, single file", TorrentCreator.CreateFromBytes("one.mp4", several[0].data, v1)),
            ("v2, several files", TorrentCreator.CreateFromMultipleFiles("SomeVideos", several, v2)),
            ("v2, folder next to a similar name", TorrentCreator.CreateFromMultipleFiles("SomeVideos", mixed, v2)),
            ("hybrid, several files", TorrentCreator.CreateFromMultipleFiles("SomeVideos", several, hybrid)),
            ("hybrid, folder next to a similar name", TorrentCreator.CreateFromMultipleFiles("SomeVideos", mixed, hybrid)),
        };
        foreach (var (what, made) in cases)
        {
            string Describe(TorrentMetadata m) => string.Join(" | ", m.Files!.Select(f => $"{f.Path} [{f.Name}] {f.Length} @{f.Offset}").OrderBy(s => s, StringComparer.Ordinal));
            var created = Describe(made.meta);
            var parsed = Describe(TorrentParser.Parse(made.bytes));
            if (created != parsed) throw new Exception($"{what}: created {created}, but parsing the same .torrent gives {parsed}");
            var createdHashes = string.Join(" ", made.meta.PieceHashes!.Select(Convert.ToHexString));
            if (createdHashes != string.Join(" ", TorrentParser.Parse(made.bytes).PieceHashes!.Select(Convert.ToHexString)))
                throw new Exception($"{what}: the created piece hashes differ from the parsed ones");
        }
        var v1Paths = string.Join(" | ", cases[0].made.meta.Files!.Select(f => f.Path));
        if (v1Paths != "SomeVideos/one.mp4 | SomeVideos/more/two.mp4") throw new Exception($"unexpected v1 paths: {v1Paths}");
    }

    /// <summary>The creator reloads its page: the torrent must still send its files.</summary>
    [TestMethod(Timeout = 180000)]
    public async Task Restored_SeededMultiFile_StillServesItsFiles()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("ContentFiles is an OPFS layout (browser only)");
        var root = $"wt-restore-seed-{Guid.NewGuid():N}";
        try
        {
            string hash;
            await using (var first = MakeRootedClient(root, TorrentStorageLayout.ContentFiles))
            {
                var t = await SeedRestoreFilesAsync(first, "SomeVideos");
                await t.UnpackTask;
                await t.WhenPersistedAsync();
                hash = t.InfoHash!;
            }
            await using var second = MakeRootedClient(root, TorrentStorageLayout.ContentFiles);
            second.ResumeRestoredTorrents = true;
            await second.InitStorageAsync();
            var back = second.Get(hash) ?? throw new Exception("the torrent was not restored");
            if (!back.Done) throw new Exception($"the restored torrent has {back.CompletedPieces}/{back.PieceCount} pieces");
            await AssertServesANewcomer(back, "restored seeder");
        }
        finally { await DropStoreDir(root); await DropStoreDir(root + "-files"); }
    }

    /// <summary>Content saved by 4.2.24 and older sits one folder up ("one.mp4", not "SomeVideos/one.mp4"): it must be found, not lost.</summary>
    [TestMethod(Timeout = 180000)]
    public async Task Restored_ContentSavedUnderTheOldPath_IsFoundAndServed()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("ContentFiles is an OPFS layout (browser only)");
        var fs = Client.AsyncFileSystem!;
        var root = $"wt-restore-old-{Guid.NewGuid():N}";
        try
        {
            string hash, files;
            await using (var first = MakeRootedClient(root, TorrentStorageLayout.ContentFiles))
            {
                var t = await SeedRestoreFilesAsync(first, "SomeVideos");
                await t.UnpackTask;
                await t.WhenPersistedAsync();
                hash = t.InfoHash!;
                files = $"{root}-files/{t.PersistKey}/files";
            }
            // Put the files where the older version put them.
            foreach (var (path, data) in RestoreFiles())
            {
                var slash = path.LastIndexOf('/');
                if (slash > 0) await fs.CreateDirectory($"{files}/{path[..slash]}");
                await fs.Write($"{files}/{path}", data);
            }
            await fs.Remove($"{files}/SomeVideos", recursive: true);

            await using var second = MakeRootedClient(root, TorrentStorageLayout.ContentFiles);
            second.ResumeRestoredTorrents = true;
            await second.InitStorageAsync();
            var back = second.Get(hash) ?? throw new Exception("the torrent was not restored");
            if (!back.Done) throw new Exception($"the restored torrent has {back.CompletedPieces}/{back.PieceCount} pieces: the files under the old path were not found");
            await AssertServesANewcomer(back, "content under the old path");
        }
        finally { await DropStoreDir(root); await DropStoreDir(root + "-files"); }
    }

    /// <summary>A content file that is gone must not be claimed: no "100%, seeding" over bytes that cannot be read.</summary>
    [TestMethod(Timeout = 120000)]
    public async Task Restored_MissingContentFile_IsNotClaimed()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("ContentFiles is an OPFS layout (browser only)");
        var fs = Client.AsyncFileSystem!;
        var root = $"wt-restore-gone-{Guid.NewGuid():N}";
        try
        {
            string hash, files;
            await using (var first = MakeRootedClient(root, TorrentStorageLayout.ContentFiles))
            {
                var t = await SeedRestoreFilesAsync(first, "SomeVideos");
                await t.UnpackTask;
                await t.WhenPersistedAsync();
                hash = t.InfoHash!;
                files = $"{root}-files/{t.PersistKey}/files";
            }
            await fs.Remove($"{files}/SomeVideos/more", recursive: true);

            await using var second = MakeRootedClient(root, TorrentStorageLayout.ContentFiles);
            await second.InitStorageAsync();
            var back = second.Get(hash) ?? throw new Exception("the torrent was not restored");
            if (back.Done) throw new Exception("the torrent says it is complete, but one of its files is gone");
        }
        finally { await DropStoreDir(root); await DropStoreDir(root + "-files"); }
    }

    /// <summary>A downloader reloads its page: the torrent must still know its trackers and web seeds. The metadata came from a peer, without them.</summary>
    [TestMethod(Timeout = 180000)]
    public async Task Restored_MagnetTorrent_KeepsItsTrackersAndWebSeeds_AndServes()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("restore from OPFS is a browser path");
        var root = $"wt-restore-magnet-{Guid.NewGuid():N}";
        var seedRoot = $"wt-restore-magnet-seed-{Guid.NewGuid():N}";
        try
        {
            string hash;
            await using (var seeder = MakeRootedClient(seedRoot, TorrentStorageLayout.PieceFiles))
            await using (var first = MakeRootedClient(root, TorrentStorageLayout.ContentFiles))
            {
                var seed = await SeedRestoreFilesAsync(seeder, "SomeVideos");
                hash = seed.InfoHash!;
                var t = first.Add($"magnet:?xt=urn:btih:{hash}&dn=SomeVideos"
                    + string.Concat(RestoreTrackers.Select(u => "&tr=" + Uri.EscapeDataString(u))) + "&ws=" + Uri.EscapeDataString(RestoreWebSeed));
                await ConnectInPage(t, seed);
                var until = DateTime.UtcNow.AddSeconds(45);
                while (!t.Done && DateTime.UtcNow < until) await Task.Delay(50);
                if (!t.Done) throw new Exception($"fixture: the download did not finish ({t.CompletedPieces}/{t.PieceCount})");
                await t.UnpackTask;
                await t.WhenPersistedAsync();
            }
            await using var second = MakeRootedClient(root, TorrentStorageLayout.ContentFiles);
            second.ResumeRestoredTorrents = true;
            await second.InitStorageAsync();
            var back = second.Get(hash) ?? throw new Exception("the torrent was not restored");
            if (!back.AnnounceUrls.SequenceEqual(RestoreTrackers))
                throw new Exception($"the restored torrent has trackers [{string.Join(", ", back.AnnounceUrls)}], expected the magnet's two: it cannot announce after a reload");
            if (!back.UrlList.Contains(RestoreWebSeed)) throw new Exception("the restored torrent lost the magnet's web seed");
            if (!back.Done) throw new Exception($"the restored torrent has {back.CompletedPieces}/{back.PieceCount} pieces");
            await AssertServesANewcomer(back, "restored downloader");
        }
        finally { foreach (var r in new[] { root, seedRoot }) { await DropStoreDir(r); await DropStoreDir(r + "-files"); } }
    }

    /// <summary>An entry saved by 4.2.24 and older from a magnet has no trackers at all: it gets the client's defaults, a private one does not.</summary>
    [TestMethod(Timeout = 120000)]
    public async Task Restored_EntryWithoutTrackers_GetsTheDefaultTrackers_UnlessPrivate()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("restore from OPFS is a browser path");
        foreach (var isPrivate in new[] { false, true })
        {
            var root = $"wt-restore-bare-{Guid.NewGuid():N}";
            try
            {
                string hash;
                await using (var first = MakeRootedClient(root, TorrentStorageLayout.PieceFiles))
                {
                    var t = await first.SeedAsync("bare.bin", MakeDeterministicData(40_000, 93), new TorrentCreatorOptions { PieceLength = 16384, HashAlgorithm = "SHA-1", IsPrivate = isPrivate });
                    await t.WhenPersistedAsync();
                    hash = t.InfoHash!;
                }
                await using var second = MakeRootedClient(root, TorrentStorageLayout.PieceFiles);
                second.DefaultTrackers = RestoreTrackers;
                await second.InitStorageAsync();
                var back = second.Get(hash) ?? throw new Exception("the torrent was not restored");
                var expected = isPrivate ? System.Array.Empty<string>() : RestoreTrackers;
                if (!back.AnnounceUrls.SequenceEqual(expected))
                    throw new Exception($"private={isPrivate}: restored with trackers [{string.Join(", ", back.AnnounceUrls)}], expected [{string.Join(", ", expected)}]");
            }
            finally { await DropStoreDir(root); await DropStoreDir(root + "-files"); }
        }
    }
}
