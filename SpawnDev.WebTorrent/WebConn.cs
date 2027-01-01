using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.WebTorrent;

/// <summary>
/// Web seed connection — converts BitTorrent block requests into HTTP range requests.
/// Direct 1:1 port of webtorrent/lib/webconn.js.
/// Acts as a fake Wire that pretends to have all pieces and fulfills requests via HTTP.
/// </summary>
public class WebConn : IAsyncDisposable
{
    // Constants matching JS exactly
    public const int SocketTimeout = 60_000;   // 60s HTTP timeout
    public const int RetryDelay = 10_000;      // the longest rest after failures in a row

    // ========================
    // STATE
    // ========================

    public string Url { get; }
    public string ConnId { get; }  // unique ID (same as URL, for dedup)
    public Wire WireInstance { get; }
    public bool Destroyed { get; private set; }

    private readonly Torrent _torrent;
    private readonly HttpClient _http;

    // ========================
    // CONSTRUCTOR
    // ========================

    public WebConn(string url, Torrent torrent, HttpClient http)
    {
        Url = url;
        ConnId = url;
        _torrent = torrent;
        _http = http;

        // Create a Wire that this web seed will drive
        WireInstance = new Wire("webSeed");
        WireInstance.SetKeepAlive(true);

        // When the torrent sends us a handshake, respond with ours
        WireInstance.OnHandshake += (infoHash, peerId, exts) =>
        {
            // Use URL hash as our fake peer ID (matches JS: hash(url, 'hex'))
            var fakeId = Convert.ToHexString(
                System.Security.Cryptography.SHA1.HashData(
                    System.Text.Encoding.UTF8.GetBytes(url)
                )
            ).ToLowerInvariant();
            var infoHashBytes = Convert.FromHexString(infoHash);
            var fakeIdBytes = Convert.FromHexString(fakeId.PadRight(40, '0')[..40]);
            _ = WireInstance.Handshake(infoHashBytes, fakeIdBytes);

            // Send bitfield with all pieces set (we "have" everything)
            if (torrent.Pieces.Length > 0)
            {
                var bitfieldBytes = new byte[(int)Math.Ceiling(torrent.Pieces.Length / 8.0)];
                for (int i = 0; i < torrent.Pieces.Length; i++)
                    bitfieldBytes[i / 8] |= (byte)(1 << (7 - (i % 8)));
                _ = WireInstance.Bitfield(bitfieldBytes);
            }
        };

        // When the torrent says it's interested, unchoke it
        WireInstance.OnInterested += () => _ = WireInstance.Unchoke();

        // When the torrent requests a block, serve it via HTTP range request
        WireInstance.OnRequest += (pieceIndex, offset, length, respond) =>
        {
            _ = HandleRequestAsync(pieceIndex, offset, length, respond);
        };
    }

    // ========================
    // HTTP RANGE REQUEST (matches JS httpRequest exactly)
    // ========================

    internal async Task HandleRequestAsync(int pieceIndex, int offset, int length, Action<Exception?, byte[]?> respond)
    {
        try
        {
            long pieceOffset = (long)pieceIndex * _torrent.PieceLength;
            long rangeStart = pieceOffset + offset;
            long rangeEnd = rangeStart + length - 1;

            byte[] data;

            if (_torrent.Files == null || _torrent.Files.Length <= 1)
            {
                // Single-file torrent: if URL ends with /, append the file name (BEP 19 directory style)
                var fileUrl = Url;
                if (fileUrl.EndsWith('/'))
                {
                    var name = _torrent.Name ?? _torrent.Files?[0]?.Name ?? _torrent.Files?[0]?.Path ?? "";
                    fileUrl = fileUrl + Uri.EscapeDataString(name);
                }
                data = await FetchSingleFileCoalescedAsync(fileUrl, rangeStart, length);
            }
            else
            {
                // Multi-file torrent: split range across files. Copy each file-overlap chunk straight into ONE
                // pre-sized buffer (no MemoryStream + .ToArray() second copy — that held ~3x the piece on the
                // .NET heap at once for every file-boundary piece of a multi-file model torrent).
                data = new byte[length];
                int pos = 0;
                foreach (var file in _torrent.Files)
                {
                    long fileStart = file.Offset;
                    long fileEnd = fileStart + file.Length - 1;

                    if (fileStart > rangeEnd || fileEnd < rangeStart) continue;

                    var fileUrl = BuildFileUrl(file);
                    long start = Math.Max(rangeStart - fileStart, 0);
                    long end = Math.Min(fileEnd - fileStart, rangeEnd - fileStart);

                    var chunk = await FetchRangeAsync(fileUrl, start, end, file.Length);
                    System.Array.Copy(chunk, 0, data, pos, chunk.Length);
                    pos += chunk.Length;
                }
                if (pos != data.Length) System.Array.Resize(ref data, pos);   // safety: trim if file coverage was partial
            }

            respond(null, data);
        }
        catch (Exception ex)
        {
            if (WebTorrentClient.VerboseLogging)
                Console.WriteLine($"[WebConn] HandleRequest piece={pieceIndex} offset={offset} len={length} FAILED: {ex.GetType().Name}: {ex.Message}");

            respond(ex, null);
        }
    }

