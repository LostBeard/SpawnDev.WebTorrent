using SpawnDev.AsyncFileSystem;
using SpawnDev.SpawnJS.JSObjects;
using SpawnDev.SpawnJS.Toolbox;

namespace SpawnDev.WebTorrent.Storage;

/// <summary>
/// Persistent chunk store that writes a torrent's CONTENT FILES as actual files and folders, the way a
/// desktop torrent client does, instead of one file per piece.
/// </summary>
/// <remarks>
/// <para>
/// 🔴 WHY THIS EXISTS - MEASURED, not assumed. <see cref="AsyncFSChunkStore"/> stores every piece as its
/// own file, so a 2375 MB model is 681 of them and every read pays a per-file open. <c>OpfsLayoutProbe</c>
/// (dedicated worker, warm, 2026-09-09) put that at 22-33x the cost of the same bytes in one file:
/// </para>
/// <code>
///   128 x 65536 B: pieces  346 ms | one file  15 ms | 22.50x
///   681 x 65536 B: pieces 1733 ms | one file  66 ms | 26.18x
///  1362 x 65536 B: pieces 3336 ms | one file 100 ms | 33.27x
/// </code>
/// <para>
/// The per-piece tax is <c>createSyncAccessHandle</c> (1.66 ms) plus <c>getFileHandle</c> (0.46 ms) plus
/// <c>close</c> (0.28 ms). This store pays each of those ONCE PER CONTENT FILE for the life of the store,
/// which is why the one-file column above is flat while the piece column scales with piece count - and why
/// the ratio grows the bigger the model gets. The reads themselves were never the problem: 256 MB in 27 ms
/// (9.5 GB/s) at the real 4 MB piece size.
/// </para>
/// <para>
/// ⚠️ THE BITFIELD MUST BE PERSISTED HERE, and that is the one thing the piece layout got for free.
/// <c>WebTorrentClient.RestoreFromStorageAsync</c> rebuilds a restored torrent's bitfield by asking
/// whether each piece FILE exists. Under this layout a piece has no file of its own - its bytes are
/// interleaved into shared content files - so there is nothing to test and the bitfield is the only record
/// of what is actually present. See <see cref="LoadBitfieldAsync"/>.
/// </para>
/// <para>
/// ⚠️ ORDERING IS A CORRECTNESS PROPERTY. A piece's bytes are flushed to their content file BEFORE its bit
/// is set, and the bitfield is flushed after. A bitfield that under-reports costs a re-download; one that
/// over-reports makes the torrent advertise pieces it cannot serve, which is the failure
/// <c>SeedFromMetadataAsync</c> already documents. Only ever lose bits, never invent them.
/// </para>
/// <para>
/// ⚠️ Sync access handles need a DEDICATED worker, in Safari a shared one will do (measured by Lore, 2026-12-24: Safari 26.4 and 27 have
/// <c>createSyncAccessHandle</c> in a shared worker, Chrome 159 and Firefox 162 do not). Where they are unavailable this falls back to
/// <c>createWritable</c> for writes and <c>getFile()+slice()</c> for reads - still one open per CONTENT
/// FILE rather than one per piece, so the layout wins there too, just by less.
/// </para>
/// </remarks>
public sealed class AsyncFSFileStore : IJSChunkStore
{
    private readonly IAsyncFS _fs;
    private readonly IAsyncBrowserFileSystem? _browserFs;
    private readonly string _basePath;
    private readonly TorrentFileInfo[] _files;
    private readonly int _pieceCount;
    private bool _initialized;

    /// <summary>Open sync access handles, one per CONTENT FILE - the whole point of this store.</summary>
    private readonly Dictionary<string, FileSystemSyncAccessHandle> _syncHandles = new();
    /// <summary>Blob handles for the fallback read path, one per content file.</summary>
    private readonly Dictionary<string, SpawnDev.SpawnJS.JSObjects.File> _blobCache = new();
    /// <summary>Set once a sync handle cannot be created, so the failed open is paid at most once.</summary>
    private bool _syncUnavailable;

    /// <summary>
    /// Force the <c>createWritable</c> / Blob fallback even where sync access handles exist. Diagnostic.
    /// </summary>
    /// <remarks>
    /// 🔴 THIS EXISTS BECAUSE THE FALLBACK IS THE PATH WE CANNOT SEE. Sync access handles are
    /// DEDICATED-worker only, so the fallback runs precisely where a SHARED worker runs - and a shared
    /// worker's console never reaches the page. Two real defects lived there undetected (a file sized by
    /// how much had arrived rather than its true length, and a cached Blob snapshot going stale mid-read)
    /// while every gate passed, because every gate ran with <c>?worker=dedicated</c> to be able to read the
    /// logs at all. That is a gate selecting the configuration that hides the bug.
    /// <para>
    /// Setting this reproduces the fallback in a DEDICATED worker, where the console is visible and a
    /// Playwright gate can assert on it. Never set it in production: it gives up the sync path's speed.
    /// </para>
    /// </remarks>
    public static bool ForceWritableFallback;

    /// <summary>Which pieces this store holds. The only record - see the class remarks.</summary>
    private bool[] _bitfield = System.Array.Empty<bool>();
    private bool _bitfieldDirty;

    /// <inheritdoc/>
    public int ChunkLength { get; }

    /// <summary>Pieces written and flushed since construction. See <see cref="AsyncFSChunkStore"/>.</summary>
    public long PiecesStored { get; private set; }

