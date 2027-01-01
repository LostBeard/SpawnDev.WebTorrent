using SpawnDev.WebTorrent.Storage;
using System.Security.Cryptography;
using System.Text;

namespace SpawnDev.WebTorrent;

/// <summary>
/// Represents a single torrent being downloaded/seeded.
/// Direct 1:1 port of webtorrent/lib/torrent.js lifecycle.
/// Download engine is in Torrent.Download.cs (partial class).
/// </summary>
public partial class Torrent : IAsyncDisposable
{
    // Fallback hash engine for the rare path where _client is null (parser
    // unit tests, in-memory torrent reconstruction without a client). Real
    // production paths run with _client set.
    private static readonly IPieceHashEngine _defaultEngine = new SystemCryptoPieceHashEngine();

    // ========================
    // STATE (match JS torrent properties)
    // ========================

    public string? InfoHash { get; set; }

    /// <summary>
    /// BEP 52 v2 info hash: lowercase hex of SHA-256 of the info dict bytes. Populated by
    /// parsing a v2 or hybrid magnet URI (<c>xt=urn:btmh:</c>) or by <see cref="InitFromMetadata"/>
    /// when the underlying torrent is v2. Empty string for v1-only torrents.
    /// </summary>
    public string V2InfoHash { get; set; } = "";

    /// <summary>
    /// The 20-byte info-hash value used on the BitTorrent wire (handshake bytes 28..47) and
    /// in tracker announce <c>info_hash</c> parameters. For v1-only and hybrid torrents this
    /// is the v1 SHA-1 infohash. For pure-v2 torrents (InfoHash empty, V2InfoHash set) this
    /// is the FIRST 20 bytes of the v2 SHA-256 infohash — the cross-client convention used
    /// by libtorrent / qBittorrent / rqbit for wire-compat with the 20-byte-wide BitTorrent
    /// handshake. Returns an empty string if neither hash is set.
    /// </summary>
    public string WireInfoHashHex
    {
        get
        {
            if (!string.IsNullOrEmpty(InfoHash)) return InfoHash;
            if (!string.IsNullOrEmpty(V2InfoHash) && V2InfoHash.Length >= 40)
                return V2InfoHash[..40].ToLowerInvariant();
            return "";
        }
    }