    // Read-ahead coalescing (single-file web seeds): collapse the per-piece Range GET storm into a few large span
    // GETs. The fetch chunk (~1 MiB) is DECOUPLED from the piece size, so pieces stay fine-grained for hashing
    // while requests stay few. A request that falls OUTSIDE the current buffer simply moves the window there with a
    // fresh span GET — so piece-priority changes are honoured at the span boundary with NO in-flight cancellation
    // (the ~1 MiB span bounds the worst-case wait). See Plans/lazy-hash-torrents.md.
    internal static int ReadAheadSpan = 1 * 1024 * 1024;
    private readonly SemaphoreSlim _readAheadLock = new(1, 1);
    // The last two spans, newest first: when the next one is fetched, the last pieces of the one before are often still to be read.
    private volatile (long Start, byte[] Data)[] _spans = [];

    private byte[]? FromSpans(long start, int length)
    {
        foreach (var (at, data) in _spans)
            if (start >= at && start + length <= at + data.Length) return data.AsSpan((int)(start - at), length).ToArray();
        return null;
    }

    // The stretch of pieces this web seed is being asked for: where it starts, and its last piece so far.
    private long _runStart = -1;
    private int _runLast = -1;

    private int _failures;
    private long _restsUntil;

    /// <summary>True while this web seed is left alone after a failure.</summary>
    internal bool Resting => Environment.TickCount64 < Volatile.Read(ref _restsUntil);

    /// <summary>
    /// A request failed, or a piece from here was wrong. What was read ahead is dropped, and nothing is asked for a while: 250 ms, twice as
    /// long after each further failure, at most <see cref="RetryDelay"/>. Returns how long, or 0 when it rests already. Until 4.2.35 a
    /// web server that was down or sent wrong bytes was asked again at once, without end.
    /// </summary>
    internal int Failed()
    {
        _spans = [];
        lock (PickGate)
        {
            if (Resting) return 0;
            int rest = Math.Min(250 << Math.Min(_failures++, 6), RetryDelay);
            Volatile.Write(ref _restsUntil, Environment.TickCount64 + rest);
            return rest;
        }
    }

    /// <summary>A piece from here was right.</summary>
    internal void Worked() => _failures = 0;

    /// <summary>One pass at a time picks for this web seed, or two passes take the next piece from each other and both jump.</summary>
    internal readonly object PickGate = new();

    /// <summary>A piece was requested here: it goes on with the stretch, or starts a new one.</summary>
    internal void Requested(int piece)
    {
        if (piece != NextInRun) _runStart = (long)piece * _torrent.PieceLength;
        _runLast = piece;
    }

    /// <summary>
    /// The piece to ask for next, as long as it lies in the span that one GET fetches; otherwise -1, and the picker chooses freely.
    /// Until 4.2.35 it always chose freely: with rarest first that is a random place each time, so nearly every piece cost a whole
    /// span (388 MB sent for a file of 8 MB in pieces of 16 KiB).
    /// </summary>
    internal int NextInRun
        => _runLast >= 0 && (_runLast + 2L) * _torrent.PieceLength - _runStart <= ReadAheadSpan ? _runLast + 1 : -1;

    private async Task<byte[]> FetchSingleFileCoalescedAsync(string fileUrl, long start, int length)
    {
        while (true)
        {
            if (FromSpans(start, length) is { } there) return there;

            await _readAheadLock.WaitAsync();
            try
            {
                // Re-check: a concurrent request may have just filled a covering span.
                if (FromSpans(start, length) is { } meanwhile) return meanwhile;

                // Requests arrive here in any order. One that a read waits for goes first, whoever holds the lock.
                var urgent = _torrent.UrgentRequest(WireInstance, start, Have);
                var (at, count) = urgent ?? (start, length);

                // Miss: fetch a fresh span of up to ~1 MiB, and the pieces in it are served from the buffer with no further GETs.
                // It starts at the first piece of the stretch that is still open, and ends before a piece that is there already
                // or comes from another peer. Never less than the request.
                var (from, to) = _torrent.WebSeedSpan(WireInstance, at, count, ReadAheadSpan, Have);
                var span = await FetchRangeAsync(fileUrl, from, to - 1, _torrent.Length);
                _spans = [(from, span), .. _spans.Take(1)];
                if (urgent == null) return span.AsSpan((int)(start - from), length).ToArray();
            }
            finally { _readAheadLock.Release(); }
        }

        bool Have(long at, int count) => _spans.Any(s => at >= s.Start && at + count <= s.Start + s.Data.Length);
    }

