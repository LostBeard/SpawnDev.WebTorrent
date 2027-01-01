using SpawnDev.SpawnJS;
// Narrow aliases (not the whole JSObjects namespace) so JS `Array` doesn't shadow System.Array.
using Uint8Array = SpawnDev.SpawnJS.JSObjects.Uint8Array;
using SubtleCrypto = SpawnDev.SpawnJS.JSObjects.SubtleCrypto;
using ArrayBuffer = SpawnDev.SpawnJS.JSObjects.ArrayBuffer;

namespace SpawnDev.WebTorrent;

/// <summary>
/// Torrent download engine — piece selection, request pipeline, choke/unchoke, hotswap.
/// Direct 1:1 port of the download logic from webtorrent/lib/torrent.js.
/// This is a partial class — combined with Torrent.cs for the full implementation.
/// </summary>
public partial class Torrent
{
    // ========================
    // CONSTANTS (match JS exactly)
    // ========================
    public const int PieceTimeoutMs = 30_000;
    public const int ChokeTimeoutMs = 5_000;
    public const int SpeedThreshold = 3 * Piece.BlockLength;  // 49152 bytes/sec
    public const double PipelineMinDuration = 0.5;
    public const double PipelineMaxDuration = 1.0;
    public const int RechokeInterval = 10_000;
    public const int RechokeOptimisticDuration = 2;  // rechoke cycles
    /// <summary>Max simultaneous web seed connections per torrent. Default 1: a web seed is a FALLBACK HTTP
    /// source, not a CDN - hammering it with several parallel range requests per client is greedy and degrades
    /// the seed/tracker for every other peer. One connection is the polite default and, with the per-piece
    /// verify cost minimized, saturates close to the link anyway. A consumer that owns its seed can raise this.</summary>
    public int MaxWebConns { get; set; } = 1;
    /// <summary>Max 16 KiB-leaf SubtleCrypto digests fired CONCURRENTLY per piece during zero-copy v2 (Merkle)
    /// verification. Bounds the work handed to the browser crypto subsystem / event loop at once: a 4 MB piece
    /// has 256 leaves, and firing all of them (across any concurrently-verifying pieces) queues a large burst on
    /// the single WASM thread. 32 keeps each piece's verify responsive. Static so it can be tuned/measured.</summary>
    public static int MaxConcurrentLeafDigests = 32;

    // ── Zero-copy verify/store PROFILING (diagnostic). OFF by default - when enabled, accumulates per-phase
    //    wall time across pieces so a measurement can see where per-piece download time goes (fetch / firing the
    //    leaf digests / waiting on SubtleCrypto / reading hashes into .NET / the .NET tree / OPFS store). Gated
    //    because Stopwatch can itself be an interop crossing in WASM; production pays nothing. Reset + read via
    //    ResetZcProfile / the Zc* fields. ──
    //    🔴 `ZcPieces` USED TO LIVE HERE AND WAS A DEAD COUNTER - REMOVED 2026-09-08. It was declared,
    //    zeroed by ResetZcProfile, and NEVER INCREMENTED anywhere (verified by a full-tree grep: the only
    //    other reference in any SpawnDev repo was a consumer READING it). The span-coalescing rewrite
    //    (`ced9d17`) replaced the per-piece loop it belonged to and left it behind, so it reported a
    //    constant 0 while the download worked fine.
    //
    //    It was not harmless. SpawnDev.ILGPU.ML's `WebTorrent_Measure_DistilGpt2_Download` printed
    //    `zeroCopyPieces={ZcPieces}` AND derived `~{fetchedMB}MB fetched` from it, so a real measurement
    //    reported "zeroCopyPieces=0 (~0MB fetched)" for a 313 MB download that had in fact zero-copied
    //    312 MB. Two numbers in a perf report that could never be anything but zero.
    //
    //    ⭐ The counter you want is the INSTANCE property <see cref="ZeroCopyPiecesVerified"/> - it is
    //    incremented in ProcessSpanPieceAsync at the point a piece is verified AND stored, and this
    //    library's own HuggingFaceProxy tests already gate on it. `ZcSpanCount`/`ZcSpanPiecesTotal` are
    //    the span-level counters, deliberately `internal`.
    public static bool EnableZcProfiling = false;
    public static double ZcFetchMs, ZcDigestFireMs, ZcDigestWaitMs, ZcReadMs, ZcTreeMs, ZcStoreMs;

    // ── The phases the BIG-ARRAY read experiment actually needs separated ───────────────────────────
    //
    // 🔴 ZcReadMs COULD NOT ANSWER THE QUESTION IT WAS ADDED FOR. It was accumulated in TWO places - the
    // per-leaf `allHashes.Set(...)` loop AND the single `allHashes.ReadBytes()` - which are precisely the
    // two costs the experiment exists to tell apart ("if the read phase collapses, the per-call marshal
    // was the cost; if not, it's the crossing count"). One bucket, both terms, no answer.
    // Likewise ZcTreeMs spanned the jagged byte[32] split AND the Merkle tree itself.
    /// <summary>Per-leaf JS-side <c>allHashes.Set(...)</c> - the crossing COUNT term.</summary>
    public static double ZcLeafSetMs;
    /// <summary>The single <c>allHashes.ReadBytes()</c> - the big-array MARSHAL term.</summary>
    public static double ZcMarshalMs;
    /// <summary>Splitting the flat hash block into jagged <c>byte[32]</c>s, before the tree.</summary>
    public static double ZcSplitMs;
    /// <summary>Wall time inside the whole v2 branch, so the unmeasured remainder can be computed.</summary>
    public static double ZcV2WallMs;
    /// <summary>Pieces that took the v2 Merkle branch / the v1 flat branch. Proves which one ran.</summary>
    public static long ZcV2Pieces, ZcV1Pieces;

    public static void ResetZcProfile()
    {
        ZcFetchMs = ZcDigestFireMs = ZcDigestWaitMs = ZcReadMs = ZcTreeMs = ZcStoreMs = 0;
        ZcLeafSetMs = ZcMarshalMs = ZcSplitMs = ZcV2WallMs = 0;
        ZcV2Pieces = ZcV1Pieces = 0;
    }

    /// <summary>
    /// The zero-copy verify profile as one line. ALWAYS reports the unmeasured remainder: a split that
    /// does not account for its own wall time is describing something other than what ran.
    /// </summary>
    public static string ZcProfileReport()
    {
        if (ZcV2Pieces == 0 && ZcV1Pieces == 0)
            return "zc-profile: NOTHING RECORDED (EnableZcProfiling was off, or no piece took the zero-copy path)";
        var accounted = ZcDigestFireMs + ZcDigestWaitMs + ZcLeafSetMs + ZcMarshalMs + ZcSplitMs + ZcTreeMs;
        var remainder = ZcV2WallMs - accounted;
        return $"zc-profile: v2Pieces={ZcV2Pieces} v1Pieces={ZcV1Pieces} v2Wall={ZcV2WallMs:F1}ms | "
             + $"digestFire={ZcDigestFireMs:F1} digestWait={ZcDigestWaitMs:F1} leafSet={ZcLeafSetMs:F1} "
             + $"marshal={ZcMarshalMs:F1} split={ZcSplitMs:F1} tree={ZcTreeMs:F1} "
             + $"| accounted={accounted:F1} remainder={remainder:F1}ms"
             + (ZcV2WallMs > 0 ? $" ({remainder / ZcV2WallMs:P1})" : "");
    }

    // ========================
    // DOWNLOAD STATE
    // ========================

    public string Strategy { get; set; } = "rarest";  // JS default is "sequential" but rarest is correct for interop
    public bool Done { get; set; }
    private int _onDoneRaised;
    internal void MarkCompletionNotificationRaised() => Interlocked.Exchange(ref _onDoneRaised, 1);
    public bool Ready { get; set; }
    public bool[] Bitfield { get; set; } = Array.Empty<bool>();

    private RarityMap? _rarityMap;
    private Selections _selections = new();
    private System.Collections.Concurrent.ConcurrentDictionary<int, bool> _critical = new();
    private readonly object _completionLock = new();
    private int _verifiedPieceCount;
    private readonly HashSet<int> _selectedPieceIndices = new();
    private int[] _selectedPieceRefCounts = Array.Empty<int>();
    private int _selectedVerifiedPieceCount;
    private int _criticalMissingCount;

    internal void RebuildCompletionAccounting()
    {
        lock (_completionLock)
        {
            _verifiedPieceCount = Bitfield.Count(have => have);
            RebuildSelectedPieceAccountingCore();
            _criticalMissingCount = _critical.Keys.Count(i => i >= 0 && i < Bitfield.Length && !Bitfield[i]);
        }
    }

    private void RefreshSelectedPieceAccounting()
    {
        lock (_completionLock)
            RebuildSelectedPieceAccountingCore();
    }

    private void RebuildSelectedPieceAccountingCore()
    {
        _selectedPieceIndices.Clear();
        _selectedPieceRefCounts = new int[Bitfield.Length];
        foreach (var selection in _selections.ToArray())
        {
            int from = Math.Max(0, selection.From);
            int to = Math.Min(Bitfield.Length - 1, selection.To);
            for (int i = from; i <= to; i++)
            {
                if (_selectedPieceRefCounts[i]++ == 0)
                    _selectedPieceIndices.Add(i);
            }
        }
        _selectedVerifiedPieceCount = _selectedPieceIndices.Count(i => Bitfield[i]);
    }

    // Stream selections are range-based and may be added/removed for every media read.
    // Keep their accounting proportional to the changed range rather than rebuilding
    // the set of all selected pieces for the entire torrent on each request.
    private void AddStreamSelectionAccounting(int from, int to)
    {
        from = Math.Max(0, from);
        to = Math.Min(Bitfield.Length - 1, to);
        for (int i = from; i <= to; i++)
        {
            if (_selectedPieceRefCounts[i]++ == 0)
            {
                _selectedPieceIndices.Add(i);
                if (Bitfield[i]) _selectedVerifiedPieceCount++;
            }
        }
    }

    private void RemoveStreamSelectionAccounting(int from, int to)
    {
        from = Math.Max(0, from);
        to = Math.Min(Bitfield.Length - 1, to);
        for (int i = from; i <= to; i++)
        {
            if (_selectedPieceRefCounts[i] <= 0) continue;
            if (--_selectedPieceRefCounts[i] == 0)
            {
                _selectedPieceIndices.Remove(i);
                if (Bitfield[i]) _selectedVerifiedPieceCount--;
            }
        }
    }

    private void SetPieceVerified(int index, bool verified)
    {
        lock (_completionLock)
        {
            if (index < 0 || index >= Bitfield.Length || Bitfield[index] == verified) return;
            Bitfield[index] = verified;
            _verifiedPieceCount += verified ? 1 : -1;
            if (_selectedPieceIndices.Contains(index))
                _selectedVerifiedPieceCount += verified ? 1 : -1;
            if (_critical.ContainsKey(index))
                _criticalMissingCount += verified ? -1 : 1;
        }
    }