    /// <summary>
    /// Human-friendly display label for this torrent. Returns <see cref="Name"/> if set,
    /// otherwise falls back to <see cref="WireInfoHashHex"/>. Never returns null or
    /// empty so UI code can consume it directly without <c>??</c> chains that miss
    /// pure-v2 torrents (which have an empty <see cref="InfoHash"/> before metadata
    /// arrives).
    /// </summary>
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrEmpty(Name)) return Name!;
            var w = WireInfoHashHex;
            return !string.IsNullOrEmpty(w) ? w : "unknown";
        }
    }

    /// <summary>
    /// Compact (&lt;= 12-char) label for narrow UI cells. Returns <see cref="Name"/>
    /// unmodified if set (name text is left alone even when long), otherwise the first
    /// 12 chars of the wire hash, otherwise <c>"unknown"</c>. Use when table columns
    /// are width-limited; for full labels use <see cref="DisplayName"/>.
    /// </summary>
    public string DisplayNameShort
    {
        get
        {
            if (!string.IsNullOrEmpty(Name)) return Name!;
            var w = WireInfoHashHex;
            if (string.IsNullOrEmpty(w)) return "unknown";
            return w.Length >= 12 ? w[..12] : w;
        }
    }

    /// <summary>
    /// BEP 52 torrent meta version (mirror of <see cref="TorrentMetadata.MetaVersion"/>).
    /// <c>0</c> = v1-only / Phase 1 (piece hashes are flat SHA-1 or flat SHA-256);
    /// <c>2</c> = BEP 52 v2 (piece hashes are Merkle roots over 16 KiB leaves, requiring
    /// Merkle-tree verification not a single flat hash). Drives piece verification in
    /// <see cref="Torrent.Download"/>.
    /// </summary>
    public int MetaVersion { get; set; }

    /// <summary>
    /// BEP 52 per-file Merkle piece-layer roots: one 32-byte root per file in the same order
    /// as <see cref="Files"/>. Empty for v1-only torrents. Required for serving BEP 52 peer-
    /// wire <c>hash_request</c> queries and for issuing our own hash_requests on v2-only
    /// magnet bootstrap paths.
    /// </summary>
    public byte[][] FileRoots { get; set; } = Array.Empty<byte[]>();

    /// <summary>
    /// BEP 52 piece-layer hashes indexed by per-file root. Each value is the concatenated
    /// piece-layer hashes for that file (one 32-byte hash per piece). Files whose length is
    /// less than or equal to <see cref="PieceLength"/> do not appear - their root IS their
    /// single piece-layer hash. Empty for v1-only torrents. Populated from
    /// <see cref="TorrentMetadata.PieceLayers"/> by <see cref="SetMetadata"/>.
    /// </summary>
    public Dictionary<byte[], byte[]> PieceLayers { get; set; }
        = new Dictionary<byte[], byte[]>(ByteArrayEqualityComparer.Instance);

    /// <summary>
    /// BEP 52 peer-wire hash-request/hashes/hash-reject correlation + verification state
    /// machine. Allocated on demand when a v2 or hybrid torrent parses metadata, shared
    /// across all peer Wires so the torrent can correlate a response on wire A to a request
    /// issued through wire B if the first peer times out. <c>null</c> for v1-only torrents.
    /// </summary>
    public V2HashRequestCoordinator? V2HashCoord { get; private set; }

    /// <summary>
    /// The bytes of content in each piece. In a v1 torrent all pieces but the last are <see cref="PieceLength"/> long. In a v2 or hybrid
    /// torrent every file begins on a piece boundary, so the last piece of EVERY file can be shorter. Read it with <see cref="PieceLengthAt"/>.
    /// </summary>
    private int[] _pieceLengths = Array.Empty<int>();

    /// <summary>
    /// The bytes of content in a piece. Use this and nothing else for the length of a piece: "the last one is shorter" is true for v1 only.
    /// </summary>
    internal int PieceLengthAt(int index) => index >= 0 && index < _pieceLengths.Length ? _pieceLengths[index]
        : index == PieceCount - 1 ? LastPieceLength : PieceLength;

    /// <summary>
    /// The length of a piece for v1 peers. In a hybrid torrent of several files the zeros between two files belong to the last piece of
    /// the first (BEP 47): v1 peers ask for them, and the v1 hashes cover them. They are not stored.
    /// </summary>
    internal int V1PieceLengthAt(int index)
    {
        int content = PieceLengthAt(index);
        return _v1Length <= 0 ? content : (int)Math.Max(content, Math.Min(PieceLength, _v1Length - (long)index * PieceLength));
    }
    private long _v1Length;

    /// <summary>See <see cref="_pieceLengths"/>.</summary>
    private static int[] ComputePieceLengths(TorrentMetadata metadata)
    {
        int n = metadata.PieceCount;
        var result = new int[n];
        int pieceLen = metadata.PieceLength;

        if (metadata.MetaVersion == 2 && metadata.Files is { Length: > 1 })
        {
            Array.Fill(result, pieceLen);
            foreach (var file in metadata.Files)
            {
                if (file.Length <= 0) continue;
                long last = (file.Offset + file.Length - 1) / pieceLen;
                if (last < n) result[last] = (int)(file.Offset + file.Length - last * pieceLen);
            }
            return result;
        }

        // Every piece is PieceLength except the last.
        int lastLen = (int)(metadata.TotalLength % pieceLen);
        if (lastLen == 0) lastLen = pieceLen;
        for (int i = 0; i < n - 1; i++) result[i] = pieceLen;
        if (n > 0) result[n - 1] = lastLen;
        return result;
    }

    public string? PeerIdHex { get; set; }
    public string? Name { get; set; }
    public int PieceLength { get; set; }
    public int LastPieceLength { get; set; }
    public long Length { get; set; }
    public bool Paused { get; set; }

    /// <summary>This torrent has verified pieces, but no currently selected or
    /// on-demand pieces remain to download. It stays connected and continues uploading.</summary>
    public bool IsPartialSeed
    {
        get
        {
            var completion = CompletionSnapshot();
            return HasMetadata && !Paused && !Destroyed && Bitfield.Length > 0
                && completion.verified > 0 && completion.verified < Bitfield.Length
                && (_selections.Length == 0 ? _deselect : completion.selectedVerified == completion.selectedCount)
                && completion.criticalMissing == 0;
        }
    }

    /// <summary>Current tracker counters. Left is based on torrent-wide verified bytes,
    /// not the currently selected files.</summary>
    private long VerifiedBytes
    {
        get
        {
            lock (_completionLock)
            {
                long total = 0;
                for (int i = 0; i < Bitfield.Length; i++)
                {
                    if (!Bitfield[i]) continue;
                    total += PieceLengthAt(i);
                }
                return Math.Min(total, Length);
            }
        }
    }

    private bool StablePartialSeed
    {
        get
        {
            bool value;
            lock (_partialSeedLock) value = _lastPartialSeed;
            return value;
        }
    }

    /// <summary>
    /// Builds the current tracker announce counters and event. The remaining byte count
    /// is torrent-wide and remains unknown (<c>-1</c>) until metadata is available.
    /// </summary>
    public AnnounceOptions CurrentAnnounceOptions()
    {
        // Capture the stable state once so the announce event and counters use the
        // same observation rather than racing across a concurrent state update.
        var stable = StablePartialSeed;
        var options = new AnnounceOptions
        {
            Event = stable ? "paused" : null,
            Uploaded = UploadedTotal,
            Downloaded = Downloaded,
            Left = HasMetadata && Length > 0 ? Math.Max(0, Length - VerifiedBytes) : -1,
            Port = _client?.AdvertisedTcpPort ?? 0
        };
        return options;
    }

    private readonly object _partialSeedLock = new();
    private bool _lastPartialSeed;
    private bool? _pendingPartialSeed;
    private Timer? _partialSeedTimer;

    private void UpdatePartialSeedState()
    {
        bool current = IsPartialSeed;
        lock (_partialSeedLock)
        {
            if (current == _lastPartialSeed)
            {
                _pendingPartialSeed = null;
                _partialSeedTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            if (_pendingPartialSeed == current) return;
            _pendingPartialSeed = current;

            if (_partialSeedTimer == null)
                _partialSeedTimer = new Timer(_ =>
                {
                    FlushPartialSeedState();
                }, null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
            else
                _partialSeedTimer.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        }
    }

    private void FlushPartialSeedState()
    {
        bool current = IsPartialSeed;
        bool? nextState = null;
        lock (_partialSeedLock)
        {
            if (Destroyed)
            {
                return;
            }
            var previous = _lastPartialSeed;
            _pendingPartialSeed = null;
            if (current != previous)
            {
                _lastPartialSeed = current;
                nextState = current;
            }
            _partialSeedTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        if (nextState.HasValue) ApplyPartialSeedState(nextState.Value);
    }

    private void ApplyPartialSeedState(bool partialSeed)
    {
        var options = CurrentAnnounceOptions();
        foreach (var wire in GetWires())
            if (wire.Type != "webSeed") _ = wire.SetUploadOnlyAsync(partialSeed);
        if (_discovery != null && !Destroyed)
            _ = _discovery.AnnounceAsync(options);
    }

    public bool Destroyed { get; private set; }
    public string? MagnetUri { get; set; }

    // Metadata
    public bool HasMetadata => _hashes.Length > 0;
    public string[] AnnounceUrls { get; set; } = Array.Empty<string>();
    public string[] UrlList { get; set; } = Array.Empty<string>();
    /// <summary>BEP 17 Hoffman-style HTTP seed URLs.</summary>
    public string[] HttpSeeds { get; set; } = Array.Empty<string>();
    public bool IsPrivate { get; set; }

    /// <summary>BEP 53: Selected file indices from magnet so= parameter. Null if not specified.</summary>
    public int[]? SelectedFileIndices { get; set; }

    // Pieces
    public Piece[] Pieces { get; set; } = Array.Empty<Piece>();
    /// <summary>The wires (peer connections) of this torrent.</summary>
    /// <remarks>
    /// ⚠️ On desktop the network raises connects and closes on thread-pool threads, so this list changes under you. Read it
    /// with <see cref="GetWires"/> (a snapshot), or under <c>lock (Wires)</c>. Unsynchronized, two wires closing at once threw
    /// out of <c>List.Remove</c> on a thread-pool thread and ended the process (2026-12-14).
    /// </remarks>
    public List<Wire> Wires { get; } = new();

    /// <summary>
    /// How many connections of this torrent were dropped because the remote's first bytes were not a BitTorrent handshake
    /// (<see cref="Wire.OnInvalidHandshake"/>). Should stay 0 between SpawnDev peers: anything else means a connection lost its
    /// first message.
    /// </summary>
    public int InvalidHandshakes => System.Threading.Volatile.Read(ref _invalidHandshakes);
    private int _invalidHandshakes;
    private void CountInvalidHandshakes(Wire wire) => wire.OnInvalidHandshake += _ => System.Threading.Interlocked.Increment(ref _invalidHandshakes);

    /// <summary>A snapshot of <see cref="Wires"/>, safe to enumerate while peers connect and disconnect.</summary>
    public Wire[] GetWires() { lock (Wires) return Wires.ToArray(); }

    /// <summary>Diagnostic: last-piece completion outcome (OK / verify-FAIL / THREW / flush=null). For streaming triage.</summary>
    public string? LastCompletionNote;

    /// <summary>Diagnostic: WebRTC peers the factory was asked to create (signaling attempts) vs peers that
    /// actually reached AddPeer (connected). The gap reveals discovery-found-none vs attempted-but-never-connected.</summary>
    public int PeersAttempted;
    public int PeersConnected;
    public TorrentFileInfo[]? Files { get; set; }

    // Peers
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Peer> _peers = new();
    public int NumPeers => PeerCount;

    // Stats
    public long Received { get; set; }
    public long UploadedTotal { get; set; }
    public double Progress => Length > 0 ? (double)Downloaded / Length : 0;
    public long Downloaded
    {
        get
        {
            if (Bitfield.Length == 0) return 0;
            long dl = 0;
            for (int i = 0; i < Pieces.Length; i++)
            {
                if (i < Bitfield.Length && Bitfield[i])
                    dl += PieceLengthAt(i);
                else if (Pieces[i] != null && Pieces[i].Length > 0)
                    dl += Pieces[i].Length - Pieces[i].Missing;
            }
            return dl;
        }
    }

    /// <summary>Alias for UploadedTotal (matches original TorrentSwarm API).</summary>
    public long Uploaded => UploadedTotal;

    /// <summary>InfoHash as hex string (already stored as hex in _Alt).</summary>
    public string InfoHashHex => InfoHash ?? "";

    /// <summary>Number of connected peers: distinct remote peers, however many wires each holds (<see cref="Wires"/> has them all).</summary>
    public int PeerCount
    {
        get
        {
            // Distinct peers, not connections: two peers that offer to each other at the same moment can hold parallel wires.
            // A wire with no handshake yet has no peer id and counts as one.
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int unidentified = 0;
            foreach (var w in GetWires())
                if (string.IsNullOrEmpty(w.PeerId)) unidentified++;
                else ids.Add(w.PeerId);
            return ids.Count + unidentified;
        }
    }

    /// <summary>True when a live, handshaken wire to the peer with this id (hex) exists.</summary>
    public bool IsConnectedToPeer(string peerId)
        => GetWires().Any(w => !w.Destroyed && string.Equals(w.PeerId, peerId, StringComparison.OrdinalIgnoreCase)
            && w.SimplePeer?.IsTransportDead != true);

    /// <summary>Number of connected web seeds.</summary>
    public int WebSeedCount => _webConns.Count;

    /// <summary>Per-tracker swarm stats (seeders/leechers) from announce responses.</summary>
    public Dictionary<string, TrackerUpdate> TrackerStats { get; } = new();

    /// <summary>
    /// Whether the WebSocket tracker at <paramref name="announceUrl"/> can be reached right now. Without it a tracker that cannot be
    /// reached at all (a proxy that strips WebSocket upgrades, a firewall, a dead host) looks the same as one that has not
    /// answered yet: no entry in <see cref="TrackerStats"/>. <see cref="TrackerConnectionState.Unknown"/> for HTTP and UDP trackers
    /// (they hold no connection) and before discovery starts.
    /// </summary>
    public TrackerConnectionState GetTrackerConnectionState(string announceUrl)
    {
        var tracker = _discovery?.WebSocketTrackers.ToArray().FirstOrDefault(t =>
            string.Equals(t.AnnounceUrl.TrimEnd('/'), announceUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        if (tracker == null) return TrackerConnectionState.Unknown;
        if (tracker.Connected) return TrackerConnectionState.Connected;
        return tracker.Reconnecting || tracker.Retries > 0 ? TrackerConnectionState.Unreachable : TrackerConnectionState.Connecting;
    }

    /// <summary>Upload/download ratio.</summary>
    public double Ratio => Downloaded > 0 ? (double)UploadedTotal / Downloaded : 0;

    /// <summary>Number of completed (verified) pieces.</summary>
    public int CompletedPieces => Bitfield.Count(b => b);

    /// <summary>Total number of pieces.</summary>
    public int PieceCount => Bitfield.Length;

    /// <summary>Announce URLs from metadata (alias for AnnounceUrls).</summary>
    public string[] Announce => AnnounceUrls;

    /// <summary>
    /// Computed magnet URI with trackers and web seeds. Emits xt=urn:btih: for v1,
    /// xt=urn:btmh:1220&lt;digest&gt; for v2, and both for hybrid torrents. Returns
    /// empty string when no infohash of either kind is available.
    /// </summary>
    public string ComputedMagnetUri
    {
        get
        {
            bool hasV1 = !string.IsNullOrEmpty(InfoHash);
            bool hasV2 = !string.IsNullOrEmpty(V2InfoHash);
            if (!hasV1 && !hasV2) return "";

            var sb = new StringBuilder("magnet:");
            bool first = true;
            void AppendParam(string key, string value)
            {
                sb.Append(first ? '?' : '&');
                first = false;
                sb.Append(key);
                sb.Append('=');
                sb.Append(value);
            }

            if (hasV1) AppendParam("xt", $"urn:btih:{InfoHash}");
            if (hasV2) AppendParam("xt", $"urn:btmh:1220{V2InfoHash}");
            if (!string.IsNullOrEmpty(Name))
                AppendParam("dn", Uri.EscapeDataString(Name));
            foreach (var tr in AnnounceUrls)
                AppendParam("tr", Uri.EscapeDataString(tr));
            foreach (var ws in UrlList)
                AppendParam("ws", Uri.EscapeDataString(ws));
            return sb.ToString();
        }
    }

    // Speed tracking
    private long _lastDownloaded;
    private long _lastUploaded;
    private DateTime _lastSpeedSample = DateTime.UtcNow;

    /// <summary>Current download speed in bytes/sec (updated by speed sampling).</summary>
    public double DownloadSpeed { get; private set; }

    /// <summary>Current upload speed in bytes/sec (updated by speed sampling).</summary>
    public double UploadSpeed { get; private set; }

    /// <summary>Download speed history (for sparkline graphs). Each entry = bytes/sec at sample time.</summary>
    public List<double> DownloadSpeedHistory { get; } = new();

    /// <summary>Upload speed history (for sparkline graphs).</summary>
    public List<double> UploadSpeedHistory { get; } = new();

    /// <summary>Estimated time remaining in milliseconds. -1 if unknown.</summary>
    public double TimeRemaining => Done ? 0 : DownloadSpeed > 0 ? (Length - Downloaded) / DownloadSpeed * 1000 : -1;

    private const int MaxSpeedHistoryLength = 60;
    private Timer? _speedTimer;
    private Timer? _noPeersTimer;

    /// <summary>Sample current speed. Called periodically by speed timer.</summary>
    internal void SampleSpeed()
    {
        var now = DateTime.UtcNow;
        var elapsed = (now - _lastSpeedSample).TotalSeconds;
        if (elapsed < 0.1) return;

        var dl = Downloaded;
        var ul = UploadedTotal;

        DownloadSpeed = (dl - _lastDownloaded) / elapsed;
        UploadSpeed = (ul - _lastUploaded) / elapsed;

        _lastDownloaded = dl;
        _lastUploaded = ul;
        _lastSpeedSample = now;

        DownloadSpeedHistory.Add(DownloadSpeed);
        UploadSpeedHistory.Add(UploadSpeed);
        if (DownloadSpeedHistory.Count > MaxSpeedHistoryLength) DownloadSpeedHistory.RemoveAt(0);
        if (UploadSpeedHistory.Count > MaxSpeedHistoryLength) UploadSpeedHistory.RemoveAt(0);
    }

    /// <summary>Start speed sampling timer (1 second interval).</summary>
    internal void StartSpeedTimer()
    {
        _lastDownloaded = Downloaded;
        _lastUploaded = UploadedTotal;
        _lastSpeedSample = DateTime.UtcNow;
        _speedTimer?.Dispose();
        _speedTimer = new Timer(_ => SampleSpeed(), null, 1000, 1000);
    }

    /// <summary>Seconds between "no peers" event checks. Default 30.</summary>
    private int _noPeersIntervalTime = 30;

    /// <summary>Start noPeers timer. Fires OnNoPeers for each enabled source with zero peers.</summary>
    private void StartNoPeersTimer()
    {
        var intervalMs = _noPeersIntervalTime * 1000;
        _noPeersTimer?.Dispose();
        _noPeersTimer = new Timer(_ => CheckNoPeers(), null, intervalMs, intervalMs);
    }

    private void CheckNoPeers()
    {
        if (Destroyed || Done) return;
        if (_peers.Count == 0)
        {
            // Fire for each enabled source — matches JS behavior
            if (AnnounceUrls.Length > 0) OnNoPeers?.Invoke("tracker");
            if (_discovery != null) OnNoPeers?.Invoke("dht");
        }
    }

    // Discovery
    private Discovery? _discovery;

    /// <summary>One announce round with fresh offers to every tracker, what the periodic timer does. For tests.</summary>
    internal Task AnnounceNowAsync() => _discovery?.AnnounceAsync(CurrentAnnounceOptions()) ?? Task.CompletedTask;

    // Store
    internal IChunkStore? _store;

    // Web seeds
    private readonly List<WebConn> _webConns = new();

    // Client reference
    private WebTorrentClient? _client;
    private HttpClient? _http;
    private bool _deselect;

    // Events
    public event Action<Wire, string>? OnWire;
    public event Action? OnMetadata;
    public event Action? OnReady;
    public event Action? OnInfoHash;
    public event Action<int>? OnDownload;  // bytes downloaded in this chunk
    public event Action<int>? OnUpload;    // bytes uploaded in this chunk
    public event Action? OnIdle;           // no active selections, now seeding
    public event Action<string>? OnNoPeers; // no peers found via tracker/dht/lsd/ut_pex

    // ========================
    // INITIALIZATION
    // ========================

    /// <summary>Initialize torrent from a magnet URI.</summary>
    public async Task InitFromMagnetAsync(string magnetUri, WebTorrentClient client, AddTorrentOptions opts)
    {
        _client = client;
        _http = client._http;
        PeerIdHex = client.PeerId;
        MagnetUri = magnetUri;
        Strategy = opts.Strategy;

        if (opts.Paused) Paused = true;
        if (opts.Deselect) _deselect = true;
        if (opts.MaxWebConns > 0) MaxWebConns = opts.MaxWebConns;
        if (opts.NoPeersIntervalTime > 0) _noPeersIntervalTime = opts.NoPeersIntervalTime;

        ParseMagnet(magnetUri);
        if (string.IsNullOrEmpty(InfoHash) && string.IsNullOrEmpty(V2InfoHash))
            throw new Exception("Malformed magnet: no info hash");
        // Pure-v2 magnet URIs (urn:btmh: only) are supported as of 3.1.3-rc.13:
        // the tracker announce + BT wire handshake use the first 20 bytes of the v2
        // SHA-256 hash (cross-client convention, see WireInfoHashHex). Metadata
        // retrieval for v2-only magnets still relies on peers running an extension
        // that can serve the v2 info dict — BEP 9 ut_metadata is v1-only; v2
        // metadata discovery is peer-to-peer via BEP 52 hash_request messages once
        // at least one peer already has the torrent file. If no such peer is
        // reachable the swarm will stall on metadata exchange, but the tracker
        // connection + WebRTC signaling layer now works for pure-v2 swarms.

        // Merge client's default trackers for maximum peer discovery
        if (_client?.DefaultTrackers?.Length > 0)
            AnnounceUrls = AnnounceUrls.Union(_client.DefaultTrackers).ToArray();

        OnInfoHash?.Invoke();

        // Peer-free metadata bootstrap: if the magnet carried an HTTP(S) exact-source (xs=)
        // URL to the full .torrent, fetch it directly instead of waiting for a peer to serve
        // ut_metadata. This is what makes a web-seed-only swarm work for the FIRST client —
        // e.g. the HuggingFace proxy / a CDN cache server hands out magnets with xs=/torrent/...
        // and there is no peer in the swarm yet. Runs concurrently with discovery; whichever
        // resolves metadata first wins (SetMetadata is idempotent via the HasMetadata guard).
        if (!HasMetadata && !string.IsNullOrEmpty(ExactSourceUrl))
            _ = FetchMetadataFromExactSourceAsync(ExactSourceUrl!);

        StartRechoke();
        StartDiscovery();
    }

    /// <summary>
    /// Fetch the full .torrent from the magnet's HTTP(S) exact-source (xs=) URL and resolve
    /// metadata from it — no peers required. The fetched info dict is verified against the
    /// magnet's info hash before it is trusted, so a hostile exact source cannot inject a
    /// mismatched torrent. Failures are non-fatal: discovery + ut_metadata remain the fallback.
    /// </summary>
    private async Task FetchMetadataFromExactSourceAsync(string url)
    {
        try
        {
            if (_http == null || Destroyed || HasMetadata) return;

            var torrentBytes = await _http.GetByteArrayAsync(url);
            if (Destroyed || HasMetadata) return;

            var metadata = TorrentParser.Parse(torrentBytes);

            // Verify the fetched .torrent actually matches the magnet's info hash. Compare on
            // whichever identifier the magnet carried (v1 InfoHash, else pure-v2 V2InfoHash).
            bool hashOk;
            if (!string.IsNullOrEmpty(InfoHash))
                hashOk = string.Equals(metadata.InfoHash, InfoHash, StringComparison.OrdinalIgnoreCase);
            else if (!string.IsNullOrEmpty(V2InfoHash))
                hashOk = string.Equals(metadata.V2InfoHash, V2InfoHash, StringComparison.OrdinalIgnoreCase);
            else
                hashOk = false;

            if (!hashOk)
            {
                OnWarning?.Invoke(
                    $"xs= exact-source .torrent info hash mismatch (magnet={WireInfoHashHex}, " +
                    $"fetched v1={metadata.InfoHash}, v2={metadata.V2InfoHash}); ignoring {url}");
                return;
            }

            if (Destroyed || HasMetadata) return;
            metadata.OriginalTorrentBytes = torrentBytes;
            SetMetadata(metadata);
        }
        catch (Exception ex)
        {
            // Non-fatal — fall back to ut_metadata via peers / web-seed discovery.
            OnWarning?.Invoke($"xs= exact-source metadata fetch failed for {url}: {ex.Message}");
        }
    }

    /// <summary>Initialize torrent from parsed metadata.</summary>
    public void InitFromMetadata(TorrentMetadata metadata, WebTorrentClient client, AddTorrentOptions opts)
        => InitFromMetadata(metadata, client, opts, startDiscovery: true);

    /// <summary>
    /// <paramref name="startDiscovery"/> false: the caller fills the bitfield from data it already holds (a seed, a
    /// restored cache) and then calls <see cref="StartDiscoveryWithLocalData"/>, so the first announce reports what
    /// this client really has.
    /// </summary>
    /// <remarks>
    /// 🔴 Starting discovery here, before the seed's pieces were stored, made every seed's first announce
    /// <c>started</c> with left = the whole length: a seed registered as a LEECHER, and over WebSocket only a lucky
    /// connect-time re-announce corrected it (SpawnDev.RTC.Server 2.5.13's per-announce seeder state made it visible:
    /// <c>Downloader_IsASeederOnTheTracker_AfterItCompletes</c> saw 1 seeder of 2). It also set "started incomplete",
    /// so the seed was treated as a download that had not finished.
    /// </remarks>
    internal void InitFromMetadata(TorrentMetadata metadata, WebTorrentClient client, AddTorrentOptions opts, bool startDiscovery)
    {
        _client = client;
        _http = client._http;
        PeerIdHex = client.PeerId;
        Strategy = opts.Strategy;
        if (opts.Paused) Paused = true;
        if (opts.Deselect) _deselect = true;
        if (opts.MaxWebConns > 0) MaxWebConns = opts.MaxWebConns;
        if (opts.NoPeersIntervalTime > 0) _noPeersIntervalTime = opts.NoPeersIntervalTime;

        SetMetadata(metadata);
        StartRechoke();
        if (startDiscovery) StartDiscovery();
    }

    /// <summary>Start tracker discovery once the bitfield holds the local data (see the internal
    /// <see cref="InitFromMetadata(TorrentMetadata, WebTorrentClient, AddTorrentOptions, bool)"/>).</summary>
    internal void StartDiscoveryWithLocalData() => StartDiscovery();

    /// <summary>The options of this torrent's first tracker announce (null before discovery starts).</summary>
    internal AnnounceOptions? FirstAnnounce { get; private set; }

    // ========================
    // MAGNET PARSING
    // ========================

    /// <summary>BEP 46 public key (from xs=urn:btpk: magnet param). Null if not a mutable torrent.</summary>
    public byte[]? BtpkPublicKey { get; set; }

    /// <summary>Whether this torrent was added via a BEP 46 btpk magnet URI.</summary>
    public bool IsMutableTorrent => BtpkPublicKey != null;

    /// <summary>
    /// HTTP(S) exact-source URL (the <c>xs=</c> magnet parameter) pointing at the full
    /// <c>.torrent</c> metainfo. When present, metadata can be bootstrapped with a single
    /// HTTP GET — no peers required. This is how a web-seed-only swarm (e.g. the HuggingFace
    /// proxy / a CDN cache server) lets the first client resolve metadata without anyone in
    /// the swarm to serve ut_metadata. Null if the magnet carries no HTTP exact-source.
    /// </summary>
    public string? ExactSourceUrl { get; private set; }

    /// <summary>Event fired when BEP 46 detects a new infohash for this mutable torrent.</summary>
    public event Action<string>? OnMutableUpdate; // new infohash hex

    /// <summary>Fire the mutable update event (called by WebTorrentClient when DHT detects new version).</summary>
    public void NotifyMutableUpdate(string newInfoHash) => OnMutableUpdate?.Invoke(newInfoHash);

    /// <summary>
    /// Parse a magnet URI and populate the torrent's info-hash / v2-info-hash / trackers /
    /// web-seeds / display-name fields. Exposed <c>internal</c> primarily for testing; normal
    /// callers go through <see cref="InitFromMagnetAsync"/>.
    /// </summary>
    /// <summary>
    /// A bare v1 info hash (40 hex characters, or 32 base32) becomes <c>magnet:?xt=urn:btih:HASH</c>; anything else (a magnet URI, an http URL) is returned unchanged.
    /// </summary>
    internal static string NormalizeToMagnet(string value)
    {
        var trimmed = value.Trim();
        bool hex40 = trimmed.Length == 40 && trimmed.All(Uri.IsHexDigit);
        bool base32 = trimmed.Length == 32 && trimmed.All(c => char.IsAsciiLetter(c) || (c >= '2' && c <= '7'));
        return hex40 || base32 ? "magnet:?xt=urn:btih:" + trimmed : value;
    }

    internal void ParseMagnet(string magnetUri)
    {
        var queryStart = magnetUri.IndexOf('?');
        if (queryStart < 0) return;
        var query = System.Web.HttpUtility.ParseQueryString(magnetUri[(queryStart)..]);

        // A magnet URI can carry multiple xt values (BEP 52 hybrid magnets carry both
        // urn:btih: v1 and urn:btmh: v2 identifiers). ParseQueryString returns them
        // comma-separated; split and handle each.
        var xtValues = query["xt"];
        if (xtValues != null)
        {
            foreach (var xt in xtValues.Split(','))
            {
                if (xt.StartsWith("urn:btih:"))
                {
                    var hashPart = xt["urn:btih:".Length..];
                    if (hashPart.Length == 40)
                        InfoHash = hashPart.ToLowerInvariant();
                    else if (hashPart.Length == 32)
                        InfoHash = Convert.ToHexString(Base32Decode(hashPart)).ToLowerInvariant();
                }
                else if (xt.StartsWith("urn:btmh:"))
                {
                    // BEP 52 v2 multihash: <code-varint><length-varint><digest>. For SHA-256
                    // code = 0x12, length = 0x20 = 32 bytes, digest = 32 bytes. Encoded as hex
                    // the prefix is "1220" and the total string is 68 hex chars (4 prefix + 64
                    // digest). Other multihash codecs could appear in theory but v2 currently
                    // mandates SHA-256 so we only accept that.
                    var multihashHex = xt["urn:btmh:".Length..];
                    if (multihashHex.Length == 68 && multihashHex.StartsWith("1220", StringComparison.OrdinalIgnoreCase))
                    {
                        V2InfoHash = multihashHex[4..].ToLowerInvariant();
                    }
                }
            }
        }

        // A magnet may carry multiple xs= (exact source) params. Two flavors we handle:
        //   - xs=urn:btpk:{public_key_hex}  → BEP 46 mutable torrent via DHT
        //   - xs=http(s)://.../file.torrent → exact source: the full .torrent over HTTP,
        //     used to bootstrap metadata peer-free (see ExactSourceUrl / FetchMetadataFromExactSourceAsync).
        var xsValues = query.GetValues("xs");
        if (xsValues != null)
        {
            foreach (var xsVal in xsValues)
            {
                if (xsVal.StartsWith("urn:btpk:"))
                {
                    var pkHex = xsVal["urn:btpk:".Length..];
                    if (pkHex.Length == 64) // 32 bytes = 64 hex chars
                        BtpkPublicKey = Convert.FromHexString(pkHex);
                }
                else if (xsVal.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                      || xsVal.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    // First HTTP exact source wins; the proxy emits exactly one.
                    ExactSourceUrl ??= xsVal;
                }
            }
        }

        var trackers = query.GetValues("tr");
        if (trackers != null) AnnounceUrls = trackers;

        var webSeeds = query.GetValues("ws");
        if (webSeeds != null) UrlList = webSeeds;

        Name = query["dn"];

        // BEP 53: so= parameter for selecting specific file indices
        // Supports both individual indices and ranges: so=0,2,4 or so=0-4,6,8-10
        var so = query["so"];
        if (!string.IsNullOrEmpty(so))
        {
            var indices = new List<int>();
            foreach (var part in so.Split(','))
            {
                try
                {
                    var trimmed = part.Trim();
                    if (string.IsNullOrEmpty(trimmed)) continue;
                    var dashIdx = trimmed.IndexOf('-');
                    if (dashIdx > 0 && dashIdx < trimmed.Length - 1)
                    {
                        // Range: "0-4" means files 0,1,2,3,4
                        int start = int.Parse(trimmed[..dashIdx]);
                        int end = int.Parse(trimmed[(dashIdx + 1)..]);
                        for (int i = start; i <= end; i++)
                            indices.Add(i);
                    }
                    else
                    {
                        indices.Add(int.Parse(trimmed));
                    }
                }
                catch { /* malformed segment - skip it, keep valid ones */ }
            }
            if (indices.Count > 0)
                SelectedFileIndices = indices.Distinct().Order().ToArray();
        }
    }

    // ========================
    // METADATA
    // ========================

    /// <summary>Original .torrent file bytes for export/re-distribution.</summary>
    public byte[]? TorrentFileBytes { get; set; }

    /// <summary>Raw bencoded info dict — what this torrent serves to magnet peers over ut_metadata (BEP 9).</summary>
    public byte[]? InfoDictBytes { get; set; }

    /// <summary>
    /// Get the .torrent file as a JS Blob (browser) for zero-copy download links.
    /// Returns null if TorrentFileBytes is null or not in browser.
    /// The caller owns the Blob and must dispose it.
    /// </summary>
    public SpawnDev.SpawnJS.JSObjects.Blob? TorrentFileBlob
    {
        get
        {
            if (TorrentFileBytes == null || !OperatingSystem.IsBrowser()) return null;
            return new SpawnDev.SpawnJS.JSObjects.Blob(
                new[] { TorrentFileBytes },
                new SpawnDev.SpawnJS.JSObjects.BlobOptions { Type = "application/x-bittorrent" });
        }
    }

    /// <summary>Comment embedded in .torrent file.</summary>
    public string? Comment { get; set; }

    /// <summary>Creator identification string.</summary>
    public string? CreatedBy { get; set; }

    /// <summary>Torrent creation timestamp.</summary>
    public DateTimeOffset? CreationDate { get; set; }

    /// <summary>Set metadata from parsed torrent info.</summary>
    public void SetMetadata(TorrentMetadata metadata)
    {
        if (HasMetadata) return;

        InfoHash = metadata.InfoHash;
        V2InfoHash = metadata.V2InfoHash;
        MetaVersion = metadata.MetaVersion;
        OnInfoHash?.Invoke();
        Name = metadata.Name;
        PieceLength = metadata.PieceLength;
        Length = metadata.TotalLength;
        IsPrivate = metadata.IsPrivate;
        _v1Length = metadata.V1Length;

        _hashes = metadata.PieceHashes;

        // BEP 52: retain per-file roots and piece-layer map so we can serve peer-wire
        // hash_request queries (seed path) and correlate any outbound hash_requests we issue
        // to fetch missing piece layers (magnet bootstrap path).
        FileRoots = metadata.FileRoots ?? Array.Empty<byte[]>();
        PieceLayers = metadata.PieceLayers ?? new Dictionary<byte[], byte[]>(ByteArrayEqualityComparer.Instance);

        _pieceLengths = ComputePieceLengths(metadata);
        LastPieceLength = _pieceLengths.Length > 0 ? _pieceLengths[^1] : PieceLength;

        // Allocate the coordinator exactly once per v2 torrent. It is shared across all peer
        // wires (requests and responses can be attributed to any peer in the swarm - the
        // RequestKey is root+baseLayer+index+length, not peer-id).
        if (metadata.MetaVersion == 2)
            V2HashCoord ??= new V2HashRequestCoordinator();

        // Store optional metadata fields
        TorrentFileBytes = metadata.OriginalTorrentBytes;
        // Raw bencoded info dict — exactly what ut_metadata (BEP 9) serves to magnet peers.
        // Without retaining this, a seeded torrent advertises no metadata_size and a magnet
        // downloader can never pull the info dict from us (the two-SpawnDev-client stall).
        InfoDictBytes = metadata.InfoDictBytes;
        Comment = metadata.Comment;
        CreatedBy = metadata.CreatedBy;
        CreationDate = metadata.CreationDate;

        Pieces = new Piece[metadata.PieceCount];
        Bitfield = new bool[metadata.PieceCount];
        for (int i = 0; i < metadata.PieceCount; i++)
        {
            Pieces[i] = new Piece(_pieceLengths[i]);
        }

        Files = metadata.Files;
        // Set back-reference on files for per-file progress computation
        if (Files != null)
            foreach (var f in Files) f.Torrent = this;
        if (AnnounceUrls.Length == 0 && metadata.AnnounceUrls != null)
            AnnounceUrls = metadata.AnnounceUrls;
        // Union the magnet's ws= seeds with the .torrent metadata's url-list (dedup) rather than letting a
        // non-empty magnet ws= SUPPRESS the metadata seeds. A hub /magnet advertises ONLY its own /hf seed,
        // but the .torrent (fetched via xs=) also lists the ORIGIN CDN as a second seed (HuggingFace
        // /resolve/main, the ollama registry blob). Dropping it left the client with NO peer-free fallback
        // when the hub /hf was unavailable (model uncached/evicted) — it would stall on dead RTC peers.
        // Keeping both (deduped, so the hub seed present in both isn't added twice) gives an always-available
        // origin fallback.
        if (metadata.UrlList != null && metadata.UrlList.Length > 0)
        {
            var mergedSeeds = new List<string>(UrlList);
            foreach (var ws in metadata.UrlList)
                if (!mergedSeeds.Contains(ws)) mergedSeeds.Add(ws);
            UrlList = mergedSeeds.ToArray();
        }
        if (HttpSeeds.Length == 0 && metadata.HttpSeeds != null)
            HttpSeeds = metadata.HttpSeeds;

        // Metadata from peers is the info dict alone. Save the magnet's trackers and web seeds with it, or the torrent restored after a
        // reload has none of them; and the piece hashes of a v2 torrent, without which it cannot be used at all.
        if (metadata.IsInfoDictOnly && InfoDictBytes != null && (AnnounceUrls.Length > 0 || UrlList.Length > 0 || PieceLayers.Count > 0))
            TorrentFileBytes = TorrentParser.WrapInfoDict(InfoDictBytes, AnnounceUrls, UrlList, PieceLayers);

        // Initialize chunk store if not already set (e.g., by SeedAsync)
        if (_store == null)
        {
            // Use PersistKey so pure-v2 torrents get a stable non-empty OPFS dir (first 20 bytes of v2 hash) and
            // Lazy-Hash torrents get a stable provisional URL-derived dir (their infohash is unknown at add and
            // must not relocate on finalize). v1 / hybrid torrents keep their v1 hash dir (PersistKey ==
            // WireInfoHashHex) so existing persisted data restores without relocation.
            var storeHash = PersistKey;
            if (_client?.AsyncFileSystem != null && !string.IsNullOrEmpty(storeHash))
            {
                // ⚠️ SEPARATE ROOTS PER LAYOUT, and not for tidiness. A piece store's `piece_0` read as
                // content bytes is silent corruption, so the two layouts must never be able to open each
                // other's directory. ChunkThenContentStore owns BOTH roots and knows which one is live, so
                // it is the one thing allowed to hold the pair.
                //
                // ⚠️ ContentFiles needs the FILE LIST, which a magnet does not have until metadata arrives.
                // Falling back to the piece layout in that case would leave the torrent in the wrong root
                // permanently, so the guard is on Files being present here - this runs inside
                // InitFromMetadata, where it is.
                bool contentLayout = _client.StorageLayout == TorrentStorageLayout.ContentFiles
                    && Files is { Length: > 0 } && Length > 0;

                // 🔴 ContentFiles DOWNLOADS INTO PIECE FILES and unpacks once when the torrent completes.
                // Writing pieces straight into shared content files needs a ranged in-place write, which
                // OPFS only offers via createSyncAccessHandle - dedicated workers only. Piece files need no
                // ranged write at all, so the download works in every scope, and the unpack still ends with
                // the torrent's real files on disk. See ChunkThenContentStore for the measured cost.
                _store = contentLayout
                    ? new Storage.ChunkThenContentStore(_client.AsyncFileSystem, _client.PieceDir(storeHash),
                        _client.ContentDir(storeHash), PieceLength, Files!, Length, PieceCount)
                    : new Storage.AsyncFSChunkStore(_client.AsyncFileSystem, _client.PieceDir(storeHash), PieceLength);
            }
            else if (_client?.AsyncFileSystem != null)
            {
                // 🔴 A FILE SYSTEM WITH NO KEY IS A CACHE THAT SILENTLY NEVER PERSISTS.
                //
                // This used to fall through to MemoryChunkStore whenever PersistKey was empty, EVEN WITH OPFS
                // AVAILABLE - so every piece downloaded fine, every read succeeded from memory, and nothing
                // ever reached disk. The next load re-downloaded the whole model with nothing anywhere saying
                // why. That is the exact failure this cache exists to prevent, and it was unobservable.
                //
                // A torrent that has reached SetMetadata always has a key: WireInfoHashHex for v1/hybrid, the
                // v2-derived key for pure-v2, the provisional URL key for Lazy-Hash (assigned in
                // InitLazyHashAsync BEFORE metadata). Reaching here means a NEW code path forgot to set one,
                // and the honest answer is to say so rather than downgrade in silence.
                throw new InvalidOperationException(
                    $"Torrent '{Name}' has an AsyncFileSystem but an EMPTY PersistKey, so its pieces would go "
                    + "to a MemoryChunkStore and never persist - the cache would silently do nothing and every "
                    + "reload would re-download. Assign a PersistKey (WireInfoHashHex, the v2 key, or a "
                    + "Lazy-Hash provisional key) before metadata is set.");
            }
            else if (!string.IsNullOrEmpty(_client?.StorageFolder) && !string.IsNullOrEmpty(PersistKey))
            {
                // Desktop disk storage: each piece is a file, so a torrent is as large as the disk, not as large as memory.
                _store = new Storage.FileChunkStore(Path.Combine(_client!.StorageFolder!, PersistKey), PieceLength);
            }
            else
            {
                // No file system at all - memory is the correct and only option.
                _store = new Storage.MemoryChunkStore(PieceLength);
            }
        }

        _rarityMap = new RarityMap(this);

        if (_client?.EnableWebSeeds == true)
        {
            // BEP 19: GetRight-style web seeds (url-list)
            foreach (var url in UrlList) AddWebSeed(url);
            // BEP 17: Hoffman-style HTTP seeds (httpseeds)
            foreach (var url in HttpSeeds) AddHttpSeed(url);
        }

        // Select pieces for download - unless paused or deselect mode
        if (Pieces.Length > 0 && !Paused && !_deselect)
        {
            // BEP 53: If SelectedFileIndices is set, only select pieces for those files
            if (SelectedFileIndices != null && Files != null && SelectedFileIndices.Length > 0)
            {
                foreach (var fileIdx in SelectedFileIndices)
                {
                    if (fileIdx >= 0 && fileIdx < Files.Length)
                        _selections.Insert(new SelectionItem { From = Files[fileIdx].StartPiece, To = Files[fileIdx].EndPiece, Priority = 0 });
                }
            }
            else
            {
                _selections.Insert(new SelectionItem { From = 0, To = Pieces.Length - 1, Priority = 0 });
            }

            // Drive the request loop now that pieces are selected. The public Select() does
            // this (Insert + UpdateWires); this internal default-select must too. Real peers
            // self-start their request cycle from their bitfield/unchoke handshake, but a web
            // seed has no handshake — without this, a web-seed-only swarm (e.g. the HuggingFace
            // proxy with no peers) selects every piece yet never issues a single request.
            UpdateWires();
        }

        RebuildCompletionAccounting();

        // BEP 27: Propagate IsPrivate to PEX extensions on wires that connected
        // before metadata arrived (magnet link flow: peers connect during ut_metadata fetch,
        // IsPrivate isn't known until info dict is parsed)
        if (IsPrivate)
        {
            foreach (var wire in GetWires())
            {
                var pex = wire.GetExtension<UtPexExtension>();
                if (pex != null) pex.IsPrivate = true;
            }
        }

        foreach (var wire in GetWires())
            OnWireWithMetadata(wire);

        StartSpeedTimer();
        StartNoPeersTimer();

        // Persist .torrent metadata for restore after page reload. (Lazy-Hash torrents have no TorrentFileBytes
        // yet — they persist on finalize once the real infohash is known; see FinalizeLazyHash.)
        if (_client?.AsyncFileSystem != null && TorrentFileBytes != null && !string.IsNullOrEmpty(PersistKey))
            QueuePersist(PersistMetadataAsync);

        Ready = true;
        OnMetadata?.Invoke();
        OnReady?.Invoke();
    }

    // ── Persistence completion, so a reload cannot race a half-written cache ──────────────────────────
    //
    // 🔴 PERSISTENCE USED TO BE FIRE-AND-FORGET FROM TWO PLACES (`_ = PersistMetadataAsync()`), and nothing
    // could wait for it. A page reload, a second client calling RestoreFromStorageAsync, or a test moving on
    // could all observe the cache MID-WRITE. Restore then found a zero-length .torrent, silently skipped it,
    // and the model re-downloaded - the exact "it re-downloads on load" failure this cache exists to prevent.
    //
    // The task is now tracked and awaitable. Callers that care - a client shutting down, a test that is about
    // to reload - await WhenPersistedAsync() and get a cache that is actually on disk.
    private Task _persistTask = Task.CompletedTask;
    private readonly object _persistLock = new();

    /// <summary>Completes when every persistence write issued so far has finished.</summary>
    /// <remarks>
    /// ⚠️ Await this before reloading, disposing the client, or restoring the same store from another client.
    /// Without it the cache can be observed half-written, and a half-written cache reads as an ABSENT one.
    /// </remarks>
    public Task WhenPersistedAsync() { lock (_persistLock) return _persistTask; }

    /// <summary>Queue a persistence write and fold it into <see cref="WhenPersistedAsync"/>.</summary>
    private void QueuePersist(Func<Task> work)
    {
        lock (_storeLock) if (_storeClosed) return; // a removed torrent that saves its state is back after the next start
        lock (_persistLock)
            _persistTask = _persistTask.ContinueWith(_ => work(), TaskScheduler.Default).Unwrap();
    }

    private async Task PersistMetadataAsync()
    {
        var key = PersistKey;
        if (_client?.AsyncFileSystem == null || TorrentFileBytes == null || string.IsNullOrEmpty(key)) return;
        try
        {
            var fs = _client.AsyncFileSystem;
            var dir = _client.StateDir;
            if (!await fs.DirectoryExists(dir))
                await fs.CreateDirectory(dir);
            var path = $"{dir}/{key}.torrent";
            await fs.Write(path, TorrentFileBytes);

            // ⚠️ VERIFY WHAT LANDED. There is no atomic rename on this file system, so a torn or empty write
            // is possible - and an EMPTY .torrent is worse than no .torrent, because RestoreFromStorageAsync
            // skips it silently and the torrent simply never comes back. If the bytes are not all there,
            // REMOVE the entry: an absent cache entry is handled correctly (re-fetch), a lying one is not.
            // ⚠️ RETRY BEFORE CONDEMNING IT. A read-back taken immediately after a write can legitimately
            // observe less than was written, so treating the first mismatch as corruption and DELETING the
            // entry manufactures the very failure this verification exists to prevent - MEASURED: it turned
            // an otherwise-fine persist into "no non-empty _state/*.torrent appeared". Rewrite once, and only
            // give up if it is still wrong; even then, leave the file alone rather than deleting a state
            // entry that restore's own zero-length check already handles safely.
            var written = await fs.ReadBytes(path);
            if (written == null || written.Length != TorrentFileBytes.Length)
            {
                await fs.Write(path, TorrentFileBytes);
                written = await fs.ReadBytes(path);
            }
            if (written == null || written.Length != TorrentFileBytes.Length)
            {
                Console.WriteLine($"[Torrent] persist VERIFY FAILED for {path} after a rewrite: wrote "
                    + $"{TorrentFileBytes.Length} bytes, read back {written?.Length.ToString() ?? "null"}. "
                    + "Restore treats a short entry as absent, so this torrent will re-download.");
                return;
            }
            await PersistStateAsync();
        }
        catch (Exception ex)
        {
            // 🔴 NOT SILENT. This was `catch { }` - "best-effort persistence" - so a cache that never
            // persisted looked identical to one that did, forever, and every reload re-downloaded.
            Console.WriteLine($"[Torrent] persist FAILED for key '{key}': {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Persist torrent state (paused, selected files) to companion JSON file.</summary>
    internal async Task PersistStateAsync()
    {
        var key = PersistKey;
        if (_client?.AsyncFileSystem == null || string.IsNullOrEmpty(key)) return;
        try
        {
            var fs = _client.AsyncFileSystem;
            var dir = _client.StateDir;
            if (!await fs.DirectoryExists(dir))
                await fs.CreateDirectory(dir);
            // ⚠️ A state.json WITHOUT its .torrent is a cache entry restore cannot use.
            //
            // This method runs on pause, on resume and on selection changes - not only after
            // PersistMetadataAsync - so it can happily (re)create `{key}.state.json` while `{key}.torrent`
            // is missing. MEASURED 2026-09-08: after the pieces were cleared behind a live torrent, the next
            // Add() deduped onto it and called Resume(), which wrote state.json; the .torrent was never
            // rewritten because FinalizeLazyHash only runs once. The cache then looked half-present forever
            // and every reload re-downloaded the model. If we hold the bytes, make sure both halves exist.
            if (TorrentFileBytes != null)
            {
                var torrentPath = $"{dir}/{key}.torrent";
                var have = await fs.FileExists(torrentPath) ? (await fs.ReadBytes(torrentPath))?.Length ?? 0 : 0;
                if (have != TorrentFileBytes.Length)
                    await fs.Write(torrentPath, TorrentFileBytes);
            }

            // No serializer: in a trimmed app it can be without reflection, and the catch below would hide that nothing was saved.
            await fs.Write($"{dir}/{key}.state.json", Paused ? "{\"paused\":true}"u8.ToArray() : "{}"u8.ToArray());
        }
        catch { }
    }

    // ========================
    // DISCOVERY
    // ========================

    // "completed" goes to the trackers once, when a download that STARTED incomplete finishes the whole torrent
    // (BEP 3). A torrent that was already complete when it started (a seed) never sends it.
    private bool _startedIncomplete;
    private int _completedAnnounced;

    private void AnnounceCompletedOnce()
    {
        if (!_startedIncomplete || _discovery == null || Destroyed) return;
        if (Interlocked.Exchange(ref _completedAnnounced, 1) == 1) return;
        _ = _discovery.CompleteAsync();
    }

    private void StartDiscovery()
    {
        // Discovery uses the 20-byte wire info hash — v1 hash if present, else first
        // 20 bytes of the v2 SHA-256 hash for pure-v2 torrents. WireInfoHashHex handles
        // the fallback.
        var wireHex = WireInfoHashHex;
        if (_discovery != null || Destroyed || _client == null || string.IsNullOrEmpty(wireHex)) return;

        var infoHashBytes = Convert.FromHexString(wireHex);

        // Tracker-based discovery (always allowed, even for private torrents per BEP 27)
        _discovery = new Discovery(
            infoHashBytes, _client.PeerIdBuffer, AnnounceUrls,
            (initiator) => { PeersAttempted++; return _client.CreatePeer(initiator); },
            _http!,
            requestTurnCredentials: _client.UseTrackerTurnCredentials,
            currentStats: CurrentAnnounceOptions
        );
        _discovery.IsConnectedToPeer = id => GetWires().Any(w => !w.Destroyed && w.SimplePeer is not (null or RtcPeer)
            && string.Equals(w.PeerId, id, StringComparison.OrdinalIgnoreCase) && !w.SimplePeer.IsTransportDead);
        _client.RegisterTurnTrackers(_discovery.WebSocketTrackers);

        _discovery.OnWebRtcPeer += AddPeer;
        _discovery.OnTcpPeer += ConnectTcpPeer;
        _discovery.OnWarning += (msg) => OnWarning?.Invoke(msg);
        _discovery.OnTrackerUpdate += (update) => TrackerStats[update.AnnounceUrl] = update;

        // Advertise our TCP listener port to mainline trackers so other clients can dial us in (0 if no advertising
        // enabled / no listener bound). Uploaded / downloaded / left come from CurrentAnnounceOptions.
        // Initialize the cached partial-seed state before the first announce.
        var discoveryPartialSeed = IsPartialSeed;
        lock (_partialSeedLock)
        {
            _lastPartialSeed = discoveryPartialSeed;
        }
        var started = CurrentAnnounceOptions();
        if (!discoveryPartialSeed) started.Event = "started";
        _startedIncomplete = started.Left != 0;
        FirstAnnounce = started;
        _ = _discovery.AnnounceAsync(started);

        // BEP 27: Private torrents MUST NOT use DHT, PEX, or LSD.
        // PEX is handled per-wire in UtPexExtension.IsPrivate.
        // DHT and LSD guards go here when per-torrent DHT/LSD is wired up.
        if (IsPrivate) return;

        // Future: DHT get_peers / announce_peer for this torrent
        // Future: LSD multicast announce for this torrent
    }

    // ========================
    // PEER MANAGEMENT
    // ========================

    /// <summary>Connect to a TCP peer by address. Desktop only — browser has no TCP.</summary>
    private void ConnectTcpPeer(string address)
    {
        if (Destroyed || OperatingSystem.IsBrowser()) return;
        if (_peers.Count >= (_client?.MaxConns ?? 55)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var tcpPeer = new TcpPeer(initiator: true);
                await tcpPeer.ConnectAsync(address);
                if (!tcpPeer.Connected || Destroyed) { await tcpPeer.DisposeAsync(); return; }
                AddPeer(tcpPeer);
            }
            catch { /* Connection failed — silently discard */ }
        });
    }

    /// <summary>
    /// Register the ut_metadata (BEP 9) wire extension for THIS torrent on a wire. When the torrent
    /// already has metadata (a seed, or a magnet that finished bootstrapping) the extension is built
    /// with the raw info dict so its extended handshake advertises <c>metadata_size</c> and it serves
    /// piece requests. Otherwise it is a fetcher that pulls the info dict from the peer and feeds it
    /// to <see cref="SetMetadata"/>. This is registered PER-TORRENT (not via the client-global
    /// extension factory) so each wire advertises the correct torrent's metadata — the old global
    /// factory only ever created fetchers, so a SpawnDev.WebTorrent seed advertised no ut_metadata and
    /// a magnet peer could never bootstrap from it.
    /// </summary>
    internal void SetupMetadataExtension(Wire wire)
    {
        bool isPureV2 = string.IsNullOrEmpty(InfoHash) && !string.IsNullOrEmpty(V2InfoHash);
        var ext = (HasMetadata && InfoDictBytes != null)
            ? new UtMetadataExtension(InfoDictBytes)   // serve our info dict to magnet peers
            : new UtMetadataExtension();               // fetch the info dict from this peer
        if (isPureV2)
        {
            ext.MetadataVersion = 2;
            ext.V2InfoHashHex = V2InfoHash;
        }
        ext.SetWire(wire);
        ext.OnMetadata += (infoDictBytes) =>
        {
            if (HasMetadata) return;
            try
            {
                TorrentMetadata? metadata = isPureV2
                    ? TorrentParser.ParseInfoDictV2(infoDictBytes, Convert.FromHexString(V2InfoHash ?? ""))
                    : TorrentParser.ParseInfoDict(infoDictBytes, Convert.FromHexString(InfoHash ?? ""));
                if (metadata == null) return;
                if (metadata.NeedsPieceLayers) _ = FetchPieceLayersAsync(metadata, wire);
                else SetMetadata(metadata);
            }
            catch (Exception ex)
            {
                // The metadata is what the magnet link names, and unusable. This runs inside an async void method: thrown on, it ends the process.
                OnWarning?.Invoke($"the metadata from a peer cannot be used: {ex.Message}");
            }
        };
        ext.OnWarning += (msg) => OnWarning?.Invoke(msg);
        wire.Use(ext);
    }

    /// <summary>Times a peer is asked for the piece hashes of a v2 torrent, and the wait between them: it may not have the pieces they cover yet.</summary>
    private const int PieceLayerAttempts = 5;
    internal static TimeSpan PieceLayerRetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The info dict of a v2-only torrent has one hash per file. The hashes of the pieces come from the peer (BEP 52 hash requests); only then
    /// is the metadata complete.
    /// </summary>
    private async Task FetchPieceLayersAsync(TorrentMetadata metadata, Wire wire)
    {
        // Its own: the torrent's V2HashCoord exists once there is metadata.
        var requests = new V2HashRequestCoordinator();
        wire.OnHashes += requests.HandleHashes;
        wire.OnHashReject += requests.HandleReject;
        try
        {
            for (int attempt = 1; !HasMetadata && !Destroyed && !wire.Destroyed; attempt++)
            {
                try
                {
                    await TorrentParser.FetchPieceLayersAsync(metadata, request => requests.RequestAsync(request, wire.SendHashRequest));
                    if (!Destroyed) SetMetadata(metadata);
                    return;
                }
                catch (Exception ex)
                {
                    OnWarning?.Invoke($"a peer did not give the piece hashes: {ex.Message}");
                    if (attempt == PieceLayerAttempts) return;
                }
                await Task.Delay(PieceLayerRetryDelay);
            }
        }
        finally
        {
            wire.OnHashes -= requests.HandleHashes;
            wire.OnHashReject -= requests.HandleReject;
        }
    }

    public void AddPeer(SimplePeer simplePeer)
    {
        if (Destroyed) return;
        if (_peers.Count >= (_client?.MaxConns ?? 55)) return;

        PeersConnected++;
        var peer = Peer.CreateWebRTCPeer(simplePeer);
        peer.Swarm = this;
        if (!_peers.TryAdd(peer.Id, peer)) return;

        // Capture all of the post-connect wire-up in a local delegate so we can
        // either subscribe it to the OnConnect event OR invoke it inline if the
        // peer already finished connecting before AddPeer was called. Critical
        // for TCP peers where ConnectAsync fires EmitConnect synchronously -
        // the caller's `AddPeer(tcpPeer)` after a completed `ConnectAsync` would
        // otherwise miss the already-fired OnConnect and the BitTorrent
        // handshake would never start. Same story for any other SimplePeer
        // variant that transitions to Connected synchronously before AddPeer.
        int connectedOnce = 0;
        Action runOnConnected = () =>
        {
            // The event and the inline call below can both run when a peer connects in between; a transport may also raise it twice.
            if (System.Threading.Interlocked.Exchange(ref connectedOnce, 1) != 0) return;
            peer.OnConnected();
            if (peer.WireInstance != null)
            {
                _client?.ApplyExtensions(peer.WireInstance);

                // Register ut_metadata (BEP 9) for THIS torrent: SERVE our info dict if we have
                // metadata (seed / post-bootstrap), else FETCH it from this peer (magnet bootstrap).
                // Per-torrent so the wire advertises this torrent's real metadata_size.
                SetupMetadataExtension(peer.WireInstance);

                // Set remote address from transport for peer display
                peer.WireInstance.RemoteAddress = simplePeer.RemoteAddress;

                // BEP 27: Propagate private flag to PEX extension
                if (IsPrivate)
                {
                    var pex = peer.WireInstance.GetExtension<UtPexExtension>();
                    if (pex != null) pex.IsPrivate = true;
                }

                lock (Wires) Wires.Add(peer.WireInstance);
                CountInvalidHandshakes(peer.WireInstance);

                // Bubble wire download/upload events → peer → torrent → client
                peer.WireInstance.OnDownload += (bytes) =>
                {
                    peer.EmitDownload(bytes);
                    OnDownload?.Invoke(bytes);
                    _client?.EmitDownload(bytes);
                };
                peer.WireInstance.OnUpload += (bytes) =>
                {
                    peer.EmitUpload(bytes);
                    OnUpload?.Invoke(bytes);
                    _client?.EmitUpload(bytes);
                };

                // Validate handshake: detect self-connections and duplicates.
                //
                // Duplicate-peer convergence rule: when two clients form multiple
                // simultaneous WebRTC connections (tracker fans out ~N offers per announce),
                // both sides can complete BT handshakes on N wires in arbitrary order
                // relative to each other. The per-side ordering of "existing" vs "newcomer"
                // is timing-dependent and NOT cross-side stable — if each side picks based
                // on its own local ordering, coord keeps wire-A while worker keeps wire-B,
                // each side's remote close kills the other's survivor, both swarms → 0.
                //
                // Fix (rc.12, Geordi's diagnosis): compare an identifier that's IDENTICAL
                // on both endpoints of the same WebRTC connection — the data channel's
                // Label. The initiator creates the channel with a random label; the
                // responder receives that same label via OnDataChannel. Both sides ranking
                // wires by channel Label pick the SAME physical connection to keep.
                //
                // Rule: when duplicate detected, keep the wire whose underlying channel
                // label is lexicographically SMALLER. Both sides converge.
                peer.WireInstance.OnHandshake += (infoHash, peerId, exts) =>
                {
                    // Self-connection detection
                    if (peerId == _client?.PeerId)
                    {
                        if (WebTorrentClient.VerboseLogging)
                            Console.WriteLine($"[Torrent.OnHandshake] SELF-CONNECTION detected: remote peerId={peerId} == client.PeerId → Destroy peer {peer.Id}");
                        peer.Destroy(); return;
                    }
                    // Duplicate peer detection (same remote peerId already connected).
                    //
                    // Phantom-wire filter: rc.19 per Geordi's DUP-DIAG finding on rc.15.
                    // `Peer.Destroy` triggers `Wire.Destroy` → wire.OnClose → the
                    // `Wires.Remove` subscription, BUT in certain destroy-race paths the
                    // wire stays in `Wires` while `_peers` has already been cleaned.
                    // Examples: the `simplePeer.OnClose` handler at line 914 fires
                    // independently and only removes from `_peers`, leaving the wire in
                    // `Wires` with `PeerId` still set. Matching these phantoms makes the
                    // tiebreaker see empty `existingLabel` (no backing Peer → no Conn →
                    // no ChannelName), and every real wire gets destroyed against the
                    // phantom's empty string. Cause of the two-popup peerCount=0 bug.
                    //
                    // Belt-and-suspenders filter:
                    //   !w.Destroyed — skip wires that already tore down cleanly but
                    //     stayed in the collection.
                    //   _peers.Values.Any(p => p.WireInstance == w) — require a live
                    //     Peer backing this wire; otherwise it's an orphan from a
                    //     destroy-race and matching it is always wrong.
                    var existingWire = GetWires().FirstOrDefault(w =>
                        w != peer.WireInstance
                        && w.PeerId == peerId
                        && !w.Destroyed
                        && _peers.Values.Any(p => p.WireInstance == w));
                    if (existingWire != null)
                    {
                        // Cross-side-stable tiebreaker: channel Label.
                        var existingPeer = _peers.Values.FirstOrDefault(p => p.WireInstance == existingWire);
                        string newLabel = (peer.Conn as SimplePeer)?.ChannelName ?? peer.Id;
                        string existingLabel = (existingPeer?.Conn as SimplePeer)?.ChannelName ?? existingPeer?.Id ?? "";
                        if (WebTorrentClient.VerboseLogging)
                        {
                            // Dump full state so we can diagnose the phantom-existing-wire
                            // scenario Geordi hit (rc.12 two-popup test: existing wire has
                            // PeerId set but its SimplePeer.ChannelName is empty, suggesting
                            // the wire is in Wires but its Peer isn't in _peers anymore).
                            var wiresDump = string.Join(" | ", GetWires().Select(w =>
                            {
                                var wp = _peers.Values.FirstOrDefault(p => p.WireInstance == w);
                                var wlab = (wp?.Conn as SimplePeer)?.ChannelName ?? "<noConn>";
                                return $"PeerId={w.PeerId ?? "<null>"}|peerInMap={(wp != null)}|label={wlab}";
                            }));
                            Console.WriteLine(
                                $"[Torrent.OnHandshake] DUP-DIAG: incomingPeerId={peerId} newPeer.Id={peer.Id} newLabel='{newLabel}' " +
                                $"existingPeer.Id={existingPeer?.Id ?? "<null>"} existingPeer.Conn={(existingPeer?.Conn?.GetType().Name ?? "<null>")} " +
                                $"existingLabel='{existingLabel}' Wires.Count={Wires.Count} _peers.Count={_peers.Count} " +
                                $"Wires=[{wiresDump}]");
                        }

                        // ALWAYS keep both wires alive when a duplicate handshake is observed.
                        // ⚠️ 2026-12-15: the cascade described here does NOT exist (measured in plain JavaScript, see Peer.Destroy).
                        // Keeping both is still safe and bounded: since 4.2.23 a connected peer's later offers are held, so only
                        // connections made in parallel at the start can be duplicates. The history below is kept as a record.
                        //
                        // Rationale (2026-05-03, after the RenderMandelbrot bug repro on Chrome
                        // Stable + Canary): proactively calling Destroy() on the "loser" peer
                        // closes its underlying RTCPeerConnection, which empirically causes
                        // Chromium to emit `sctp-failure | User-Initiated Abort | sctpCauseCode=12`
                        // on the SURVIVOR's data channel. Both sides observe the cascade — the
                        // worker destroys its loser, the coord destroys its loser, and BOTH lose
                        // their winner immediately after. The two PCs are spec'd-independent
                        // (separate ufrag, DTLS fingerprint, UDP port) so this shouldn't happen,
                        // but it does, on every Chromium version we've tested. Filing-upstream
                        // is its own task; the fix here is to stop triggering the cascade.
                        //
                        // The bridge layer (`SpawnDev.ILGPU.P2P.P2PWebRtcBridge`) already dedupes
                        // by canonical BT peerId — `_wiresByBtPeerId[canonical]` holds the set of
                        // wires for a logical peer, and `UnregisterPeer` only fires when the LAST
                        // wire's `wire.OnClose` fires AND the bridge filter (Destroyed ||
                        // IsTransportDead) is empty. With both wires alive, the bridge sees one
                        // logical peer with N wires; consumer-level state stays correct. When the
                        // remote eventually disconnects, both wires close naturally, bridge cleans
                        // up. Cost: a small amount of duplicate keepalive traffic over the lifetime
                        // of the connection (one canonical peer with 2 PCs). Net traffic impact
                        // is negligible compared to actual dispatch payloads.
                        //
                        // Self-connection check above (line 894) is unaffected — that's a real
                        // self-loop hazard, not a duplicate-of-the-same-remote.
                        if (WebTorrentClient.VerboseLogging)
                            Console.WriteLine(
                                $"[Torrent.OnHandshake] DUP-OBSERVED: incomingPeerId={peerId[..Math.Min(16, peerId.Length)]}... " +
                                $"newPeer.Id={peer.Id} newLabel='{newLabel?[..Math.Min(8, newLabel?.Length ?? 0)]}...' " +
                                $"existingPeer.Id={existingPeer?.Id} existingLabel='{existingLabel?[..Math.Min(8, existingLabel?.Length ?? 0)]}...'. " +
                                $"BOTH wires kept alive; bridge layer will dedupe by canonical peerId. " +
                                $"Wires.Count={Wires.Count} _peers.Count={_peers.Count}.");
                        return;
                    }
                    if (WebTorrentClient.VerboseLogging)
                        Console.WriteLine($"[Torrent.OnHandshake] OK: peer {peer.Id} remote={peerId[..Math.Min(16, peerId.Length)]}... accepted (Wires count={Wires.Count})");
                };

                OnWire?.Invoke(peer.WireInstance, peer.Id);
                if (HasMetadata) OnWireWithMetadata(peer.WireInstance);

                peer.WireInstance.OnClose += () =>
                {
                    lock (Wires) Wires.Remove(peer.WireInstance);
                    _peers.TryRemove(peer.Id, out _);
                };
            }
        };

        // Subscribe for the normal case (peer is still connecting), and if the
        // peer already transitioned to Connected before we got here, run the
        // wire-up inline so we don't miss the already-fired OnConnect.
        simplePeer.OnConnect += runOnConnected;
        if (simplePeer.Connected)
        {
            // Safe to run now: everything above just wires up event handlers +
            // creates the Wire; none of it depends on being inside the OnConnect
            // handler's callback stack.
            runOnConnected();
        }

        simplePeer.OnError += (err) => { peer.Destroy(err); _peers.TryRemove(peer.Id, out _); };
        simplePeer.OnClose += () => _peers.TryRemove(peer.Id, out _);
        peer.StartConnectTimeout();
    }

    /// <summary>Remove a peer from the swarm by peer ID.</summary>
    public void RemovePeer(string peerId)
    {
        if (_peers.TryRemove(peerId, out var peer))
            peer.Destroy();
    }

    /// <summary>Remove a peer by Wire reference.</summary>
    public void RemovePeer(Wire wire)
    {
        wire.Destroy();
        lock (Wires) Wires.Remove(wire);
    }

    /// <summary>Re-verify all pieces against the chunk store and update the bitfield.</summary>
    public async Task RescanFilesAsync(CancellationToken ct = default)
    {
        if (_store == null || !HasMetadata) return;

        for (int i = 0; i < PieceCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pieceData = await _store.GetAsync(i, ct: ct);
            if (pieceData == null) { SetPieceVerified(i, false); continue; }

            // Verify via the MetaVersion-aware check (the same one the download path uses). The old inline
            // flat-SHA was WRONG for BEP 52 v2: a v2 piece hash is the Merkle root over 16 KiB leaves, not a
            // flat SHA of the whole piece — so every v2 piece (PieceLength > 16 KiB, the default for models)
            // failed and a rescan zeroed the entire bitfield → a full re-download.
            SetPieceVerified(i, await VerifyPieceHashAsync(i, pieceData));
        }

        RebuildCompletionAccounting();
        // BEP 53: when a file selection is active, Done means all selected pieces verified.
        Done = SelectedFileIndices != null && Files != null && SelectedFileIndices.Length > 0
            ? _selectedVerifiedPieceCount == _selectedPieceIndices.Count
            : _verifiedPieceCount == Bitfield.Length;
        UpdatePartialSeedState();
    }

    public void AddWebSeed(string url)
    {
        if (Destroyed || !HasMetadata || _http == null) return;
        if (_webConns.Any(wc => wc.Url == url)) return;

        var webConn = new WebConn(url, this, _http);
        var wire = webConn.WireInstance;
        wire.RemoteAddress = url;

        // Web seed SendRaw: intercept outbound request messages (id=6) and route them
        // directly to the WebConn's HTTP handler, bypassing wire protocol parsing entirely.
        wire.SendRaw = async (data) =>
        {
            try
            {
                // Request message: 4-byte length + 1-byte id(6) + 4-byte index + 4-byte offset + 4-byte length = 17 bytes
                if (data.Length >= 17 && data[4] == 6)
                {
                    int pieceIndex = (data[5] << 24) | (data[6] << 16) | (data[7] << 8) | data[8];
                    int offset = (data[9] << 24) | (data[10] << 16) | (data[11] << 8) | data[12];
                    int length = (data[13] << 24) | (data[14] << 16) | (data[15] << 8) | data[16];

                    if (WebTorrentClient.VerboseLogging)
                        Console.WriteLine($"[WebSeed SendRaw] {url} request piece={pieceIndex} offset={offset} length={length} (Requests.Count={wire.Requests.Count})");

                    // Fire-and-forget HTTP request - don't block the send pipeline
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var pendingReq = wire.Requests.ToArray().FirstOrDefault(r => r.Piece == pieceIndex && r.Offset == offset);
                            if (pendingReq == null)
                            {
                                if (WebTorrentClient.VerboseLogging)
                                    Console.WriteLine($"[WebSeed SendRaw] piece={pieceIndex} offset={offset}: NO pendingReq in wire.Requests (dropped)");
                                return;
                            }

                            await webConn.HandleRequestAsync(pieceIndex, offset, length, (err, buf) =>
                            {
                                try
                                {
                                    if (WebTorrentClient.VerboseLogging)
                                        Console.WriteLine($"[WebSeed respond] piece={pieceIndex} err={(err?.GetType().Name ?? "null")} bytes={(buf?.Length ?? -1)}");
                                    if (buf != null)
                                    {
                                        Interlocked.Add(ref wire._downloadedSinceLastCheck, buf.Length);
                                        wire.Downloaded += buf.Length;
                                    }
                                    wire.Requests.Remove(pendingReq);
                                    pendingReq.Callback(err, buf);
                                }
                                catch (Exception cbEx)
                                {
                                    if (WebTorrentClient.VerboseLogging)
                                        Console.WriteLine($"[WebSeed respond] callback threw: {cbEx}");
                                }
                            });
                        }
                        catch (Exception hrEx)
                        {
                            if (WebTorrentClient.VerboseLogging)
                                Console.WriteLine($"[WebSeed SendRaw] HandleRequest threw: {hrEx}");
                        }
                    });
                }
            }
            catch { }
        };

        _webConns.Add(webConn);
        lock (Wires) Wires.Add(wire);
        CountInvalidHandshakes(wire);

        // Set web seed wire state directly - bypass wire protocol handshake
        wire.PeerHasAll = true;
        wire.PeerChoking = false;
        wire.AmInterested = true;

        OnWire?.Invoke(wire, url);
        if (HasMetadata) OnWireWithMetadata(wire);
    }

    /// <summary>Add a BEP 17 Hoffman-style HTTP seed. Uses ?info_hash=X&amp;piece=N query format.</summary>
    public void AddHttpSeed(string seedUrl)
    {
        if (Destroyed || !HasMetadata || _http == null || string.IsNullOrEmpty(InfoHash)) return;
        if (_webConns.Any(wc => wc.Url == seedUrl)) return;

        var webConn = new WebConn(seedUrl, this, _http);
        var wire = webConn.WireInstance;
        wire.RemoteAddress = seedUrl;

        // BEP 17: intercept request messages and fetch via ?info_hash=X&piece=N&ranges=offset-length
        var infoHashBytes = Convert.FromHexString(InfoHash);
        wire.SendRaw = async (data) =>
        {
            try
            {
                if (data.Length >= 17 && data[4] == 6)
                {
                    int pieceIndex = (data[5] << 24) | (data[6] << 16) | (data[7] << 8) | data[8];
                    int offset = (data[9] << 24) | (data[10] << 16) | (data[11] << 8) | data[12];
                    int length = (data[13] << 24) | (data[14] << 16) | (data[15] << 8) | data[16];

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var pendingReq = wire.Requests.ToArray().FirstOrDefault(r => r.Piece == pieceIndex && r.Offset == offset);
                            if (pendingReq == null) return;

                            // BEP 17 URL: seedUrl?info_hash=XXXX&piece=N&ranges=offset-length
                            var encodedHash = Uri.EscapeDataString(System.Text.Encoding.Latin1.GetString(infoHashBytes));
                            var requestUrl = $"{seedUrl}?info_hash={encodedHash}&piece={pieceIndex}";
                            if (offset > 0 || length < PieceLength)
                                requestUrl += $"&ranges={offset}-{offset + length - 1}";

                            using var cts = new CancellationTokenSource(60_000);
                            var pieceData = await _http!.GetByteArrayAsync(requestUrl, cts.Token);

                            // Extract the requested range from the response
                            byte[] block;
                            if (offset > 0 || pieceData.Length > length)
                            {
                                block = new byte[Math.Min(length, pieceData.Length - offset)];
                                Array.Copy(pieceData, offset, block, 0, block.Length);
                            }
                            else
                            {
                                block = pieceData;
                            }

                            wire.Downloaded += block.Length;
                            Interlocked.Add(ref wire._downloadedSinceLastCheck, block.Length);
                            wire.Requests.Remove(pendingReq);
                            pendingReq.Callback(null, block);
                        }
                        catch (Exception ex)
                        {
                            var pendingReq = wire.Requests.ToArray().FirstOrDefault(r => r.Piece == pieceIndex && r.Offset == offset);
                            if (pendingReq != null)
                            {
                                wire.Requests.Remove(pendingReq);
                                pendingReq.Callback(ex, null);
                            }
                        }
                    });
                }
            }
            catch { }
        };

        _webConns.Add(webConn);
        lock (Wires) Wires.Add(wire);
        CountInvalidHandshakes(wire);

        wire.PeerHasAll = true;
        wire.PeerChoking = false;
        wire.AmInterested = true;

        OnWire?.Invoke(wire, seedUrl);
        if (HasMetadata) OnWireWithMetadata(wire);
    }

    // ========================
    // PIECE SELECTION
    // ========================

    public void Select(int start, int end, int priority = 0, bool isStreamSelection = false)
    {
        // isStreamSelection=true keeps this range a SEPARATE entry (not concatenated into the whole-file
        // selection), so its priority is preserved instead of smeared across every piece — required for a
        // streaming media player's small high-priority tail (moov) request to actually outrank the front.
        bool checkDone;
        lock (_completionLock)
        {
            _selections.Insert(new SelectionItem { From = start, To = end, Priority = priority, IsStreamSelection = isStreamSelection });
            if (isStreamSelection)
                AddStreamSelectionAccounting(start, end);
            else
                RefreshSelectedPieceAccounting();
            var completion = CompletionSnapshot();
            if (completion.selectedVerified < completion.selectedCount ||
                (_selections.Length == 0 && completion.verified < Bitfield.Length))
            {
                Done = false;
                Interlocked.Exchange(ref _onDoneRaised, 0);
            }
            checkDone = !Done;
        }
        if (checkDone) CheckDone();
        UpdatePartialSeedState();
        UpdateWires();
    }

    public void Deselect(int start, int end, bool isStreamSelection = false)
    {
        // Selections.Remove only matches entries whose IsStreamSelection flag equals the item's, so a
        // streaming priority range (added with isStreamSelection: true) is ONLY removed when this is passed
        // true. Default false preserves existing whole-file/regular Deselect callers. Re-run the picker so an
        // abandoned stream's pieces stop being prioritized.
        bool checkDone;
        lock (_completionLock)
        {
            bool hadSelection = !isStreamSelection || _selections.ToArray().Any(s =>
                s.IsStreamSelection && s.From == start && s.To == end);
            _selections.Remove(new SelectionItem { From = start, To = end, IsStreamSelection = isStreamSelection });
            if (isStreamSelection)
            {
                if (hadSelection) RemoveStreamSelectionAccounting(start, end);
            }
            else
            {
                RefreshSelectedPieceAccounting();
            }
            var completion = CompletionSnapshot();
            bool selectedWorkComplete = _selections.Length > 0
                ? completion.selectedVerified == completion.selectedCount
                : completion.verified == Bitfield.Length;
            if (!selectedWorkComplete)
            {
                Done = false;
                Interlocked.Exchange(ref _onDoneRaised, 0);
            }
            checkDone = selectedWorkComplete && !Done;
        }
        if (checkDone) CheckDone();
        UpdatePartialSeedState();
        UpdateWires();
    }

    public void Critical(int start, int end)
    {
        for (int i = start; i <= end; i++)
        {
            lock (_completionLock)
            {
                if (_critical.TryAdd(i, true) && i >= 0 && i < Bitfield.Length && !Bitfield[i])
                {
                    _criticalMissingCount++;
                    Done = false;
                }
            }
        }
        UpdatePartialSeedState();
        // Kick the request loop immediately so read-awaited pieces are fetched now.
        // Real peers self-trigger requests from piece-completion / unchoke events, but a
        // read can mark a piece critical when nothing else is driving UpdateWires (a cold
        // streaming read over a web seed, which has no handshake) - without this the
        // critical piece waits for the next unrelated trigger. (Select() already does this.)
        UpdateWires();
    }

    /// <summary>Diagnostic snapshot of the live piece-selection + critical state (for streaming triage).</summary>
    public string DebugSelectionState()
    {
        var sels = new List<string>();
        for (int i = 0; i < _selections.Length; i++)
        {
            var s = _selections.Get(i);
            if (s != null)
            {
                int h = 0;
                for (int p = s.From; p <= s.To && p < Bitfield.Length; p++) if (Bitfield[p]) h++;
                sels.Add($"[{s.From}-{s.To}:p{s.Priority}:have{h}/{s.To - s.From + 1}]");
            }
        }
        var crit = new List<int>(_critical.Keys);
        crit.Sort();
        int have = 0; for (int i = 0; i < Bitfield.Length; i++) if (Bitfield[i]) have++;
        var last8 = new System.Text.StringBuilder();
        for (int p = Math.Max(0, Bitfield.Length - 8); p < Bitfield.Length; p++) last8.Append(Bitfield[p] ? '1' : '0');
        // Targeted last-piece triage: a partial last piece (e.g. a non-faststart moov ending in it) not
        // downloading even with a healthy swarm -> is it received at all (missing<len), do wires advertise it,
        // and is a web seed (which always has every piece) present to fall back on?
        int lpi = PieceCount - 1;
        var lp = (lpi >= 0 && lpi < Pieces.Length) ? Pieces[lpi] : null;
        var wiresArr = GetWires();
        int wiresWithLast = 0;
        foreach (var w in wiresArr) { try { if (w.PeerHasPiece(lpi)) wiresWithLast++; } catch { } }
        var trackerHosts = new List<string>();
        foreach (var k in TrackerStats.Keys) { try { trackerHosts.Add(new Uri(k).Host); } catch { trackerHosts.Add(k); } }
        var lastInfo = $" lastPiece[{lpi}]:len={(lp != null ? lp.Length : -1)},missing={(lp != null ? lp.Missing : -1)},wiresHave={wiresWithLast}/{wiresArr.Length},webSeeds={WebSeedCount} note='{LastCompletionNote}'" +
            $" peers[att={PeersAttempted},conn={PeersConnected}] trackers={TrackerStats.Count}[{string.Join(",", trackerHosts)}] peerDrops=[{string.Join(" | ", Peer.RecentDrops)}]" +
            $" zc={ZeroCopyPiecesVerified}";
        return $"pieces={Bitfield.Length} have={have} last8={last8} sel={{{string.Join(" ", sels)}}} crit={{{string.Join(",", crit)}}}{lastInfo}";
    }

    // ========================
    // FILE READ (for streaming and download)
    // ========================

    // Ensure a range read's pieces will actually download: select the file's piece range (unless in
    // deselect / inspect mode, where per-piece Critical() drives on-demand fetching) and resume if paused.
    // Shared by the byte[] and Uint8Array readers so both prioritize identically. In deselect mode do NOT
    // select the whole file — Critical() (marked per-piece) + critical-first picking fetch only the pieces a
    // read touches, so structure inspection of a multi-GB checkpoint never pulls weights.
    private void EnsureReadSelection(TorrentFileInfo file)
    {
        if (!_deselect && (Paused || !_selections.Any()))
            Select(file.StartPiece, file.EndPiece, 1);
        if (Paused) Resume();
    }

    // Mark a piece critical (jump the picker queue) and poll until it arrives. Shared on-demand
    // prioritization for range reads — without it a read would block on pieces nobody requested.
    /// <summary>
    /// The bitfield claims a piece the store cannot serve. Forget the claim and re-fetch it, ONCE per read.
    /// </summary>
    /// <remarks>
    /// 🔴 A CACHE ANOTHER PARTY CAN CLEAR MUST NOT BE FATAL WHEN IT IS CLEARED.
    ///
    /// A restored torrent's bitfield is built from what OPFS held AT RESTORE TIME, and OPFS is not ours alone:
    /// the browser evicts origin storage under pressure, the user clears site data, and any other holder of the
    /// same origin can remove the directory. When that happens every restored torrent is instantly lying about
    /// what it holds, and the only symptom used to be an <see cref="InvalidOperationException"/> from the first
    /// read - unrecoverable, for a condition whose correct answer is simply "download it again".
    ///
    /// MEASURED 2026-09-08 (SpawnDev.ILGPU.ML <c>WebTorrent_OpfsReloadPersistence</c>, ~1 run in 3): the test
    /// wipes <c>webtorrent/</c> at the start, but the client had already RESTORED that torrent at startup, and
    /// <c>AddLazyHash</c> dedups on the web-seed URL - so the test got back the restored torrent, complete
    /// bitfield, empty store, directory gone. The store's own report said it plainly once it was asked:
    /// "the store directory DOES NOT EXIST ... this store has written 0 piece(s) since it was created".
    ///
    /// Recovery is bounded: each piece is forgiven at most once per read (<paramref name="recovered"/>), so a
    /// store that genuinely cannot hold the piece still fails loudly instead of looping.
    /// </remarks>
    private bool TryRecoverUnservablePiece(int pieceIdx, HashSet<int> recovered)
    {
        if (pieceIdx < 0 || pieceIdx >= Bitfield.Length) return false;
        if (!recovered.Add(pieceIdx)) return false;          // already given this piece its second chance
        SetPieceVerified(pieceIdx, false);
        Pieces[pieceIdx] = new Piece(PieceLengthAt(pieceIdx));
        Done = false;
        if (Paused) Resume();                                 // a restored torrent is paused; it has to fetch now
        Critical(pieceIdx, pieceIdx);

        // The pieces are not the whole cache entry. If the store was cleared, the companion
        // `_state/{key}.torrent` almost certainly went with it, and without that file a reload cannot restore
        // this torrent at all - it would re-download everything we are about to re-fetch. Re-persisting is
        // idempotent and cheap, and it is queued, so it cannot race the re-fetch.
        if (TorrentFileBytes != null && _client?.AsyncFileSystem != null && !string.IsNullOrEmpty(PersistKey))
            QueuePersist(PersistMetadataAsync);

        OnWarning?.Invoke(
            $"Piece {pieceIdx} was marked available but the store cannot serve it - the cached copy is gone "
            + "(evicted, cleared, or removed by another holder of this origin). Re-fetching it.");
        return true;
    }

    /// <summary>Counters for how much of a read is spent WAITING for pieces rather than reading them.</summary>
    /// <remarks>
    /// 🔴 Added while chasing model-load time. A ranged read calls this per piece; when the piece is absent
    /// it polls. If most of a load's time is here rather than in the store, the fix is a completion signal
    /// rather than a faster disk path.
    /// </remarks>
    public static bool TraceEnsurePiece { get; set; }
    /// <summary>Calls that returned immediately because the piece was present.</summary>
    public static long EnsureImmediate;
    /// <summary>Calls that had to wait for a piece to arrive.</summary>
    public static long EnsureWaited;
    /// <summary>Total milliseconds spent waiting for pieces.</summary>
    public static double EnsureWaitMs;
    /// <summary>Zero the ensure-piece and ranged-read counters.</summary>
    public static void ResetEnsurePieceTiming()
    {
        EnsureImmediate = EnsureWaited = 0;
        EnsureWaitMs = ReadAllocMs = ReadSetupMs = ReadStoreMs = ReadSetMs = ReadTotalMs = 0;
        ReadRangeCalls = 0;
    }

    // ── Ranged-read breakdown ABOVE the chunk store ────────────────────────────────────────────────
    // 🔴 The store was made ~150x faster (2375 MB in 828 ms) and the reported read time barely moved, so
    // the cost is in this wrapper rather than in the disk access it wraps. These say which part.
    /// <summary>Milliseconds allocating the JS result buffer.</summary>
    public static double ReadAllocMs;
    /// <summary>Milliseconds in per-read setup (selection + critical marking).</summary>
    public static double ReadSetupMs;
    /// <summary>Milliseconds inside the chunk store.</summary>
    public static double ReadStoreMs;
    /// <summary>Milliseconds copying each slice into the result buffer.</summary>
    public static double ReadSetMs;
    /// <summary>Milliseconds for the whole ranged read.</summary>
    public static double ReadTotalMs;
    /// <summary>Ranged reads made.</summary>
    public static long ReadRangeCalls;

    private async Task EnsurePieceAsync(int pieceIdx, CancellationToken ct)
    {
        if (pieceIdx < Bitfield.Length && !Bitfield[pieceIdx])
        {
            if (TraceEnsurePiece) EnsureWaited++;
            long _tw = TraceEnsurePiece ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            Critical(pieceIdx, pieceIdx);
            try
            {
                while (!Bitfield[pieceIdx] && !Destroyed)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(100, ct);
                }
            }
            finally
            {
                // Always un-mark Critical, even when the read is CANCELLED (a media element seeking away cancels
                // its prior read). Without the finally, ThrowIfCancellationRequested throws before this line and
                // the piece leaks into _critical forever - the critical-first pass then burns every pass on stale
                // pieces and the sort grows unbounded.
                lock (_completionLock)
                {
                    if (_critical.TryRemove(pieceIdx, out _) && !Bitfield[pieceIdx])
                        _criticalMissingCount--;
                }
                UpdatePartialSeedState();
                if (TraceEnsurePiece)
                    EnsureWaitMs += System.Diagnostics.Stopwatch.GetElapsedTime(_tw).TotalMilliseconds;
            }
            if (Destroyed) throw new OperationCanceledException("Torrent destroyed while waiting for piece");
        }
        else if (TraceEnsurePiece) EnsureImmediate++;
    }

    /// <summary>
    /// Read bytes from a file within the torrent. Assembles data across piece boundaries.
    /// If pieces are not yet downloaded, waits for them (supports streaming while downloading).
    /// Marks needed pieces as critical to prioritize their download.
    /// </summary>
    /// <param name="fileIndex">Index into the Files array.</param>
    /// <param name="offset">Byte offset within the file.</param>
    /// <param name="length">Number of bytes to read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The requested bytes.</returns>
    public async Task<byte[]> ReadFileAsync(int fileIndex, long offset, int length, CancellationToken ct = default)
    {
        if (Files == null || fileIndex < 0 || fileIndex >= Files.Length)
            throw new ArgumentOutOfRangeException(nameof(fileIndex));
        if (_store == null) throw new InvalidOperationException("No chunk store available");

        var file = Files[fileIndex];
        if (offset + length > file.Length)
            length = (int)(file.Length - offset);
        if (length <= 0) return Array.Empty<byte>();

        // Convert file offset to absolute torrent offset
        long absOffset = file.Offset + offset;
        var result = new byte[length];
        int resultPos = 0;
        var recovered = new HashSet<int>();

        EnsureReadSelection(file);

        // Mark the ENTIRE read range critical UP FRONT so its pieces download in PARALLEL. Without this the
        // loop below awaits EnsurePieceAsync one piece at a time (serial), so a multi-piece read - e.g. the
        // tail moov of a non-faststart mp4 spanning several pieces - fetches piece-by-piece and loses the race
        // to a concurrent read's critical pieces (the element's autoplay front read), stalling loadedmetadata
        // on the moov's last piece. Critical() is idempotent + EnsurePieceAsync removes each as it is consumed.
        {
            int firstReadPiece = (int)(absOffset / PieceLength);
            int lastReadPiece = (int)((absOffset + (long)length - 1) / PieceLength);
            if (lastReadPiece > firstReadPiece) Critical(firstReadPiece, lastReadPiece);
        }

        while (resultPos < length)
        {
            ct.ThrowIfCancellationRequested();

            int pieceIdx = (int)(absOffset / PieceLength);
            int pieceOffset = (int)(absOffset % PieceLength);
            int available = PieceLengthAt(pieceIdx) - pieceOffset;
            int toRead = Math.Min(available, length - resultPos);

            await EnsurePieceAsync(pieceIdx, ct);

            if (pieceIdx < Bitfield.Length && Bitfield[pieceIdx])
            {
                var data = await _store.GetAsync(pieceIdx, pieceOffset, toRead);
                if (data != null)
                {
                    Array.Copy(data, 0, result, resultPos, data.Length);
                    resultPos += data.Length;
                    absOffset += data.Length;
                    continue;
                }
            }

            // 🔴 THE BITFIELD AND THE STORE DISAGREE. Say WHICH, and what the store actually holds - this
            // was a bare "shouldn't happen" and it cost a real investigation. The usual cause is a piece
            // file that EXISTS but is EMPTY: restore marks the bitfield from an existence check while the
            // read path needs bytes. AsyncFSChunkStore.PieceExistsAsync now checks SIZE for exactly that
            // reason, so reaching here again means something new.
            if (TryRecoverUnservablePiece(pieceIdx, recovered)) continue;   // cache gone - fetch it again

            var storeState = _store is Storage.IJSChunkStore afsDiag
                ? await afsDiag.DescribePieceAsync(pieceIdx, ct)
                : $"store is {_store?.GetType().Name ?? "null"} (no description available)";
            throw new InvalidOperationException(
                $"Piece {pieceIdx} is marked verified in the bitfield but the store cannot serve it "
                + $"(wanted offset {pieceOffset}, {toRead} bytes), and re-fetching it did not help. "
                + $"Store says: {storeState}");
        }

        return result;
    }

    /// <summary>
    /// Read a byte range from a file as a JS <c>Uint8Array</c>, staying in JS memory (no .NET
    /// <c>byte[]</c> hop) when the chunk store is OPFS-backed. Selects + prioritizes (Critical) the needed
    /// pieces exactly like <see cref="ReadFileAsync(int,long,int,CancellationToken)"/>, so the read is
    /// fulfilled on demand. Intended for zero-copy GPU upload (<c>writeBuffer</c>) — the bytes never leave JS.
    /// </summary>
    public async Task<SpawnDev.SpawnJS.JSObjects.Uint8Array> ReadFileUint8ArrayAsync(int fileIndex, long offset, int length, CancellationToken ct = default)
    {
        // Returns a JS Uint8Array (for zero-copy browser GPU upload), so it needs a JS runtime.
        // Desktop has none — use ReadFileAsync (byte[]) there instead. Fail fast with a clear message
        // rather than a cryptic JS-object-creation error.
        if (!OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException(
                "ReadFileUint8ArrayAsync returns a JS Uint8Array and requires a browser runtime; use ReadFileAsync on desktop.");
        if (Files == null || fileIndex < 0 || fileIndex >= Files.Length)
            throw new ArgumentOutOfRangeException(nameof(fileIndex));
        if (_store == null) throw new InvalidOperationException("No chunk store available");

        var file = Files[fileIndex];
        if (offset + length > file.Length)
            length = (int)(file.Length - offset);
        if (length <= 0) return new SpawnDev.SpawnJS.JSObjects.Uint8Array(0);

        long absOffset = file.Offset + offset;
        long _tTotal = TraceEnsurePiece ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        long _tAlloc = TraceEnsurePiece ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var result = new SpawnDev.SpawnJS.JSObjects.Uint8Array(length);            // JS-side result buffer
        if (TraceEnsurePiece) ReadAllocMs += System.Diagnostics.Stopwatch.GetElapsedTime(_tAlloc).TotalMilliseconds;
        int resultPos = 0;
        // Zero-copy JS path only when the store is OPFS-backed and can hand back Uint8Arrays.
        var opfs = _store as Storage.IJSChunkStore;
        bool jsPath = opfs != null && opfs.SupportsUint8Array;
        var recovered = new HashSet<int>();

        long _tSetup = TraceEnsurePiece ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        EnsureReadSelection(file);

        // Mark the ENTIRE read range critical UP FRONT so its pieces download in PARALLEL. Without this the
        // loop below awaits EnsurePieceAsync one piece at a time (serial), so a multi-piece read - e.g. the
        // tail moov of a non-faststart mp4 spanning several pieces - fetches piece-by-piece and loses the race
        // to a concurrent read's critical pieces (the element's autoplay front read), stalling loadedmetadata
        // on the moov's last piece. Critical() is idempotent + EnsurePieceAsync removes each as it is consumed.
        {
            int firstReadPiece = (int)(absOffset / PieceLength);
            int lastReadPiece = (int)((absOffset + (long)length - 1) / PieceLength);
            if (lastReadPiece > firstReadPiece) Critical(firstReadPiece, lastReadPiece);
        }
        if (TraceEnsurePiece) ReadSetupMs += System.Diagnostics.Stopwatch.GetElapsedTime(_tSetup).TotalMilliseconds;

        while (resultPos < length)
        {
            ct.ThrowIfCancellationRequested();

            int pieceIdx = (int)(absOffset / PieceLength);
            int pieceOffset = (int)(absOffset % PieceLength);
            int available = PieceLengthAt(pieceIdx) - pieceOffset;
            int toRead = Math.Min(available, length - resultPos);

            await EnsurePieceAsync(pieceIdx, ct);

            if (pieceIdx < Bitfield.Length && Bitfield[pieceIdx])
            {
                if (jsPath)
                {
                    // Read ONLY the needed sub-range directly from the OPFS file (File.slice → ArrayBuffer),
                    // never the whole piece — memory-bounded, and the bytes stay JS-side (zero-copy).
                    long _tStore = TraceEnsurePiece ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    using var slice = await opfs!.GetUint8ArrayAsync(pieceIdx, pieceOffset, toRead, ct);
                    if (TraceEnsurePiece) ReadStoreMs += System.Diagnostics.Stopwatch.GetElapsedTime(_tStore).TotalMilliseconds;
                    if (slice != null)
                    {
                        int got = (int)slice.Length;
                        long _tSet = TraceEnsurePiece ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        result.Set(slice, resultPos);
                        if (TraceEnsurePiece) ReadSetMs += System.Diagnostics.Stopwatch.GetElapsedTime(_tSet).TotalMilliseconds;
                        resultPos += got;
                        absOffset += got;
                        continue;
                    }
                }
                else
                {
                    // Desktop / non-OPFS fallback: read .NET bytes and copy them into the JS buffer.
                    // (No zero-copy win here, but desktop isn't feeding a browser GPU anyway.)
                    var data = await _store.GetAsync(pieceIdx, pieceOffset, toRead);
                    if (data != null)
                    {
                        result.Set(data, resultPos);
                        resultPos += data.Length;
                        absOffset += data.Length;
                        continue;
                    }
                }
            }

            // The cached copy can be gone (OPFS eviction, cleared site data, another holder removing the
            // directory). Forget the claim and fetch it again - ONCE per piece per read. The result buffer
            // has to survive that, so its Dispose stays BELOW the recovery attempt.
            if (TryRecoverUnservablePiece(pieceIdx, recovered)) continue;

            result.Dispose();
            // 🔴 THE BITFIELD AND THE STORE DISAGREE. Say WHICH, and what the store actually holds - this
            // was a bare "shouldn't happen" and it cost a real investigation. The usual cause is a piece
            // file that EXISTS but is EMPTY: restore marks the bitfield from an existence check while the
            // read path needs bytes. AsyncFSChunkStore.PieceExistsAsync now checks SIZE for exactly that
            // reason, so reaching here again means something new.
            var storeState = _store is Storage.IJSChunkStore afsDiag
                ? await afsDiag.DescribePieceAsync(pieceIdx, ct)
                : $"store is {_store?.GetType().Name ?? "null"} (no description available)";
            throw new InvalidOperationException(
                $"Piece {pieceIdx} is marked verified in the bitfield but the store cannot serve it "
                + $"(wanted offset {pieceOffset}, {toRead} bytes), and re-fetching it did not help. "
                + $"Store says: {storeState}");
        }

        if (TraceEnsurePiece)
        {
            ReadTotalMs += System.Diagnostics.Stopwatch.GetElapsedTime(_tTotal).TotalMilliseconds;
            ReadRangeCalls++;
        }
        return result;
    }

    /// <summary>
    /// Read the entire file data.
    /// </summary>
    public async Task<byte[]> ReadFileAsync(int fileIndex, CancellationToken ct = default)
    {
        if (Files == null || fileIndex < 0 || fileIndex >= Files.Length)
            throw new ArgumentOutOfRangeException(nameof(fileIndex));
        return await ReadFileAsync(fileIndex, 0, (int)Files[fileIndex].Length, ct);
    }

    // ========================
    // PAUSE / RESUME
    // ========================

    public void Pause()
    {
        Paused = true;
        UpdatePartialSeedState();
        // Choke all wires so peers stop sending blocks, cancel outstanding requests
        foreach (var wire in GetWires())
        {
            wire.Choke();
            foreach (var req in wire.Requests.ToArray())
                wire.Cancel(req.Piece, req.Offset, req.Length);
        }
        QueuePersist(PersistStateAsync); // tracked: WhenPersistedAsync covers it, so a reload cannot lose a pause
    }

    public void Resume()
    {
        Paused = false;
        StorageQuotaExceeded = false;   // a resume is the app's signal it freed storage / wants to retry
        _zcSpanStrikes.Clear();         // give every span a fresh retry budget after a pause
        // A torrent restored paused never ran SetMetadata's default-select (that's gated on !Paused), so it has no
        // selections and UpdateWires would request nothing. Select all remaining pieces now so resume actually
        // downloads. (No-op when already selected, deselect-mode, or complete.)
        if (!_deselect && Pieces.Length > 0 && CompletionSnapshot().verified < Bitfield.Length && _selections.Length == 0)
        {
            _selections.Insert(new SelectionItem { From = 0, To = Pieces.Length - 1, Priority = 0 });
            Done = false;
        }
        RefreshSelectedPieceAccounting();
        UpdatePartialSeedState();
        UpdateWires();
        QueuePersist(PersistStateAsync); // tracked: WhenPersistedAsync covers it, so a reload cannot lose a pause
    }

    // ========================
    // DESTROY
    // ========================

    /// <summary>Ends the torrent. When this completes, nothing of it writes to storage any more, also for a caller that was not the first.</summary>
    public async ValueTask DisposeAsync()
    {
        TaskCompletionSource ended;
        bool first;
        lock (_storeLock)
        {
            first = _disposed == null;
            ended = _disposed ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        if (!first) { await ended.Task; return; }
        try { await DisposeOnceAsync(); }
        finally { ended.TrySetResult(); }
    }

    private async Task DisposeOnceAsync()
    {
        Destroyed = true;
        lock (_partialSeedLock)
        {
            _partialSeedTimer?.Dispose();
            _partialSeedTimer = null;
        }
        // 🔴 FLUSH THE CACHE BEFORE TEARING DOWN, or disposing ABANDONS it.
        //
        // Persistence is issued asynchronously when metadata arrives and again when a Lazy-Hash torrent
        // finalizes. Nothing here waited for it, so a client disposed shortly after a download - which is
        // exactly what a page reload, and every test that models one, does - could drop the write on the
        // floor. The next restore then finds NO FILE and re-downloads the whole model, with nothing
        // anywhere explaining why.
        //
        // ⚠️ MEASURED 2026-09-08: this is the third and last failure mode of the OPFS reload lifecycle,
        // and the one the new store diagnostic finally named -
        //   "Piece 0 is marked verified in the bitfield but the store cannot serve it.
        //    Store says: no file at webtorrent/<key>/piece_0"
        // Not a short file and not a stale handle: never written at all.
        //
        // Best-effort and bounded - disposal must not hang on a wedged file system.
        try { await WhenPersistedAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (Exception ex) { Console.WriteLine($"[Torrent] dispose: persistence did not flush: {ex.Message}"); }

        // Timer.Dispose() does NOT wait for in-flight callbacks. Rechoke iterates
        // Wires in a LINQ OrderBy; if a callback is mid-iteration when the Wires
        // collection is cleared below, it dereferences a null wire and NREs on
        // the thread-pool — crashing the testhost during back-to-back test teardown.
        // DisposeAsync drains in-flight callbacks first.
        _speedTimer?.Dispose();
        _noPeersTimer?.Dispose();
        if (_rechokeTimer != null) await _rechokeTimer.DisposeAsync();
        _rarityMap?.Destroy();

        if (_discovery != null)
        {
            try { await _discovery.StopAsync(); } catch { }
            await _discovery.DisposeAsync();
        }

        foreach (var peer in _peers.Values.ToArray()) peer.Destroy();
        _peers.Clear();

        foreach (var wc in _webConns) await wc.DisposeAsync();
        _webConns.Clear();

        foreach (var wire in GetWires()) wire.Destroy();
        lock (Wires) Wires.Clear();

        // 🔴 STOP WRITING TO STORAGE, THEN CLOSE IT. Nothing here stopped the unpack or disposed the store, so a
        // torrent removed mid-unpack went on copying into its content root after RemoveAsync had deleted it, and
        // re-created every file. Bounded like the persistence flush above.
        _lifetimeCts.Cancel();
        try { await UnpackTask.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Console.WriteLine($"[Torrent] dispose: unpack did not stop: {ex.Message}"); }
        catch (OperationCanceledException) { }
        try
        {
            await CloseStoreAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await WhenPersistedAsync().WaitAsync(TimeSpan.FromSeconds(30)); // what was queued since the wait above
        }
        catch (Exception ex) { Console.WriteLine($"[Torrent] dispose: a write to storage did not end: {ex.Message}"); }
        if (_store != null)
        {
            try { await _store.DisposeAsync(); } catch { }
        }
    }

    // ========================
    // HELPERS
    // ========================

    private static byte[] Base32Decode(string input)
    {
        input = input.ToUpperInvariant();
        var output = new byte[input.Length * 5 / 8];
        int bitIndex = 0, inputIndex = 0;
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        while (inputIndex < input.Length)
        {
            int byteIndex = bitIndex / 8, bitOffset = bitIndex % 8;
            int val = alphabet.IndexOf(input[inputIndex]);
            if (val < 0) { inputIndex++; continue; }
            if (bitOffset <= 3) { if (byteIndex < output.Length) output[byteIndex] |= (byte)(val << (3 - bitOffset)); }
            else
            {
                if (byteIndex < output.Length) output[byteIndex] |= (byte)(val >> (bitOffset - 3));
                if (byteIndex + 1 < output.Length) output[byteIndex + 1] |= (byte)(val << (11 - bitOffset));
            }
            bitIndex += 5; inputIndex++;
        }
        return output;
    }
}

/// <summary>File info within a torrent.</summary>
public class TorrentFileInfo
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public long Length { get; set; }
    public long Offset { get; set; }

    /// <summary>MIME type (derived from file extension).</summary>
    public string Type => MimeTypes.GetMimeType(Name);

    /// <summary>Reference to parent torrent for computing per-file progress.</summary>
    internal Torrent? Torrent { get; set; }

    /// <summary>First piece index that contains data for this file.</summary>
    public int StartPiece => Torrent?.PieceLength > 0 ? (int)(Offset / Torrent.PieceLength) : 0;

    /// <summary>Last piece index that contains data for this file.</summary>
    public int EndPiece => Torrent?.PieceLength > 0 ? (int)((Offset + Length - 1) / Torrent.PieceLength) : 0;

    /// <summary>Bytes downloaded for this file.</summary>
    public long Downloaded
    {
        get
        {
            if (Torrent == null || Torrent.Bitfield.Length == 0) return 0;
            long dl = 0;
            for (int i = StartPiece; i <= EndPiece && i < Torrent.Bitfield.Length; i++)
            {
                if (!Torrent.Bitfield[i]) continue;
                int pieceSize = Torrent.PieceLengthAt(i);
                long pieceStart = (long)i * Torrent.PieceLength;
                long overlapStart = Math.Max(pieceStart, Offset);
                long overlapEnd = Math.Min(pieceStart + pieceSize, Offset + Length);
                if (overlapEnd > overlapStart) dl += overlapEnd - overlapStart;
            }
            return dl;
        }
    }

    /// <summary>Download progress for this file (0.0 to 1.0).</summary>
    public double Progress => Length > 0 ? (double)Downloaded / Length : 0;

    /// <summary>Whether this file is fully downloaded.</summary>
    public bool Done => Length > 0 && Downloaded >= Length;

    /// <summary>Select this file for download.</summary>
    public void Select() => Torrent?.Select(StartPiece, EndPiece, 1);

    /// <summary>Deselect this file from download.</summary>
    public void Deselect() => Torrent?.Deselect(StartPiece, EndPiece);

    /// <summary>
    /// Get the streaming URL for this file (served by the service worker).
    /// Point a video/audio/img element's src at this URL for streaming with seeking.
    /// Pieces download on demand as the media plays.
    /// </summary>
    public string? StreamURL => Torrent != null ? ServiceWorkerStreamHandler.GetStreamUrl(Torrent, this) : null;

    /// <summary>
    /// Set the src of an HTML media element to this file's streaming URL.
    /// Supports streaming, seeking, and all browser codecs.
    /// Pieces download on demand as the media plays.
    /// </summary>
    public void StreamTo(SpawnDev.SpawnJS.JSObjects.HTMLMediaElement elem)
    {
        var url = StreamURL;
        if (url != null) elem.Src = url;
    }

    /// <summary>
    /// Get the entire file as a byte array. Blocks until all pieces are downloaded.
    /// For streaming, use StreamURL or CreateReadStream() instead.
    /// </summary>
    public Task<byte[]> GetArrayBufferAsync(CancellationToken ct = default)
        => Torrent?.ReadFileAsync(Array.IndexOf(Torrent.Files!, this), 0, (int)Length, ct)
           ?? Task.FromResult(Array.Empty<byte>());

    /// <summary>
    /// Read a byte range from this file. Waits for needed pieces to download.
    /// Works during active download — pieces are fetched on demand.
    /// </summary>
    public Task<byte[]> ReadAsync(long offset, int length, CancellationToken ct = default)
        => Torrent?.ReadFileAsync(Array.IndexOf(Torrent.Files!, this), offset, length, ct)
           ?? Task.FromResult(Array.Empty<byte>());

    /// <summary>
    /// Read a byte range as a JS <c>Uint8Array</c> — stays in JS memory on OPFS-backed stores (no .NET
    /// <c>byte[]</c> hop). Selects + prioritizes the needed pieces like <see cref="ReadAsync"/>. Ideal for
    /// zero-copy GPU upload (<c>writeBuffer</c>): read a weight range, hand the Uint8Array straight to the GPU.
    /// </summary>
    public Task<SpawnDev.SpawnJS.JSObjects.Uint8Array> ReadUint8ArrayAsync(long offset, int length, CancellationToken ct = default)
        => Torrent?.ReadFileUint8ArrayAsync(Array.IndexOf(Torrent.Files!, this), offset, length, ct)
           ?? Task.FromResult(new SpawnDev.SpawnJS.JSObjects.Uint8Array(0));

    /// <summary>
    /// Get a seekable .NET Stream for this file. Pieces download on demand as the
    /// stream is read. Works on both desktop and browser. Use like any System.IO.Stream.
    /// </summary>
    public Stream CreateReadStream(long start = 0) => new TorrentReadStream(this, start);

    /// <summary>Alias for Length (matches JS WebTorrent file.size).</summary>
    public long Size => Length;

    /// <summary>
    /// Get the file as a JS Blob. In browser with OPFS, uses zero-copy Uint8Array path
    /// (data stays in JS land, no .NET→JS round-trip). On desktop, falls back to byte[].
    /// The caller owns the Blob and must dispose it.
    /// </summary>
    public async Task<SpawnDev.SpawnJS.JSObjects.Blob?> BlobAsync(CancellationToken ct = default)
    {
        if (Torrent == null || !Done) return null;

        // Try zero-copy path: assemble Blob from Uint8Array pieces directly in JS
        if (Torrent._store is Storage.IJSChunkStore opfsStore && opfsStore.SupportsUint8Array)
        {
            var parts = new List<SpawnDev.SpawnJS.JSObjects.Uint8Array>();
            try
            {
                for (int i = StartPiece; i <= EndPiece; i++)
                {
                    var uint8 = await opfsStore.GetUint8ArrayAsync(i, ct);
                    if (uint8 == null) { DisposeParts(parts); return null; }

                    // Trim to file boundaries for first/last piece
                    if (i == StartPiece || i == EndPiece)
                    {
                        long pieceStart = (long)i * Torrent.PieceLength;
                        int sliceStart = i == StartPiece ? (int)(Offset - pieceStart) : 0;
                        int sliceEnd = i == EndPiece ? (int)(Offset + Length - pieceStart) : (int)uint8.Length;
                        if (sliceStart > 0 || sliceEnd < uint8.Length)
                        {
                            var sliced = uint8.Slice(sliceStart, sliceEnd);
                            uint8.Dispose();
                            uint8 = sliced;
                        }
                    }
                    parts.Add(uint8);
                }

                // Build the Blob DIRECTLY from the JS Uint8Array parts. The JS Blob constructor accepts
                // ArrayBufferView (TypedArray) parts, so the pieces are concatenated in JS and the bytes
                // NEVER enter the .NET/WASM heap — the genuine zero-copy this method always claimed.
                // (Previously it called ReadBytes() to pull every Uint8Array into a .NET byte[] and then
                // shipped the byte[][] back to JS to build the Blob — a full JS->.NET->JS round-trip.)
                var blob = new SpawnDev.SpawnJS.JSObjects.Blob(
                    parts,
                    new SpawnDev.SpawnJS.JSObjects.BlobOptions { Type = Type });
                return blob;
            }
            finally
            {
                DisposeParts(parts);
            }
        }

        // Fallback: read full file as byte[], create Blob from that
        var data = await GetArrayBufferAsync(ct);
        return new SpawnDev.SpawnJS.JSObjects.Blob(
            new[] { data },
            new SpawnDev.SpawnJS.JSObjects.BlobOptions { Type = Type });
    }

    private static void DisposeParts(List<SpawnDev.SpawnJS.JSObjects.Uint8Array> parts)
    {
        foreach (var p in parts) p.Dispose();
        parts.Clear();
    }

    /// <summary>Check if a piece index contains data from this file.</summary>
    public bool Includes(int pieceIndex) => pieceIndex >= StartPiece && pieceIndex <= EndPiece;

    /// <summary>
    /// Get a seekable .NET Stream for a range of this file.
    /// Pieces download on demand as the stream is read.
    /// </summary>
    public Stream CreateReadStream(long start, long end)
    {
        return new TorrentReadStream(this, start, end);
    }

    /// <summary>
    /// Get a byte range as ArrayBuffer (byte[]). Waits for needed pieces.
    /// Matches JS file.arrayBuffer({start, end}).
    /// </summary>
    public Task<byte[]> ArrayBufferAsync(long start = 0, long end = -1, CancellationToken ct = default)
    {
        if (end < 0) end = Length - 1;
        return ReadAsync(start, (int)(end - start + 1), ct);
    }

    /// <summary>
    /// Async enumerable for streaming file data in chunks.
    /// Pieces download on demand. Matches JS file[Symbol.asyncIterator].
    /// </summary>
    public async IAsyncEnumerable<byte[]> StreamAsync(long start = 0, long end = -1, int chunkSize = 65536,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (end < 0) end = Length - 1;
        long pos = start;
        while (pos <= end)
        {
            ct.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(chunkSize, end - pos + 1);
            var chunk = await ReadAsync(pos, toRead, ct);
            if (chunk.Length == 0) break;
            yield return chunk;
            pos += chunk.Length;
        }
    }

    // Events
    public event Action? OnDone;
    internal void CheckDone() { if (Done) OnDone?.Invoke(); }
}

/// <summary>Simple MIME type lookup from file extension.</summary>
internal static class MimeTypes
{
    private static readonly Dictionary<string, string> _types = new(StringComparer.OrdinalIgnoreCase)
    {
        { ".mp4", "video/mp4" }, { ".webm", "video/webm" }, { ".mkv", "video/x-matroska" },
        { ".avi", "video/x-msvideo" }, { ".mov", "video/quicktime" },
        { ".mp3", "audio/mpeg" }, { ".ogg", "audio/ogg" }, { ".flac", "audio/flac" },
        { ".wav", "audio/wav" }, { ".aac", "audio/aac" },
        { ".jpg", "image/jpeg" }, { ".jpeg", "image/jpeg" }, { ".png", "image/png" },
        { ".gif", "image/gif" }, { ".webp", "image/webp" }, { ".svg", "image/svg+xml" },
        { ".pdf", "application/pdf" }, { ".zip", "application/zip" },
        { ".txt", "text/plain" }, { ".html", "text/html" }, { ".css", "text/css" },
        { ".js", "text/javascript" }, { ".json", "application/json" },
        { ".onnx", "application/octet-stream" }, { ".bin", "application/octet-stream" },
        { ".torrent", "application/x-bittorrent" },
    };

    public static string GetMimeType(string fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName);
        return _types.TryGetValue(ext, out var type) ? type : "application/octet-stream";
    }
}