    /// <summary>Count of actual HTTP Range GETs issued by all web seeds — used by tests to prove read-ahead
    /// coalescing collapses the per-piece request storm. Not thread-isolated; reset + read in a scoped test.</summary>
    internal static int FetchRangeCount;

    /// <summary>A server without ranges sends the whole file for each one. Up to this size the part is taken out of it; a bigger file is refused.</summary>
    internal const long MaxWholeFile = 16 * 1024 * 1024;

    /// <summary>
    /// Where the browser landed when a URL redirected it. WORKAROUND: Safari (17 to 27, also on iPhones) drops the Range header at every redirect,
    /// also to the same host, so the server sends the whole file. The range is asked for again where the redirect led, and later ones go there
    /// directly. Other browsers save the redirect of each request, which Hugging Face counts against its limit.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _landed = new();

    /// <summary>How long a range may take: the usual limit, and time for its bytes at 16 KB/s.</summary>
    private static TimeSpan TimeFor(long length) => TimeSpan.FromMilliseconds(SocketTimeout + length / 16);

    private static HttpRequestException NoRanges(string url, long fileLength) =>
        new($"{url} sends the whole file of {fileLength} bytes when it is asked for a part of it, so it cannot be a web seed");

    internal async Task<byte[]> FetchRangeAsync(string url, long start, long end, long fileLength)
    {
        if (OperatingSystem.IsBrowser() && _landed.ContainsKey(url)) return await InBrowserAsync();
        System.Threading.Interlocked.Increment(ref FetchRangeCount);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };

        long length = end - start + 1;
        using var cts = new CancellationTokenSource(TimeFor(length));
        if (WebTorrentClient.VerboseLogging)
            Console.WriteLine($"[WebConn] GET {url} Range=bytes {start}-{end}");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (WebTorrentClient.VerboseLogging)
            Console.WriteLine($"[WebConn] {url} -> {(int)response.StatusCode} {response.StatusCode}");
        response.EnsureSuccessStatusCode();
        bool whole = response.StatusCode != System.Net.HttpStatusCode.PartialContent && length < fileLength;
        if (whole && OperatingSystem.IsBrowser())
        {
            response.Dispose();     // or the browser goes on loading the whole file
            return await InBrowserAsync();
        }
        if (whole && fileLength > MaxWholeFile) throw NoRanges(url, fileLength);
        var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
        if (WebTorrentClient.VerboseLogging)
            Console.WriteLine($"[WebConn] {url} read {bytes.Length} bytes");
        if (whole && bytes.Length == fileLength) bytes = bytes.AsSpan((int)start, (int)length).ToArray();
        if (bytes.Length != length) throw new HttpRequestException($"{url} sent {bytes.Length} bytes for {start}-{end}");
        return bytes;