    private (int verified, int selectedVerified, int selectedCount, int criticalMissing) CompletionSnapshot()
    {
        lock (_completionLock)
            return (_verifiedPieceCount, _selectedVerifiedPieceCount, _selectedPieceIndices.Count, _criticalMissingCount);
    }
    // ConcurrentDictionary: written from RequestBlock + the wire-request callbacks, which on the
    // multi-threaded desktop runtime run concurrently (same reason MemoryChunkStore is concurrent). Entries
    // are removed on piece completion (below) — previously they were NEVER removed, so this grew O(pieces)
    // for the torrent's whole life (thousands on a multi-GB model) and Hotswap kept scanning stale entries.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Wire?[]> _reservations = new();
    /// <summary>Piece indices with an in-flight ZERO-COPY web-seed fetch (browser path). Caps that path's
    /// concurrency at <see cref="MaxWebConns"/> (the zero-copy path doesn't use wire.Requests).</summary>
    private readonly HashSet<int> _zeroCopyInFlight = new();
    /// <summary>Count of pieces verified + stored via the ZERO-COPY browser web-seed path (data never
    /// entered the .NET heap). Diagnostic + lets tests assert the zero-copy path actually fired.</summary>
    public int ZeroCopyPiecesVerified { get; private set; }
    private int _rechokeNumSlots = 10;  // JS default: opts.uploads || 10
    private Wire? _rechokeOptimisticWire;
    private int _rechokeOptimisticTime;
    private Timer? _rechokeTimer;
    private byte[][] _hashes = Array.Empty<byte[]>();
    private static readonly Random _random = new();

    // ========================
    // ADAPTIVE PIPELINE (matches JS getBlockPipelineLength exactly)
    // ========================

    /// <summary>
    /// How many requests this wire may have open. The picker and <see cref="RequestBlock"/> have to go by the same number: until 4.2.35
    /// the picker went by the speed for a web seed too, so with all its requests open it tried every piece of every selection, and each
    /// was refused (7000 scans of the piece list per pass, 0.8 s in Safari 17).
    /// </summary>
    private int MaxOutstanding(Wire wire, double duration)
        => wire.Type == "webSeed" ? MaxWebConns : GetBlockPipelineLength(wire, duration);