/// <summary>State of a WebSocket tracker's connection, from <see cref="Torrent.GetTrackerConnectionState"/>.</summary>
public enum TrackerConnectionState
{
    /// <summary>Not a WebSocket tracker, or discovery has not started.</summary>
    Unknown,
    /// <summary>The first connection attempt is still in progress.</summary>
    Connecting,
    /// <summary>The socket is open.</summary>
    Connected,
    /// <summary>The last attempt failed or the socket dropped; it is retried with a growing delay.</summary>
    Unreachable,
}

/// <summary>Parsed torrent metadata.</summary>
public class TorrentMetadata
{
    public string InfoHash { get; set; } = "";
    public string Name { get; set; } = "";
    public int PieceLength { get; set; }
    public int PieceCount { get; set; }
    public long TotalLength { get; set; }
    public bool IsPrivate { get; set; }
    public byte[][] PieceHashes { get; set; } = Array.Empty<byte[]>();
    public TorrentFileInfo[] Files { get; set; } = Array.Empty<TorrentFileInfo>();
    public string[]? UrlList { get; set; }
    /// <summary>BEP 17 Hoffman-style HTTP seed URLs (httpseeds key in .torrent).</summary>
    public string[]? HttpSeeds { get; set; }
    public string[]? AnnounceUrls { get; set; }
    /// <summary>Raw bencoded info dictionary bytes (for computing info hash without re-encoding).</summary>
    public byte[]? InfoDictBytes { get; set; }
    /// <summary>Original raw .torrent file bytes (for export/re-distribution).</summary>
    public byte[]? OriginalTorrentBytes { get; set; }

