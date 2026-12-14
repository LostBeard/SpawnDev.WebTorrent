using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// <see cref="WebTorrentClient.ResumeRestoredTorrents"/>: a torrent client app resumes what the user had running before a
/// reload; the default still restores everything paused.
/// </summary>
public abstract partial class WebTorrentTestBase
{
    [TestMethod(Timeout = 180000)]
    public async Task InitStorage_ResumeRestoredTorrents_ResumesOnlyWhatTheUserHadNotPaused()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("restore from OPFS is a browser path");

        // 1. One client seeds two torrents and the user pauses the second. Both are persisted before it goes away.
        var first = MakeQuietOpfsClient(TorrentStorageLayout.PieceFiles);
        string running, paused;
        try
        {
            var t1 = await first.SeedAsync($"resume-running-{Guid.NewGuid():N}.bin", MakeDeterministicData(70_000, 71));
            var t2 = await first.SeedAsync($"resume-paused-{Guid.NewGuid():N}.bin", MakeDeterministicData(70_000, 72));
            t2.Pause();
            await t1.WhenPersistedAsync();
            await t2.WhenPersistedAsync();
            running = t1.InfoHash!;
            paused = t2.InfoHash!;
        }
        finally { await first.DisposeAsync(); }

        // 2. A client that opts in resumes the one the user left running, and only that one.
        var resuming = MakeQuietOpfsClient(TorrentStorageLayout.PieceFiles);
        resuming.ResumeRestoredTorrents = true;
        try
        {
            await resuming.InitStorageAsync();
            var r = resuming.Get(running) ?? throw new Exception("the running torrent was not restored");
            var p = resuming.Get(paused) ?? throw new Exception("the paused torrent was not restored");
            if (r.Paused) throw new Exception("ResumeRestoredTorrents left the torrent the user had running paused");
            if (!r.Done) throw new Exception("the resumed torrent is not Done: its pieces were not found on restore");
            if (!p.Paused) throw new Exception("ResumeRestoredTorrents resumed a torrent the user had paused");
        }
        finally { await resuming.DisposeAsync(); }

        // 3. The default is unchanged: everything comes back paused.
        var plain = MakeQuietOpfsClient(TorrentStorageLayout.PieceFiles);
        try
        {
            await plain.InitStorageAsync();
            var r = plain.Get(running) ?? throw new Exception("the running torrent was not restored (default client)");
            var p = plain.Get(paused) ?? throw new Exception("the paused torrent was not restored (default client)");
            if (!r.Paused || !p.Paused) throw new Exception($"the default must restore everything paused: running.Paused={r.Paused}, paused.Paused={p.Paused}");
            await plain.RemoveWithDataAsync(r);
            await plain.RemoveWithDataAsync(p);
        }
        finally { await plain.DisposeAsync(); }
    }
}