    /// <summary>Leaves a web seed alone for a while after a failure, and picks again when the rest is over.</summary>
    private void RestWebSeed(WebConn? seed)
    {
        if (seed?.Failed() is not (> 0 and var rest)) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(rest + 20);
            UpdateWires();
        });
    }

    /// <summary>An open request of this wire whose piece a read waits for and that <paramref name="have"/> does not cover; null when there is none or the one at <paramref name="start"/> is one itself.</summary>
    internal (long Start, int Length)? UrgentRequest(Wire wire, long start, Func<long, int, bool> have)
    {
        if (_critical.IsEmpty || _critical.ContainsKey((int)(start / PieceLength))) return null;
        foreach (var r in wire.Requests.ToArray())
            if (r != null && _critical.ContainsKey(r.Piece) && !have((long)r.Piece * PieceLength + r.Offset, r.Length))
                return ((long)r.Piece * PieceLength + r.Offset, r.Length);
        return null;
    }

    /// <summary>
    /// What one GET of a web seed fetches for a request: the open requests right before it, and the pieces behind it that nobody else
    /// brings and <paramref name="read"/> does not say are there. A piece that a read waits for starts its own GET, or the read waits for those before it too.
    /// </summary>
    internal (long From, long To) WebSeedSpan(Wire wire, long start, int length, int maxSpan, Func<long, int, bool> read)
    {
        var open = new Dictionary<int, int>();   // piece -> first byte asked for
        foreach (var r in wire.Requests.ToArray())
            if (r != null) open[r.Piece] = open.TryGetValue(r.Piece, out var o) ? Math.Min(o, r.Offset) : r.Offset;
        long end = start + length, from = start;
        int first = (int)(start / PieceLength), next = (int)((end - 1) / PieceLength) + 1;
        while (first > 0 && !_critical.ContainsKey(first) && from == (long)first * PieceLength && open.TryGetValue(first - 1, out var offset)
               && end - ((long)(first - 1) * PieceLength + offset) <= maxSpan)
            from = (long)--first * PieceLength + offset;
        long to = end;
        // Behind it only when the request reaches the end of its piece
        if (end == Math.Min((long)next * PieceLength, Length))
            for (; next < Pieces.Length; next++)
            {
                var pieceEnd = Math.Min((next + 1L) * PieceLength, Length);
                if (pieceEnd - from > maxSpan || Bitfield[next] || read(to, (int)(pieceEnd - to)) || !(open.ContainsKey(next) || Pieces[next].HasUnreservedBlock)) break;
                to = pieceEnd;
            }
        return (from, to);
    }

    /// <summary>
    /// Calculate number of outstanding requests to maintain for a wire.
    /// Formula: 2 + ceil(duration * downloadSpeed / blockLength)
    /// Respects peer's reqq (max outstanding requests) from BEP 10 handshake.
    /// </summary>
    private static int GetBlockPipelineLength(Wire wire, double duration)
    {
        int length = 2 + (int)Math.Ceiling(duration * wire.DownloadSpeed() / Piece.BlockLength);

        // Honor reqq from BEP 10 extended handshake
        if (wire.PeerExtendedHandshake != null &&
            wire.PeerExtendedHandshake.TryGetValue("reqq", out var reqqObj))
        {
            if (reqqObj is long reqq && reqq > 0)
                length = Math.Min(length, (int)reqq);
            else if (reqqObj is int reqqInt && reqqInt > 0)
                length = Math.Min(length, reqqInt);
        }

        return length;
    }

    private static int GetPiecePipelineLength(Wire wire, double duration, int pieceLength)
    {
        return 1 + (int)Math.Ceiling(duration * wire.DownloadSpeed() / pieceLength);
    }

    // ========================
    // REQUEST A BLOCK (matches JS _request exactly)
    // ========================

    /// <summary>
    /// Attempt to request a block from the given wire for the given piece.
    /// Returns true if a request was made, false if no blocks available.
    /// </summary>
    private bool RequestBlock(Wire wire, int index, bool hotswap)
    {
        if (wire.Destroyed) return false;
        bool isWebSeed = wire.Type == "webSeed";

        if (index >= Bitfield.Length || Bitfield[index]) return false;

        // ZERO-COPY browser web-seed path: keep the piece's bytes in JS end to end (fetch -> SubtleCrypto
        // leaf-hash -> OPFS) so they never cross into the .NET heap — the browser model-download bottleneck.
        // Only when the store is browser OPFS and the torrent is single-file (the contiguous-range case).
        // Lazy-Hash takes this path too: VerifyPieceZeroCopyAsync COMPUTES+stores the hash JS-side (SubtleCrypto)
        // for lazy instead of verifying — so a lazy browser download stays zero-copy (JS.Fetch -> Uint8Array ->
        // SubtleCrypto -> OPFS), never crossing into .NET. RequestSpanZeroCopy coalesces ~1 MiB of pieces per GET.
        if (isWebSeed && _store is Storage.IJSChunkStore { SupportsUint8Array: true }
            && Files != null && (Files.Length == 1 || !PieceSpansMultipleFiles(index)))
        {
            var wc = _webConns.FirstOrDefault(c => c.WireInstance == wire);
            if (wc != null) return RequestSpanZeroCopy(wc, index);
        }

        // Web seed = HTTP range requests. Use a FIXED concurrency (MaxWebConns) to hide per-request latency
        // and saturate bandwidth. Do NOT gate it on the speed-based piece pipeline: GetPiecePipelineLength is
        // chicken-and-egg for a web seed — it starts at ~1, so the wire runs one range at a time, so the
        // measured DownloadSpeed stays low, so the pipeline stays at ~1. Observed as one 4MB piece in flight
        // → model loads from the hub crawled far below LAN bandwidth.
        int maxOutstanding = MaxOutstanding(wire, PipelineMaxDuration);

        if (wire.Requests.Count >= maxOutstanding) return false;

        var piece = Pieces[index];
        int reservation = isWebSeed ? piece.ReserveRemaining() : piece.Reserve();

        if (reservation == -1 && hotswap && Hotswap(wire, index))
            reservation = isWebSeed ? piece.ReserveRemaining() : piece.Reserve();

        if (reservation == -1) return false;

        // Track which wire reserved which block
        if (!_reservations.TryGetValue(index, out var r))
        {
            r = new Wire?[piece.Length / Piece.BlockLength + 1];
            _reservations[index] = r;
        }
        int slot = Array.IndexOf(r, null);
        if (slot == -1) { Array.Resize(ref r, r.Length + 1); slot = r.Length - 1; _reservations[index] = r; }
        r[slot] = wire;

        var seed = isWebSeed ? _webConns.FirstOrDefault(c => c.WireInstance == wire) : null;
        seed?.Requested(index);

        int chunkOffset = piece.ChunkOffset(reservation);
        int chunkLength = isWebSeed ? piece.ChunkLengthRemaining(reservation) : piece.ChunkLength(reservation);

        wire.Request(index, chunkOffset, chunkLength, async (err, chunk) =>
        {
            if (Done) return;
            if (slot < r.Length && r[slot] == wire) r[slot] = null;
            if (piece != Pieces[index]) { UpdateWires(); return; }

            if (err != null)
            {
                if (isWebSeed) { piece.CancelRemaining(reservation); RestWebSeed(seed); }
                else piece.Cancel(reservation);
                UpdateWires();
                return;
            }

            if (chunk == null) { UpdateWires(); return; }

            // Set block data — returns true if piece is now complete
            if (!piece.Set(reservation, chunk, wire.PeerId ?? "unknown"))
            {
                UpdateWires();
                return;
            }

            // Piece complete — flush and verify hash (v1 SHA-1, Phase 1 flat SHA-256,
            // or BEP 52 v2 Merkle via MetaVersion-aware VerifyPieceHash).
            // This runs inside a fire-and-forget wire.Request callback: an unhandled throw here (e.g. an OPFS
            // PutAsync failure) used to be silently swallowed, leaving the piece at missing=0 / Bitfield=false
            // FOREVER — the picker thinks it's still needed but it never re-downloads (observed stranding the
            // tail moov's last piece, so a non-faststart <video> never got loadedmetadata). Catch + reset so a
            // failed completion re-requests instead of stranding, and record why for triage.
            byte[]? buf = null;
            try
            {
                buf = piece.Flush();
                if (buf == null)
                {
                    // Set() said complete but Flush() saw _buffered!=_chunks — a concurrent completion (the
                    // same piece finished on another wire / the zero-copy web-seed path) already flushed it.
                    if (index == PieceCount - 1) LastCompletionNote = $"p{index} flush=null (already flushed elsewhere)";
                    UpdateWires();
                    return;
                }

                bool hashMatch = await VerifyPieceHashAsync(index, buf);

                if (hashMatch)
                {
                    // Verified! Store the piece to chunk store for seeding.
                    // 🔴 The bit below is a PROMISE that the store can serve this piece, so it must not be
                    // set when there is no store to serve it from. See the zero-copy site for the full note.
                    if (_store != null)
                    {
                        await WriteStoreAsync(() => _store.PutAsync(index, buf));
                    }
                    else
                    {
                        OnWarning?.Invoke($"Piece {index} verified but there is no chunk store to hold it - not marking it available");
                        piece = Pieces[index] = new Piece(PieceLengthAt(index));            // re-arm; do NOT advertise
                        UpdateWires();
                        return;
                    }

                    seed?.Worked();
                    Pieces[index] = new Piece(0); // mark as done (length 0 = flushed)
                    SetPieceVerified(index, true);
                    _reservations.TryRemove(index, out _);  // piece done — drop its reservation array (leak fix)
                    if (index == PieceCount - 1) LastCompletionNote = $"p{index} OK len={buf.Length}";

                    // Announce to all peers
                    foreach (var w in GetWires())
                        _ = w.Have(index);

                    OnPieceVerified?.Invoke(index);
                    CheckDone();
                }
                else
                {
                    // Failed verification — reset piece
                    if (index == PieceCount - 1) LastCompletionNote = $"p{index} verify-FAIL len={buf.Length}";
                    Pieces[index] = new Piece(PieceLengthAt(index));
                    RestWebSeed(seed);
                    OnWarning?.Invoke($"Piece {index} failed verification");
                }
            }
            catch (Exception) when (Destroyed) { } // removed: nothing to ask for again, nothing to report
            catch (Exception cex)
            {
                // NEVER strand the piece on a completion error — reset it so the picker re-requests it.
                if (index == PieceCount - 1) LastCompletionNote = $"p{index} THREW (buf={(buf?.Length ?? -1)}): {cex.GetType().Name}: {cex.Message}";
                if (piece == Pieces[index])
                    Pieces[index] = new Piece(PieceLengthAt(index));
                OnWarning?.Invoke($"Piece {index} completion error: {cex.GetType().Name}: {cex.Message}");
            }

            UpdateWires();
        });

        return true;
    }

    /// <summary>
    /// ZERO-COPY web-seed piece download (browser): fetch the piece as a JS <see cref="Uint8Array"/>,
    /// verify it with SubtleCrypto (leaf hashes in JS, Merkle tree in .NET), and store it to OPFS — all
    /// without the piece bytes ever entering the .NET heap. Concurrency is capped at <see cref="MaxWebConns"/>
    /// via <see cref="_zeroCopyInFlight"/>. Returns true if a fetch was started for this piece.
    /// </summary>
    /// <summary>True if piece <paramref name="index"/>'s byte range straddles a file boundary in a multi-file
    /// torrent. Such pieces can't use the single-fetch zero-copy web-seed path (one file range per fetch); they
    /// fall back to the .NET block path, which already splits a piece across files. Interior pieces (the vast
    /// majority) return false and stay on the fast zero-copy path.</summary>
    private bool PieceSpansMultipleFiles(int index)
    {
        var files = Files;
        if (files == null || files.Length <= 1) return false;
        long s = (long)index * PieceLength;
        long e = s + PieceLengthAt(index) - 1;
        int hits = 0;
        foreach (var f in files)
        {
            if (f.Offset > e || f.Offset + f.Length - 1 < s) continue;
            if (++hits > 1) return true;
        }
        return false;
    }

    // Deterministic zero-copy SPAN coalescing: fetch ~1 MiB of contiguous needed pieces in ONE JS.Fetch instead of
    // one GET per piece (~623 GETs/10MB → ~10). The span is a Uint8Array that never enters .NET; each piece is a
    // SubArray VIEW (no copy), hashed by SubtleCrypto (compute+store for Lazy-Hash, verify otherwise) and stored to
    // OPFS. ~1 MiB bounds the worst-case latency so priority is honoured at the span boundary with no cancellation.
    internal static int ZeroCopySpanBytes = 1 * 1024 * 1024;
    // Several spans in flight so fetches OVERLAP processing and the link stays saturated (otherwise the thread sits
    // idle during each GET). With the large web-seed piece size a span is ~one piece, so this is the cross-piece
    // download concurrency. The bidirectional span grab keeps each span on its own contiguous run (no refragment).
    private const int ZeroCopyMaxSpans = 4;
    // Consecutive failed attempts on the SAME span before we stop retrying and PAUSE the torrent (a stuck
    // span - persistent OPFS/network fault - must not loop forever). Reset on the span's first success.
    private const int ZeroCopyMaxSpanStrikes = 5;
    private int _zcSpansInFlight;

    // Diagnostics (tests reset + read): span-size distribution + the first spans' (start..last) boundaries to
    // reveal the picker's request order.
    internal static int ZcSpanCount, ZcSpanMaxPieces;
    internal static long ZcSpanPiecesTotal;
    internal static System.Text.StringBuilder ZcSpanLog = new();

    private bool RequestSpanZeroCopy(WebConn webConn, int startIndex)
    {
        if (_zeroCopyInFlight.Contains(startIndex)) return false;     // already covered by an in-flight span
        if (_zcSpansInFlight >= ZeroCopyMaxSpans) return false;       // concurrency cap (on SPANS, each ~1 MiB)
        if (Pieces[startIndex] == null || Pieces[startIndex].Length <= 0) return false;

        // Span = the WHOLE contiguous free run CONTAINING startIndex (extend both UP and DOWN), capped at
        // ~ZeroCopySpanBytes. The picker requests pieces scattered + DESCENDING (read-ahead window of equal-priority
        // pieces iterated in hash order), so an UPWARD-only span gets blocked by the have-piece just above and
        // collapses to 1. Growing both directions grabs the full ~1 MiB run regardless of walk direction. We
        // prefetch over unselected (null) pieces — the web seed has every piece; the reader only selects a window.
        bool multiFile = Files != null && Files.Length > 1;
        // One fetch is one range of one file, so a span ends where its file does, also when the next file begins with the next piece.
        TorrentFileInfo? FileAt(int p) => Files!.FirstOrDefault(f => f.Length > 0 && f.Offset <= (long)p * PieceLength && (long)p * PieceLength < f.Offset + f.Length);
        var spanFile = multiFile ? FileAt(startIndex) : null;
        bool Free(int p) => p >= 0 && p < Bitfield.Length && !Bitfield[p] && !_zeroCopyInFlight.Contains(p)
                            && !(multiFile && (Pieces[p] == null || PieceSpansMultipleFiles(p) || FileAt(p) != spanFile));
        int maxPiecesPerSpan = Math.Max(1, ZeroCopySpanBytes / PieceLength);
        int first = startIndex, last = startIndex;
        while (last - first + 1 < maxPiecesPerSpan && Free(last + 1)) last++;   // grow up
        while (last - first + 1 < maxPiecesPerSpan && Free(first - 1)) first--; // grow down

        for (int p = first; p <= last; p++) _zeroCopyInFlight.Add(p);
        int spanPieces = last - first + 1;
        ZcSpanCount++; ZcSpanPiecesTotal += spanPieces; if (spanPieces > ZcSpanMaxPieces) ZcSpanMaxPieces = spanPieces;
        if (ZcSpanCount <= 24) ZcSpanLog.Append($"{first}..{last}({spanPieces}) ");
        _zcSpansInFlight++;
        long spanStart = (long)first * PieceLength;
        long spanEnd = (long)last * PieceLength + PieceLengthAt(last) - 1;
        _ = ZeroCopySpanAsync(webConn, first, last, spanStart, spanEnd);
        return true;
    }

    private async Task ZeroCopySpanAsync(WebConn webConn, int first, int last, long spanStart, long spanEnd)
    {
        Uint8Array? span = null;
        try
        {
            var _zcSw = EnableZcProfiling ? System.Diagnostics.Stopwatch.StartNew() : null;
            span = await webConn.FetchPieceUint8ArrayAsync(spanStart, spanEnd);   // ONE JS.Fetch for the whole span
            if (_zcSw != null) ZcFetchMs += _zcSw.Elapsed.TotalMilliseconds;

            // Process the span's pieces with BOUNDED CONCURRENCY + a yield between batches. A strictly-sequential
            // 64-piece chain of SubtleCrypto+OPFS interop monopolized the single WASM thread and froze the browser
            // render ~5s. Batching (≈MaxWebConns at a time, then Task.Yield) keeps the thread responsive — the same
            // bounded-concurrency the per-piece path had — while the one big span fetch keeps the GET count low.
            int batch = Math.Max(2, MaxWebConns);
            var pending = new List<Task>(batch);
            for (int p = first; p <= last; p++)
            {
                if (Done) break;
                if (Bitfield[p]) continue;                                        // already have / completed elsewhere
                pending.Add(ProcessSpanPieceAsync(webConn, p, span, spanStart));
                if (pending.Count >= batch)
                {
                    await Task.WhenAll(pending);
                    pending.Clear();
                    await Task.Yield();                                           // let the render loop run between batches
                }
            }
            if (pending.Count > 0) await Task.WhenAll(pending);
            _zcSpanStrikes.TryRemove(first, out _);   // span succeeded — clear its failure streak
            CheckDone();
        }
        catch (Exception) when (Destroyed) { } // removed: nothing to retry, nothing to report
        catch (Exception ex)
        {
            if (WebTorrentClient.VerboseLogging)
                Console.WriteLine($"[ZeroCopySpan] {first}..{last} failed: {ex.GetType().Name}: {ex.Message}");
            // A save/fetch failure must NEVER hot-loop the span. The old "leave it for the picker" policy
            // re-requested the same pieces forever (fetch -> throw -> re-request; 169 identical GETs observed
            // live on the 1.5B model, 2026-07-04). Classify + BOUND the retries:
            bool quota = ex.Message.Contains("exceed", StringComparison.OrdinalIgnoreCase) &&
                         ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase);
            int strikes = _zcSpanStrikes.AddOrUpdate(first, 1, (_, n) => n + 1);
            if (quota || strikes >= ZeroCopyMaxSpanStrikes)
            {
                // Quota can never recover by retrying; a span that has failed ZeroCopyMaxSpanStrikes times in a
                // row is stuck on a persistent OPFS/network fault. Either way retrying only burns bandwidth (and,
                // before the AsyncFileSystem abort-on-throw fix, leaked an OPFS swap file per attempt). Surface a
                // torrent error and PAUSE so the app can react (free storage / warn the user) instead of looping.
                StorageQuotaExceeded = quota;
                OnError?.Invoke(quota
                    ? $"Storage quota exceeded writing pieces {first}..{last} - torrent paused. Free origin storage (OPFS) and resume."
                    : $"Pieces {first}..{last} failed to store {strikes}x ({ex.GetType().Name}: {ex.Message}) - torrent paused.");
                Pause();
            }
            else
            {
                // Transient failure class (network hiccup, hub restart): retry is legitimate but NEVER hot.
                // Same-span repeat failures back off exponentially (250ms, 500ms, ... capped 8s).
                int delayMs = Math.Min(250 << Math.Min(strikes - 1, 5), 8000);
                await Task.Delay(delayMs);
            }
            // leave unflagged pieces for the picker to retry (unless we paused above)
        }
        finally
        {
            span?.Dispose();
            for (int p = first; p <= last; p++) _zeroCopyInFlight.Remove(p);
            _zcSpansInFlight--;
            UpdateWires();
        }
    }

    /// <summary>True once a piece-store write failed with a storage-quota error (the torrent auto-pauses;
    /// clearing origin storage and resuming recovers). Reset on <see cref="Resume"/>.</summary>
    public bool StorageQuotaExceeded { get; internal set; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _zcSpanStrikes = new();

    /// <summary>Hash (compute+store for lazy, else verify) one piece from an in-memory span Uint8Array and store it
    /// to OPFS — all JS-side. Run bounded-concurrent by <see cref="ZeroCopySpanAsync"/> so no single chain hogs the
    /// WASM thread. The SubArray is a VIEW into the span (no copy).</summary>
    private async Task ProcessSpanPieceAsync(WebConn seed, int p, Uint8Array span, long spanStart)
    {
        var piece = Pieces[p];                                                    // may be NULL — prefetched ahead of selection
        int pieceLen = PieceLengthAt(p);
        int off = (int)((long)p * PieceLength - spanStart);
        using var pieceUa = span.SubArray(off, off + pieceLen);                   // VIEW into the span, no copy

        bool match = await VerifyPieceZeroCopyAsync(p, pieceUa, pieceLen);        // COMPUTE+store for lazy, else verify
        if (Done || Bitfield[p]) return;                                          // completed elsewhere while hashing
        if (piece != null && piece != Pieces[p])
        {
            // DIAGNOSTIC (2026-07-04 repeated-piece loop): a verified completion discarded because the
            // picker re-armed the Piece object mid-flight. If this fires repeatedly for one index, the
            // re-arm cadence is outpacing fetch+hash and this discard IS the infinite loop.
            if (WebTorrentClient.VerboseLogging)
                Console.WriteLine($"[ZeroCopySpan] p{p} COMPLETION DISCARDED (piece object swapped mid-flight, match={match})");
            return;                                                               // a selected piece object was swapped (superseded)
        }

        if (match)
        {
            // 🔴 A CONDITIONAL WRITE UNDER AN UNCONDITIONAL BIT IS A LIE THE READER PAYS FOR.
            //
            // This used to write only `if (_store is AsyncFSChunkStore)` and then set `Bitfield[p] = true`
            // whatever happened - so with any other store (or none) the torrent advertised a piece it had
            // never persisted, and the failure surfaced far away as "marked verified but data not in store"
            // with a store directory that did not even exist. Same shape as the seed-from-data bug fixed in
            // WebTorrentClient; this was the third instance. Every store gets the bytes, and a store that
            // cannot take them keeps the bit clear so the piece is re-fetched instead of trusted.
            if (_store is Storage.IJSChunkStore { SupportsUint8Array: true } afs)
            {
                await WriteStoreAsync(() => afs.PutUint8ArrayAsync(p, pieceUa));                    // JS Uint8Array -> OPFS, no .NET copy
            }
            else if (_store != null)
            {
                // Not an OPFS store (memory / native). It still has to hold the piece before we claim it.
                // This costs a JS->.NET read, which is why the OPFS path above avoids it - but a store that
                // never sees the bytes cannot serve them later.
                await WriteStoreAsync(() => _store.PutAsync(p, pieceUa.ReadBytes()));
            }
            else
            {
                OnWarning?.Invoke($"Piece {p} verified but there is no chunk store to hold it - not marking it available");
                Pieces[p] = new Piece(PieceLengthAt(p));                               // re-arm; do NOT advertise
                return;
            }
            seed.Worked();
            Pieces[p] = new Piece(0);                                             // mark done (length 0 = flushed)
            SetPieceVerified(p, true);
            _reservations.TryRemove(p, out _);
            ZeroCopyPiecesVerified++;
            foreach (var w in GetWires()) _ = w.Have(p);
            OnPieceVerified?.Invoke(p);
        }
        else
        {
            Pieces[p] = new Piece(PieceLengthAt(p));                                   // re-arm for retry (non-lazy verify failure)
            RestWebSeed(seed);
            OnWarning?.Invoke($"Piece {p} failed verification (zero-copy span)");
        }
    }

    /// <summary>
    /// Verifies a fetched piece (JS <see cref="Uint8Array"/>) against its expected hash WITHOUT copying the
    /// bytes into .NET. v2 (Merkle): hash each 16 KiB leaf with SubtleCrypto over zero-copy Uint8Array views
    /// (a short last leaf as it is), then build the tree in .NET via
    /// <see cref="MerkleHasher.ComputePieceRootFromLeafHashes"/>. v1/flat: a single SubtleCrypto digest of
    /// the whole piece. Only the small (≤32-byte) hashes cross the boundary. Mirrors <see cref="VerifyPieceHash"/>.
    /// </summary>
    internal async Task<bool> VerifyPieceZeroCopyAsync(int index, Uint8Array pieceData, int pieceLen)
    {
        if (index < 0 || index >= _hashes.Length) return false;

        if (LazyHash)
        {
            // Lazy: COMPUTE the piece hash JS-side (SubtleCrypto) and store it — the first downloader trusts the
            // seed (subsequent downloaders who get the finalized .torrent verify normally). Lazy is v1/flat
            // (MetaVersion 0, 32-byte SHA-256); only the 32-byte hash crosses into .NET — bytes stay JS-side.
            using var subtleL = SpawnJSRuntime.Instance.Get<SubtleCrypto>("crypto.subtle");
            string algL = _hashes[index].Length == MerkleHasher.HashSize ? "SHA-256" : "SHA-1";
            using var habL = await subtleL.Digest(algL, pieceData);
            using var huaL = new Uint8Array(habL);
            _hashes[index] = huaL.ReadBytes();
            return true;
        }

        var expected = _hashes[index];
        using var subtle = SpawnJSRuntime.Instance.Get<SubtleCrypto>("crypto.subtle");

        if (MetaVersion == 2 && expected.Length == MerkleHasher.HashSize)
        {
            if (!IsV2PieceLength(PieceLength) || pieceLen <= 0 || pieceLen > PieceLength) return false;
            int actualLeaves = (pieceLen + MerkleHasher.LeafSize - 1) / MerkleHasher.LeafSize;
            int leavesInTree = LeavesInPieceTree(index, actualLeaves);
            // Hash the 16 KiB leaves in BOUNDED-CONCURRENCY batches rather than firing all ~256 at once. A 4 MB
            // piece is 256 leaves; with MaxWebConns pieces verifying at once that was ~1024 SubtleCrypto ops +
            // Promise->Task bridges queued on the single WASM thread simultaneously, which starves the event
            // loop (observed: download fetches 4 pieces fast, then the thread is busy ~15-20s verifying before
            // the next fetch can start). Capping in-flight digests keeps each piece's verify quick. Native SHA
            // still overlaps within a batch; ComputePieceRootFromLeafHashes (cheap .NET tree) runs after.
            // BIG-ARRAY read experiment (TJ): instead of a 32-byte ReadBytes per leaf (256 small JS->.NET
            // marshals/piece), Set each leaf hash into ONE Uint8Array JS-side, then ReadBytes the whole 8 KB
            // ONCE. If the read phase collapses, the per-call marshal was the cost; if not, it's the crossing
            // count (the Sets are still per-leaf). Tree then runs on the collective byte[] (sliced in .NET).
            using var allHashes = new Uint8Array((long)actualLeaves * MerkleHasher.HashSize);
            var _vSw = EnableZcProfiling ? new System.Diagnostics.Stopwatch() : null;
            // Spans the whole v2 branch, so the phase split can be checked against the time it claims to
            // describe. A split that does not account for its own wall is measuring something else.
            var _wallSw = EnableZcProfiling ? System.Diagnostics.Stopwatch.StartNew() : null;
            for (int batchStart = 0; batchStart < actualLeaves; batchStart += MaxConcurrentLeafDigests)
            {
                int batchEnd = Math.Min(batchStart + MaxConcurrentLeafDigests, actualLeaves);
                int batchN = batchEnd - batchStart;
                var inputs = new Uint8Array[batchN];
                var digests = new Task<ArrayBuffer>[batchN];
                _vSw?.Restart();
                for (int j = 0; j < batchN; j++)
                {
                    int li = batchStart + j;
                    int leafStart = li * MerkleHasher.LeafSize;
                    int leafLen = Math.Min(MerkleHasher.LeafSize, pieceLen - leafStart);
                    var input = pieceData.SubArray(leafStart, leafStart + leafLen);   // a view, no copy
                    inputs[j] = input;
                    digests[j] = subtle.Digest("SHA-256", input);
                }
                if (_vSw != null) { ZcDigestFireMs += _vSw.Elapsed.TotalMilliseconds; _vSw.Restart(); }
                var hashBuffers = await Task.WhenAll(digests);
                if (_vSw != null) { ZcDigestWaitMs += _vSw.Elapsed.TotalMilliseconds; _vSw.Restart(); }
                for (int j = 0; j < batchN; j++)
                {
                    using (hashBuffers[j])
                    using (var hashUa = new Uint8Array(hashBuffers[j]))
                        allHashes.Set(hashUa, (batchStart + j) * MerkleHasher.HashSize); // JS-side copy, no marshal
                    inputs[j].Dispose();
                }
                // The per-leaf Set loop: the CROSSING-COUNT term of the experiment, on its own.
                if (_vSw != null) { ZcLeafSetMs += _vSw.Elapsed.TotalMilliseconds; ZcReadMs += _vSw.Elapsed.TotalMilliseconds; }
            }
            _vSw?.Restart();
            var allBytes = allHashes.ReadBytes();                       // ONE JS->.NET marshal of all leaf hashes
            // The single big marshal: the term the experiment predicted would collapse.
            if (_vSw != null) { ZcMarshalMs += _vSw.Elapsed.TotalMilliseconds; ZcReadMs += _vSw.Elapsed.TotalMilliseconds; _vSw.Restart(); }
            var leafHashes = new byte[actualLeaves][];
            for (int li = 0; li < actualLeaves; li++)
            {
                var h = new byte[MerkleHasher.HashSize];
                System.Array.Copy(allBytes, li * MerkleHasher.HashSize, h, 0, MerkleHasher.HashSize);
                leafHashes[li] = h;
            }
            // The jagged split, separated from the tree it feeds - this is the copy under review.
            if (_vSw != null) { ZcSplitMs += _vSw.Elapsed.TotalMilliseconds; _vSw.Restart(); }
            var root = MerkleHasher.ComputePieceRootFromLeafHashes(leafHashes, leavesInTree);
            if (_vSw != null) ZcTreeMs += _vSw.Elapsed.TotalMilliseconds;
            if (_wallSw != null) { ZcV2WallMs += _wallSw.Elapsed.TotalMilliseconds; ZcV2Pieces++; }
            if (root.AsSpan().SequenceEqual(expected)) return true;
            // A torrent made here before 4.2.28? Only the end of a file differs.
            int tail = pieceLen % MerkleHasher.LeafSize;
            if (tail == 0 && actualLeaves == leavesInTree) return false;
            if (tail != 0)
            {
                using var last = pieceData.SubArray(pieceLen - tail, pieceLen);
                leafHashes[^1] = MerkleHasher.HashLeafBefore4228(last.ReadBytes());
            }
            return MerkleHasher.ComputePieceRootFromLeafHashes(leafHashes, leavesInTree, MerkleHasher.EmptyLeafBefore4228).AsSpan().SequenceEqual(expected);
        }
        else
        {
            // A hybrid torrent that is checked by its v1 hashes: they cover the padding behind a file too.
            using var padded = MetaVersion == 2 && V1PieceLengthAt(index) > pieceLen ? new Uint8Array(V1PieceLengthAt(index)) : null;
            if (padded != null) { padded.Set(pieceData, 0); pieceData = padded; }
            // v1 / Phase 1 flat: single SHA-1 (20B) or SHA-256 (32B) over the whole piece.
            string alg = expected.Length == MerkleHasher.HashSize ? "SHA-256" : "SHA-1";
            using var hashAb = await subtle.Digest(alg, pieceData);
            using var hashUa = new Uint8Array(hashAb);
            // Counted so a profile can never be read as "the v2 leaf path is cheap" when it never ran.
            if (EnableZcProfiling) ZcV1Pieces++;
            return hashUa.ReadBytes().AsSpan().SequenceEqual(expected);
        }
    }

    // ========================
    // HOTSWAP (matches JS _hotswap exactly)
    // ========================

    /// <summary>
    /// Attempt to steal a block from the slowest peer working on this piece.
    /// The thief must be at least 2x faster than the victim.
    /// Does NOT send Cancel — duplicate data is harmlessly ignored.
    /// </summary>
    private bool Hotswap(Wire wire, int index)
    {
        double speed = wire.DownloadSpeed();
        if (speed < Piece.BlockLength) return false;
        if (!_reservations.TryGetValue(index, out var r)) return false;

        double minSpeed = double.MaxValue;
        Wire? minWire = null;

        for (int i = 0; i < r.Length; i++)
        {
            var otherWire = r[i];
            if (otherWire == null || otherWire == wire) continue;
            double otherSpeed = otherWire.DownloadSpeed();
            if (otherSpeed >= SpeedThreshold) continue;
            if (2 * otherSpeed > speed || otherSpeed > minSpeed) continue;
            minWire = otherWire;
            minSpeed = otherSpeed;
        }

        if (minWire == null) return false;

        // Cancel blocks owned by the slow wire
        for (int i = 0; i < r.Length; i++)
            if (r[i] == minWire) r[i] = null;

        foreach (var req in minWire.Requests)
        {
            if (req.Piece != index) continue;
            Pieces[index].Cancel(req.Offset / Piece.BlockLength);
        }

        OnHotswap?.Invoke(minWire, wire, index);
        return true;
    }

    // ========================
    // UPDATE WIRES (matches JS _updateWire / _updateWireInterest)
    // ========================

    private int _updateWiresScheduled;

    /// <summary>
    /// Trigger piece requests on all wires - DEBOUNCED. Coalesces a burst of triggers (a media-element
    /// streaming read marking many pieces Critical, plus many block arrivals) into ONE request-loop pass per
    /// tick. Mirrors JS webtorrent: critical() and block-receipt schedule a queueMicrotask _update rather than
    /// running the O(wires*selections*pieces) request loop synchronously per trigger (torrent.js:1786). Without
    /// this, a media element's streaming reads (Critical per piece) hammered the picker and starved the bulk
    /// download - the live-Sintel moov downloaded far too slowly, so the element gave up before it arrived.
    /// </summary>
    private void UpdateWires()
    {
        if (System.Threading.Interlocked.Exchange(ref _updateWiresScheduled, 1) == 1) return;
        _ = Task.Run(() =>
        {
            System.Threading.Interlocked.Exchange(ref _updateWiresScheduled, 0);
            try { UpdateWiresNow(); } catch { }
        });
    }

    /// <summary>The actual request-loop pass (formerly UpdateWires). Always reached via the debounced
    /// <see cref="UpdateWires"/> so bursts coalesce into one pass.</summary>
    private void UpdateWiresNow()
    {
        foreach (var wire in GetWires())
            UpdateWire(wire);
    }

    /// <summary>Update interest and request pieces for a single wire.</summary>
    private void UpdateWire(Wire wire)
    {
        if (wire.Destroyed || Paused || Destroyed) return;

        int minOutstanding = MaxOutstanding(wire, PipelineMinDuration);
        if (wire.Requests.Count >= minOutstanding) return;
        int maxOutstanding = MaxOutstanding(wire, PipelineMaxDuration);

        if (wire.PeerChoking) return;

        // Try selections: first without hotswap, then with
        var web = wire.Type == "webSeed" ? _webConns.FirstOrDefault(c => c.WireInstance == wire) : null;
        if (web == null) Select();
        else lock (web.PickGate) { if (!web.Resting) Select(); }

        void Select()
        {
            TrySelectWire(wire, maxOutstanding, false);
            TrySelectWire(wire, maxOutstanding, true);
        }
    }

    /// <summary>How many rarest-piece scans the picker has run (each is O(pieces)). Tests bound it per piece.</summary>
    internal long RarestScans => System.Threading.Interlocked.Read(ref _rarestScans);
    private long _rarestScans;

    private bool TrySelectWire(Wire wire, int maxOutstanding, bool hotswap)
    {
        // Zero-copy web-seed concurrency is tracked in _zeroCopyInFlight, NOT wire.Requests (which stays
        // PINNED AT 0 on the zero-copy path — RequestBlock returns before wire.Request). The picker's normal
        // brakes are all keyed on wire.Requests.Count, so they never fire here. This MUST be checked INSIDE
        // the walk loops too (the breaks below), or the rarest walk re-scans EVERY piece after each
        // completion — O(pieces^2), GetRarestPiece is an O(pieces) scan — which made SD-Turbo model loads
        // crawl at ~1.5 pieces/s (~750ms/piece in interpreted WASM). Regression introduced in 4da1613.
        bool ZeroCopyFull() => wire.Type == "webSeed" && _zeroCopyInFlight.Count >= MaxWebConns
            && _store is Storage.IJSChunkStore { SupportsUint8Array: true };
        if (wire.Requests.Count >= maxOutstanding || ZeroCopyFull()) return true;

        // CRITICAL-FIRST pass: read-awaited pieces (ReadFileAsync / streaming) must be
        // fetched ahead of the normal rarest/sequential walk. Without this, a piece marked
        // Critical() that sits late in the walk order waits for the walk to reach it
        // (observed: browser first-read 21.5s vs desktop 669ms over a web seed). Critical
        // pieces always allow hotswap so they can steal block reservations from
        // lower-priority in-flight pieces. RequestBlock already skips have/out-of-range.
        //
        // Order critical pieces by SELECTION PRIORITY (high first). A media player streaming a
        // non-faststart MP4 reads the front (low-priority selection) AND range-requests the tail moov
        // (high-priority selection, priority ∝ inverse range size — see RespondWithStream). Both are
        // critical, but this pass returns as soon as the wire fills (ZeroCopyFull), so arbitrary
        // _critical iteration let the continuously-advancing front read consume every freed web-seed slot
        // and starve the tail — the moov request then blocks forever and the video never demuxes. Sorting
        // by selection priority makes the small tail win the slot. _critical holds only read-awaited pieces
        // (a few), so this sort is cheap.
        if (!_critical.IsEmpty)
        {
            var criticalPieces = new List<int>(_critical.Keys);
            if (criticalPieces.Count > 1)
                criticalPieces.Sort((a, b) => PiecePriority(b).CompareTo(PiecePriority(a)));
            foreach (var piece in criticalPieces)
            {
                if (!wire.PeerHasPiece(piece)) continue;

                while (RequestBlock(wire, piece, true) &&
                       wire.Requests.Count < maxOutstanding) { }

                if (wire.Requests.Count >= maxOutstanding || ZeroCopyFull()) return true;
            }
        }

        // A web seed goes on where it is before it jumps: one GET brings several pieces.
        var web = wire.Type == "webSeed" ? _webConns.FirstOrDefault(c => c.WireInstance == wire) : null;
        bool FullAfterRun()
        {
            if (web != null)
                for (int piece = web.NextInRun; piece >= 0 && PiecePriority(piece) != int.MinValue && RequestBlock(wire, piece, false); piece = web.NextInRun)
                    if (wire.Requests.Count >= maxOutstanding) break;
            return wire.Requests.Count >= maxOutstanding || ZeroCopyFull();
        }
        if (FullAfterRun()) return true;

        for (int i = 0; i < _selections.Length; i++)
        {
            var next = _selections.Get(i);
            if (next == null) continue;

            if (Strategy == "rarest" && _rarityMap != null)
            {
                int start = next.From + next.Offset;
                int end = next.To;
                int len = end - start + 1;
                var tried = new HashSet<int>();
                int tries = 0;

                while (tries < len)
                {
                    // Only pieces this wire could be asked for: not verified, and (without hotswap) with a block left to
                    // reserve. Before 4.2.21 the filter let verified and fully-requested pieces through, RequestBlock refused
                    // them one per iteration, and each iteration is a full GetRarestPiece scan: O(pieces^2) per pass, run after
                    // every block. Late in a download, in interpreted WASM, that pass WAS the download speed (a 4-core
                    // BrowserStack VM fell to 0.85 MB/s with the sender idle).
                    System.Threading.Interlocked.Increment(ref _rarestScans);
                    var bitfield = Bitfield;
                    var pieces = Pieces;
                    int piece = _rarityMap.GetRarestPiece(idx =>
                        idx >= start && idx <= end && !(idx < bitfield.Length && bitfield[idx]) && !tried.Contains(idx)
                        && (hotswap || _critical.ContainsKey(idx) || idx >= pieces.Length || pieces[idx].HasUnreservedBlock)
                        && wire.PeerHasPiece(idx));
                    if (piece < 0) break;

                    while (RequestBlock(wire, piece, _critical.ContainsKey(piece) || hotswap) &&
                           wire.Requests.Count < maxOutstanding) { }

                    if (FullAfterRun()) return true;
                    tried.Add(piece);
                    tries++;
                }
            }
            else
            {
                // Sequential
                for (int piece = next.From + next.Offset; piece <= next.To; piece++)
                {
                    if (!wire.PeerHasPiece(piece)) continue;

                    while (RequestBlock(wire, piece, _critical.ContainsKey(piece) || hotswap) &&
                           wire.Requests.Count < maxOutstanding) { }

                    if (wire.Requests.Count >= maxOutstanding || ZeroCopyFull()) return true;
                }
            }
        }

        return false;
    }

    // Effective download priority of a piece = the priority of the highest-priority selection covering it.
    // _selections is kept priority-ordered (descending), so the first covering selection is the highest.
    // Used to order the critical-first pass so a high-priority streaming range (tail moov) outranks a
    // low-priority one (front) when both are read-awaited. Returns int.MinValue if no selection covers it.
    private int PiecePriority(int piece)
    {
        for (int i = 0; i < _selections.Length; i++)
        {
            var s = _selections.Get(i);
            if (s != null && piece >= s.From && piece <= s.To) return s.Priority;
        }
        return int.MinValue;
    }

    /// <summary>Update interest state for a wire based on available pieces.</summary>
    private void UpdateWireInterest(Wire wire)
    {
        bool dominated = false;

        // Check if the wire has any piece we need
        for (int i = 0; i < Bitfield.Length; i++)
        {
            if (!Bitfield[i] && wire.PeerHasPiece(i))
            {
                dominated = true;
                break;
            }
        }

        if (dominated)
        {
            if (!wire.AmInterested) _ = wire.Interested();
        }
        else
        {
            if (wire.AmInterested) _ = wire.Uninterested();
        }
    }

    // ========================
    // RECHOKE (matches JS _rechoke exactly — multi-criteria sort, 10 slots, optimistic)
    // ========================

    /// <summary>
    /// Periodically update choke status of all peers.
    /// Sort by download speed, upload speed, current choke state, random tiebreaker.
    /// Unchoke top N-1, optimistic unchoke 1 more, choke the rest.
    /// </summary>
    private void Rechoke()
    {
        if (Destroyed) return;
        if (!Ready || Paused || Destroyed) return;

        // Sort wires: increasing quality (pop = best)
        // Null filter defends against a concurrent wire Destroy between the
        // ToArray snapshot and the OrderBy key-selector evaluation. The outer
        // DisposeAsync timer-drain handles the primary shutdown race.
        var wireStack = GetWires()
            .Where(wire => wire != null)
            .Select(wire => (wire, random: _random.NextDouble()))
            .OrderBy(x =>
            {
                var w = x.wire;
                return (w.DownloadSpeed(), w.UploadSpeed(), w.AmChoking ? 0 : 1, x.random);
            })
            .Select(x => x.wire)
            .ToList();

        if (_rechokeOptimisticTime <= 0)
            _rechokeOptimisticWire = null;
        else
            _rechokeOptimisticTime--;

        int numInterestedUnchoked = 0;
        while (wireStack.Count > 0 && numInterestedUnchoked < _rechokeNumSlots - 1)
        {
            var wire = wireStack[^1];
            wireStack.RemoveAt(wireStack.Count - 1);

            if (wire == _rechokeOptimisticWire) continue;

            _ = wire.Unchoke();
            if (wire.PeerInterested) numInterestedUnchoked++;
        }

        // Fill optimistic unchoke slot
        if (_rechokeOptimisticWire == null && _rechokeNumSlots > 0)
        {
            var remaining = wireStack.Where(w => w.PeerInterested).ToList();
            if (remaining.Count > 0)
            {
                var newOptimistic = remaining[_random.Next(remaining.Count)];
                _ = newOptimistic.Unchoke();
                _rechokeOptimisticWire = newOptimistic;
                _rechokeOptimisticTime = RechokeOptimisticDuration;
            }
        }

        // Choke the rest (except optimistic)
        foreach (var wire in wireStack)
        {
            if (wire != _rechokeOptimisticWire)
                _ = wire.Choke();
        }
    }

    private bool _unreadablePieceReported;

    /// <summary>Unchokes an interested peer right away when fewer than <c>_rechokeNumSlots</c> interested peers are unchoked.</summary>
    private void UnchokeIfSlotFree(Wire wire)
    {
        if (Destroyed || !wire.AmChoking || !wire.PeerInterested) return;
        int unchokedInterested = GetWires().Count(w => w != wire && !w.AmChoking && w.PeerInterested);
        if (unchokedInterested < _rechokeNumSlots) _ = wire.Unchoke();
    }

    /// <summary>Start the rechoke timer.</summary>
    public void StartRechoke()
    {
        _rechokeTimer?.Dispose();
        _rechokeTimer = new Timer(_ =>
        {
            // Belt-and-suspenders: a callback that races with disposal should
            // never escape to the thread-pool unhandled-exception handler.
            try { Rechoke(); }
            catch { /* Shutdown race — callback will not fire again after DisposeAsync. */ }
        }, null, RechokeInterval, RechokeInterval);
    }

    // ========================
    // WIRE SETUP (matches JS _onWireWithMetadata)
    // ========================

    /// <summary>
    /// Set up a newly connected wire for piece exchange.
    /// Called after metadata is available and handshake is complete.
    /// </summary>
    public void OnWireWithMetadata(Wire wire)
    {
        if (wire.Type != "webSeed") _ = wire.SetUploadOnlyAsync(StablePartialSeed);
        wire.SetTimeout(PieceTimeoutMs);

        // Send our bitfield (or HaveNone if empty)
        bool hasPieces = Bitfield.Any(b => b);
        if (hasPieces)
        {
            _ = wire.Bitfield(BoolBitfieldToBytes(Bitfield));
        }
        else if (wire.HasFast)
        {
            _ = wire.HaveNone_Send();
        }
        else
        {
            // Send empty bitfield (BEP 3 requires bitfield message)
            _ = wire.Bitfield(new byte[(int)Math.Ceiling(Bitfield.Length / 8.0)]);
        }

        // Express interest in the peer's pieces
        UpdateWireInterest(wire);

        // When peer bitfield/have changes, update interest and request
        wire.OnBitfield += (_) => { UpdateWireInterest(wire); UpdateWire(wire); };
        wire.OnHaveAll += () => { UpdateWireInterest(wire); UpdateWire(wire); };
        wire.OnHaveNone += () => { UpdateWireInterest(wire); };
        wire.OnHave += (_) => { UpdateWireInterest(wire); UpdateWire(wire); };

        // When peer unchokes us, start requesting
        wire.OnUnchoke += () => UpdateWire(wire);

        // 🔴 SERVE A NEW INTERESTED PEER AT ONCE when an upload slot is free. Unchoking only happened in Rechoke, on a 10 s
        // timer, so every new downloader sat choked until the next tick: measured 2026-12-14, first unchoke at 10.01 s and
        // a 64 KB download done 0.1 s after it (the browser demo's 20 s to first byte was this plus a 10 s TURN wait).
        // Rechoke still rebalances the slots on its schedule.
        wire.OnInterested += () => UnchokeIfSlotFree(wire);
        if (wire.PeerInterested) UnchokeIfSlotFree(wire);

        // BEP 52 v2 peer-wire extensions (msg ids 21/22/23). We forward the peer's hashes
        // and hash_reject messages into the per-torrent coordinator so the outstanding
        // RequestAsync task resolves correctly, regardless of which wire in the swarm we
        // originally sent the matching hash_request through. OnHashRequest is the inbound
        // seed path - handled in OnV2HashRequest.
        if (MetaVersion == 2 && V2HashCoord != null)
        {
            var coord = V2HashCoord;
            wire.OnHashes += msg => coord.HandleHashes(msg);
            wire.OnHashReject += msg => coord.HandleReject(msg);
            wire.OnHashRequest += msg => OnV2HashRequest(wire, msg);
        }

        // BEP 11: Wire PEX discovered peers into TCP connection pipeline
        var pex = wire.GetExtension<UtPexExtension>();
        if (pex != null)
        {
            pex.OnPeersReceived += (peers) =>
            {
                foreach (var p in peers)
                {
                    if (!OperatingSystem.IsBrowser())
                        ConnectTcpPeer(p.Address);
                }
            };
        }

        // Handle incoming piece requests (seeding) — serve from store
        wire.OnRequest += (index, offset, length, respond) =>
        {
            if (_store == null || index < 0 || index >= Bitfield.Length || !Bitfield[index])
            {
                respond(new Exception("piece not available"), null);
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // A v1 peer of a hybrid torrent asks for the zeros behind a file too (see V1PieceLengthAt). They are not stored.
                    int content = PieceLengthAt(index);
                    bool intoPadding = offset >= 0 && length > 0 && (long)offset + length > content && (long)offset + length <= V1PieceLengthAt(index);
                    var data = !intoPadding ? await _store.GetAsync(index, offset, length)
                        : offset >= content ? new byte[length]
                        : await _store.GetAsync(index, offset, content - offset);
                    if (intoPadding && data != null) Array.Resize(ref data, length);
                    if (data != null)
                    {
                        // Apply upload rate limiting if configured
                        if (_client?.UploadRateLimiter is { Rate: >= 0 } limiter)
                            await limiter.WaitAsync(data.Length);
                        UploadedTotal += data.Length;
                        respond(null, data);
                    }
                    else
                    {
                        // The bitfield says we have it. Say so once: peers only see a seeder that never sends.
                        if (!_unreadablePieceReported)
                        {
                            _unreadablePieceReported = true;
                            OnWarning?.Invoke($"Piece {index} is marked as stored but could not be read, so it was not sent to a peer");
                        }
                        respond(new Exception("piece data not found in store"), null);
                    }
                }
                catch (Exception ex)
                {
                    respond(ex, null);
                }
            });
        };
    }

    // ========================
    // CHECK DONE
    // ========================

    private void CheckDone()
    {
        if (Done)
        {
            UpdatePartialSeedState();
            return;
        }

        // Counters are maintained as pieces change and rebuilt only when metadata,
        // the bitfield or selections are replaced. Completion is O(1) per piece.
        var completion = CompletionSnapshot();
        bool allDone = _selections.Length > 0
            ? completion.selectedCount > 0 && completion.selectedVerified == completion.selectedCount
            : Bitfield.Length > 0 && completion.verified == Bitfield.Length;

        if (allDone)
        {
            Done = true;
            // Lazy-Hash: once the WHOLE file is present every piece hash has been computed, so finalize the real
            // infohash BEFORE OnDone fires (consumers then see an identified, seedable torrent). Requires ALL
            // pieces (not just a selected subset) so the computed info dict is complete.
            bool wholeTorrent = completion.verified == Bitfield.Length;
            if (LazyHash && wholeTorrent) FinalizeLazyHash();
            // Tell the trackers (before, every WebSocket re-announce repeated the "started" left forever, so a
            // finished download stayed a leecher in the swarm stats). Only for the WHOLE torrent, not a selection.
            if (wholeTorrent) AnnounceCompletedOnce();
            if (Interlocked.Exchange(ref _onDoneRaised, 1) == 0)
                OnDone?.Invoke();
            OnIdle?.Invoke();
            // AFTER the events, never before: the unpack moves the whole torrent (~2.9 s/GB measured), and
            // holding OnDone for that would make completion look like a stall. Reads are correct either
            // way - the store serves from piece files until the unpack finishes.
            StartUnpackIfNeeded();
        }
        UpdatePartialSeedState();
    }

    // ========================
    // EVENTS
    // ========================

    public event Action<int>? OnPieceVerified;  // piece index
    public event Action? OnDone;
    public event Action<Wire, Wire, int>? OnHotswap;  // oldWire, newWire, pieceIndex
    public event Action<string>? OnWarning;
    /// <summary>Raised when the torrent auto-pauses on an unrecoverable download-store failure (storage quota
    /// exceeded, or a span that failed to store repeatedly). The string is a human-readable reason. Distinct from
    /// <see cref="OnWarning"/> (transient/recoverable): an OnError means the torrent is now Paused - free storage
    /// (OPFS) if needed, then call <see cref="Resume"/>. See also <see cref="StorageQuotaExceeded"/>.</summary>
    public event Action<string>? OnError;

    // ========================
    // HELPERS
    // ========================

    /// <summary>Convert bool[] bitfield to byte[] for wire protocol.</summary>
    public static byte[] BoolBitfieldToBytes(bool[] bitfield)
    {
        var bytes = new byte[(int)Math.Ceiling(bitfield.Length / 8.0)];
        for (int i = 0; i < bitfield.Length; i++)
            if (bitfield[i])
                bytes[i / 8] |= (byte)(1 << (7 - (i % 8)));
        return bytes;
    }

    /// <summary>
    /// BEP 52 client path: issue a <c>hash_request</c> for a Merkle-hash range on behalf of
    /// this torrent and wait for the verified response. Picks a peer wire that supports the
    /// BEP 52 extension (plain BitTorrent peer-wire messages 21/22/23 - core protocol, not
    /// BEP 10 extended) to actually send through; the per-torrent
    /// <see cref="V2HashRequestCoordinator"/> correlates the reply, verifies it against the
    /// <paramref name="req"/>'s <c>pieces_root</c>, and resolves the returned task.
    ///
    /// Intended consumer: magnet-only v2 bootstrap (when we have the info dict but not the
    /// piece layers dict), and re-verification on a corrupted piece where the cached piece-
    /// layer hash may itself be suspect.
    /// </summary>
    /// <param name="req">The hash_request to issue. PiecesRoot, BaseLayer, Index, Length,
    /// and ProofLayers must all be consistent with BEP 52's indexing rules.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="wire">Optional specific wire to send through. When null, picks the
    /// first connected wire that is neither destroyed nor a web seed.</param>
    /// <returns>The verified hash list (length + proof_layers entries) as delivered by the
    /// peer, already validated to re-climb to the claimed <c>pieces_root</c>.</returns>
    public Task<byte[][]> RequestV2HashesAsync(
        Bep52WireMessages.HashRequest req,
        CancellationToken ct = default,
        Wire? wire = null)
    {
        if (V2HashCoord == null)
            throw new InvalidOperationException(
                "V2HashRequestCoordinator is only allocated for v2 torrents. " +
                "Check MetaVersion == 2 before calling RequestV2HashesAsync.");

        Wire? target = wire ?? PickV2HashRequestWire();
        if (target == null)
            throw new InvalidOperationException(
                "No peer wire available to serve a BEP 52 hash_request. Connect a peer first.");

        return V2HashCoord.RequestAsync(req, send: target.SendHashRequest, ct: ct);
    }

    private Wire? PickV2HashRequestWire()
    {
        // Web seeds are plain HTTP range servers - they can't speak the BEP 52 peer wire.
        foreach (var w in GetWires())
        {
            if (w.Destroyed) continue;
            if (w.Type == "webSeed") continue;
            return w;
        }
        return null;
    }

    /// <summary>
    /// BEP 52 seed path: a peer asked us for a range of Merkle hashes for a file root we may
    /// know. If we hold piece-layer hashes for that root (from our parsed metadata), build the
    /// matching base-layer + proof payload via <see cref="MerkleProofBuilder"/> and reply with
    /// a <c>hashes</c> message. Otherwise reply with <c>hash_reject</c>.
    ///
    /// Only <c>base_layer == pieceLayerLevel</c> requests are served today: a peer asking for
    /// piece-layer hashes to bootstrap a v2-only magnet or to re-verify after a corrupt piece.
    /// Leaf-level (base_layer=0) requests would require re-hashing piece data from our chunk
    /// store, which is doable but deferred - we reject politely rather than stall.
    /// </summary>
    private void OnV2HashRequest(Wire wire, Bep52WireMessages.HashRequest req)
    {
        // Try the sync piece-layer path first (zero I/O; fast-path for the common case).
        var syncPayload = TryBuildV2HashesPayload(req);
        if (syncPayload != null)
        {
            SendHashesReply(wire, req, syncPayload.Value);
            return;
        }

        // Sync returned null. Either the request is definitely refusable (wrong base_layer,
        // unknown root, malformed params, bitfield shows we don't have the pieces needed)
        // or it's a leaf-level request we might be able to serve by re-hashing from the
        // store. Precheck SYNC conditions that would guarantee the leaf-level async path
        // also fails - reject immediately rather than race-pending a fire-and-forget reject.
        if (!CanPossiblyServeLeafLevel(req))
        {
            _ = wire.SendHashReject(new Bep52WireMessages.HashReject(
                req.PiecesRoot, req.BaseLayer, req.Index, req.Length, req.ProofLayers));
            return;
        }

        // Leaf-level path: need store I/O. Fire-and-forget so we don't block the wire
        // event thread.
        _ = Task.Run(async () =>
        {
            try
            {
                var asyncPayload = await TryBuildV2HashesPayloadAsync(req);
                if (asyncPayload != null)
                {
                    SendHashesReply(wire, req, asyncPayload.Value);
                }
                else
                {
                    _ = wire.SendHashReject(new Bep52WireMessages.HashReject(
                        req.PiecesRoot, req.BaseLayer, req.Index, req.Length, req.ProofLayers));
                }
            }
            catch
            {
                _ = wire.SendHashReject(new Bep52WireMessages.HashReject(
                    req.PiecesRoot, req.BaseLayer, req.Index, req.Length, req.ProofLayers));
            }
        });
    }

    /// <summary>
    /// Sync gate for whether the async leaf-level path might succeed. Returns false when
    /// any precondition visible in sync state is already unmet - so the wire thread sends
    /// hash_reject immediately instead of race-pending it behind a fire-and-forget Task.
    /// </summary>
    private bool CanPossiblyServeLeafLevel(Bep52WireMessages.HashRequest req)
    {
        if (req.BaseLayer != 0) return false;
        if (_store == null) return false;
        if (PieceLength < MerkleHasher.LeafSize || PieceLength % MerkleHasher.LeafSize != 0) return false;
        if (Files == null || FileRoots == null || FileRoots.Length == 0) return false;

        int fileIndex = -1;
        for (int i = 0; i < FileRoots.Length; i++)
        {
            if (FileRoots[i].AsSpan().SequenceEqual(req.PiecesRoot))
            {
                fileIndex = i;
                break;
            }
        }
        if (fileIndex < 0 || fileIndex >= Files.Length) return false;

        var file = Files[fileIndex];
        if (file.Length == 0) return false;

        // We must have every piece of this file (can't re-hash what we don't have).
        int fileStartGlobalPiece = (int)(file.Offset / PieceLength);
        int filePieceCount = (int)((file.Length + PieceLength - 1) / PieceLength);
        for (int pi = 0; pi < filePieceCount; pi++)
        {
            int gp = fileStartGlobalPiece + pi;
            if (gp < 0 || gp >= Bitfield.Length || !Bitfield[gp]) return false;
        }
        return true;
    }

    private static void SendHashesReply(Wire wire, Bep52WireMessages.HashRequest req, (byte[][] baseLayer, byte[][] proof) payload)
    {
        var (baseLayer, proof) = payload;
        var hashList = new byte[baseLayer.Length + proof.Length][];
        Array.Copy(baseLayer, 0, hashList, 0, baseLayer.Length);
        Array.Copy(proof, 0, hashList, baseLayer.Length, proof.Length);
        _ = wire.SendHashes(new Bep52WireMessages.Hashes(
            req.PiecesRoot, req.BaseLayer, req.Index, req.Length, req.ProofLayers, hashList));
    }

    /// <summary>
    /// Internal for tests: attempt to build the hashes-message payload for a hash_request.
    /// Returns <c>null</c> to signal "I can't serve this - send hash_reject."
    /// </summary>
    internal (byte[][] baseLayer, byte[][] proof)? TryBuildV2HashesPayload(Bep52WireMessages.HashRequest req)
    {
        if (PieceLength < MerkleHasher.LeafSize || PieceLength % MerkleHasher.LeafSize != 0) return null;
        int leavesPerPiece = PieceLength / MerkleHasher.LeafSize;
        if (leavesPerPiece < 1 || (leavesPerPiece & (leavesPerPiece - 1)) != 0) return null;
        int pieceLayerLevel = IntLog2(leavesPerPiece);

        // Only the piece-layer level is served today. Other levels require file content.
        if ((int)req.BaseLayer != pieceLayerLevel) return null;

        if (!PieceLayers.TryGetValue(req.PiecesRoot, out var concat)) return null;
        if (concat == null || concat.Length == 0 || concat.Length % MerkleHasher.HashSize != 0) return null;

        int totalPieces = concat.Length / MerkleHasher.HashSize;
        var layer = new byte[totalPieces][];
        for (int i = 0; i < totalPieces; i++)
        {
            layer[i] = new byte[MerkleHasher.HashSize];
            Buffer.BlockCopy(concat, i * MerkleHasher.HashSize, layer[i], 0, MerkleHasher.HashSize);
        }

        return MerkleProofBuilder.Build(
            layer,
            baseLayerLevel: pieceLayerLevel,
            index: req.Index,
            length: (int)Math.Min(req.Length, int.MaxValue),
            proofHashes: (int)Math.Min(Bep52WireMessages.ProofHashCount(req.Length, req.ProofLayers), int.MaxValue),
            expectedRoot: req.PiecesRoot);
    }

    private static int IntLog2(int powerOfTwo)
    {
        int log = 0;
        while ((1 << log) < powerOfTwo) log++;
        return log;
    }

    /// <summary>
    /// Async companion to <see cref="TryBuildV2HashesPayload"/>. Handles base_layer == 0
    /// (leaf-level) requests by re-hashing 16 KiB leaves from the chunk store, building
    /// the file's full leaf layer, and delegating to <see cref="MerkleProofBuilder"/>.
    /// Also handles the piece-layer case (so callers can use this single async method
    /// uniformly if they don't need the sync fast-path).
    ///
    /// Returns <c>null</c> when the request is malformed, the file root is unknown, the
    /// level is neither 0 nor the piece-layer level, or any of the pieces needed for the
    /// requested leaf range haven't been downloaded yet (can't re-hash what we don't have).
    /// </summary>
    internal async Task<(byte[][] baseLayer, byte[][] proof)?> TryBuildV2HashesPayloadAsync(
        Bep52WireMessages.HashRequest req)
    {
        if (PieceLength < MerkleHasher.LeafSize || PieceLength % MerkleHasher.LeafSize != 0) return null;
        int leavesPerPiece = PieceLength / MerkleHasher.LeafSize;
        if (leavesPerPiece < 1 || (leavesPerPiece & (leavesPerPiece - 1)) != 0) return null;
        int pieceLayerLevel = IntLog2(leavesPerPiece);

        if ((int)req.BaseLayer == pieceLayerLevel)
        {
            // Piece-layer path: zero I/O, delegate straight through.
            return TryBuildV2HashesPayload(req);
        }
        if ((int)req.BaseLayer != 0)
        {
            // Levels between 0 and pieceLayerLevel require re-combining leaves internally;
            // valid in principle but not requested in practice. Refuse politely.
            return null;
        }

        // Leaf-level: find the file whose root matches the request, read every piece we
        // need, hash each 16 KiB leaf, and build the full leaf layer.
        if (_store == null) return null;
        if (Files == null || FileRoots == null || FileRoots.Length == 0) return null;

        int fileIndex = -1;
        for (int i = 0; i < FileRoots.Length; i++)
        {
            if (FileRoots[i].AsSpan().SequenceEqual(req.PiecesRoot))
            {
                fileIndex = i;
                break;
            }
        }
        if (fileIndex < 0 || fileIndex >= Files.Length) return null;

        var file = Files[fileIndex];
        if (file.Length == 0) return null; // empty file has no leaves

        int fileLeafCount = (int)((file.Length + MerkleHasher.LeafSize - 1) / MerkleHasher.LeafSize);
        if (fileLeafCount == 0) return null;

        // File's first piece in the (possibly padded) global piece stream.
        int fileStartGlobalPiece = (int)(file.Offset / PieceLength);
        int filePieceCount = (int)((file.Length + PieceLength - 1) / PieceLength);

        // Must have every piece of this file to serve leaf hashes - can't re-hash what
        // we don't have. Shortcut: verify up-front before doing any I/O.
        for (int pi = 0; pi < filePieceCount; pi++)
        {
            int gp = fileStartGlobalPiece + pi;
            if (gp < 0 || gp >= Bitfield.Length || !Bitfield[gp]) return null;
        }

        // Read each piece and hash its 16 KiB leaves. Leaves 0..fileLeafCount-1 are REAL;
        // MerkleProofBuilder handles padding to next-pow-2 at level 0 with PadHashAtLevel(0).
        var leafLayer = new byte[fileLeafCount][];
        byte[]? shortLeaf = null;
        for (int pi = 0; pi < filePieceCount; pi++)
        {
            int gp = fileStartGlobalPiece + pi;
            var pieceData = await _store.GetAsync(gp);
            if (pieceData == null) return null;

            int pieceStartLeaf = pi * leavesPerPiece;
            int pieceEndLeaf = Math.Min(pieceStartLeaf + leavesPerPiece, fileLeafCount);
            for (int lj = pieceStartLeaf; lj < pieceEndLeaf; lj++)
            {
                int offsetInPiece = (lj - pieceStartLeaf) * MerkleHasher.LeafSize;
                int leafBytes = Math.Min(MerkleHasher.LeafSize, pieceData.Length - offsetInPiece);
                if (leafBytes <= 0) break;
                leafLayer[lj] = MerkleHasher.HashLeaf(pieceData.AsSpan(offsetInPiece, leafBytes));
                if (leafBytes < MerkleHasher.LeafSize) shortLeaf = pieceData.AsSpan(offsetInPiece, leafBytes).ToArray();
            }
        }

        (byte[][], byte[][])? Answer() => MerkleProofBuilder.Build(
            leafLayer,
            baseLayerLevel: 0,
            index: req.Index,
            length: (int)Math.Min(req.Length, int.MaxValue),
            proofHashes: (int)Math.Min(Bep52WireMessages.ProofHashCount(req.Length, req.ProofLayers), int.MaxValue),
            expectedRoot: req.PiecesRoot);
        var answer = Answer();
        if (answer != null || shortLeaf == null) return answer;
        leafLayer[^1] = MerkleHasher.HashLeafBefore4228(shortLeaf); // a torrent made here before 4.2.28
        return Answer();
    }

    /// <summary>
    /// Verify an assembled piece buffer against the expected hash at <paramref name="index"/>.
    /// Branch matrix:
    /// <list type="bullet">
    /// <item><c>MetaVersion = 2</c> (BEP 52 v2 / hybrid): the stored hash is the piece layer
    /// hash - the Merkle root over the piece's 16 KiB leaves, NOT a flat SHA-256 of the
    /// whole piece. A hybrid torrent that came from a magnet link has no piece layers; its v1 hashes are used.
    /// Required for correctness when <see cref="PieceLength"/> &gt; 16 KiB: a flat SHA-256
    /// would always mismatch.</item>
    /// <item><c>MetaVersion = 0</c> (v1 / Phase 1): the stored hash is a flat 20-byte SHA-1
    /// (v1) or flat 32-byte SHA-256 (Phase 1 "BEP 52 Phase 1" torrents). Pick the algorithm
    /// from the stored hash length, matching the original Phase 1 behavior.</item>
    /// </list>
    /// Returns false on any out-of-range index, mismatched hash, or malformed piece data.
    /// Internal for test visibility; the production caller is the piece-arrival path in
    /// <c>_onPiece</c>.
    /// </summary>
    /// <summary>
    /// One flat hash over a whole piece: SubtleCrypto in the browser, the pluggable engine everywhere else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⭐ MEASURED under PMT (published), 4 MiB piece: SubtleCrypto <b>2.5 ms</b> against .NET
    /// <b>59.2 ms</b> - <b>24x</b>. The managed-to-JS copy this needs is ~1 ms at ~3-4 GB/s, so the round
    /// trip still wins by ~15x. Avoiding that copy was never the goal; avoiding UNNECESSARY ones was.
    /// </para>
    /// <para>
    /// ⚠️ FLAT SHAPE ONLY. The v2 merkle path hashes 256 x 16 KiB leaves, where SubtleCrypto measured just
    /// 1.34x over .NET (it collapses from 1629 MB/s to 90 MB/s at that granularity while .NET pays no
    /// crossing and barely moves). Routing v2 here would be applying a measurement of a different
    /// computation - it needs a batched primitive instead, not this.
    /// </para>
    /// <para>
    /// ⚠️ Falls back to the engine on ANY failure, and says so once. A hash path that silently produced
    /// wrong bytes would fail pieces that are fine and re-download them forever.
    /// </para>
    /// </remarks>
    private async Task<byte[]> FlatPieceHashAsync(byte[] buf, bool sha256)
    {
        if (OperatingSystem.IsBrowser() && !_subtleHashUnavailable)
        {
            try
            {
                using var subtle = SpawnJSRuntime.Instance!.Get<SpawnDev.SpawnJS.JSObjects.SubtleCrypto>("crypto.subtle");
                using var ua = SpawnDev.SpawnJS.JSObjects.HeapView.CreateCopy(new ReadOnlyMemory<byte>(buf));
                using var ab = await subtle.Digest(sha256 ? "SHA-256" : "SHA-1", ua).ConfigureAwait(false);
                using var h = new SpawnDev.SpawnJS.JSObjects.Uint8Array(ab);
                return h.ReadBytes();
            }
            catch (Exception ex)
            {
                _subtleHashUnavailable = true;
                Console.WriteLine($"[Torrent] SubtleCrypto piece hashing unavailable ({ex.Message}) - falling "
                    + "back to the .NET engine, which measured 24x slower on this shape.");
            }
        }
        var eng = _client?.PieceHashEngine ?? Torrent._defaultEngine;
        return sha256 ? eng.Sha256(buf) : eng.Sha1(buf);
    }

    /// <summary>Set once SubtleCrypto hashing has failed, so the cost is paid at most once.</summary>
    private bool _subtleHashUnavailable;

    private static bool IsV2PieceLength(int length) => length >= MerkleHasher.LeafSize && System.Numerics.BitOperations.IsPow2(length);

    /// <summary>
    /// How many leaves the hash tree over a piece has. A file that fits in one piece has no piece layer: the hash of its piece is the file's
    /// root, over only as many leaves as the file needs. All other pieces have the full number.
    /// </summary>
    private int LeavesInPieceTree(int index, int leaves)
    {
        long start = (long)index * PieceLength;
        return Files?.FirstOrDefault(f => f.Offset == start && f.Length > 0) is { } file && file.Length <= PieceLength
            ? (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)leaves)
            : PieceLength / MerkleHasher.LeafSize;
    }

    internal async Task<bool> VerifyPieceHashAsync(int index, byte[] buf)
    {
        if (index < 0 || index >= _hashes.Length) return false;

        if (LazyHash)
        {
            // Infohash not yet known (added from a web-seed URL): the FIRST downloader TRUSTS the seed and
            // COMPUTES this piece's hash from the bytes, recording it into the (zeroed) slot. Subsequent
            // downloaders who receive the finalized .torrent verify against the real hash via the path below.
            _hashes[index] = MetaVersion == 2
                ? MerkleHasher.ComputePieceLayer(buf, PieceLength)[0]
                : await FlatPieceHashAsync(buf, sha256: _hashes[index].Length == 32).ConfigureAwait(false);
            return true;
        }

        var expected = _hashes[index];

        if (MetaVersion == 2 && expected.Length == MerkleHasher.HashSize)
        {
            // BEP 52 Merkle piece-layer hash.
            if (!IsV2PieceLength(PieceLength) || buf.Length == 0 || buf.Length > PieceLength) return false;
            var leaves = new byte[(buf.Length + MerkleHasher.LeafSize - 1) / MerkleHasher.LeafSize][];
            for (int i = 0; i < leaves.Length; i++)
                leaves[i] = MerkleHasher.HashLeaf(buf.AsSpan(i * MerkleHasher.LeafSize, Math.Min(MerkleHasher.LeafSize, buf.Length - i * MerkleHasher.LeafSize)));
            int leavesInTree = LeavesInPieceTree(index, leaves.Length);
            if (MerkleHasher.ComputePieceRootFromLeafHashes(leaves, leavesInTree).AsSpan().SequenceEqual(expected)) return true;
            // A torrent made here before 4.2.28? Only the end of a file differs.
            int tail = buf.Length % MerkleHasher.LeafSize;
            if (tail == 0 && leaves.Length == leavesInTree) return false;
            if (tail != 0) leaves[^1] = MerkleHasher.HashLeafBefore4228(buf.AsSpan(buf.Length - tail));
            return MerkleHasher.ComputePieceRootFromLeafHashes(leaves, leavesInTree, MerkleHasher.EmptyLeafBefore4228).AsSpan().SequenceEqual(expected);
        }
        // A hybrid torrent that is checked by its v1 hashes: they cover the padding behind a file too.
        if (MetaVersion == 2 && buf.Length < V1PieceLengthAt(index)) Array.Resize(ref buf, V1PieceLengthAt(index));

        // v1 / Phase 1: flat SHA-1 (20B) or SHA-256 (32B) per stored hash length.
        // Routed through WebTorrentClient.PieceHashEngine so a GPU-backed
        // engine can intercept the hot path (default = SystemCryptoPieceHashEngine
        // which calls System.Security.Cryptography directly - byte-identical to
        // the legacy code).
        var actual = await FlatPieceHashAsync(buf, sha256: expected.Length == 32).ConfigureAwait(false);
        return actual.SequenceEqual(expected);
    }
}