    /// <summary>True when this came from a bare info dict (peers, BEP 9): <see cref="OriginalTorrentBytes"/> then has no trackers or web seeds.</summary>
    internal bool IsInfoDictOnly { get; set; }

    /// <summary>A v2-only torrent whose metadata came from a peer: the hashes of its pieces are still to be asked for.</summary>
    internal bool NeedsPieceLayers { get; set; }

    /// <summary>
    /// In a hybrid torrent, the length of the content as v1 clients see it, with the padding between the files; 0 in every other torrent.
    /// </summary>
    internal long V1Length { get; set; }
    /// <summary>Creator identification string.</summary>
    public string? CreatedBy { get; set; }
    /// <summary>Torrent creation timestamp.</summary>
    public DateTimeOffset? CreationDate { get; set; }
    /// <summary>Comment embedded in .torrent file.</summary>
    public string? Comment { get; set; }

    /// <summary>
    /// Piece hash algorithm derived from <see cref="PieceHashes"/>. 32-byte hashes are
    /// SHA-256 (BEP 52 Phase 1 compatibility); 20-byte hashes are classic v1 SHA-1.
    /// Returns <c>"SHA-256"</c>, <c>"SHA-1"</c>, or <c>null</c> when pieces haven't
    /// been parsed yet.
    /// </summary>
    public string? PieceHashAlgorithm => PieceHashes.Length == 0 ? null
        : PieceHashes[0].Length == 32 ? "SHA-256"
        : PieceHashes[0].Length == 20 ? "SHA-1"
        : null;

