using SpawnDev.AsyncFileSystem.BrowserWASM;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;
using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

public abstract partial class WebTorrentTestBase
{
    /// <summary>
    /// Some private windows refuse a page the browser's file system. Torrents have to work there all the same, from memory: seeded ones and
    /// added ones. Before, every piece was written to the refused file system and failed.
    /// </summary>
    [TestMethod(Timeout = 60000)]
    public async Task Storage_RefusedByTheBrowser_TorrentsAreKeptInMemory()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("only a browser refuses a page its file system");
        var js = SpawnJSRuntime.Instance;
        var refused = new AsyncFSFileSystemDirectoryHandle();
        using (var navigator = js.Get<Navigator>("navigator"))
        using (var storage = navigator.Storage)
        {
            // An own property hides the browser's getDirectory() until it is deleted, so asking for the file system fails for real.
            storage.JSRef!.Set("getDirectory", (string?)null);
            try { await refused.Ready; }
            finally { storage.JSRef!.Delete("getDirectory"); }
        }
        if (refused.Refused == null) throw new Exception("the test did not get the file system refused, so it proves nothing");

        foreach (var layout in new[] { TorrentStorageLayout.PieceFiles, TorrentStorageLayout.ContentFiles })
        {
            var client = MakeQuietOpfsClient(layout);
            client.AsyncFileSystem = refused;
            var other = MakeQuietOpfsClient(layout);
            other.AsyncFileSystem = refused;
            try
            {
                await client.InitStorageAsync();
                await other.InitStorageAsync();
                var data = MakeDeterministicData(70_000, 91);
                var seeded = await client.SeedAsync($"refused-{Guid.NewGuid():N}.bin", data);
                await seeded.WhenPersistedAsync();
                if (!seeded.Done) throw new Exception($"{layout}: the seeded torrent is not done");
                var back = await seeded.ReadFileAsync(0, 0, data.Length);
                if (!back.AsSpan().SequenceEqual(data)) throw new Exception($"{layout}: the seeded torrent does not give its bytes back");

                var added = other.Add(seeded.TorrentFileBytes!, new AddTorrentOptions { Paused = true });
                if (added._store is not Storage.MemoryChunkStore) throw new Exception($"{layout}: the added torrent stores its pieces in {added._store?.GetType().Name ?? "nothing"}");
            }
            finally
            {
                await client.DisposeAsync();
                await other.DisposeAsync();
            }
        }
    }
}