    /// <summary>
    /// New store over a torrent's own files.
    /// </summary>
    /// <param name="fs">Backing filesystem (OPFS in the browser).</param>
    /// <param name="basePath">Store root. Content files land under <c>{basePath}/files/</c>.</param>
    /// <param name="chunkLength">Torrent piece length.</param>
    /// <param name="files">The torrent's files, with their offsets into the concatenated stream.</param>
    /// <param name="totalLength">Sum of every file's length.</param>
    public AsyncFSFileStore(IAsyncFS fs, string basePath, int chunkLength, TorrentFileInfo[] files, long totalLength)
    {
        // 🔴 BROWSER ONLY, ENFORCED. This store writes pieces at OFFSETS inside shared content files. The
        // generic IAsyncFS has no ranged write - `Write(path, bytes)` REPLACES the file - so a non-browser
        // filesystem here would silently destroy every piece already in a file each time a new one landed.
        // Failing at construction is the only honest option; the desktop equivalent is FileChunkStore.
        if (fs is not IAsyncBrowserFileSystem)
            throw new NotSupportedException(
                $"AsyncFSFileStore needs an IAsyncBrowserFileSystem (got {fs.GetType().Name}). It writes "
                + "pieces at offsets inside shared content files, and IAsyncFS.Write replaces a file rather "
                + "than writing a range - which would destroy the pieces already stored in it.");
        if (files == null || files.Length == 0)
            throw new ArgumentException(
                "AsyncFSFileStore writes a torrent's own files, so it cannot be built before the file list is "
                + "known. Construct it from metadata, not from a magnet with no info dictionary yet.",
                nameof(files));

        _fs = fs;
        _browserFs = fs as IAsyncBrowserFileSystem;
        _basePath = basePath.TrimEnd('/');
        ChunkLength = chunkLength;
        _files = files;
        // Not totalLength: in a v2 or hybrid torrent every file begins on a piece boundary, so the files reach further than their lengths add up to.
        long end = Math.Max(totalLength, files.Max(f => f.Length > 0 ? f.Offset + f.Length : 0));
        _pieceCount = chunkLength > 0 ? (int)((end + chunkLength - 1) / chunkLength) : 0;
    }

    /// <summary>Where a content file lives, relative to the filesystem root.</summary>
    private string PathOf(TorrentFileInfo f) => _storedPaths.TryGetValue(f, out var stored) ? stored : ContentPath(f, 0);

    /// <summary>Files found on disk under the path older versions stored them at (see <see cref="LocateFilesAsync"/>).</summary>
    private readonly Dictionary<TorrentFileInfo, string> _storedPaths = new();