    /// <summary>
    /// BEP 52 torrent meta version. <c>0</c> means this torrent does not carry a
    /// <c>meta version</c> key (classic v1); <c>2</c> means the info dict is BEP 52
    /// v2-shaped (has <c>file tree</c>, <c>piece layers</c>, SHA-256 info hash). A
    /// hybrid v1+v2 torrent reports <c>2</c> and also populates <see cref="InfoHash"/>
    /// with the v1 SHA-1 infohash while <see cref="V2InfoHash"/> carries the v2 SHA-256.
    /// </summary>
    public int MetaVersion { get; set; }

    /// <summary>
    /// BEP 52 v2 info hash: lowercase hex of SHA-256 of the info dictionary bytes.
    /// Empty for v1-only torrents. For v2-only torrents, <see cref="InfoHash"/> will
    /// be empty string and this field carries the canonical identity. For hybrid
    /// torrents both are populated.
    /// </summary>
    public string V2InfoHash { get; set; } = "";

    /// <summary>
    /// BEP 52 per-file Merkle roots at the piece layer. One 32-byte root per file in
    /// the same order as <see cref="Files"/>. Empty for v1-only torrents.
    /// </summary>
    public byte[][] FileRoots { get; set; } = Array.Empty<byte[]>();

    /// <summary>
    /// Same semantics as <see cref="Torrent.WireInfoHashHex"/>: v1 hash when present
    /// (v1-only or hybrid), else the first 20 bytes of the v2 SHA-256 hash (pure v2).
    /// Used as the canonical 40-char hex identity for OPFS persistence paths so that
    /// pure-v2 torrents get a stable non-empty directory.
    /// </summary>
    public string WireInfoHashHex
    {
        get
        {
            if (!string.IsNullOrEmpty(InfoHash)) return InfoHash;
            if (!string.IsNullOrEmpty(V2InfoHash) && V2InfoHash.Length >= 40)
                return V2InfoHash[..40].ToLowerInvariant();
            return "";
        }
    }

