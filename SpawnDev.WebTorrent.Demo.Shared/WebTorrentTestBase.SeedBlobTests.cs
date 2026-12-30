using SpawnDev.SpawnJS.JSObjects;
using SpawnDev.UnitTesting;
using SpawnDev.WebTorrent.Storage;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// Seeding a JS Blob / File in the browser without the content entering the .NET heap
/// (<see cref="TorrentCreator.CreateFromBlobAsync"/>, <see cref="WebTorrentClient.SeedAsync(string, Blob, TorrentCreatorOptions?, AddTorrentOptions?, CancellationToken)"/>).
/// </summary>
/// <remarks>
/// 🔴 The creator half is only worth anything if it is BYTE-IDENTICAL to the managed creators: a different
/// info hash for the same bytes is a different swarm. Every format (v1 SHA-1, v1 SHA-256, v2, hybrid) is
/// compared against <see cref="TorrentCreator.CreateFromStreamAsync"/> at sizes straddling the leaf and piece
/// boundaries, and at a production size with the default piece length.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    private static Blob BlobOf(byte[] data) => new Blob(new[] { data });

    private WebTorrentClient MakeQuietOpfsClient(TorrentStorageLayout layout) => new(new WebTorrentClientOptions
    {
        AsyncFileSystem = Client.AsyncFileSystem ?? throw new UnsupportedTestException("no AsyncFileSystem on the shared client"),
        StorageLayout = layout,
        EnableTrackers = false, EnableDht = false, EnableLsd = false, EnableUtPex = false, EnableWebSeeds = false,
        DefaultTrackers = System.Array.Empty<string>(),
    });

    private static IEnumerable<(string label, TorrentCreatorOptions options)> AllFormats(int pieceLength) => new[]
    {
        ("v1 SHA-1", new TorrentCreatorOptions { PieceLength = pieceLength, HashAlgorithm = "SHA-1" }),
        ("v1 SHA-256", new TorrentCreatorOptions { PieceLength = pieceLength, HashAlgorithm = "SHA-256" }),
        ("v2", new TorrentCreatorOptions { PieceLength = pieceLength, MetaVersion = 2 }),
        ("hybrid", new TorrentCreatorOptions { PieceLength = pieceLength, MetaVersion = 2, Hybrid = true }),
    };

    private static void SameTorrent(string what, (byte[] bytes, TorrentMetadata meta) blob, (byte[] bytes, TorrentMetadata meta) stream)
    {
        if (blob.meta.InfoHash != stream.meta.InfoHash || blob.meta.V2InfoHash != stream.meta.V2InfoHash)
            throw new Exception($"{what}: info hash differs: blob v1 '{blob.meta.InfoHash}' v2 '{blob.meta.V2InfoHash}', stream v1 '{stream.meta.InfoHash}' v2 '{stream.meta.V2InfoHash}'");
        if (blob.meta.PieceCount != stream.meta.PieceCount || blob.meta.TotalLength != stream.meta.TotalLength)
            throw new Exception($"{what}: pieces {blob.meta.PieceCount} vs {stream.meta.PieceCount}, length {blob.meta.TotalLength} vs {stream.meta.TotalLength}");
        // CreationDate is in the outer dict, so compare the info dicts (what the hash covers) and then the piece layers.
        if (!blob.meta.InfoDictBytes.AsSpan().SequenceEqual(stream.meta.InfoDictBytes))
            throw new Exception($"{what}: the info dict bytes differ");
        if ((blob.meta.PieceLayers?.Count ?? 0) != (stream.meta.PieceLayers?.Count ?? 0))
            throw new Exception($"{what}: piece layers {blob.meta.PieceLayers?.Count ?? 0} vs {stream.meta.PieceLayers?.Count ?? 0}");
        if (stream.meta.PieceLayers != null)
            foreach (var kv in stream.meta.PieceLayers)
                if (!blob.meta.PieceLayers!.TryGetValue(kv.Key, out var v) || !v.AsSpan().SequenceEqual(kv.Value))
                    throw new Exception($"{what}: a piece layer differs");
    }

    [TestMethod(Timeout = 120000)]
    public async Task CreateFromBlob_MatchesTheStreamCreator_EveryFormat_AtBoundarySizes()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("Blob + SubtleCrypto are browser APIs");
        const int pl = 32768; // two leaves a piece, so v2 pieces have inner structure
        // one byte, a leaf minus one, a leaf, a leaf plus one, a piece, a piece plus one, several pieces with a short tail
        foreach (var size in new[] { 1, 16383, 16384, 16385, pl, pl + 1, 5 * pl + 12345 })
        {
            var data = MakeDeterministicData(size, seed: size);
            using var blob = BlobOf(data);
            foreach (var (label, options) in AllFormats(pl))
            {
                var fromBlob = await TorrentCreator.CreateFromBlobAsync("blob.bin", blob, options);
                var fromStream = await TorrentCreator.CreateFromStreamAsync("blob.bin", new MemoryStream(data), data.Length, options);
                SameTorrent($"{label} at {size} bytes", fromBlob, fromStream);
            }
        }
    }

    [TestMethod(Timeout = 300000)]
    public async Task CreateFromBlob_MatchesTheStreamCreator_AtProductionSize_DefaultPieceLength()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("Blob + SubtleCrypto are browser APIs");
        // 48 MB with the default piece length: many full pieces, a short tail, every leaf path.
        var data = MakeDeterministicData(48 * 1024 * 1024 + 777, seed: 48);
        using var blob = BlobOf(data);
        foreach (var (label, options) in AllFormats(0))
        {
            var fromBlob = await TorrentCreator.CreateFromBlobAsync("big.bin", blob, options);
            var fromStream = await TorrentCreator.CreateFromStreamAsync("big.bin", new MemoryStream(data), data.Length, options);
            if (fromBlob.metadata.PieceCount < 8) throw new Exception($"{label}: only {fromBlob.metadata.PieceCount} pieces, the fixture is too small to mean anything");
            SameTorrent($"{label} at 48 MB", fromBlob, fromStream);
        }
    }

    [TestMethod(Timeout = 120000)]
    public async Task CreateFromBlobs_MatchesTheInMemoryMultiFileCreator()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("Blob + SubtleCrypto are browser APIs");
        // the same awkward sizes as CreateFromFilePaths: under a piece, exactly a piece, a piece plus one, several pieces, an empty file in the middle
        var sizes = new[] { 1, 16384, 16385, 100_003, 0, 70_000 };
        var inMemory = new List<(string path, byte[] data)>();
        var blobs = new List<(string path, Blob blob)>();
        try
        {
            for (int i = 0; i < sizes.Length; i++)
            {
                var data = MakeDeterministicData(sizes[i], seed: 100 + i);
                var path = $"dir{i % 2}/file{i}.bin";
                inMemory.Add((path, data));
                blobs.Add((path, BlobOf(data)));
            }
            foreach (var alg in new[] { "SHA-1", "SHA-256" })
            {
                var options = new TorrentCreatorOptions { PieceLength = 16384, HashAlgorithm = alg };
                var mem = TorrentCreator.CreateFromMultipleFiles("world", inMemory.ToArray(), options);
                var fromBlobs = await TorrentCreator.CreateFromBlobsAsync("world", blobs.ToArray(), options);
                SameTorrent($"multi-file {alg}", fromBlobs, mem);
            }
        }
        finally { foreach (var b in blobs) b.blob.Dispose(); }
    }

    /// <summary>
    /// The point of the Blob path: a 64 MB file is hashed AND stored without the content entering the .NET heap,
    /// and the stored torrent then serves exactly the bytes it was made from.
    /// </summary>
    [TestMethod(Timeout = 300000)]
    public async Task SeedBlob_64MB_ContentNeverEntersTheManagedHeap_AndReadsBackExactly()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("Blob + SubtleCrypto + OPFS are browser APIs");
        // Build 64 MB of varied content IN JS: 64 references to one 1 MiB random chunk, each behind a unique
        // 7-byte header so no two pieces are alike. Only the 1 MiB chunk ever existed in .NET.
        var chunk = MakeDeterministicData(1024 * 1024, seed: 64);
        using var chunkUa = new Uint8Array(chunk);
        using var chunkBlob = new Blob(new TypedArray[] { chunkUa });
        var parts = new List<Blob>();
        for (int k = 0; k < 64; k++) { parts.Add(new Blob(new[] { $"#{k:D5}|" })); parts.Add(chunkBlob); }
        using var blob = new Blob(parts);
        foreach (var p in parts) if (!ReferenceEquals(p, chunkBlob)) p.Dispose();
        long size = blob.Size;
        if (size != 64L * (1024 * 1024 + 7)) throw new Exception($"fixture is {size} bytes");

        var client = MakeQuietOpfsClient(TorrentStorageLayout.PieceFiles);
        Torrent? torrent = null;
        try
        {
            long before = GC.GetTotalAllocatedBytes(true);
            torrent = await client.SeedAsync($"seedblob-{Guid.NewGuid():N}.bin", blob);
            long allocated = GC.GetTotalAllocatedBytes(true) - before;

            if (!torrent.Done) throw new Exception("the seeded torrent is not Done");
            if (torrent.Length != size) throw new Exception($"torrent length {torrent.Length}, blob {size}");
            // What the calls themselves need was 17 MB in Safari 27, where files are written through a worker. The content would be 64 MB.
            if (allocated > 32L * 1024 * 1024)
                throw new Exception($"seeding a 64 MB Blob allocated {allocated / (1024 * 1024)} MB in .NET: the content went through the managed heap");

            // Every piece is in the store, and sample ranges read back byte-exact (start, a piece seam, the tail).
            var store = torrent._store as IJSChunkStore ?? throw new Exception("the OPFS client did not build a JS store");
            for (int i = 0; i < torrent.PieceCount; i++)
                if (!await store.PieceExistsAsync(i)) throw new Exception($"piece {i} is marked done but the store does not hold it");
            var file = torrent.Files![0];
            foreach (var (offset, length) in new[] { (0L, 4096), ((long)torrent.PieceLength - 100, 200), (size - 5000, 5000) })
            {
                using var got = await file.ReadUint8ArrayAsync(offset, length);
                using var wantSlice = blob.Slice(offset, offset + length);
                using var wantAb = await wantSlice.ArrayBuffer();
                using var want = new Uint8Array(wantAb);
                if (!got.ReadBytes().AsSpan().SequenceEqual(want.ReadBytes()))
                    throw new Exception($"bytes [{offset}, {offset + length}) read back differently from the Blob they were seeded from");
            }

            // And the torrent is exactly the one the creator makes for this Blob.
            var (_, meta) = await TorrentCreator.CreateFromBlobAsync(torrent.Name!, blob);
            if (meta.InfoHash != torrent.InfoHash) throw new Exception($"seeded info hash {torrent.InfoHash}, creator {meta.InfoHash}");
        }
        finally
        {
            if (torrent != null) { try { await client.RemoveWithDataAsync(torrent); } catch { } }
            await client.DisposeAsync();
        }
    }

    /// <summary>A Blob seeded into the ContentFiles layout ends up as the real file on disk.</summary>
    [TestMethod(Timeout = 120000)]
    public async Task SeedBlob_ContentFiles_LeavesTheRealFileOnDisk()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("ContentFiles is an OPFS layout (browser only)");
        var fs = Client.AsyncFileSystem!;
        var client = MakeQuietOpfsClient(TorrentStorageLayout.ContentFiles);
        Torrent? torrent = null;
        string? pieceBase = null, contentBase = null;
        try
        {
            var name = $"seedblob-ctc-{Guid.NewGuid():N}.bin";
            var data = MakeDeterministicData(300_000, seed: 300);
            using var blob = BlobOf(data);
            torrent = await client.SeedAsync(name, blob, new TorrentCreatorOptions { PieceLength = 32768 });
            pieceBase = $"webtorrent/{torrent.PersistKey}";
            contentBase = $"webtorrent-files/{torrent.PersistKey}";
            await torrent.UnpackTask;
            var written = await fs.ReadBytes($"{contentBase}/files/{name}");
            if (written == null || !written.SequenceEqual(data))
                throw new Exception($"the unpacked file is {written?.Length.ToString() ?? "missing"} and does not match the {data.Length} bytes seeded");
        }
        finally
        {
            if (torrent != null) { try { await client.RemoveAsync(torrent); } catch { } }
            await client.DisposeAsync();
            if (pieceBase != null) await DropStoreDir(pieceBase);
            if (contentBase != null) await DropStoreDir(contentBase);
        }
    }

    /// <summary>Several Blobs seeded as one multi-file torrent: every file reads back as itself.</summary>
    [TestMethod(Timeout = 120000)]
    public async Task SeedBlobs_MultiFile_EveryFileReadsBackAsItself()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("Blob + SubtleCrypto + OPFS are browser APIs");
        var client = MakeQuietOpfsClient(TorrentStorageLayout.PieceFiles);
        Torrent? torrent = null;
        var datas = new[] { MakeDeterministicData(40_000, 1), MakeDeterministicData(0, 2), MakeDeterministicData(70_001, 3) };
        var blobs = datas.Select((d, i) => ($"set/part{i}.bin", BlobOf(d))).ToArray();
        try
        {
            torrent = await client.SeedAsync($"seedblobs-{Guid.NewGuid():N}", blobs, new TorrentCreatorOptions { PieceLength = 16384 });
            if (torrent.Files!.Length != datas.Length) throw new Exception($"{torrent.Files.Length} files, expected {datas.Length}");
            for (int i = 0; i < datas.Length; i++)
            {
                var got = await torrent.ReadFileAsync(i);
                if (!got.AsSpan().SequenceEqual(datas[i])) throw new Exception($"file {i} reads back as {got.Length} bytes that do not match the {datas[i].Length} seeded");
            }
        }
        finally
        {
            if (torrent != null) { try { await client.RemoveWithDataAsync(torrent); } catch { } }
            await client.DisposeAsync();
            foreach (var b in blobs) b.Item2.Dispose();
        }
    }
}
