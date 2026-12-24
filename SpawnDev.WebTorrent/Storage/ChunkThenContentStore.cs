using SpawnDev.AsyncFileSystem;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.WebTorrent.Storage;

/// <summary>
/// Downloads into piece files, then UNPACKS once into the torrent's real content files.
/// </summary>
/// <remarks>
/// <para>
/// 🔴 WHY BOTH, INSTEAD OF PICKING ONE. Writing pieces straight into shared content files needs a RANGED
/// IN-PLACE WRITE, and OPFS only offers that through <c>createSyncAccessHandle</c>, which exists solely
/// in a DedicatedWorkerGlobalScope. Everywhere else it falls back to <c>createWritable</c>, which is
/// whole-file. Piece files need no ranged write at all - every piece is its own file, written once, so
/// no two writes can ever touch the same bytes. Downloading into piece files therefore works in EVERY
/// scope with plain streams, and the awkward requirement disappears.
/// </para>
/// <para>
/// 🔴 AND A P2P TORRENT CAN NEVER BE IN THAT WORKER. WebTorrent's peer transport is WebRTC, and
/// <c>RTCPeerConnection</c> is Window-scope - so any torrent with actual peers runs where
/// <c>createSyncAccessHandle</c> does not exist (TJ, 2026-09-14). The ranged-write path was therefore
/// never available to the case it was designed for: content-file writes during a P2P download fall to
/// <c>createWritable</c>, which with <c>keepExistingData: true</c> COPIES THE WHOLE FILE AT OPEN -
/// measured 5.2 s each on a 2.5 GB file, once per piece, quadratic in torrent size. Piece files are not
/// a preference here, they are the only workable write path.
/// </para>
/// <para>
/// ⚠️ The exemption is lazy-hash / web-seed torrents (the hub's model delivery): peer-free over HTTP, so
/// they CAN be hosted in a dedicated worker and do get sync handles. This store deliberately behaves the
/// SAME in both cases. Branching storage on "is sync available" would make on-disk layout depend on
/// execution scope, and scope-dependent behaviour is exactly what hid two separate defects in this
/// codebase - gates that ran <c>?worker=dedicated</c> and so selected AGAINST the createWritable bug,
/// and a stale-snapshot retry that lived only on the path production does not take.
/// </para>
/// <para>
/// ⭐ MEASURED 2026-09-14 (OPFSStream, dedicated worker, constant 64 MiB) - this is what the trade
/// actually costs, and it is not what the original 22-33x suggested:
/// </para>
/// <code>
///   piece size | read pieces vs one file | unpack cost once | saved per later load | break-even
///       4 MiB  |         1.30x           |    ~2.9 s/GB     |     ~0.27 s/GB       | ~10 loads
///      64 KiB  |         4.26x           |   ~36.7 s/GB     |    ~23.5 s/GB        | ~1.6 loads
/// </code>
/// <para>
/// ⚠️ SO THE UNPACK IS NOT PRIMARILY A SPEED FEATURE at production piece sizes - reading piece files
/// costs only 1.30x at 4 MiB, and the unpack needs ~10 loads of the same torrent to repay itself. Its
/// real value is that it ends with the torrent's ACTUAL FILES on disk (seeding from files, the HTTP file
/// browser) while never once needing a ranged in-place write. Do not justify it with load times.
/// </para>
/// <para>
/// ⚠️ EACH PIECE IS READ FROM WHERE IT IS. A download writes piece files only; an unpack moves what is there into the content files. That
/// can be a part of the torrent: a selection of its files, a download that was interrupted, or everything except pieces that had to be
/// fetched again. Until 4.2.26 one store was used for all pieces, and the content files only when they had every one of them: a download
/// interrupted twice, or one bad piece in an unpacked torrent, made the whole torrent look empty.
/// </para>
/// <para>
/// ⚠️ INTERRUPTION IS SAFE BY ORDERING. <see cref="AsyncFSFileStore.MigrateFromAsync"/> COPIES, and a piece file is removed only when all
/// that were copied are committed in the content files. An unpack killed halfway leaves both copies intact and simply runs again.
/// </para>
/// </remarks>
public sealed class ChunkThenContentStore : IJSChunkStore
{
    private readonly AsyncFSChunkStore _pieces;
    private readonly AsyncFSFileStore _content;
    private readonly int _pieceCount;

    private bool _initialized;
    private Task? _initTask;