    /// <param name="f">The file.</param>
    /// <param name="skip">Leading path segments to leave out.</param>
    private string ContentPath(TorrentFileInfo f, int skip)
    {
        // ⚠️ The torrent's own path, sanitised only enough to be safe. A torrent path is attacker-supplied:
        // "../" segments would escape the store, and an absolute path would leave it entirely.
        var raw = (f.Path ?? f.Name ?? "").Replace('\\', '/');
        var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries)
                       .Where(p => p != "." && p != "..")
                       .Skip(skip)
                       .ToArray();
        if (parts.Length == 0) parts = new[] { "file" };
        return $"{_basePath}/files/{string.Join('/', parts)}";
    }

    /// <summary>
    /// Checks that every content file the bitfield relies on is there and is no longer than it should be, and clears the pieces that
    /// cannot be trusted. True when it cleared any.
    /// </summary>
    /// <remarks>
    /// Before 4.2.25 a multi-file torrent seeded here stored its files as "a.mp4" and looked for "Name/a.mp4" after a reload. Such a file is
    /// used where it is. The bitfield alone said 100% while every read failed, so peers connected to a seeder that never sent anything.
    /// <para>
    /// Before 4.2.27 Safari stored a piece that crosses files wrongly wherever there is no sync access handle (a page; Safari's shared workers have one):
    /// given a view of a part of a buffer, its createWritable stream wrote the whole buffer (SpawnJS 3.0.20 hands it a copy). So the
    /// first file got the whole piece at the place of its last part and is now TOO LONG, which nothing else makes it, and the next file got
    /// the piece's first bytes at its start, over the beginning of the piece after it if that one was there already.
    /// </para>
    /// </remarks>
    private async Task<bool> LocateFilesAsync(bool[] bits)
    {
        if (ChunkLength <= 0) return false;
        bool cleared = false;
        foreach (var f in _files)
        {
            if (f.Length <= 0 || _storedPaths.ContainsKey(f)) continue;
            int first = (int)(f.Offset / ChunkLength);
            int last = (int)Math.Min((f.Offset + f.Length - 1) / ChunkLength, bits.Length - 1);
            bool claimed = false;
            for (int i = first; i <= last && !claimed; i++) claimed = bits[i];
            if (!claimed) continue;

            var path = ContentPath(f, 0);
            var older = ContentPath(f, 1);
            bool found = await _fs.FileExists(path).ConfigureAwait(false);
            if (!found && older != path && await _fs.FileExists(older).ConfigureAwait(false)) { _storedPaths[f] = path = older; found = true; }
            if (found)
            {
                using var stored = await _browserFs!.ReadFile(path).ConfigureAwait(false);
                if (stored == null || stored.Size <= f.Length) continue;
                Console.WriteLine($"[AsyncFSFileStore] {path} is {stored.Size} bytes and should be {f.Length} (a Safari file API bug), so pieces {last} and {last + 1} are fetched again.");
                for (int i = last; i <= Math.Min(last + 1, bits.Length - 1); i++) { cleared |= bits[i]; bits[i] = false; }
                continue; // writing piece `last` again gives the file its length back
            }

            Console.WriteLine($"[AsyncFSFileStore] {path} is missing, so its pieces ({first} to {last}) are fetched again.");
            for (int i = first; i <= last; i++) bits[i] = false;
            cleared = true;
        }
        return cleared;
    }

    private async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;

        if (_bitfield.Length != _pieceCount) _bitfield = new bool[_pieceCount];
        await LoadBitfieldAsync().ConfigureAwait(false);

        foreach (var f in _files)
        {
            var path = PathOf(f);
            var dir = path[..path.LastIndexOf('/')];
            if (!await _fs.DirectoryExists(dir).ConfigureAwait(false))
                await _fs.CreateDirectory(dir).ConfigureAwait(false);
        }
    }

    // ── Piece <-> file mapping ─────────────────────────────────────────────────────────────────────────
    // ⚠️ The same arithmetic WebConn already does to turn a piece request into per-file HTTP Range GETs
    // (WebConn.HandleRequestAsync). It is written once more here because there it produces URLs and here it
    // produces file handles; the SHAPE - walk Files[], intersect with the global range, translate to a
    // file-relative offset - is deliberately identical, so a bug found in one is findable in the other.

    /// <summary>Split a global byte range into per-file spans, in order.</summary>
    private IEnumerable<(TorrentFileInfo File, long FileOffset, int Length, int BufferOffset)>
        Spans(long globalOffset, int length)
    {
        long end = globalOffset + length - 1;
        int bufPos = 0;
        foreach (var f in _files)
        {
            long fStart = f.Offset;
            long fEnd = f.Offset + f.Length - 1;
            if (fStart > end || fEnd < globalOffset) continue;

            long overlapStart = Math.Max(fStart, globalOffset);
            long overlapEnd = Math.Min(fEnd, end);
            int span = (int)(overlapEnd - overlapStart + 1);
            yield return (f, overlapStart - fStart, span, bufPos);
            bufPos += span;
        }
    }

    /// <summary>Global byte offset of a piece, and how much content is in it: up to the end of the last file that reaches into it.</summary>
    private (long Offset, int Length) PieceRange(int index)
    {
        long offset = (long)index * ChunkLength;
        long limit = offset + ChunkLength, end = offset;
        foreach (var f in _files)
            if (f.Length > 0 && f.Offset < limit) end = Math.Max(end, Math.Min(f.Offset + f.Length, limit));
        return (offset, (int)(end - offset));
    }

    // ── Handles ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Open (or reuse) the sync access handle for one content file, or null when unavailable.</summary>
    private async Task<FileSystemSyncAccessHandle?> GetSyncHandleAsync(TorrentFileInfo f, bool create)
    {
        if (ForceWritableFallback || _syncUnavailable || _browserFs == null) return null;
        var path = PathOf(f);
        if (_syncHandles.TryGetValue(path, out var open)) return open;
        try
        {
            var handle = await _browserFs.GetFileHandle(path).ConfigureAwait(false);
            if (handle == null)
            {
                if (!create) return null;
                // Create it at its final length so a later ranged read of an unwritten region returns
                // zeros rather than a short read, and so GetSize() means what it says.
                await _fs.Write(path, System.Array.Empty<byte>()).ConfigureAwait(false);
                handle = await _browserFs.GetFileHandle(path).ConfigureAwait(false);
                if (handle == null) return null;
            }
            var sync = await handle.CreateSyncAccessHandle().ConfigureAwait(false);
            handle.Dispose();
            if (sync == null) return null;
            if (create && sync.GetSize() != f.Length) sync.Truncate(f.Length);
            _syncHandles[path] = sync;
            return sync;
        }
        // Another tab has the file open. That passes; and a file that is locked can still be read with getFile().
        catch (SpawnDev.SpawnJS.JSObjects.JSException ex) when (!create && IsLocked(ex)) { return null; }
        catch (SpawnDev.SpawnJS.JSObjects.JSException ex) when (IsLocked(ex)) { throw new IOException($"{path} is open in another tab or worker.", ex); }
        catch (Exception ex)
        {
            // 🔴 SAY WHY, ONCE. The usual cause is not an error at all: createSyncAccessHandle() exists
            // only in a DEDICATED worker, so a shared-worker host takes the slower path by design. Silently
            // is exactly how that stayed invisible in AsyncFSChunkStore.
            _syncUnavailable = true;
            Console.WriteLine("[AsyncFSFileStore] sync access handles are unavailable here, falling back to "
                + "a file worker or createWritable, and getFile. createSyncAccessHandle() requires a DEDICATED "
                + "worker. Reason: " + ex.Message);
            return null;
        }
    }

    /// <summary>What createSyncAccessHandle() throws for a file that is open elsewhere; the second name is WebKit's.</summary>
    internal static bool IsLocked(SpawnDev.SpawnJS.JSObjects.JSException ex) => ex.Name is "NoModificationAllowedError" or "InvalidStateError";

    // ── In place, from a page ─────────────────────────────────────────────────

    /// <summary>Content files open in SpawnJS's file worker. They are locked for others while they are, so only an unpack keeps them open.</summary>
    private readonly Dictionary<string, OPFSFile> _placed = new();
    private readonly SemaphoreSlim _placing = new(1, 1);
    private bool _keepPlaced;
    private static bool _placeUnavailable;

    /// <summary>
    /// Writes into a content file in place, from a scope that has no sync access handles itself. Nothing is copied, and the bytes are on the disk
    /// and readable when it returns. False where no worker can be started (a shared worker in Chrome).
    /// </summary>
    private async Task<bool> WriteInPlaceAsync(TorrentFileInfo file, long fileOffset, Uint8Array data)
    {
        if (ForceWritableFallback || _placeUnavailable) return false;
        var path = PathOf(file);
        await _placing.WaitAsync().ConfigureAwait(false);       // a second open of a file is refused, also in one page
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (!_placed.TryGetValue(path, out var open))
                    {
                        var slash = path.LastIndexOf('/');
                        using var dir = await _browserFs!.GetDirectoryHandle(path[..slash]).ConfigureAwait(false) ?? throw new IOException($"{path[..slash]} is missing");
                        // At its final length, so an unwritten span reads as zeros at the right offset, as in GetSyncHandleAsync.
                        _placed[path] = open = await OPFSFile.Open(dir, path[(slash + 1)..], file.Length).ConfigureAwait(false);
                    }
                    await open.Write(data, fileOffset).ConfigureAwait(false);
                    await open.Flush().ConfigureAwait(false);
                    return true;
                }
                catch (NotSupportedException ex)
                {
                    _placeUnavailable = true;
                    Console.WriteLine($"[AsyncFSFileStore] no file worker here, so content files are written with createWritable: {ex.Message}");
                    return false;
                }
                catch (SpawnDev.SpawnJS.JSObjects.JSException ex) when (IsLocked(ex)) { throw new IOException($"{path} is open in another tab or worker.", ex); }
                catch (IOException) when (attempt == 0) { _placed.Clear(); }    // the worker has ended, and every open file with it
            }
        }
        finally
        {
            if (!_keepPlaced) await ReleasePlacedAsync().ConfigureAwait(false);
            _placing.Release();
        }
    }

    /// <summary>Closes the files of <see cref="WriteInPlaceAsync"/>, which frees them for other tabs.</summary>
    private async Task ReleasePlacedAsync()
    {
        foreach (var open in _placed.Values.ToList())
            try { await open.CloseAsync().ConfigureAwait(false); } catch { /* its bytes are flushed; a worker that has ended holds no lock */ }
        _placed.Clear();
    }

    /// <summary>Close the sync handle for one content file, releasing its exclusive lock.</summary>
    private void CloseSyncHandle(string path)
    {
        if (!_syncHandles.Remove(path, out var h)) return;
        try { h.Flush(); } catch { }
        try { h.Close(); } catch { }
        try { h.Dispose(); } catch { }
    }

    private void DropBlob(string path)
    {
        if (!_blobCache.Remove(path, out var b)) return;
        try { b.Dispose(); } catch { }
    }

    // ── IChunkStore ────────────────────────────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    /// <remarks>
    /// 🔴 THIS IS AN ADAPTER, NOT A SECOND WRITE PATH. It performs the ONE unavoidable managed-to-JS copy
    /// and then hands off to <see cref="PutUint8ArrayAsync"/>, which slices per file span with
    /// <c>SubArray</c> views and copies nothing further.
    /// <para>
    /// It used to be a parallel implementation of that same loop, and it allocated a managed
    /// <c>byte[]</c> PER FILE SPAN - <c>data.Slice(bufPos, span).ToArray()</c> - feeding a
    /// <c>Uint8Array.WriteBytes</c> that copies again. Two copies where one is unavoidable, on the write
    /// path of every piece of every torrent, with a comment directly above it claiming "no byte[]
    /// marshalling per write". Bulk bytes crossing the managed heap is exactly what this store exists to
    /// prevent (see <see cref="IJSChunkStore"/>), and a second implementation of a path that already
    /// existed is how the two drifted apart without anyone noticing.
    /// </para>
    /// <para>
    /// ⚠️ Callers holding the piece as a JS buffer already must call <see cref="PutUint8ArrayAsync"/>
    /// directly - reaching this overload means the bytes are on the managed heap, and the interesting
    /// question is why.
    /// </para>
    /// </remarks>
    public async Task PutAsync(int index, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        var (offset, length) = PieceRange(index);
        if (data.Length < length)
            throw new ArgumentException(
                $"piece {index} needs {length} bytes but only {data.Length} were supplied; storing it short "
                + "would set a bitfield bit for data that is not there.", nameof(data));
        // No _browserFs null check: the constructor already refuses a non-browser filesystem outright.

        // Exactly `length` bytes cross, not data.Length - a caller may hand us a larger buffer.
        using var pieceUa = HeapView.CreateCopy(data.Slice(0, length));
        await PutUint8ArrayAsync(index, pieceUa, ct).ConfigureAwait(false);
    }

    /// <summary>Fallback write from a JS buffer - no managed copy.</summary>
    private async Task WriteViewViaWritableAsync(TorrentFileInfo file, long fileOffset, Uint8Array data)
    {
        var path = PathOf(file);
        var writable = await GetWritableAsync(file, path).ConfigureAwait(false);
        await writable.Seek(fileOffset).ConfigureAwait(false);
        await writable.Write(data).ConfigureAwait(false);
        _writesSinceCommit++;
        if (_writesSinceCommit >= WritesPerCommit) await CommitWritablesAsync().ConfigureAwait(false);
    }

    /// <summary>Writes buffered into an open writable before it is committed and becomes readable.</summary>
    private readonly Dictionary<string, FileSystemWritableFileStream> _writables = new();
    private int _writesSinceCommit;

    /// <summary>
    /// How many piece-writes share one <c>createWritable</c>.
    /// </summary>
    /// <remarks>
    /// 🔴 THE SINGLE MOST EXPENSIVE THING THIS CLASS DOES, and it is paid at OPEN, not at write.
    /// <c>createWritable({keepExistingData:true})</c> copies the ENTIRE existing file into a swap file
    /// before you may touch it. MEASURED inside a live shared worker, instrumenting the browser's own
    /// FileSystemFileHandle.prototype:
    /// <code>
    ///   opens:  5   openMs: 25850   -> 5.2 SECONDS each (copying a 2.5 GB file at ~480 MB/s)
    ///   writes: 4   bytes: 16 MiB   writeMs: 65.8   -> 16 ms per 4 MiB piece
    ///   closes: 4   closeMs: 476.6
    /// </code>
    /// Opened once per piece, a 1.8 GB model pays ~450 x 5.2 s - about forty minutes of file copying to
    /// write sixteen milliseconds of data each time. That is the ten-minute model load the Captain hit,
    /// and it is quadratic in file size: the bigger the model, the worse each individual piece gets.
    /// <para>
    /// ⚠️ WHY NOT SIMPLY HOLD IT OPEN FOREVER: data written to a writable is NOT visible to a reader until
    /// <c>close()</c>. This store is read WHILE it is written, so never committing would hide every piece
    /// from the model loader. Batching keeps both properties - the copy is amortised over N pieces, and a
    /// piece still becomes readable at a commit. 64 matches the bitfield's own save cadence.
    /// </para>
    /// <para>
    /// 🔴 THE ORDERING RULE STILL HOLDS, and it is why <see cref="MarkStored"/> is now deferred: a piece's
    /// bit may only be set once its bytes are READABLE. Setting it at write time would advertise a piece
    /// that is still sitting in an uncommitted swap file, and the class remarks are explicit that a
    /// bitfield which over-reports is the one failure mode that matters.
    /// </para>
    /// </remarks>
    private const int WritesPerCommit = 64;

    /// <summary>Pieces written but not yet committed, so their bits are set only once they are readable.</summary>
    private readonly List<int> _pendingPieces = new();

    /// <summary>Files whose final length has been established, so it is set once rather than per write.</summary>
    private readonly HashSet<string> _lengthEstablished = new();

    /// <summary>Files already reported as having gone stale mid-read, so it is said once, not per read.</summary>
    private readonly HashSet<string> _staleReported = new();

    private async Task<FileSystemWritableFileStream> GetWritableAsync(TorrentFileInfo file, string path)
    {
        if (_writables.TryGetValue(path, out var open)) return open;
        // WORKAROUND: https://bugs.webkit.org/show_bug.cgi?id=337393. In Safari every closed createWritable() leaves a file as big as the one
        // written, which neither the page nor the user can remove (Lore, 2026-12-24: three updates of 1 MB in a file of 200 MB left 600 MB).
        using (var dir = await _browserFs!.GetDirectoryHandle(path[..path.LastIndexOf('/')]).ConfigureAwait(false))
            if (dir != null && OPFSFileWriter.UsesWorkerFor(dir))
                throw new NotSupportedException("No file worker can be started here, and createWritable() would leave a copy of the whole file on the disk each time (WebKit bug 337393).");
        var handle = await _browserFs!.GetFileHandle(path).ConfigureAwait(false);
        if (handle == null)
        {
            await _fs.Write(path, System.Array.Empty<byte>()).ConfigureAwait(false);
            handle = await _browserFs.GetFileHandle(path).ConfigureAwait(false);
            if (handle == null) throw new IOException($"could not create {path}");
        }
        try
        {
            var w = await handle.CreateWritable(new FileSystemCreateWritableOptions { KeepExistingData = true })
                .ConfigureAwait(false);
            // The file is given its final length once, so an unwritten span reads as zeros at the right
            // OFFSET rather than shifting every later byte - see the note on GetSyncHandleAsync, which has
            // always done this. Truncate SETS the length, so repeating it would be a no-op anyway.
            if (_lengthEstablished.Add(path)) await w.Truncate(file.Length).ConfigureAwait(false);
            _writables[path] = w;
            return w;
        }
        finally { handle.Dispose(); }
    }

    /// <summary>
    /// Close every open writable, making its bytes readable, then mark the pieces that are now durable.
    /// </summary>
    /// <remarks>
    /// ⚠️ Bits are set AFTER the closes, never before - see <see cref="WritesPerCommit"/>. A reader that
    /// sees a bit must be able to read the bytes behind it. A file that could not be closed does not have
    /// the bytes, so its pieces are no longer claimed.
    /// </remarks>
    private async Task CommitWritablesAsync()
    {
        bool failed = false;
        if (_writables.Count > 0)
        {
            foreach (var kv in _writables)
            {
                try
                {
                    if (TestFailClose) throw new IOException("[test] close failed");
                    await kv.Value.Close().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Nothing of what was written since the last commit is in the file, for example because the disk is full.
                    failed = true;
                    _lengthEstablished.Remove(kv.Key);
                    Console.WriteLine($"[filestore] closing {kv.Key} failed, so {_pendingPieces.Count} piece(s) are not stored: {ex.Message}");
                }
                finally { kv.Value.Dispose(); }
            }
            _writables.Clear();
            // A committed write makes every cached snapshot of those files stale by definition.
            foreach (var path in _blobCache.Keys.ToList()) DropBlob(path);
        }
        _writesSinceCommit = 0;
        foreach (var index in _pendingPieces)
        {
            if (!failed) MarkStored(index);
            else if (_bitfield[index]) { _bitfield[index] = false; _bitfieldDirty = true; PiecesStored--; }
        }
        _pendingPieces.Clear();
        // WriteBitfieldFileAsync, not SaveBitfieldAsync - that one calls back into here.
        if (_bitfieldDirty) await WriteBitfieldFileAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public bool SupportsUint8Array => _browserFs != null;

    /// <inheritdoc/>
    /// <remarks>
    /// ⚠️ THE DOWNLOAD HOT PATH. <c>Torrent.ProcessSpanPieceAsync</c> verifies a piece in JS (SubtleCrypto
    /// over a <see cref="Uint8Array"/>) and hands it straight here, so the bytes of a multi-GB model never
    /// enter the managed heap. The alternative branch is <c>PutAsync(p, pieceUa.ReadBytes())</c>, which
    /// would copy every 4 MB piece across - see <see cref="IJSChunkStore"/> for why this is an interface.
    /// </remarks>
    public async Task PutUint8ArrayAsync(int index, Uint8Array data, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (_browserFs == null)
            throw new InvalidOperationException("PutUint8ArrayAsync requires a browser file system (OPFS).");

        var (offset, length) = PieceRange(index);
        if (data.Length < length)
            throw new ArgumentException(
                $"piece {index} needs {length} bytes but the buffer holds {data.Length}; storing it short "
                + "would set a bitfield bit for data that is not there.", nameof(data));

        foreach (var (file, fileOffset, span, bufPos) in Spans(offset, length))
        {
            ct.ThrowIfCancellationRequested();
            var path = PathOf(file);
            // A view over the SAME buffer - no copy, and nothing to dispose but the view itself.
            using var view = data.SubArray(bufPos, bufPos + span);
            var sync = await GetSyncHandleAsync(file, create: true).ConfigureAwait(false);
            if (sync != null)
            {
                sync.Write(view, new FileSystemSyncReadWriteOptions { At = fileOffset });
                sync.Flush();
            }
            else if (!await WriteInPlaceAsync(file, fileOffset, view).ConfigureAwait(false))
            {
                await WriteViewViaWritableAsync(file, fileOffset, view).ConfigureAwait(false);
            }
            // 🔴 THE SNAPSHOT IS *NOT* DROPPED HERE, and that reversal is the difference between a model
            // loading in seconds and in ten minutes. Dropping eagerly on every write means that while the
            // torrent is still downloading, the next read must re-acquire the file with getFile() - which
            // is precisely the per-read cost this layout exists to remove (MEASURED 483 ms per piece under
            // the old piece layout against 0.6 ms once per content file). Warm, nothing notices, which is
            // why every gate passed. DOWNLOADING - the case that actually matters, because the demo loads
            // a model while its remaining pieces arrive - it turned a load into 626 SECONDS on a real run,
            // and hands-free simply timed out and went back to listening.
            //
            // ⚠️ SAFE BECAUSE OF HOW A SNAPSHOT FAILS, not because staleness is tolerable. The browser
            // INVALIDATES a File snapshot when its file changes, so a stale one throws rather than
            // returning old bytes - ReadViaBlobAsync catches exactly that and re-acquires once. And a
            // piece is written once and never rewritten, so a snapshot that is still valid cannot be
            // serving superseded data for a region; an unwritten region is refused by the bitfield before
            // any read reaches here.
        }

        // Bytes are flushed above BEFORE the bit is set - see the class remarks on ordering.
        // ⚠️ On the writable path the bytes are NOT readable until the batch is committed, so the bit waits
        // for that commit. Setting it here would advertise a piece still sitting in a swap file.
        await MarkStoredWhenReadableAsync(index).ConfigureAwait(false);
    }

    /// <summary>
    /// Set a piece's bit now if its bytes are already readable, or at the next commit if they are not.
    /// </summary>
    /// <remarks>
    /// The sync path writes straight through, so its bytes are readable the moment they are flushed. The
    /// writable path buffers until <see cref="CommitWritablesAsync"/>, and a bit set before that would
    /// claim a piece no reader could fetch.
    /// </remarks>
    private async Task MarkStoredWhenReadableAsync(int index)
    {
        // 🔴 THE BIT IS SET NOW, NOT AT THE COMMIT. Deferring it broke the contract this store has with the
        // torrent and produced, on a real run:
        //
        //   "Piece 0 is marked verified in the bitfield but the store cannot serve it ... Store says: the
        //    bitfield does not claim piece 0"
        //
        // A successful Put IS the store saying it holds the piece; the torrent records it verified on that
        // basis. Withholding the bit until a later commit made the two disagree, and the load simply hung.
        // Correctness of the handshake beats the tidiness of "the bit means it is on disk".
        MarkStored(index);
        // Readability is kept honest at the READ end instead - see GetUint8ArrayAsync, which commits before
        // serving a piece whose bytes may still be in an open writable.
        if (_writables.Count > 0) { _pendingPieces.Add(index); return; }
        // ⚠️ The PERSISTED bitfield still only advances at a commit (CommitWritablesAsync saves it), so a
        // crash can lose bytes but can never leave a bitfield on disk claiming pieces that were never
        // written. Over-reporting across a restart is the failure that matters; in-memory it is not,
        // because the writable is right there to be committed.
        if (_bitfieldDirty && PiecesStored % 64 == 0) await SaveBitfieldAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<string> DescribePieceAsync(int index, CancellationToken ct = default)
    {
        try
        {
            await EnsureInitializedAsync().ConfigureAwait(false);
            if (index < 0 || index >= _pieceCount)
                return $"piece {index} is outside this torrent's {_pieceCount} pieces";
            if (!_bitfield[index])
                return $"the bitfield at {BitfieldPath} does not claim piece {index}";

            var (offset, length) = PieceRange(index);
            var parts = new List<string>();
            foreach (var (file, fileOffset, span, _) in Spans(offset, length))
            {
                var path = PathOf(file);
                long size = -1;
                try
                {
                    if (_browserFs != null)
                    {
                        using var blob = await _browserFs.ReadFile(path).ConfigureAwait(false);
                        size = blob?.Size ?? -1;
                    }
                }
                catch { size = -1; }
                parts.Add(size < 0
                    ? $"{path}: MISSING (needs [{fileOffset}, {fileOffset + span}) of {file.Length})"
                    : $"{path}: {size} bytes, needs [{fileOffset}, {fileOffset + span})"
                      + (size < fileOffset + span ? " - TOO SHORT" : ""));
            }
            return string.Join("; ", parts);
        }
        catch (Exception ex) { return $"could not inspect piece {index}: {ex.Message}"; }
    }

    /// <summary>Record that a piece is stored. Called only AFTER its bytes are flushed.</summary>
    private void MarkStored(int index)
    {
        if (index < 0 || index >= _bitfield.Length || _bitfield[index]) return;
        _bitfield[index] = true;
        _bitfieldDirty = true;
        PiecesStored++;
    }

    /// <inheritdoc/>
    public async Task<byte[]?> GetAsync(int index, CancellationToken ct = default)
    {
        var (_, length) = PieceRange(index);
        return await GetAsync(index, 0, length, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<byte[]?> GetAsync(int index, int offset, int length, CancellationToken ct = default)
    {
        using var ua = await GetUint8ArrayAsync(index, offset, length, ct).ConfigureAwait(false);
        return ua?.ReadBytes();
    }

    /// <inheritdoc/>
    public async Task<Uint8Array?> GetUint8ArrayAsync(int index, CancellationToken ct = default)
    {
        var (_, length) = PieceRange(index);
        return await GetUint8ArrayAsync(index, 0, length, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Read part of a piece as a JS Uint8Array, without copying through the .NET heap.
    /// </summary>
    /// <remarks>
    /// ⚠️ THE HOT PATH. The model loader streams gigabytes through here, so the bytes must stay in JS end
    /// to end (global rule 4). The caller owns the returned array and must dispose it.
    /// </remarks>
    public async Task<Uint8Array?> GetUint8ArrayAsync(int index, int offset, int length, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (index < 0 || index >= _pieceCount) return null;
        if (!_bitfield[index]) return null;

        // 🔴 A piece whose bytes are still inside an open writable is INVISIBLE to a reader - createWritable
        // buffers into a swap file and only publishes on close(). Committing here is what lets writes be
        // batched (the expensive part is the OPEN, which copies the whole file) without a reader ever being
        // told "yes" by the bitfield and then handed nothing.
        if (_pendingPieces.Contains(index)) await CommitWritablesAsync().ConfigureAwait(false);
        if (!_bitfield[index]) return null;     // the commit failed

        var (pieceOffset, pieceLength) = PieceRange(index);
        if (offset >= pieceLength) return null;
        int want = (int)Math.Min(length, pieceLength - offset);
        if (want <= 0) return null;

        var result = new Uint8Array(want);
        int filled = 0;
        foreach (var (file, fileOffset, span, bufPos) in Spans(pieceOffset + offset, want))
        {
            ct.ThrowIfCancellationRequested();
            var sync = await GetSyncHandleAsync(file, create: false).ConfigureAwait(false);
            if (sync != null)
            {
                using var chunk = new Uint8Array(span);
                var read = sync.Read(chunk, new FileSystemSyncReadWriteOptions { At = fileOffset });
                if (read != span) { result.Dispose(); return null; }
                result.Set(chunk, bufPos);
                filled += span;
                continue;
            }

            var slice = await ReadViaBlobAsync(file, fileOffset, span).ConfigureAwait(false);
            if (slice == null) { result.Dispose(); return null; }
            using (slice) result.Set(slice, bufPos);
            filled += span;
        }
        if (filled != want) { result.Dispose(); return null; }
        return result;
    }

    /// <summary>Fallback read: one cached Blob per CONTENT FILE, sliced per range.</summary>
    /// <remarks>
    /// ⚠️ Still a large win over the piece layout even though it is the slow path: the piece store paid
    /// ~40 ms of <c>getFile</c> per PIECE (681 of them on a 2375 MB model), where this pays it once per
    /// content file and slices the cached Blob thereafter.
    /// </remarks>
    private async Task<Uint8Array?> ReadViaBlobAsync(TorrentFileInfo file, long fileOffset, int length)
    {
        // ⚠️ No whole-file read here on purpose. Reading a multi-GB content file into a byte[] to serve a
        // 4 MB range is exactly the copy this store exists to avoid; the constructor guarantees _browserFs.
        var path = PathOf(file);

        // 🔴 A CACHED Blob GOES STALE THE MOMENT THE FILE IS WRITTEN, and this store's whole purpose is to
        // be read WHILE the torrent is still writing. `getFile()` returns a SNAPSHOT; once the underlying
        // file changes, every read from that snapshot throws
        //   "The requested file could not be read, typically due to permission problems that have occurred
        //    after a reference to a file was acquired"
        // - a NotReadableError, whose text names permissions and has nothing to do with them.
        //
        // `DropBlob` on the write side is not sufficient by itself: the read is a sequence of awaits
        // (Slice -> ArrayBuffer), so a write can land BETWEEN acquiring the snapshot and using it, and the
        // entry that gets dropped is the one the in-flight read is already holding. MEASURED: a model load
        // racing its own download failed this way with the demo reporting
        // "POST /api/transcribe -> 500".
        //
        // So: re-acquire once and retry. A stale snapshot is expected here, not exceptional - it means a
        // piece landed while we were reading, which is the normal case for a model that starts loading
        // before its download finishes.
        // 🔴 A SNAPSHOT IS ONLY CACHED ONCE THE FILE HAS STOPPED CHANGING. `getFile()` returns a snapshot
        // that the browser INVALIDATES the moment its file is written, and this store's whole purpose is to
        // be read WHILE the torrent writes. Caching one across writes therefore does not save a read - it
        // guarantees that every read throws, is caught, re-acquires and redoes the work. MEASURED on a real
        // shared-worker load: a continuous stream of "snapshot went stale mid-read", one per read, and
        // "[model-load] 626.0s parse 100%" - ten minutes, against 21 s for the same model on the sync path.
        //
        // ⚠️ AN EXCEPTION PER READ IS NOT A SLOW PATH, IT IS A BROKEN ONE. Acquiring the handle fresh costs
        // ~0.7 ms (MEASURED: 681 getFile calls in 468 ms), which is the price of a read, not a catastrophe.
        // Caching only pays once nothing can invalidate it.
        var stable = PiecesStored >= _pieceCount;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!stable) DropBlob(path);
            if (!_blobCache.TryGetValue(path, out var blob))
            {
                blob = await _browserFs!.ReadFile(path).ConfigureAwait(false);
                if (blob == null) return null;
                // Only keep it when the file can no longer change under us.
                if (stable) _blobCache[path] = blob;
            }
            if (fileOffset + length > blob.Size)
            {
                // Short only because the snapshot predates a write that has since extended the file - a
                // fresh one may well cover the range. Never treat the first look as the final answer.
                if (attempt == 0) { DropBlob(path); continue; }
                return null;
            }
            try
            {
                using var sliced = blob.Slice(fileOffset, fileOffset + length);
                using var ab = await sliced.ArrayBuffer().ConfigureAwait(false);
                return new Uint8Array(ab);
            }
            catch (Exception ex) when (attempt == 0)
            {
                // ⚠️ Reported ONCE per file, not per read. While the file is still being written this can
                // fire on every read, and a message per read is how a diagnostic becomes the cost it is
                // meant to be measuring.
                if (_staleReported.Add(path))
                    Console.WriteLine("[filestore] " + path + ": snapshot went stale mid-read - a piece "
                        + "landed while reading; re-reading (" + ex.GetType().Name + "). Reported once per file.");
                DropBlob(path);
            }
            finally
            {
                // ⚠️ Only ours to dispose when it was NOT cached; a cached one is owned by _blobCache and
                // disposing it here would hand the next read a dead handle.
                if (!stable) { try { blob.Dispose(); } catch { } }
            }
        }
        return null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// ⚠️ A piece cannot be individually removed under this layout - its bytes share files with its
    /// neighbours. Clearing the bit is the honest equivalent: the store stops claiming the piece and it is
    /// re-fetched and overwritten in place, which is what removing it was for.
    /// </remarks>
    public async Task RemoveAsync(int index, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (index < 0 || index >= _bitfield.Length || !_bitfield[index]) return;
        _bitfield[index] = false;
        _pendingPieces.Remove(index);       // else the commit in the next line claims it again
        _bitfieldDirty = true;
        await SaveBitfieldAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        foreach (var path in _syncHandles.Keys.ToList()) CloseSyncHandle(path);
        foreach (var path in _blobCache.Keys.ToList()) DropBlob(path);
        await ReleasePlacedAsync().ConfigureAwait(false);
        try { if (await _fs.DirectoryExists(_basePath).ConfigureAwait(false)) await _fs.Remove(_basePath, recursive: true).ConfigureAwait(false); }
        catch { }
        _storedPaths.Clear();
        _bitfield = new bool[_pieceCount];
        _bitfieldDirty = false;
        _initialized = false;
    }

    // ── Bitfield persistence ───────────────────────────────────────────────────────────────────────────

    private string BitfieldPath => $"{_basePath}/bitfield.bin";

    /// <summary>Which pieces this store holds, as restored from disk. Empty before initialisation.</summary>
    /// <remarks>
    /// 🔴 The piece layout gets this for free by testing whether each piece FILE exists. Here a piece has
    /// no file of its own, so this IS the record - and a wrong one is worse than none. See the class
    /// remarks on ordering.
    /// </remarks>
    public async Task<bool[]> LoadBitfieldAsync()
    {
        if (_bitfield.Length != _pieceCount) _bitfield = new bool[_pieceCount];
        try
        {
            if (!await _fs.FileExists(BitfieldPath).ConfigureAwait(false)) return _bitfield;
            var packed = await _fs.ReadBytes(BitfieldPath).ConfigureAwait(false);
            if (packed == null) return _bitfield;
            var bits = new bool[_pieceCount];
            for (int i = 0; i < _pieceCount; i++)
            {
                int b = i >> 3;
                if (b >= packed.Length) break;
                bits[i] = (packed[b] & (1 << (7 - (i & 7)))) != 0;
            }
            bool cleared = await LocateFilesAsync(bits).ConfigureAwait(false);
            _bitfield = bits;
            // Saved before anything is written: the first write corrects the file's length, and with it goes the sign that these were bad.
            if (cleared) await WriteBitfieldFileAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // An unreadable bitfield means "we have nothing", never "we have everything".
            Console.WriteLine($"[AsyncFSFileStore] could not read {BitfieldPath} ({ex.Message}); treating the "
                + "store as empty so its pieces are re-fetched rather than claimed without data.");
            _bitfield = new bool[_pieceCount];
        }
        return _bitfield;
    }

    /// <summary>
    /// Commit any buffered content writes and persist which pieces this store holds.
    /// </summary>
    /// <remarks>
    /// 🔴 IT COMMITS THE BYTES FIRST, and that ordering is the point. On the <c>createWritable</c> fallback
    /// a write is buffered in an open writable and is invisible - to a reader, and to the file itself -
    /// until that writable is CLOSED. Persisting the bitfield without closing them writes bits describing
    /// bytes that are not on disk yet, which is exactly the "bytes before bits" law in this class's
    /// remarks, inverted.
    /// <para>
    /// ⚠️ It also makes the content files readable to anything OUTSIDE this store, which is the entire
    /// point of the layout. Previously this persisted the bitfield alone, so a caller that wrote pieces,
    /// checkpointed, and then opened the content file directly found it EMPTY - the store's own read path
    /// hid this, because <c>GetUint8ArrayAsync</c> forces a commit when the piece is pending.
    /// </para>
    /// </remarks>
    public async Task SaveBitfieldAsync()
    {
        await CommitWritablesAsync().ConfigureAwait(false);
        await WriteBitfieldFileAsync().ConfigureAwait(false);
    }

    /// <summary>Reads the bitfield again, unless this store has changes of its own: another tab may have unpacked the torrent.</summary>
    internal Task ReloadBitfieldAsync() => _bitfieldDirty || _pendingPieces.Count > 0 ? Task.CompletedTask : LoadBitfieldAsync();

    /// <summary>Writes the bitfield file itself. Assumes content bytes are already committed.</summary>
    private async Task WriteBitfieldFileAsync()
    {
        if (_pieceCount == 0) return;
        var packed = new byte[(_pieceCount + 7) / 8];
        for (int i = 0; i < _pieceCount; i++)
            if (_bitfield[i]) packed[i >> 3] |= (byte)(1 << (7 - (i & 7)));
        try
        {
            if (!await _fs.DirectoryExists(_basePath).ConfigureAwait(false))
                await _fs.CreateDirectory(_basePath).ConfigureAwait(false);
            await _fs.Write(BitfieldPath, packed).ConfigureAwait(false);
            _bitfieldDirty = false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AsyncFSFileStore] could not write {BitfieldPath} ({ex.Message}); this "
                + "torrent will re-download on the next load.");
        }
    }

    /// <summary>Fault injection for tests: closing a writable fails, as it does on a full disk.</summary>
    internal static bool TestFailClose;

    /// <summary>Whether the bitfield read by <see cref="LoadBitfieldAsync"/>, or changed since, claims the piece. Touches no file.</summary>
    internal bool Holds(int index) => index >= 0 && index < _bitfield.Length && _bitfield[index];

    /// <summary>Whether it claims every piece.</summary>
    internal bool HoldsAll => _bitfield.Length > 0 && !_bitfield.Contains(false);

    /// <summary>Whether this store holds the piece. Metadata only - reads the bitfield, not the bytes.</summary>
    public async Task<bool> PieceExistsAsync(int index, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        return index >= 0 && index < _bitfield.Length && _bitfield[index];
    }

    // ── Migration from the piece layout ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Copy an existing piece-per-file cache into this store, locally, instead of re-downloading it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 WHY THIS EXISTS. The two layouts deliberately use separate roots, so switching
    /// <c>StorageLayout</c> otherwise orphans every cached torrent - for a 7.1 GB model that is a 7.1 GB
    /// re-download to gain a faster load, which is a bad trade for the user who most needs the faster load.
    /// This is an OPFS-to-OPFS copy at local speed instead.
    /// </para>
    /// <para>
    /// ⚠️ Zero managed copies: each piece moves as a JS <see cref="Uint8Array"/> from the old store
    /// straight into this one. A migration that read pieces into <c>byte[]</c> would pull the whole model
    /// through the WASM heap, which is the cost this whole change exists to remove.
    /// </para>
    /// <para>
    /// ⚠️ Only pieces the SOURCE actually holds are copied, and the bitfield is written at the end. A
    /// migration interrupted half way therefore leaves a store that under-reports (the copied pieces are
    /// re-fetched) rather than one that claims bytes it does not have.
    /// </para>
    /// </remarks>
    /// <param name="source">A store over the old <c>webtorrent/{key}</c> directory.</param>
    /// <param name="pieceCount">Pieces in the torrent.</param>
    /// <param name="progress">Called with (copied, total) as it goes.</param>
    /// <param name="ct">Cancellation. Cancelling leaves the store consistent, just incomplete.</param>
    /// <returns>
    /// How many pieces were copied, and whether EVERY piece the source held is now present here - the
    /// precondition for deleting the source. Reported from this loop rather than re-derived afterwards
    /// because the caller would otherwise ask both stores about every piece a second time, and on the
    /// piece layout each of those questions is two OPFS metadata calls.
    /// </returns>
    public async Task<(int Copied, bool SourceFullyCovered)> MigrateFromAsync(IJSChunkStore source,
        int pieceCount, Action<int, int>? progress = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (!source.SupportsUint8Array)
            throw new NotSupportedException(
                "the source store cannot hand back Uint8Arrays, so migrating from it would copy every piece "
                + "through the .NET heap - which is the cost this layout exists to remove.");

        int copied = 0;
        bool covered = true;
        var written = new List<int>();
        _keepPlaced = true;
        try
        {
            for (int i = 0; i < pieceCount && i < _bitfield.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (_bitfield[i]) { progress?.Invoke(copied, pieceCount); continue; }   // already here
                if (!await source.PieceExistsAsync(i, ct).ConfigureAwait(false)) continue;

                using var ua = await source.GetUint8ArrayAsync(i, ct).ConfigureAwait(false);
                if (ua == null) { covered = false; continue; } // source lost it - leave the bit clear
                await PutUint8ArrayAsync(i, ua, ct).ConfigureAwait(false);
                written.Add(i);
                copied++;
                progress?.Invoke(copied, pieceCount);
            }
        }
        catch (OperationCanceledException)
        {
            covered = false;                                   // an interrupted pass has not covered anything
            throw;
        }
        finally
        {
            _keepPlaced = false;
            await _placing.WaitAsync().ConfigureAwait(false);
            try { await ReleasePlacedAsync().ConfigureAwait(false); } finally { _placing.Release(); }
            // Even on cancellation, persist what really landed - those pieces are on disk either way.
            await SaveBitfieldAsync().ConfigureAwait(false);
        }
        // Asked after the last commit: a write that did not take, or a file that could not be closed, has cleared its bits.
        if (written.Any(i => !_bitfield[i])) covered = false;
        return (copied, covered);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        // Commit FIRST: anything still in an open writable is neither readable nor recorded, and closing
        // is what makes it both.
        try { await CommitWritablesAsync().ConfigureAwait(false); }
        catch (Exception ex) { Console.WriteLine($"[filestore] final commit failed: {ex.Message}"); }
        await ReleasePlacedAsync().ConfigureAwait(false);
        if (_bitfieldDirty) await SaveBitfieldAsync().ConfigureAwait(false);
        foreach (var path in _syncHandles.Keys.ToList()) CloseSyncHandle(path);
        foreach (var path in _blobCache.Keys.ToList()) DropBlob(path);
    }
}
