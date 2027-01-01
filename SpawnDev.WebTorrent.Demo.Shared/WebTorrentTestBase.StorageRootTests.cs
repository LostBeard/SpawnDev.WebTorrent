using SpawnDev.UnitTesting;
using SpawnDev.WebTorrent.Storage;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// <see cref="WebTorrentClient.StorageRoot"/>: apps sharing one web origin (one OPFS) keep separate torrent stores.
/// </summary>
/// <remarks>
/// 🔴 Found on lostbeard.github.io: the WebTorrent demo and the ILGPU.ML demo are one origin, and both kept torrents under
/// "webtorrent/". The WebTorrent demo on ContentFiles would have migrated the ML demo's cached models out of the piece layout
/// that demo reads.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    private WebTorrentClient MakeRootedClient(string root, TorrentStorageLayout layout = TorrentStorageLayout.PieceFiles, bool webSeeds = false) => new(new WebTorrentClientOptions
    {
        AsyncFileSystem = Client.AsyncFileSystem ?? throw new UnsupportedTestException("no AsyncFileSystem on the shared client"),
        StorageRoot = root,
        StorageLayout = layout,
        EnableTrackers = false, EnableDht = false, EnableLsd = false, EnableUtPex = false, EnableWebSeeds = webSeeds,
        DefaultTrackers = System.Array.Empty<string>(),
    });

    [TestMethod(Timeout = 120000)]
    public async Task StorageRoot_IsolatesAppsOnOneOrigin()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("OPFS is a browser store");
        var fs = Client.AsyncFileSystem!;
        string rootA = $"wt-root-a-{Guid.NewGuid():N}", rootB = $"wt-root-b-{Guid.NewGuid():N}";
        try
        {
            string hash, key;
            var a = MakeRootedClient(rootA);
            try
            {
                var t = await a.SeedAsync($"root-iso-{Guid.NewGuid():N}.bin", MakeDeterministicData(50_000, 81));
                await t.WhenPersistedAsync();
                hash = t.InfoHash!; key = t.PersistKey!;
            }
            finally { await a.DisposeAsync(); }

            // Everything A persisted is under A's root, and nothing under the default root.
            if (!await fs.FileExists($"{rootA}/_state/{key}.torrent")) throw new Exception($"no {rootA}/_state/{key}.torrent: the metadata did not go under the client's root");
            if (!await fs.DirectoryExists($"{rootA}/{key}")) throw new Exception($"no {rootA}/{key}: the pieces did not go under the client's root");
            if (await fs.FileExists($"{WebTorrentClient.DefaultStorageRoot}/_state/{key}.torrent")) throw new Exception("the torrent was also persisted under the default root");

            // A client on another root does not see it; a client on the same root does.
            var b = MakeRootedClient(rootB);
            try
            {
                await b.InitStorageAsync();
                if (b.Get(hash) != null) throw new Exception("a client on another StorageRoot restored this app's torrent");
            }
            finally { await b.DisposeAsync(); }
            var a2 = MakeRootedClient(rootA);
            try
            {
                await a2.InitStorageAsync();
                var back = a2.Get(hash) ?? throw new Exception("a client on the same StorageRoot did not restore the torrent");
                if (!back.Done) throw new Exception("the restored torrent is not complete: its pieces were not found under the root");
            }
            finally { await a2.DisposeAsync(); }
        }
        finally
        {
            foreach (var d in new[] { rootA, rootA + "-files", rootB, rootB + "-files" }) await DropStoreDir(d);
        }
    }

    [TestMethod(Timeout = 120000)]
    public async Task RemoveWithData_ContentFiles_DeletesTheRealFilesToo()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("ContentFiles is an OPFS layout (browser only)");
        var fs = Client.AsyncFileSystem!;
        var root = $"wt-root-rm-{Guid.NewGuid():N}";
        var client = MakeRootedClient(root, TorrentStorageLayout.ContentFiles);
        try
        {
            var name = $"rm-ctc-{Guid.NewGuid():N}.bin";
            var t = await client.SeedAsync(name, MakeDeterministicData(100_000, 82), new TorrentCreatorOptions { PieceLength = 16384 });
            await t.UnpackTask;
            var key = t.PersistKey!;
            if (!await fs.FileExists($"{root}-files/{key}/files/{name}")) throw new Exception("fixture: the unpack did not write the content file");
            await client.RemoveWithDataAsync(t);
            if (await fs.DirectoryExists($"{root}-files/{key}"))
                throw new Exception($"RemoveWithDataAsync left {root}-files/{key} behind: the torrent's real files leak in OPFS");
            if (await fs.DirectoryExists($"{root}/{key}")) throw new Exception($"RemoveWithDataAsync left {root}/{key} behind");
        }
        finally
        {
            await client.DisposeAsync();
            await DropStoreDir(root);
            await DropStoreDir(root + "-files");
        }
    }

    /// <summary>
    /// Removed WHILE a download is running: nothing may be written to storage afterwards.
    /// </summary>
    /// <remarks>Found on the live demo: Big Buck Bunny removed with "Delete Data" mid-download left all 276 MB of its
    /// content files. RemoveAsync deleted the files and only then disposed the torrent, so the download went on
    /// writing pieces in between, finished, and unpacked into a fresh content root.</remarks>
    [TestMethod(Timeout = 180000)]
    public async Task RemoveWithData_DuringDownload_NothingComesBack()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("ContentFiles is an OPFS layout (browser only)");
        var fs = Client.AsyncFileSystem!;
        var root = $"wt-root-rmd-{Guid.NewGuid():N}";
        // The seeder keeps its copy in memory, so the only OPFS writer is the leech under test.
        var seedClient = new WebTorrentClient(new WebTorrentClientOptions
        {
            EnableTrackers = false, EnableDht = false, EnableLsd = false, EnableUtPex = false, EnableWebSeeds = false,
            DefaultTrackers = System.Array.Empty<string>(),
        });
        var leechClient = MakeRootedClient(root, TorrentStorageLayout.ContentFiles);
        try
        {
            var seed = await seedClient.SeedAsync($"rm-dl-{Guid.NewGuid():N}.bin", MakeDeterministicData(32 * 1024 * 1024, 84), new TorrentCreatorOptions { PieceLength = 16384 });
            var leech = leechClient.Add(seed.TorrentFileBytes!);
            var key = leech.PersistKey!;

            var state = await ConnectInPage(leech, seed);

            // Remove once the download is under way and well short of done.
            var until = DateTime.UtcNow.AddSeconds(60);
            while (leech.CompletedPieces < 16 && DateTime.UtcNow < until) await Task.Delay(20);
            if (leech.CompletedPieces < 16) throw new Exception($"fixture: the download never got going in 60 s ({state()})");
            if (leech.Done) throw new Exception("fixture: the download finished before remove started, so this cannot test the race");
            int atRemove = leech.CompletedPieces;
            await leechClient.RemoveWithDataAsync(leech);

            // Give anything still running on the removed torrent time to write, then look.
            await Task.Delay(5000);
            if (await fs.DirectoryExists($"{root}/{key}"))
                throw new Exception($"{root}/{key} exists after RemoveWithDataAsync (removed at {atRemove}/{leech.PieceCount} pieces): the download went on writing pieces");
            if (await fs.DirectoryExists($"{root}-files/{key}"))
                throw new Exception($"{root}-files/{key} exists after RemoveWithDataAsync: the download finished and unpacked after the remove");
        }
        finally
        {
            await leechClient.DisposeAsync();
            await seedClient.DisposeAsync();
            await DropStoreDir(root);
            await DropStoreDir(root + "-files");
        }
    }

    /// <summary>Holds every write until <see cref="Open"/> is set, and counts those that end after the store was closed.</summary>
    private sealed class HeldStore(IChunkStore inner) : IChunkStore
    {
        public readonly TaskCompletionSource Open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running, _late, _closed;
        public int Running => Volatile.Read(ref _running);
        public int Late => Volatile.Read(ref _late);
        public int ChunkLength => inner.ChunkLength;
        public async Task PutAsync(int index, ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _running);
            await Open.Task;
            if (Volatile.Read(ref _closed) != 0) Interlocked.Increment(ref _late);
            await inner.PutAsync(index, data, ct);
            Interlocked.Decrement(ref _running);
        }
        public Task<byte[]?> GetAsync(int index, CancellationToken ct = default) => inner.GetAsync(index, ct);
        public Task<byte[]?> GetAsync(int index, int offset, int length, CancellationToken ct = default) => inner.GetAsync(index, offset, length, ct);
        public Task RemoveAsync(int index, CancellationToken ct = default) => inner.RemoveAsync(index, ct);
        public Task ClearAsync(CancellationToken ct = default) => inner.ClearAsync(ct);
        public ValueTask DisposeAsync() { Volatile.Write(ref _closed, 1); return inner.DisposeAsync(); }
    }

    /// <summary>
    /// A piece is being written at the moment its torrent is removed: the removal waits for it, so nothing is written after the files were deleted.
    /// </summary>
    /// <remarks>Found in Safari 27 (2027-01-01): RemoveWithData_DuringDownload_NothingComesBack failed once in about thirty runs.</remarks>
    [TestMethod(Timeout = 60000)]
    public async Task Remove_WhileAPieceIsWritten_WaitsForIt()
    {
        await using var seedClient = NewTcpOnlyClient();
        await using var leechClient = NewTcpOnlyClient();
        var seed = await seedClient.SeedAsync($"held-{Guid.NewGuid():N}.bin", MakeDeterministicData(1024 * 1024, 85), new TorrentCreatorOptions { PieceLength = 16384 });
        var leech = leechClient.Add(seed.TorrentFileBytes!);
        var store = new HeldStore(leech._store!);
        leech._store = store;
        try
        {
            await ConnectTwo(leech, seed);
            await V2WaitFor(() => store.Running > 0, 45, () => "fixture: no piece reached the store in 45 s");

            var removed = leechClient.RemoveWithDataAsync(leech);
            var again = leechClient.RemoveAsync(leech);   // a second caller must not delete while the first still waits
            await Task.Delay(500);
            if (removed.IsCompleted) throw new Exception($"the torrent counts as removed while {store.Running} pieces are still written");
            if (again.IsCompleted) throw new Exception($"the second removal did not wait: {store.Running} pieces are still written");

            store.Open.TrySetResult();
            await removed.WaitAsync(TimeSpan.FromSeconds(20));
            await again.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(300);
            if (store.Running != 0 || store.Late != 0) throw new Exception($"{store.Running} writes still run and {store.Late} ended after the store was closed");

            var refused = false;
            try { await leech.WriteStoreAsync(() => store.PutAsync(0, new byte[16384])); }
            catch (OperationCanceledException) { refused = true; }
            if (!refused) throw new Exception("a removed torrent still writes pieces");
        }
        finally { store.Open.TrySetResult(); }
    }

    /// <summary>An app that pauses or resumes a torrent it has just removed must not bring its saved state back.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task Remove_ThenPause_SavesNothing()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("the saved state is in the browser's file system");
        var root = $"wt-root-rmp-{Guid.NewGuid():N}";
        var client = MakeRootedClient(root);
        try
        {
            var torrent = await client.SeedAsync($"rm-pause-{Guid.NewGuid():N}.bin", MakeDeterministicData(64 * 1024, 86), new TorrentCreatorOptions { PieceLength = 16384 });
            await torrent.WhenPersistedAsync();
            var fs = Client.AsyncFileSystem!;
            string[] files = { $"{client.StateDir}/{torrent.PersistKey}.torrent", $"{client.StateDir}/{torrent.PersistKey}.state.json" };
            torrent.Pause();
            await torrent.WhenPersistedAsync();
            foreach (var file in files) if (!await fs.FileExists(file)) throw new Exception($"fixture: {file} was not saved before the removal");

            await client.RemoveWithDataAsync(torrent);
            torrent.Resume();
            torrent.Pause();
            await torrent.WhenPersistedAsync();
            await Task.Delay(300);
            foreach (var file in files) if (await fs.FileExists(file)) throw new Exception($"{file} is back after the removal");
        }
        finally
        {
            await client.DisposeAsync();
            await DropStoreDir(root);
        }
    }

    [TestMethod]
    public async Task StorageRoot_RejectsPathsThatEscapeOrAreEmpty()
    {
        foreach (var bad in new[] { "", " ", "/abs", "trailing/", "a//b", "../up", "a/./b" })
        {
            bool threw = false;
            try { _ = new WebTorrentClient(new WebTorrentClientOptions { StorageRoot = bad }); }
            catch (ArgumentException) { threw = true; }
            if (!threw) throw new Exception($"StorageRoot \"{bad}\" was accepted");
        }
        await using var ok = new WebTorrentClient(new WebTorrentClientOptions { StorageRoot = "apps/mine" });
        if (ok.StorageRoot != "apps/mine") throw new Exception("a nested relative root was not kept");
    }
}