    /// <summary>True once every piece is in the content store and the piece files are gone.</summary>
    public bool IsUnpacked { get; private set; }

    /// <inheritdoc/>
    public int ChunkLength { get; }

    private bool _unpacking;

    /// <param name="fs">Backing filesystem (OPFS in the browser).</param>
    /// <param name="pieceBase">Piece-file root, e.g. <c>webtorrent/{key}</c>.</param>
    /// <param name="contentBase">Content-file root, e.g. <c>webtorrent-files/{key}</c>.</param>
    /// <param name="chunkLength">Torrent piece length.</param>
    /// <param name="files">The torrent's files, with offsets into the concatenated stream.</param>
    /// <param name="totalLength">Sum of every file's length.</param>
    /// <param name="pieceCount">Pieces in the torrent.</param>
    public ChunkThenContentStore(IAsyncFS fs, string pieceBase, string contentBase, int chunkLength,
        TorrentFileInfo[] files, long totalLength, int pieceCount)
    {
        ChunkLength = chunkLength;
        _pieceCount = pieceCount;
        _pieces = new AsyncFSChunkStore(fs, pieceBase, chunkLength);
        _content = new AsyncFSFileStore(fs, contentBase, chunkLength, files, totalLength);
    }

    /// <summary>Reads, once, which pieces the content files hold. A piece has no file of its own there, so that record is all there is.</summary>
    private Task EnsureInitializedAsync()
    {
        if (_initialized) return Task.CompletedTask;
        return _initTask ??= RunAsync();

        async Task RunAsync()
        {
            var bits = await _content.LoadBitfieldAsync().ConfigureAwait(false);
            IsUnpacked = _pieceCount > 0 && bits.Length >= _pieceCount
                && !bits.Take(_pieceCount).Contains(false);
            _initialized = true;
        }
    }

    /// <summary>
    /// Move every piece that is in a piece file into the torrent's content files. Does nothing where that would leave copies of them on
    /// the disk: in Safari without a file worker, for example under a content security policy that forbids <c>blob:</c> workers.
    /// </summary>
    /// <remarks>
    /// Safe and cheap to call repeatedly: already unpacked returns immediately, and a partial run resumes
    /// because <see cref="AsyncFSFileStore.MigrateFromAsync"/> skips pieces already present.
    /// <para>
    /// ⚠️ Call it AFTER the torrent reports done, not from inside the write that completes it. The unpack
    /// moves the whole torrent (~2.9 s/GB measured), and burying that in a piece write would stall the
    /// download loop and delay the completion event by seconds with nothing explaining why.
    /// </para>
    /// </remarks>
    /// <param name="progress">Called with (copied, total).</param>
    /// <param name="ct">Cancellation. An interrupted unpack leaves both copies intact.</param>
    /// <returns>Pieces copied. Zero when there was nothing to do.</returns>
    public async Task<int> UnpackAsync(Action<int, int>? progress = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (IsUnpacked) return 0;

        _unpacking = true;
        try
        {
            var (copied, covered) = await _content.MigrateFromAsync(_pieces, _pieceCount, progress, ct)
                .ConfigureAwait(false);

            // 🔴 REMOVE NOTHING UNLESS `covered`: every piece that was in a piece file is committed in the content files.
            if (!covered) return copied;
            IsUnpacked = _content.HoldsAll;
            await ReclaimPieceFilesAsync(ct).ConfigureAwait(false);
            return copied;
        }
        catch (NotSupportedException ex)
        {
            Console.WriteLine($"[ChunkThenContentStore] not unpacked, the torrent stays in its piece files: {ex.Message}");
            return 0;
        }
        finally { _unpacking = false; }
    }