    /// <summary>
    /// BEP 52 <c>piece layers</c> dict. Keys are per-file root hashes (32 bytes) for
    /// files whose length exceeds <see cref="PieceLength"/>; values are the concatenated
    /// piece-layer hashes for that file (one 32-byte entry per piece). Files smaller
    /// than or equal to the piece size do not appear here - their root equals their
    /// single piece-layer hash. Empty for v1-only torrents.
    /// </summary>
    public Dictionary<byte[], byte[]> PieceLayers { get; set; } = new Dictionary<byte[], byte[]>(ByteArrayEqualityComparer.Instance);
}

/// <summary>
/// Byte-array equality + hash comparer for use as dictionary keys where the keys are
/// raw binary data (e.g. SHA-256 piece-layer roots per BEP 52). Provides
/// content-based equality; the default reference equality on byte[] is useless here.
/// </summary>
public sealed class ByteArrayEqualityComparer : IEqualityComparer<byte[]>
{
    public static readonly ByteArrayEqualityComparer Instance = new();

    public bool Equals(byte[]? x, byte[]? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null) return false;
        return x.AsSpan().SequenceEqual(y);
    }

    public int GetHashCode(byte[] obj)
    {
        if (obj is null) return 0;
        // FNV-1a 32-bit hash over all bytes - stable across process runs (unlike
        // HashCode.Combine on a long array which hashes structure, not content).
        unchecked
        {
            uint hash = 2166136261u;
            foreach (var b in obj)
            {
                hash = (hash ^ b) * 16777619u;
            }
            return (int)hash;
        }
    }
}