        async Task<byte[]> InBrowserAsync()
        {
            using var part = await FetchInBrowserAsync(url, start, end, fileLength);
            return part.ReadBytes();
        }
    }

    /// <summary>The bytes of a range as a <see cref="Uint8Array"/>, which the caller disposes. Browser only.</summary>
    private async Task<Uint8Array> FetchInBrowserAsync(string url, long start, long end, long fileLength)
    {
        long length = end - start + 1;
        for (int attempt = 0; ; attempt++)
        {
            bool again = attempt < 3;       // the web seed, where it redirects to, and once more each when that address is no longer good
            System.Threading.Interlocked.Increment(ref FetchRangeCount);
            var from = _landed.GetValueOrDefault(url, url);
            using var abort = new AbortController();
            using var signal = abort.Signal;
            using var limit = new CancellationTokenSource(TimeFor(length));
            using var stop = limit.Token.Register(() => abort.Abort());
            if (WebTorrentClient.VerboseLogging)
                Console.WriteLine($"[WebConn] FETCH {from} Range=bytes {start}-{end}");
            Response response;
            try
            {
                response = await SpawnJSRuntime.Instance.Fetch(from, new FetchOptions
                {
                    Headers = new Dictionary<string, string> { ["Range"] = $"bytes={start}-{end}" }, Cache = "no-store", Signal = signal,
                });
            }
            catch when (from != url && again) { _landed.TryRemove(url, out _); continue; }
            using (response)
            {
                int status = response.Status;
                if (status != 200 && status != 206)
                {
                    // The address behind a redirect may be good for a while only: ask the web seed itself again.
                    if (from != url && again) { _landed.TryRemove(url, out _); continue; }
                    throw new HttpRequestException($"[WebConn] {from} -> HTTP {status}");
                }
                bool redirected = from == url && response.Redirected && !string.IsNullOrEmpty(response.Url);
                if (redirected) _landed[url] = response.Url;
                bool whole = status == 200 && length < fileLength;
                if (whole && (redirected || fileLength > MaxWholeFile))
                {
                    abort.Abort();      // or the browser goes on loading the whole file
                    if (redirected && again) continue;
                    throw NoRanges(from, fileLength);
                }
                using var content = await response.ArrayBuffer();
                var bytes = new Uint8Array(content);
                if (whole && bytes.Length == fileLength)
                {
                    using var all = bytes;
                    bytes = all.Slice(start, end + 1);
                }
                if (bytes.Length == length) return bytes;
                var got = bytes.Length;
                bytes.Dispose();
                throw new HttpRequestException($"[WebConn] {from} sent {got} bytes for {start}-{end}");
            }
        }
    }

    /// <summary>
    /// ZERO-COPY browser fetch of a piece's byte range as a JS <see cref="Uint8Array"/> that NEVER enters
    /// the .NET heap. Uses the browser fetch API directly (<see cref="SpawnJSRuntime"/>), not the .NET
    /// HttpClient — which would marshal every byte into the WASM heap (the streaming/model-download
    /// bottleneck). The returned Uint8Array is hashed (SubtleCrypto) and stored to OPFS entirely JS-side.
    /// Works for single-file torrents AND for pieces INTERIOR to one file of a multi-file torrent (the caller,
    /// <c>RequestBlock</c>, sends boundary pieces down the .NET block path instead). The caller owns +
    /// disposes the returned Uint8Array. Browser-only (SpawnJSRuntime.Instance).
    /// </summary>
    internal async Task<Uint8Array> FetchPieceUint8ArrayAsync(long start, long end)
    {
        string fileUrl;
        long fetchStart = start, fetchEnd = end, fileLength = _torrent.Length;
        var files = _torrent.Files;
        if (files != null && files.Length > 1)
        {
            // Multi-file: the caller guarantees [start,end] is interior to ONE file. Locate it, translate to a
            // file-relative range, and build its BEP 19 URL (baseUrl/torrentName/filePath) - same mapping as
            // the .NET block path in HandleRequestAsync.
            TorrentFileInfo? file = null;
            foreach (var f in files)
                if (f.Offset <= start && start <= f.Offset + f.Length - 1) { file = f; break; }
            if (file == null) throw new InvalidOperationException($"[WebConn zero-copy] no file contains offset {start}");
            fileUrl = BuildFileUrl(file);
            fetchStart = start - file.Offset;
            fetchEnd = end - file.Offset;
            fileLength = file.Length;
        }
        else
        {
            fileUrl = Url;
            if (fileUrl.EndsWith('/'))
            {
                var name = _torrent.Name ?? _torrent.Files?[0]?.Name ?? _torrent.Files?[0]?.Path ?? "";
                fileUrl = fileUrl + Uri.EscapeDataString(name);
            }
        }
        return await FetchInBrowserAsync(fileUrl, fetchStart, fetchEnd, fileLength);
    }

    /// <summary>Build the BEP 19 web-seed URL (baseUrl/torrentName/filePath) for one file of a multi-file
    /// torrent.</summary>
    private string BuildFileUrl(TorrentFileInfo file)
    {
        var filePath = (file.Path ?? file.Name ?? "").Replace('\\', '/');
        // v1 paths begin with the torrent's name, v2 paths never do: there, a first folder of the same name is a folder.
        if (_torrent.Name != null && (_torrent.MetaVersion == 2 || !filePath.StartsWith(_torrent.Name + "/", StringComparison.OrdinalIgnoreCase)))
            filePath = _torrent.Name + "/" + filePath;
        var encodedPath = string.Join("/", filePath.Split('/').Select(Uri.EscapeDataString));
        return Url.TrimEnd('/') + "/" + encodedPath;
    }

    // ========================
    // DISPOSE
    // ========================

    public async ValueTask DisposeAsync()
    {
        if (Destroyed) return;
        Destroyed = true;
        WireInstance.Destroy();
    }
}