    /// <summary>Removes the piece files whose pieces are in the content files. A piece stored since the unpack passed it is not, and stays.</summary>
    private async Task ReclaimPieceFilesAsync(CancellationToken ct)
    {
        try
        {
            if (IsUnpacked) { await _pieces.ClearAsync(ct).ConfigureAwait(false); return; }
            for (int i = 0; i < _pieceCount && !ct.IsCancellationRequested; i++)
                if (_content.Holds(i)) await _pieces.RemoveAsync(i, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Not fatal - the bytes are safely in the content store either way, this just costs quota.
            Console.WriteLine($"[ChunkThenContentStore] unpacked, but could not reclaim the piece files "
                + $"({ex.Message}) - they are now a redundant second copy using storage quota.");
        }
    }

    /// <summary>
    /// Writes a piece into its piece file. Only when the content files hold the whole torrent, which makes it a repair, it goes into them,
    /// if they can be written here.
    /// </summary>
    private async Task WriteAsync(int index, Func<IJSChunkStore, Task> write, CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (IsUnpacked)
        {
            try { await write(_content).ConfigureAwait(false); return; }
            catch (NotSupportedException) { }
        }
        await write(_pieces).ConfigureAwait(false);
        await PieceFileWrittenAsync(index, ct).ConfigureAwait(false);
    }

    /// <summary>The piece file that was just written is the one to read, so the content files no longer claim that piece.</summary>
    private async Task PieceFileWrittenAsync(int index, CancellationToken ct)
    {
        if (!_content.Holds(index)) return;
        await _content.RemoveAsync(index, ct).ConfigureAwait(false);
        IsUnpacked = false;
    }

    /// <summary>Reads a piece from where it is. During an unpack from its piece file if it has one, because reading content files then would commit them each time.</summary>
    private async Task<T?> ReadAsync<T>(int index, Func<IJSChunkStore, Task<T?>> read) where T : class
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (IsUnpacked || (!_unpacking && _content.Holds(index))) return await read(_content).ConfigureAwait(false);
        if (await read(_pieces).ConfigureAwait(false) is { } bytes) return bytes;
        if (!_unpacking && !_content.Holds(index))
        {
            // Another tab with the same torrent may have unpacked it and removed the piece files.
            await _content.ReloadBitfieldAsync().ConfigureAwait(false);
            IsUnpacked = _content.HoldsAll;
        }
        return _content.Holds(index) ? await read(_content).ConfigureAwait(false) : null;
    }

    /// <inheritdoc/>
    public bool SupportsUint8Array => _content.SupportsUint8Array;

    /// <inheritdoc/>
    public Task PutAsync(int index, ReadOnlyMemory<byte> data, CancellationToken ct = default) => WriteAsync(index, store => store.PutAsync(index, data, ct), ct);

    /// <inheritdoc/>
    public Task PutUint8ArrayAsync(int index, Uint8Array data, CancellationToken ct = default) => WriteAsync(index, store => store.PutUint8ArrayAsync(index, data, ct), ct);

    /// <inheritdoc/>
    public Task<byte[]?> GetAsync(int index, CancellationToken ct = default) => ReadAsync(index, store => store.GetAsync(index, ct));

    /// <inheritdoc/>
    public Task<byte[]?> GetAsync(int index, int offset, int length, CancellationToken ct = default)
        => ReadAsync(index, store => store.GetAsync(index, offset, length, ct));

    /// <inheritdoc/>
    public Task<Uint8Array?> GetUint8ArrayAsync(int index, CancellationToken ct = default) => ReadAsync(index, store => store.GetUint8ArrayAsync(index, ct));

    /// <inheritdoc/>
    public Task<Uint8Array?> GetUint8ArrayAsync(int index, int offset, int length, CancellationToken ct = default)
        => ReadAsync(index, store => store.GetUint8ArrayAsync(index, offset, length, ct));

    /// <inheritdoc/>
    public async Task<bool> PieceExistsAsync(int index, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        return _content.Holds(index) || (!IsUnpacked && await _pieces.PieceExistsAsync(index, ct).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public async Task<string> DescribePieceAsync(int index, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        return IsUnpacked || _content.Holds(index)
            ? "[content files] " + await _content.DescribePieceAsync(index, ct).ConfigureAwait(false)
            : "[piece files] " + await _pieces.DescribePieceAsync(index, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task RemoveAsync(int index, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (!IsUnpacked) await _pieces.RemoveAsync(index, ct).ConfigureAwait(false);
        if (_content.Holds(index)) await _content.RemoveAsync(index, ct).ConfigureAwait(false);
    }

    /// <summary>Removes BOTH backings - this torrent's data is being discarded entirely.</summary>
    /// <remarks>
    /// ⚠️ Always both. Clearing only one would leave the other as an orphaned copy of a torrent the caller believes they deleted.
    /// </remarks>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        await _pieces.ClearAsync(ct).ConfigureAwait(false);
        await _content.ClearAsync(ct).ConfigureAwait(false);
        IsUnpacked = false;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _pieces.DisposeAsync().ConfigureAwait(false);
        await _content.DisposeAsync().ConfigureAwait(false);
    }
}
