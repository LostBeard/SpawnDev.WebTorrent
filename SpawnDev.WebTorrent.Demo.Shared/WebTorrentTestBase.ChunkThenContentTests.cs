using SpawnDev.UnitTesting;
using SpawnDev.SpawnJS.Toolbox;
using SpawnDev.WebTorrent.Storage;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// <see cref="ChunkThenContentStore"/> - download into piece files, unpack once into content files.
/// </summary>
/// <remarks>
/// <para>
/// 🔴 THE PROPERTY UNDER TEST IS WHERE THE BYTES ARE, not merely that reads work. A store that wrote
/// straight into content files the whole time would pass every round-trip assertion while defeating the
/// entire point, which is that downloading never needs a ranged in-place write. So these assert the
/// FILES ON DISK before and after the unpack, not just what the store hands back.
/// </para>
/// <para>
/// ⚠️ These run in the WINDOW, where <c>createSyncAccessHandle</c> does not exist. That is deliberate:
/// it is the scope the design exists to serve, and if piece-file downloading works here it works
/// everywhere.
/// </para>
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    private const int CtcPiece = 16384;

    private (ChunkThenContentStore Store, string PieceBase, string ContentBase) MakeChunkThenContent(
        string name, params (string Path, long Length)[] files)
    {
        var fs = Client.AsyncFileSystem
            ?? throw new UnsupportedTestException("no AsyncFileSystem on the shared client");

        long offset = 0;
        var infos = new TorrentFileInfo[files.Length];
        for (int i = 0; i < files.Length; i++)
        {
            infos[i] = new TorrentFileInfo
            {
                Name = files[i].Path.Split('/')[^1],
                Path = files[i].Path,
                Length = files[i].Length,
                Offset = offset,
            };
            offset += files[i].Length;
        }
        var pieceBase = $"webtorrent/_test-ctc-{name}";
        var contentBase = $"webtorrent-files/_test-ctc-{name}";
        var pieceCount = (int)((offset + CtcPiece - 1) / CtcPiece);
        return (new ChunkThenContentStore(fs, pieceBase, contentBase, CtcPiece, infos, offset, pieceCount),
            pieceBase, contentBase);
    }

    /// <summary>Fills a store with deterministic pieces and returns what was written.</summary>
    private async Task<Dictionary<int, byte[]>> FillAsync(ChunkThenContentStore store, long total, int seed)
    {
        var written = new Dictionary<int, byte[]>();
        var pieces = (int)((total + CtcPiece - 1) / CtcPiece);
        for (int p = 0; p < pieces; p++)
        {
            int len = (int)Math.Min(CtcPiece, total - (long)p * CtcPiece);
            var data = MakeDeterministicData(len, seed: seed + p);
            written[p] = data;
            await store.PutAsync(p, data);
        }
        return written;
    }

    private async Task<bool> DirExistsAsync(string path)
    {
        var fs = Client.AsyncFileSystem!;
        try { return await fs.DirectoryExists(path); } catch { return false; }
    }

    /// <summary>
    /// Before the unpack the bytes are in PIECE files; after it they are in the torrent's real content
    /// files, the piece files are reclaimed, and every piece still reads back byte for byte.
    /// </summary>
    [TestMethod]
    public async Task ChunkThenContent_DownloadsToPieceFiles_ThenUnpacksToContentFiles()
    {
        if (!OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("OPFS store (browser only)");

        long aLen = CtcPiece * 2 + 3000;          // deliberately not piece-aligned, so a piece straddles
        long bLen = CtcPiece + 1000;
        var (store, pieceBase, contentBase) = MakeChunkThenContent("unpack",
            ("pack/a.bin", aLen), ("pack/b.bin", bLen));
        var fs = Client.AsyncFileSystem!;
        try
        {
            var written = await FillAsync(store, aLen + bLen, seed: 900);

            // --- DOWNLOAD PHASE: piece files exist, content files do NOT ---
            if (store.IsUnpacked)
                throw new Exception("store reported unpacked before UnpackAsync was ever called");
            if (!await fs.FileExists($"{pieceBase}/piece_0"))
                throw new Exception(
                    "piece_0 is not on disk during download - the whole point is that a download writes "
                    + "one file per piece and never needs a ranged in-place write");
            if (await fs.FileExists($"{contentBase}/files/pack/a.bin"))
                throw new Exception(
                    "a content file exists during the download phase - bytes went straight into shared "
                    + "content files, which is exactly the ranged in-place write this design avoids");

            // --- UNPACK ---
            var copied = await store.UnpackAsync();
            if (copied != written.Count)
                throw new Exception($"unpack copied {copied} pieces, expected {written.Count}");
            if (!store.IsUnpacked) throw new Exception("unpack finished but IsUnpacked is still false");

            // --- AFTER: real files on disk, piece files reclaimed ---
            var aBytes = await fs.ReadBytes($"{contentBase}/files/pack/a.bin");
            if (aBytes == null || aBytes.Length != aLen)
                throw new Exception($"a.bin is {aBytes?.Length.ToString() ?? "missing"}, expected {aLen}");
            if (await fs.FileExists($"{pieceBase}/piece_0"))
                throw new Exception("piece_0 survived the unpack - the cache now holds two copies");

            // --- and the data is still correct, read through the store ---
            foreach (var (index, expected) in written)
            {
                var back = await store.GetAsync(index);
                if (back == null || !back.SequenceEqual(expected))
                    throw new Exception($"piece {index} did not read back correctly after the unpack");
            }
        }
        finally
        {
            await store.DisposeAsync();
            await DropStoreDir(pieceBase);
            await DropStoreDir(contentBase);
        }
    }

    /// <summary>
    /// A store opened over an ALREADY unpacked torrent comes up reading content files, and does not
    /// report its pieces missing.
    /// </summary>
    /// <remarks>
    /// 🔴 THE REGRESSION THIS EXISTS FOR is a cached torrent re-downloading itself. After an unpack a
    /// piece has no file of its own, so a store that decided "no piece files, therefore nothing cached"
    /// would discard a complete multi-GB torrent on every reload.
    /// </remarks>
    [TestMethod]
    public async Task ChunkThenContent_ReopenAfterUnpack_ReadsFromContentFiles()
    {
        if (!OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("OPFS store (browser only)");

        long total = CtcPiece * 3;
        var (store, pieceBase, contentBase) = MakeChunkThenContent("reopen", ("solo.bin", total));
        Dictionary<int, byte[]> written;
        try
        {
            written = await FillAsync(store, total, seed: 950);
            await store.UnpackAsync();
        }
        finally { await store.DisposeAsync(); }

        // A SECOND store over the same roots - the reload case.
        var (reopened, _, _) = MakeChunkThenContent("reopen", ("solo.bin", total));
        try
        {
            foreach (var (index, expected) in written)
            {
                if (!await reopened.PieceExistsAsync(index))
                    throw new Exception(
                        $"piece {index} reported MISSING after reopen - a complete torrent would re-download");
                var back = await reopened.GetAsync(index);
                if (back == null || !back.SequenceEqual(expected))
                    throw new Exception($"piece {index} did not read back correctly after reopen");
            }
            if (!reopened.IsUnpacked)
                throw new Exception("reopened store did not recognise it was already unpacked");

            // Idempotent: nothing left to do, and it must not copy anything a second time.
            if (await reopened.UnpackAsync() != 0)
                throw new Exception("a second unpack copied pieces - it is not idempotent");
        }
        finally
        {
            await reopened.DisposeAsync();
            await DropStoreDir(pieceBase);
            await DropStoreDir(contentBase);
        }
    }

    // Nine pieces in two files; piece 2 crosses from the first into the second.
    private static readonly (string Path, long Length)[] CtcTwoFiles = { ("pack/a.bin", CtcPiece * 2 + 3000), ("pack/b.bin", CtcPiece * 6) };
    private const int CtcTwoFilesPieces = 9;

    private static byte[] CtcTwoFilesPiece(int index)
    {
        long total = CtcTwoFiles.Sum(f => f.Length);
        return MakeDeterministicData((int)Math.Min(CtcPiece, total - (long)index * CtcPiece), seed: 7000 + index);
    }

    /// <summary>Exactly these pieces are there, and they have the right bytes.</summary>
    private static async Task AssertHoldsAsync(ChunkThenContentStore store, string when, params int[] expected)
    {
        for (int i = 0; i < CtcTwoFilesPieces; i++)
        {
            bool held = await store.PieceExistsAsync(i);
            if (held != expected.Contains(i)) throw new Exception($"{when}: piece {i} is {(held ? "claimed but was never stored or is bad" : "missing although it was stored")}: {await store.DescribePieceAsync(i)}");
            var bytes = await store.GetAsync(i);
            if (!held && bytes != null) throw new Exception($"{when}: piece {i} is not claimed but returns {bytes.Length} bytes");
            if (held && (bytes == null || !bytes.SequenceEqual(CtcTwoFilesPiece(i)))) throw new Exception($"{when}: piece {i} did not read back as written: {await store.DescribePieceAsync(i)}");
        }
    }

    /// <summary>The torrent is unpacked: its files are complete and the piece files are gone.</summary>
    private async Task AssertUnpackedAsync(ChunkThenContentStore store, string pieceBase, string contentBase)
    {
        if (!store.IsUnpacked) throw new Exception("every piece was unpacked, but IsUnpacked is false");
        var whole = Enumerable.Range(0, CtcTwoFilesPieces).SelectMany(CtcTwoFilesPiece).ToArray();
        int at = 0;
        foreach (var (path, length) in CtcTwoFiles)
        {
            var bytes = await Client.AsyncFileSystem!.ReadBytes($"{contentBase}/files/{path}");
            if (bytes == null || !bytes.AsSpan().SequenceEqual(whole.AsSpan(at, (int)length))) throw new Exception($"{path} is wrong after the unpack ({bytes?.Length.ToString() ?? "missing"} bytes, expected {length})");
            at += (int)length;
        }
        for (int i = 0; i < CtcTwoFilesPieces; i++)
            if (await Client.AsyncFileSystem!.FileExists($"{pieceBase}/piece_{i}")) throw new Exception($"piece_{i} is still there after the unpack");
    }

    private const string NoCreateWritable = "this browser leaves a copy of every file written with createWritable (WebKit bug 337393), so it is never used for content files";

    /// <summary>Safari: there the store refuses to write content files with createWritable, see ChunkThenContent_CloseLeavesCopies_NothingIsUnpacked.</summary>
    private async Task<bool> CreateWritableLeavesCopiesAsync()
    {
        var fs = Client.AsyncFileSystem as SpawnDev.AsyncFileSystem.BrowserWASM.IAsyncBrowserFileSystem ?? throw new UnsupportedTestException("no AsyncFileSystem on the shared client");
        await fs.CreateDirectory("webtorrent-files");
        using var dir = await fs.GetDirectoryHandle("webtorrent-files") ?? throw new Exception("the folder is not there");
        return OPFSFileWriter.UsesWorkerFor(dir);
    }

    /// <summary>Runs the test with content files written in place and, where no file worker can be started, with createWritable().</summary>
    private async Task WithCtcTwoFiles(string name, Func<Func<ChunkThenContentStore>, string, string, Task> test, bool? inPlace = null)
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("OPFS store (browser only)");
        foreach (var worker in new[] { true, false }.Where(w => inPlace == null || w == inPlace))
        {
            if (!worker && await CreateWritableLeavesCopiesAsync())
            {
                if (inPlace == false) throw new UnsupportedTestException(NoCreateWritable);
                continue;
            }
            var (first, pieceBase, contentBase) = MakeChunkThenContent(name, CtcTwoFiles);
            await first.DisposeAsync();
            await DropStoreDir(pieceBase);
            await DropStoreDir(contentBase);
            var before = OPFSFileWriter.InWorker;
            try
            {
                AsyncFSFileStore.ForceWritableFallback = !worker;
                await test(() => MakeChunkThenContent(name, CtcTwoFiles).Store, pieceBase, contentBase);
            }
            catch (Exception ex) when (ex is not UnsupportedTestException) { throw new Exception($"{(worker ? "in place" : "createWritable")}: {ex.Message}", ex); }
            finally
            {
                OPFSFileWriter.InWorker = before;
                AsyncFSFileStore.ForceWritableFallback = false;
                AsyncFSFileStore.TestFailClose = false;
                await DropStoreDir(pieceBase);
                await DropStoreDir(contentBase);
            }
        }
    }

    /// <summary>A download that is interrupted twice goes on where it was. Every start unpacks what there is, and until 4.2.26 the second one found nothing.</summary>
    [TestMethod]
    public Task ChunkThenContent_InterruptedTwice_KeepsItsPieces() => WithCtcTwoFiles("twice", async (open, pieceBase, contentBase) =>
    {
        await using (var store = open())
            for (int i = 0; i < 4; i++) await store.PutAsync(i, CtcTwoFilesPiece(i));
        await using (var store = open())
        {
            await store.UnpackAsync();      // what WebTorrentClient.InitStorageAsync does
            await AssertHoldsAsync(store, "second start", 0, 1, 2, 3);
            for (int i = 4; i < 7; i++) await store.PutAsync(i, CtcTwoFilesPiece(i));
            await AssertHoldsAsync(store, "second start, three more", 0, 1, 2, 3, 4, 5, 6);
        }
        await using (var store = open())
        {
            await AssertHoldsAsync(store, "third start", 0, 1, 2, 3, 4, 5, 6);
            await store.UnpackAsync();
            await AssertHoldsAsync(store, "third start, unpacked", 0, 1, 2, 3, 4, 5, 6);
            for (int i = 7; i < CtcTwoFilesPieces; i++) await store.PutAsync(i, CtcTwoFilesPiece(i));
            await store.UnpackAsync();
            await AssertUnpackedAsync(store, pieceBase, contentBase);
        }
    });

    /// <summary>A piece that arrives while the others are unpacked is not removed with their piece files.</summary>
    [TestMethod]
    public Task ChunkThenContent_PieceStoredWhileUnpacking_IsKept() => WithCtcTwoFiles("meanwhile", async (open, pieceBase, contentBase) =>
    {
        await using var store = open();
        for (int i = 1; i < CtcTwoFilesPieces; i++) await store.PutAsync(i, CtcTwoFilesPiece(i));
        Task? late = null;
        await store.UnpackAsync((_, _) => late ??= store.PutAsync(0, CtcTwoFilesPiece(0)));
        await late!;
        await AssertHoldsAsync(store, "after the unpack", Enumerable.Range(0, CtcTwoFilesPieces).ToArray());
        await store.UnpackAsync();
        await AssertUnpackedAsync(store, pieceBase, contentBase);
    });

    /// <summary>In an unpacked torrent with a file that Safari spoiled, only the bad pieces are fetched again, not all of them.</summary>
    [TestMethod]
    public Task ChunkThenContent_SpoiledFile_OnlyItsPiecesAgain() => WithCtcTwoFiles("spoiled", async (open, pieceBase, contentBase) =>
    {
        await using (var store = open())
        {
            for (int i = 0; i < CtcTwoFilesPieces; i++) await store.PutAsync(i, CtcTwoFilesPiece(i));
            await store.UnpackAsync();
            await AssertUnpackedAsync(store, pieceBase, contentBase);
        }
        // See FileStore_WrongFilesFromSafari_SpoiledPiecesFetchedAgain: all of piece 2 is in both files.
        var fs = Client.AsyncFileSystem!;
        string a = $"{contentBase}/files/pack/a.bin", b = $"{contentBase}/files/pack/b.bin";
        await fs.Write(a, (await fs.ReadBytes(a))![..(CtcPiece * 2)].Concat(CtcTwoFilesPiece(2)).ToArray());
        await fs.Write(b, CtcTwoFilesPiece(2).Concat((await fs.ReadBytes(b))![CtcPiece..]).ToArray());

        await using var again = open();
        await AssertHoldsAsync(again, "with a spoiled file", 0, 1, 4, 5, 6, 7, 8);
        await again.PutAsync(2, CtcTwoFilesPiece(2));
        await again.PutAsync(3, CtcTwoFilesPiece(3));
        var copied = await again.UnpackAsync();
        if (copied != 2) throw new Exception($"{copied} pieces were unpacked again, expected the two bad ones");
        await AssertUnpackedAsync(again, pieceBase, contentBase);
    });

    /// <summary>When a content file cannot be closed, as on a full disk, the piece files are the only good copy and stay.</summary>
    [TestMethod]
    public Task ChunkThenContent_CloseFails_PieceFilesStay() => WithCtcTwoFiles("close", async (open, pieceBase, contentBase) =>
    {
        var all = Enumerable.Range(0, CtcTwoFilesPieces).ToArray();
        await using (var store = open())
        {
            foreach (var i in all) await store.PutAsync(i, CtcTwoFilesPiece(i));
            AsyncFSFileStore.TestFailClose = true;
            await store.UnpackAsync();
            AsyncFSFileStore.TestFailClose = false;
            if (store.IsUnpacked) throw new Exception("the store says it is unpacked, but no content file could be closed");
            await AssertHoldsAsync(store, "after the failed unpack", all);
        }
        await using var again = open();
        await AssertHoldsAsync(again, "next start", all);
        await again.UnpackAsync();
        await AssertUnpackedAsync(again, pieceBase, contentBase);
    }, inPlace: false);

    /// <summary>
    /// Where files are written through a worker, as in a Safari page, a torrent is stored, unpacked and repaired like anywhere else, and no
    /// unfinished file stays behind.
    /// </summary>
    [TestMethod]
    public Task ChunkThenContent_FilesWrittenInAWorker_SameAsElsewhere() => WithCtcTwoFiles("worker", async (open, pieceBase, contentBase) =>
    {
        OPFSFileWriter.InWorker = true;
        var all = Enumerable.Range(0, CtcTwoFilesPieces).ToArray();
        await using (var store = open())
        {
            foreach (var i in all) await store.PutAsync(i, CtcTwoFilesPiece(i));
            foreach (var file in await Client.AsyncFileSystem!.GetFiles(pieceBase))
                if (file.EndsWith(OPFSFileWriter.Ending)) throw new Exception($"{file} was left in the piece folder");
            await store.UnpackAsync();
            await AssertUnpackedAsync(store, pieceBase, contentBase);
            await Task.WhenAll(store.PutAsync(3, CtcTwoFilesPiece(3)), store.PutAsync(4, CtcTwoFilesPiece(4)));      // two repairs at once in one file
            await AssertHoldsAsync(store, "after two repairs", all);
        }
        await using var again = open();
        await AssertHoldsAsync(again, "next start", all);
        await AssertUnpackedAsync(again, pieceBase, contentBase);
    }, inPlace: true);

    /// <summary>
    /// In a Safari page that can start no worker, every closed content file would leave a copy of itself on the disk
    /// (https://bugs.webkit.org/show_bug.cgi?id=337393). There pieces stay in their piece files, repairs too, until a worker can be had.
    /// </summary>
    [TestMethod]
    public Task ChunkThenContent_CloseLeavesCopies_NothingIsUnpacked() => WithCtcTwoFiles("copies", async (open, pieceBase, contentBase) =>
    {
        var all = Enumerable.Range(0, CtcTwoFilesPieces).ToArray();
        var fs = Client.AsyncFileSystem!;
        void SafariWithoutWorker(bool on) { OPFSFileWriter.InWorker = on; AsyncFSFileStore.ForceWritableFallback = on; }
        await using (var store = open())
        {
            foreach (var i in all) await store.PutAsync(i, CtcTwoFilesPiece(i));
            SafariWithoutWorker(true);
            if (await store.UnpackAsync() != 0 || store.IsUnpacked) throw new Exception("the torrent was unpacked although each close leaves a copy of the file");
            foreach (var (path, _) in CtcTwoFiles)
                if (await fs.FileExists($"{contentBase}/files/{path}")) throw new Exception($"{path} was written although each close leaves a copy of it");
            await AssertHoldsAsync(store, "not unpacked", all);

            SafariWithoutWorker(false);
            await store.UnpackAsync();
            await AssertUnpackedAsync(store, pieceBase, contentBase);

            // A repair in a torrent that is unpacked already.
            SafariWithoutWorker(true);
            await store.PutAsync(3, CtcTwoFilesPiece(3));
            if (!await fs.FileExists($"{pieceBase}/piece_3")) throw new Exception("the repaired piece was written into its content file, which leaves a copy of that file");
            await AssertHoldsAsync(store, "after the repair", all);
        }
        await using var again = open();
        await AssertHoldsAsync(again, "next start", all);
        SafariWithoutWorker(false);
        if (await again.UnpackAsync() != 1) throw new Exception("not only the repaired piece was unpacked again");
        await AssertUnpackedAsync(again, pieceBase, contentBase);
    }, inPlace: true);

    /// <summary>A content file that another tab has open cannot be written. The piece files stay, and the next unpack finishes the work.</summary>
    [TestMethod]
    public Task ChunkThenContent_FileOpenInAnotherTab_UnpackedLater() => WithCtcTwoFiles("locked", async (open, pieceBase, contentBase) =>
    {
        var all = Enumerable.Range(0, CtcTwoFilesPieces).ToArray();
        var fs = Client.AsyncFileSystem!;
        await using var store = open();
        foreach (var i in all) await store.PutAsync(i, CtcTwoFilesPiece(i));
        await fs.CreateDirectory($"{contentBase}/files/pack");
        using (var dir = await ((SpawnDev.AsyncFileSystem.IAsyncBrowserFileSystem)fs).GetDirectoryHandle($"{contentBase}/files/pack"))
        await using (var other = await OPFSFile.Open(dir!, "b.bin"))
        {
            string? said = null;
            try { await store.UnpackAsync(); } catch (IOException ex) { said = ex.Message; }
            if (said?.Contains("b.bin is open in another tab") != true) throw new Exception($"unpacking into a locked file: {said ?? "no error"}; expected one that names the file");
            if (store.IsUnpacked) throw new Exception("the store says it is unpacked, but one of its files could not be written");
            await AssertHoldsAsync(store, "while the file is locked", all);
        }
        await store.UnpackAsync();
        await AssertUnpackedAsync(store, pieceBase, contentBase);
    }, inPlace: true);

    /// <summary>Two tabs hold the same torrent and one unpacks it, which removes the piece files: the other one reads the content files.</summary>
    [TestMethod]
    public Task ChunkThenContent_UnpackedInAnotherTab_StillReads() => WithCtcTwoFiles("tabs", async (open, pieceBase, contentBase) =>
    {
        var all = Enumerable.Range(0, CtcTwoFilesPieces).ToArray();
        await using var here = open();
        await using var there = open();
        foreach (var i in all) await here.PutAsync(i, CtcTwoFilesPiece(i));
        // As a torrent reads: a part of a piece, which keeps its file at hand.
        async Task ReadThere(string when)
        {
            foreach (var i in all)
                if (await there.GetAsync(i, 100, 1000) is not { } bytes || !bytes.AsSpan().SequenceEqual(CtcTwoFilesPiece(i).AsSpan(100, 1000)))
                    throw new Exception($"{when}: piece {i} cannot be read in the other tab: {await there.DescribePieceAsync(i)}");
        }
        await ReadThere("before the unpack");
        await here.UnpackAsync();
        await AssertUnpackedAsync(here, pieceBase, contentBase);
        await ReadThere("after the unpack");
        await AssertUnpackedAsync(there, pieceBase, contentBase);
    });

    // A torrent of the size people download: 128 pieces of 1 MiB in two files, piece 95 crosses from the first into the second. The two tests
    // differ only in how the content files are written, so their times compare the two ways (in place: 4.2.27; createWritable: before).
    [TestMethod(Timeout = 120000)]
    public Task ChunkThenContent_Unpack128MB_InPlace() => Unpack128MB(inPlace: true);

    [TestMethod(Timeout = 120000)]
    public Task ChunkThenContent_Unpack128MB_CreateWritable() => Unpack128MB(inPlace: false);

    private async Task Unpack128MB(bool inPlace)
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("OPFS store (browser only)");
        if (await CreateWritableLeavesCopiesAsync() && !inPlace) throw new UnsupportedTestException(NoCreateWritable);
        const int piece = 1 << 20, count = 128;
        const long total = (long)piece * count, first = piece * 95L + 12345;
        TorrentFileInfo[] files =
        {
            new() { Name = "a.bin", Path = "big/a.bin", Length = first, Offset = 0 },
            new() { Name = "b.bin", Path = "big/b.bin", Length = total - first, Offset = first },
        };
        var name = inPlace ? "big-inplace" : "big-writable";
        string pieceBase = $"webtorrent/_test-ctc-{name}", contentBase = $"webtorrent-files/_test-ctc-{name}";
        await DropStoreDir(pieceBase);
        await DropStoreDir(contentBase);
        var bytes = MakeDeterministicData(piece, seed: 4227);
        byte[] Mark(int index) => BitConverter.GetBytes(0x5EED0000 + index);
        try
        {
            AsyncFSFileStore.ForceWritableFallback = !inPlace;
            await using var store = new ChunkThenContentStore(Client.AsyncFileSystem!, pieceBase, contentBase, piece, files, total, count);
            for (int i = 0; i < count; i++)
            {
                Mark(i).CopyTo(bytes, 0);
                Mark(i).CopyTo(bytes, piece - 4);
                await store.PutAsync(i, bytes);
            }
            await store.UnpackAsync();
            if (!store.IsUnpacked) throw new Exception("the torrent was not unpacked");
            for (int i = 0; i < count; i++)
                if (await store.GetAsync(i, 0, 4) is not { } head || !head.SequenceEqual(Mark(i)) || await store.GetAsync(i, piece - 4, 4) is not { } tail || !tail.SequenceEqual(Mark(i)))
                    throw new Exception($"piece {i} is wrong after the unpack: {await store.DescribePieceAsync(i)}");
            if (await Client.AsyncFileSystem!.FileExists($"{pieceBase}/piece_{count - 1}")) throw new Exception("piece files are still there after the unpack");
        }
        finally
        {
            AsyncFSFileStore.ForceWritableFallback = false;
            await DropStoreDir(pieceBase);
            await DropStoreDir(contentBase);
        }
    }
}
