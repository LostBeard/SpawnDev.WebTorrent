using SpawnDev.UnitTesting;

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
    private WebTorrentClient MakeRootedClient(string root, TorrentStorageLayout layout = TorrentStorageLayout.PieceFiles) => new(new WebTorrentClientOptions
    {
        AsyncFileSystem = Client.AsyncFileSystem ?? throw new UnsupportedTestException("no AsyncFileSystem on the shared client"),
        StorageRoot = root,
        StorageLayout = layout,
        EnableTrackers = false, EnableDht = false, EnableLsd = false, EnableUtPex = false, EnableWebSeeds = false,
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
