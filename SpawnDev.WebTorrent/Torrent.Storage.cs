namespace SpawnDev.WebTorrent;

public partial class Torrent
{
    /// <summary>
    /// Copy this torrent's cached pieces out of the old piece-per-file layout and into its
    /// content-file store, locally, instead of re-downloading them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 WHY THIS IS NEEDED AT ALL. <see cref="TorrentStorageLayout.PieceFiles"/> and
    /// <see cref="TorrentStorageLayout.ContentFiles"/> use separate store roots on purpose - a
    /// <c>piece_0</c> read as content bytes is silent corruption - so turning the new layout on otherwise
    /// orphans every cached torrent. For a 7.1 GB model that is a 7.1 GB re-download in exchange for a
    /// faster load, which is the worst possible trade for whoever most wants the faster load. This is an
    /// OPFS-to-OPFS copy instead, and every piece moves as a JS buffer with no managed copy.
    /// </para>
    /// <para>
    /// ⚠️ Safe to call on anything: a torrent already on the piece layout, one with nothing cached, or one
    /// already migrated all return 0 without touching disk. Interrupting it leaves the store
    /// under-reporting (those pieces re-download) rather than claiming bytes it does not hold.
    /// </para>
    /// </remarks>
    /// <param name="progress">Called with (copied, total).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Pieces copied.</returns>
    /// <summary>
    /// Completes when the post-download unpack finishes. <see cref="Task.CompletedTask"/> when none is
    /// running. Never faults - a failed unpack leaves the data intact and readable from the piece files.
    /// </summary>
    /// <remarks>
    /// Await this when you need the torrent's REAL FILES on disk (seeding from files, the HTTP file
    /// browser) rather than merely a complete torrent. <see cref="OnDone"/> fires first and does not wait
    /// for it.
    /// </remarks>
    public Task UnpackTask { get; private set; } = Task.CompletedTask;

    /// <summary>Cancelled by <see cref="DisposeAsync"/>: stops work that writes to this torrent's storage.</summary>
    private readonly CancellationTokenSource _lifetimeCts = new();

    private readonly object _storeLock = new();
    private int _storeWrites;
    private bool _storeClosed;
    private TaskCompletionSource? _storeIdle;
    private TaskCompletionSource? _disposed;

    /// <summary>Runs <paramref name="write"/>, which puts something into this torrent's storage. Every write goes through here.</summary>
    /// <remarks>
    /// The file stores create the torrent's folder when they write. A piece whose write began, or only reached the store, after the torrent was
    /// removed therefore brought the deleted folder back. <see cref="DisposeAsync"/> refuses new writes and waits for those that run.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The torrent is disposed.</exception>
    internal async Task<T> WriteStoreAsync<T>(Func<Task<T>> write)
    {
        lock (_storeLock)
        {
            if (_storeClosed) throw new OperationCanceledException("The torrent was removed.");
            _storeWrites++;
        }
        try { return await write().ConfigureAwait(false); }
        finally
        {
            lock (_storeLock) if (--_storeWrites == 0) _storeIdle?.TrySetResult();
        }
    }

    /// <inheritdoc cref="WriteStoreAsync{T}"/>
    internal Task WriteStoreAsync(Func<Task> write) => WriteStoreAsync(async () => { await write().ConfigureAwait(false); return true; });

    /// <summary>No write begins from now on. Completes when those that run have ended.</summary>
    private Task CloseStoreAsync()
    {
        lock (_storeLock)
        {
            _storeClosed = true;
            if (_storeWrites == 0) return Task.CompletedTask;
            return (_storeIdle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    /// <summary>
    /// Starts the unpack into content files, if this torrent uses the two-phase store and still needs one.
    /// </summary>
    /// <remarks>
    /// ⚠️ Fire-and-forget BUT TRACKED AND NEVER FAULTING. <c>CheckDone</c> is sync so it cannot await, and
    /// an untracked <c>async void</c> would turn any unpack failure into an unobserved exception that
    /// takes the runtime down. Failure here is recoverable by construction: the piece files are only
    /// reclaimed after every piece is verified present in the content store, so a failed unpack leaves a
    /// complete, readable torrent that simply unpacks on a later run.
    /// </remarks>
    internal void StartUnpackIfNeeded()
    {
        if (_store is not Storage.ChunkThenContentStore ctc || ctc.IsUnpacked) return;
        if (!UnpackTask.IsCompleted) return;                     // one already in flight
        if (Destroyed) return;
        UnpackTask = RunAsync();

        async Task RunAsync()
        {
            try
            {
                // Bound to the torrent's lifetime: an unpack still copying after RemoveAsync deleted the
                // content root RE-CREATED every file there (276 MB of Big Buck Bunny survived "Delete Data").
                var copied = await ctc.UnpackAsync(null, _lifetimeCts.Token).ConfigureAwait(false);
                if (copied > 0)
                    Console.WriteLine($"[Torrent] '{Name}': unpacked {copied} piece(s) into content files "
                        + "- the torrent's real files are now on disk and the piece files are reclaimed.");
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
                // Disposed mid-unpack. The piece files are only reclaimed after a complete copy, so the cache
                // is still whole; a torrent that is not being removed unpacks again on its next run.
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Torrent] '{Name}': unpack failed ({ex.Message}) - every byte is still "
                    + "present in the piece files, and it will unpack again on a later run.");
            }
        }
    }

    public async Task<int> MigrateStorageLayoutAsync(Action<int, int>? progress = null,
        CancellationToken ct = default)
    {
        // The two-phase store owns both roots, so "migration" is just its unpack - and running it at
        // startup is what resumes an unpack that was interrupted by a closed tab.
        if (_store is Storage.ChunkThenContentStore ctc)
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
            return await WriteStoreAsync(() => ctc.UnpackAsync(progress, either.Token)).ConfigureAwait(false);
        }

        // Nothing else to migrate. A ContentFiles torrent is ALWAYS on ChunkThenContentStore (since 5875487), whose
        // piece root is the PieceFiles layout's root, so a cache from the piece layout is picked up and unpacked
        // above. The old direct-AsyncFSFileStore migration that lived here was unreachable and is gone.
        return 0;
    }
}
