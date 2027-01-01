using System.Security.Cryptography;
using System.Text;
using SpawnDev.SpawnJS.Cryptography;

namespace SpawnDev.WebTorrent;

/// <summary>
/// WebTorrent client — manages torrents, peer connections, and trackers.
/// Direct 1:1 port of webtorrent/index.js.
/// </summary>
public class WebTorrentClient : IAsyncDisposable
{
    // ========================
    // CONSTANTS (match JS exactly)
    // ========================
    public const int DefaultMaxConns = 55;

    /// <summary>
    /// Default WSS trackers merged into every torrent for peer discovery.
    /// openwebtorrent is the most reliable public WSS tracker observed; tracker.webtorrent.dev
    /// is fickle and blocks some origins so it is not included by default.
    /// Configurable via WebTorrentClientOptions.DefaultTrackers. Set to empty array to disable.
    /// </summary>
    public string[] DefaultTrackers { get; set; } = new[]
    {
        "wss://tracker.openwebtorrent.com",
        "wss://hub.spawndev.com:44365/announce",
    };

    /// <summary>
    /// Version prefix for peer ID. WebTorrent uses Azureus-style:
    /// -WW0102- followed by random bytes.
    /// </summary>
    private const string VersionPrefix = "-WW0208-";

    // ========================
    // CONFIGURATION
    // ========================

    /// <summary>Peer ID as hex string (40 chars).</summary>
    public string PeerId { get; }

    /// <summary>Peer ID as 20 bytes.</summary>
    public byte[] PeerIdBuffer { get; }

    /// <summary>Max peer connections across all torrents.</summary>
    public int MaxConns { get; set; } = DefaultMaxConns;

    /// <summary>Enable web seeds (BEP 19). Default true.</summary>
    public bool EnableWebSeeds { get; set; } = true;

    /// <summary>Is the client destroyed?</summary>
    public bool Destroyed { get; private set; }

    /// <summary>Is the client ready?</summary>
    public bool Ready { get; private set; }

    /// <summary>Active torrents.</summary>
    public List<Torrent> Torrents { get; } = new();

    /// <summary>Aggregate download speed across all torrents (bytes/sec).</summary>
    public double DownloadSpeed => Torrents.Sum(t => t.DownloadSpeed);

    /// <summary>Aggregate upload speed across all torrents (bytes/sec).</summary>
    public double UploadSpeed => Torrents.Sum(t => t.UploadSpeed);

    /// <summary>Aggregate download progress across all active torrents (0.0 to 1.0).</summary>
    public double Progress
    {
        get
        {
            var total = Torrents.Sum(t => t.Length);
            return total > 0 ? Torrents.Sum(t => (double)t.Downloaded) / total : 0;
        }
    }

    /// <summary>Aggregate seed ratio (uploaded / downloaded).</summary>
    public double Ratio
    {
        get
        {
            var dl = Torrents.Sum(t => t.Downloaded);
            return dl > 0 ? Torrents.Sum(t => t.Uploaded) / (double)dl : 0;
        }
    }

    /// <summary>Verbose logging flag — gate all Console output behind this.</summary>
    public static bool VerboseLogging { get; set; }

    // ICE servers for WebRTC
    public string[] IceServers { get; set; } = SimplePeer.DefaultIceServers;

    /// <summary>See <see cref="WebTorrentClientOptions.UseTrackerTurnCredentials"/>.</summary>
    public bool UseTrackerTurnCredentials { get; set; }

    /// <summary>See <see cref="WebTorrentClientOptions.IceTransportPolicy"/>.</summary>
    public string? IceTransportPolicy { get; set; }

    // WebSocket trackers whose issued TURN credentials go into every new RtcPeer (UseTrackerTurnCredentials).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<WebSocketTracker, byte> _turnTrackers = new();

    internal void RegisterTurnTrackers(IEnumerable<WebSocketTracker> trackers)
    {
        if (!UseTrackerTurnCredentials) return;
        foreach (var t in trackers) _turnTrackers.TryAdd(t, 0);
    }

    /// <summary>
    /// <see cref="GetIceServerConfigs"/>, waiting first - only while NO tracker has issued TURN credentials yet - for a request
    /// still in flight (at most 10 s), so a peer created while the credentials are on their way still gets them.
    /// </summary>
    /// <remarks>
    /// 🔴 ONE RELAY IS ENOUGH. This used to wait for EVERY tracker's request to finish. A torrent that lists a tracker without
    /// the turn_credentials extension (tracker.openwebtorrent.com ignores it and never answers) then held every new peer for the
    /// full 10 s, even with the hub's credentials already in hand: measured 2026-12-14, 10.5 s from discovery to the first
    /// peer in the demo. Now the wait ends at the first credentials, and is skipped once any tracker has issued them.
    /// </remarks>
    public async Task<SpawnDev.RTC.RTCIceServerConfig[]> GetIceServerConfigsAsync()
    {
        bool HaveAny() => _turnTrackers.Keys.Any(t => !t.Destroyed && t.TurnCredentials != null);
        if (!HaveAny())
        {
            var remaining = _turnTrackers.Keys.Select(t => t.TurnCredentialsRequest)
                .Where(r => r is { IsCompleted: false }).Cast<Task>().ToList();
            var deadline = Task.Delay(10_000);
            while (remaining.Count > 0 && !HaveAny())
            {
                var finished = await Task.WhenAny(remaining.Append(deadline)).ConfigureAwait(false);
                if (finished == deadline) break;
                remaining.Remove(finished);   // answered or refused (a refusal is reported by the tracker): look again
            }
        }
        return GetIceServerConfigs();
    }

    /// <summary>Raised for every peer <see cref="CreatePeer"/> makes, before it initializes. For instrumentation (for
    /// example reaching an <see cref="RtcPeer.PeerConnection"/> once it exists).</summary>
    public event Action<SimplePeer>? OnPeerCreated;

    /// <summary>
    /// The ICE servers a new peer gets: <see cref="IceServers"/> (STUN urls) plus, with
    /// <see cref="UseTrackerTurnCredentials"/>, the latest TURN credentials each WebSocket tracker issued to this client.
    /// </summary>
    public SpawnDev.RTC.RTCIceServerConfig[] GetIceServerConfigs()
    {
        var list = IceServers.Select(url => new SpawnDev.RTC.RTCIceServerConfig { Urls = new[] { url } }).ToList();
        foreach (var t in _turnTrackers.Keys)
        {
            if (t.Destroyed) { _turnTrackers.TryRemove(t, out _); continue; }
            if (t.TurnCredentials is { } c)
                list.Add(new SpawnDev.RTC.RTCIceServerConfig { Urls = c.Urls.ToArray(), Username = c.Username, Credential = c.Credential });
        }
        return list.ToArray();
    }

    // HTTP client for web seeds
    internal readonly HttpClient _http;

    /// <summary>Portable crypto for Ed25519 operations (BEP 44/46). Null if not configured.</summary>
    public IPortableCrypto? Crypto { get; set; }

    /// <summary>
    /// Hash engine used by piece verification. Defaults to
    /// <see cref="SystemCryptoPieceHashEngine"/> (System.Security.Cryptography,
    /// hardware-accelerated SHA-NI on modern CPUs). Replace with a GPU-backed
    /// engine (e.g. <c>SpawnDev.WebTorrent.GpuHash</c> when shipped) for
    /// recheck-heavy workloads where amortized GPU dispatch wins on large
    /// torrents.
    /// </summary>
    public IPieceHashEngine PieceHashEngine { get; set; } = new SystemCryptoPieceHashEngine();

    /// <summary>
    /// Active upload bandwidth policy. Mirrors
    /// <see cref="WebTorrentClientOptions.BandwidthPolicy"/>; mutating this
    /// property alone does NOT retroactively change <c>UploadRateLimiter.Rate</c>.
    /// Use <see cref="ApplyBandwidthPolicy(BandwidthPolicy)"/> to update both at
    /// once. Surfaces the operator's intent for UI / telemetry.
    /// </summary>
    public BandwidthPolicy BandwidthPolicy { get; set; } = BandwidthPolicy.Unlimited;

    /// <summary>
    /// Apply <paramref name="policy"/> to <see cref="UploadRateLimiter.Rate"/>
    /// at runtime. Updates <see cref="BandwidthPolicy"/> simultaneously so the
    /// two can't drift. Pass <see cref="BandwidthPolicy.Custom"/> only if
    /// you're also calling <see cref="ThrottleUpload"/> with the exact rate -
    /// otherwise it's a no-op (the existing rate stays).
    /// </summary>
    public void ApplyBandwidthPolicy(BandwidthPolicy policy)
    {
        BandwidthPolicy = policy;
        if (policy != BandwidthPolicy.Custom)
            UploadRateLimiter.Rate = policy.ToUploadBytesPerSec();
    }

    /// <summary>
    /// Async file system for persistent storage. Null when there is none, and also when the browser refuses the page one, as some private
    /// windows do: torrents are then kept in memory and are gone after a reload.
    /// </summary>
    public SpawnDev.AsyncFileSystem.IAsyncFS? AsyncFileSystem
    {
        get => RefusedFileSystem == null ? _asyncFileSystem : null;
        set => _asyncFileSystem = value;
    }
    private SpawnDev.AsyncFileSystem.IAsyncFS? _asyncFileSystem;

    /// <summary>Why the browser gives this page no file system, or null.</summary>
    private Exception? RefusedFileSystem => (_asyncFileSystem as SpawnDev.AsyncFileSystem.BrowserWASM.AsyncFSFileSystemDirectoryHandle)?.Refused;

    /// <summary>
    /// DESKTOP DISK STORAGE: a folder where each torrent keeps its pieces as files (<c>{folder}/{infoHash}/piece_N.bin</c>) instead of in memory. Without this (and without a browser
    /// <see cref="AsyncFileSystem"/>) every torrent is held entirely in RAM, seeds and downloads alike, which cannot work for a large torrent. The files are a session cache: they are not
    /// read back as already-downloaded pieces after a restart. <see cref="RemoveWithDataAsync(Torrent)"/> deletes a torrent's folder.
    /// </summary>
    public string? StorageFolder { get; set; }

    /// <summary>How persistent stores lay a torrent's data out. See <see cref="TorrentStorageLayout"/>.</summary>
    public TorrentStorageLayout StorageLayout { get; set; } = TorrentStorageLayout.PieceFiles;

    /// <summary>The default <see cref="StorageRoot"/>.</summary>
    public const string DefaultStorageRoot = "webtorrent";

    /// <summary>
    /// The folder in <see cref="AsyncFileSystem"/> under which this client keeps everything it persists:
    /// <c>{root}/_state</c> (each torrent's .torrent and state), <c>{root}/{key}</c> (pieces) and <c>{root}-files/{key}</c>
    /// (content files, <see cref="TorrentStorageLayout.ContentFiles"/>). Default <see cref="DefaultStorageRoot"/>.
    /// </summary>
    /// <remarks>
    /// 🔴 EVERY PAGE OF ONE WEB ORIGIN SHARES ONE OPFS. Two apps on one origin (say two GitHub Pages projects under one
    /// user) with the same root restore, migrate, resume and remove EACH OTHER'S torrents: one app switching to
    /// ContentFiles moves the other's pieces out from under it. Give each app its own root. Changing it later orphans
    /// what was stored under the old one.
    /// </remarks>
    public string StorageRoot
    {
        get => _storageRoot;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith('/') || value.EndsWith('/') || value.Split('/').Any(s => s is "" or "." or ".."))
                throw new ArgumentException($"StorageRoot must be a relative folder path like \"webtorrent\" or \"apps/mine\", not \"{value}\".", nameof(value));
            _storageRoot = value;
        }
    }
    private string _storageRoot = DefaultStorageRoot;
    internal string StateDir => $"{StorageRoot}/_state";
    internal string PieceDir(string key) => $"{StorageRoot}/{key}";
    internal string ContentDir(string key) => $"{StorageRoot}-files/{key}";

    /// <summary>
    /// When true, <see cref="InitStorageAsync"/> resumes every restored torrent the user had not paused, so a torrent
    /// client app picks up downloading and seeding where it left off. Default false: a reload restores everything
    /// paused, so an app that caches models does not start downloading or seeding all of them at once.
    /// </summary>
    /// <remarks>Honored by <see cref="InitStorageAsync"/> only, after the layout migration: resuming before it would
    /// let a torrent whose pieces have not been moved yet start downloading what is already on disk.</remarks>
    public bool ResumeRestoredTorrents { get; set; }

    /// <summary>Torrents restored by <see cref="RestoreFromStorageAsync"/> whose saved state was not paused.</summary>
    private readonly List<Torrent> _restoredUnpaused = new();

    /// <summary>Upload rate limiter. Rate = -1 for unlimited, 0 for paused, positive for bytes/sec.</summary>
    public RateLimiter UploadRateLimiter { get; } = new RateLimiter(-1);

    /// <summary>Download rate limiter. Rate = -1 for unlimited, 0 for paused, positive for bytes/sec.</summary>
    public RateLimiter DownloadRateLimiter { get; } = new RateLimiter(-1);

    /// <summary>DHT discovery instance (desktop only). Null in browser.</summary>
    public DhtDiscovery? Dht { get; private set; }

    /// <summary>Service worker stream handler for media streaming. Set via options or RegisterStreamHandler.</summary>
    public ServiceWorkerStreamHandler? StreamHandler { get; private set; }

    /// <summary>Whether trackers are enabled.</summary>
    public bool EnableTrackers { get; set; } = true;

    /// <summary>Whether DHT is enabled (desktop only).</summary>
    public bool EnableDht { get; set; } = true;

    /// <summary>Whether Local Service Discovery is enabled (desktop only).</summary>
    public bool EnableLsd { get; set; } = true;

    /// <summary>Whether Peer Exchange (ut_pex) is enabled.</summary>
    public bool EnableUtPex { get; set; } = true;

    /// <summary>IP addresses to block.</summary>
    public HashSet<string> Blocklist { get; } = new();

    /// <summary>Set max download speed (bytes/sec). -1 to disable limit.</summary>
    public void ThrottleDownload(long rate) => DownloadRateLimiter.Rate = rate;

    /// <summary>Set max upload speed (bytes/sec). -1 to disable limit.</summary>
    public void ThrottleUpload(long rate) => UploadRateLimiter.Rate = rate;

    /// <summary>Event fired when a BEP 46 mutable torrent updates to a new infohash.</summary>
    public event Action<Torrent, string>? OnMutableUpdate; // torrent, new infohash

    // Extension factories — registered before torrent creation
    private readonly List<Func<Wire, IWireExtension>> _extensionFactories = new();

    // ========================
    // EVENTS
    // ========================

    public event Action<Torrent>? OnAdd;
    public event Action<Torrent>? OnRemove;
    public event Action<Torrent>? OnTorrentReady;
    public event Action<int>? OnDownload;   // bytes downloaded across any torrent
    public event Action<int>? OnUpload;     // bytes uploaded across any torrent
    public event Action<string>? OnWarning;
    public event Action<Exception>? OnError;

    /// <summary>Called by Torrent when wire download event bubbles up.</summary>
    internal void EmitDownload(int bytes) => OnDownload?.Invoke(bytes);

    /// <summary>Called by Torrent when wire upload event bubbles up.</summary>
    internal void EmitUpload(int bytes) => OnUpload?.Invoke(bytes);

    // ========================
    // CONSTRUCTOR
    // ========================

    public WebTorrentClient(WebTorrentClientOptions? opts = null)
    {
        opts ??= new WebTorrentClientOptions();

        // Generate peer ID (Azureus-style, matches JS)
        if (!string.IsNullOrEmpty(opts.PeerId))
        {
            PeerId = opts.PeerId;
        }
        else
        {
            var randomSuffix = Convert.ToBase64String(RandomNumberGenerator.GetBytes(9))
                .Replace("+", "").Replace("/", "").Replace("=", "");
            var peerIdStr = VersionPrefix + randomSuffix;
            // Peer ID must be exactly 20 bytes
            PeerIdBuffer = Encoding.ASCII.GetBytes(peerIdStr[..Math.Min(20, peerIdStr.Length)]);
            if (PeerIdBuffer.Length < 20)
            {
                var padded = new byte[20];
                PeerIdBuffer.CopyTo(padded, 0);
                RandomNumberGenerator.Fill(padded.AsSpan(PeerIdBuffer.Length));
                PeerIdBuffer = padded;
            }
            PeerId = Convert.ToHexString(PeerIdBuffer).ToLowerInvariant();
        }

        PeerIdBuffer ??= Convert.FromHexString(PeerId);

        if (opts.MaxConns > 0) MaxConns = opts.MaxConns;
        EnableWebSeeds = opts.EnableWebSeeds;
        EnableTrackers = opts.EnableTrackers;
        EnableDht = opts.EnableDht;
        EnableLsd = opts.EnableLsd;
        EnableUtPex = opts.EnableUtPex;
        if (opts.IceServers != null) IceServers = opts.IceServers;
        UseTrackerTurnCredentials = opts.UseTrackerTurnCredentials;
        IceTransportPolicy = opts.IceTransportPolicy;
        if (opts.DefaultTrackers != null) DefaultTrackers = opts.DefaultTrackers;
        if (opts.DownloadLimit >= 0) DownloadRateLimiter.Rate = opts.DownloadLimit;
        // UploadLimit (explicit bytes/sec) wins over BandwidthPolicy when set
        // (>= 0). Otherwise the policy translates to a rate via the helper -
        // Unlimited stays at -1 (legacy default), Conservative/Metered apply
        // their ceilings, SeedingDisabled pins rate=0.
        if (opts.UploadLimit >= 0)
            UploadRateLimiter.Rate = opts.UploadLimit;
        else
            UploadRateLimiter.Rate = opts.BandwidthPolicy.ToUploadBytesPerSec();
        BandwidthPolicy = opts.BandwidthPolicy;
        if (opts.Blocklist != null) foreach (var ip in opts.Blocklist) Blocklist.Add(ip);

        _http = opts.HttpClient ?? new HttpClient();
        AsyncFileSystem = opts.AsyncFileSystem;
        StorageFolder = opts.StorageFolder;
        StorageLayout = opts.StorageLayout;
        StorageRoot = opts.StorageRoot;
        ResumeRestoredTorrents = opts.ResumeRestoredTorrents;
        Crypto = opts.Crypto;

        // Wire up stream handler if provided
        if (opts.StreamHandler != null)
            RegisterStreamHandler(opts.StreamHandler);

        // Auto-start the inbound TCP listener if a port was requested. Bind +
        // accept-loop start are async so this is fire-and-forget; consumers who
        // need to know the kernel-assigned port should await EnsureTcpListenerAsync
        // explicitly instead of relying on the option.
        if (opts.TcpListenPort.HasValue && !OperatingSystem.IsBrowser())
            _ = EnsureTcpListenerAsync(opts.TcpListenPort.Value, opts.TcpListenAddress);
        AdvertiseTcpListenerToTrackers = opts.AdvertiseTcpListenerToTrackers;
        if (opts.PieceHashEngine != null) PieceHashEngine = opts.PieceHashEngine;

        Ready = true; // No blocklist to load in C# version

        // Register ut_pex extension (BEP 11) — peer exchange for all wires
        UseExtension((wire) =>
        {
            var ext = new UtPexExtension();
            ext.SetWire(wire);
            return ext;
        });
    }

    // ========================
    // EXTENSION REGISTRATION (matches JS client.use / torrent.use pattern)
    // ========================

    /// <summary>Register a wire extension factory. Extensions are created per-wire before handshake.</summary>
    public void UseExtension(Func<Wire, IWireExtension> factory)
    {
        _extensionFactories.Add(factory);
    }

    /// <summary>Apply all registered extension factories to a wire.</summary>
    internal void ApplyExtensions(Wire wire)
    {
        foreach (var factory in _extensionFactories)
        {
            var ext = factory(wire);
            wire.Use(ext);
        }
    }

    // ========================
    // ADD TORRENT
    // ========================

    /// <summary>
    /// Add a torrent from a magnet URI (or info hash hex) and await until its metadata is
    /// resolved, returning the ready <see cref="Torrent"/>. Metadata resolves via the magnet's
    /// HTTP(S) exact-source (<c>xs=</c>) <c>.torrent</c> when present (one GET, no peers — the
    /// HuggingFace-proxy / CDN-cache case), otherwise via ut_metadata from peers in the swarm.
    /// Pass a <paramref name="ct"/> to bound the wait; without one the task completes only when
    /// metadata arrives (so always supply a timeout token for peer-only magnets).
    /// </summary>
    public async Task<Torrent> AddAsync(string magnetOrInfoHash, AddTorrentOptions? opts = null,
        CancellationToken ct = default)
    {
        // 🔴 AN ADD THAT OVERTAKES RESTORE RE-DOWNLOADS WHAT IS ALREADY ON DISK. Add() dedups against
        // torrents already in the list, so if startup restore has not put them there yet this creates a
        // fresh torrent with an empty bitfield and fetches gigabytes that were sitting in OPFS the whole
        // time. MEASURED 2026-09-09: layout migration finished AFTER a model load had already completed.
        // Waiting is only possible when the caller opted into InitStorageAsync; otherwise this is a no-op.
        if (_storageInit != null) await _storageInit.ConfigureAwait(false);
        var torrent = Add(magnetOrInfoHash, opts);
        if (torrent.HasMetadata) return torrent;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnReady() => tcs.TrySetResult();
        torrent.OnReady += OnReady;
        try
        {
            // Re-check after subscribing — metadata may have resolved between Add() and the
            // event hookup (e.g. xs= fetch already completed, or a duplicate add returned a
            // torrent that was already ready).
            if (torrent.HasMetadata) return torrent;
            using (ct.Register(static s => ((TaskCompletionSource)s!).TrySetCanceled(), tcs))
                await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            torrent.OnReady -= OnReady;
        }
        return torrent;
    }

    /// <summary>
    /// Add a torrent to download. Accepts magnet URI or info hash hex.
    /// Returns the Torrent immediately (metadata may still be resolving via ut_metadata
    /// from peers, or via an HTTP exact-source <c>xs=</c> fetch if the magnet carried one).
    /// Use <see cref="AddAsync(string, AddTorrentOptions?, CancellationToken)"/> to await readiness.
    /// </summary>
    public Torrent Add(string magnetOrInfoHash, AddTorrentOptions? opts = null)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        opts ??= new AddTorrentOptions();

        // Lazy-Hash: a plain http(s) URL → a torrent whose infohash is computed AS it downloads from the URL web
        // seed (no magnet / pre-known infohash needed). The model becomes a persistent, cacheable, seedable torrent
        // from byte 0. See Torrent.InitLazyHashAsync + Plans/lazy-hash-torrents.md.
        if (magnetOrInfoHash.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || magnetOrInfoHash.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return AddLazyHash(magnetOrInfoHash, opts);

        // A bare info hash (40 hex characters, or 32 base32) is accepted as the doc says: it is the magnet "xt=urn:btih:" with nothing else.
        // ParseMagnet only reads a query string, so without this the hash was never parsed and the torrent had no info hash at all.
        magnetOrInfoHash = Torrent.NormalizeToMagnet(magnetOrInfoHash);

        var torrent = new Torrent();

        // ut_metadata (BEP 9) is registered PER-TORRENT in Torrent.SetupMetadataExtension (called from
        // Torrent.AddPeer), NOT client-global. The old client-global factory captured a single
        // torrent's closure (wrong once a client holds >1 torrent) and only ever created FETCHERS — so
        // a seeded torrent advertised no ut_metadata and a magnet peer could never pull its info dict
        // (two SpawnDev.WebTorrent clients stalled at hasMetadata=false). The per-torrent registration
        // serves the info dict when the torrent has it and fetches when it doesn't.

        // Start the torrent — parse magnet and begin discovery
        // Default trackers are merged inside InitFromMagnetAsync before StartDiscovery
        var init = torrent.InitFromMagnetAsync(magnetOrInfoHash, this, opts);
        // InitFromMagnetAsync parses the magnet before its first await, so a malformed one has already faulted here. It used to be dropped (fire and forget), and Add returned a
        // torrent with no info hash that could never connect to anyone and never said why.
        // (A BEP 46 key-only magnet, xs=urn:btpk:, legitimately has no info hash yet: the DHT supplies it later, so that one is kept.)
        if (init.IsFaulted && torrent.BtpkPublicKey == null) throw init.Exception!.GetBaseException();
        _ = init;

        // Check for duplicate after WireInfoHashHex is set. WireInfoHashHex resolves
        // to v1 InfoHash when present, else truncated V2InfoHash — so pure-v2 magnets
        // dedup correctly where the pre-rc.20 plain-InfoHash match would miss them.
        var existing = Torrents.FirstOrDefault(t =>
            t != torrent &&
            !string.IsNullOrEmpty(torrent.WireInfoHashHex) &&
            string.Equals(t.WireInfoHashHex, torrent.WireInfoHashHex, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            OnWarning?.Invoke($"Duplicate torrent: {torrent.WireInfoHashHex}");
            return existing;
        }

        Torrents.Add(torrent);
        torrent.OnReady += () => OnTorrentReady?.Invoke(torrent);
        OnAdd?.Invoke(torrent);

        return torrent;
    }

    /// <summary>Add a Lazy-Hash torrent from an http(s) web-seed URL (infohash unknown at add; computed while
    /// downloading). Dedups against any torrent already serving this URL as a web seed.</summary>
    private Torrent AddLazyHash(string url, AddTorrentOptions opts)
    {
        var existing = Torrents.FirstOrDefault(t =>
            string.Equals(t.LazyUrl, url, StringComparison.OrdinalIgnoreCase)
            || (t.UrlList != null && t.UrlList.Any(u => url.StartsWith(u, StringComparison.OrdinalIgnoreCase))));
        if (existing != null)
        {
            // A demo is requesting this model — resume it if it was restored paused (so it downloads any missing
            // pieces / seeds). Complete torrents resume to a no-op and just serve their cached pieces.
            if (existing.Paused) existing.Resume();
            return existing;
        }

        var torrent = new Torrent();
        Torrents.Add(torrent);
        torrent.OnReady += () => OnTorrentReady?.Invoke(torrent);
        _ = torrent.InitLazyHashAsync(url, this, opts); // fire-and-forget (mirrors InitFromMagnetAsync); AddAsync awaits OnReady
        OnAdd?.Invoke(torrent);
        return torrent;
    }

    /// <summary>
    /// Add a BEP 46 mutable torrent by public key. Resolves the current infohash from the DHT,
    /// downloads it, and subscribes for updates. When the publisher pushes a new version,
    /// OnMutableUpdate fires and the client can transition to the new torrent.
    /// </summary>
    /// <param name="publicKey">Publisher's Ed25519 public key (32 bytes).</param>
    /// <param name="salt">Optional salt for multi-channel publishers.</param>
    /// <param name="signer">Signer for verifying received items. Required for signature checks.</param>
    /// <summary>
    /// Eagerly initialize the DHT with optional custom <see cref="DhtOptions"/>. Without calling this,
    /// the DHT is lazy-initialized on the first BEP 46 operation using default options (port 6881),
    /// which blocks running two clients on a single host (port collision). Call this when:
    /// <list type="bullet">
    ///   <item>Running multiple clients on one host (tests / local relays / embedded workers) and they
    ///         need distinct DHT ports.</item>
    ///   <item>Pre-warming the routing table before the first BEP 46 op so the get/put latency doesn't
    ///         include bootstrap time.</item>
    ///   <item>Overriding bootstrap nodes (e.g. private tracker / isolated DHT network).</item>
    /// </list>
    /// <para>
    /// Idempotent: returns immediately if the DHT is already running, or if running in the browser
    /// where UDP sockets are unavailable (browser DHT is not implemented - BEP 46 over tracker-relay
    /// is a future item).
    /// </para>
    /// </summary>
    /// <param name="options">Optional DHT configuration. When null, uses defaults (port 6881, standard
    /// bootstrap nodes). Setting <see cref="DhtOptions.Port"/> to a unique value per instance enables
    /// multi-client loopback testing.</param>
    /// <param name="ct">Cancellation token for the initial bind + routing-table bootstrap.</param>
    public async Task EnsureDhtAsync(DhtOptions? options = null, CancellationToken ct = default)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        if (OperatingSystem.IsBrowser()) return;
        if (Dht != null) return;

        var opts = options ?? new DhtOptions();
        Dht = new DhtDiscovery(opts);
        await Dht.StartAsync(new byte[20], opts.Port, ct);
    }

    /// <summary>The TCP peer-wire listener, if one is running. Set by
    /// <see cref="EnsureTcpListenerAsync"/> (or auto-start via
    /// <see cref="WebTorrentClientOptions.TcpListenPort"/>). Inspect
    /// <c>TcpListener.LocalEndPoint.Port</c> to get the actually-bound port
    /// when the requested port was 0 (kernel-assigned ephemeral). Always
    /// null in the browser - listening sockets are desktop-only.</summary>
    public TcpListenerService? TcpListener { get; private set; }

    /// <summary>
    /// Whether tracker announces should advertise our <see cref="TcpListener"/>
    /// port. When <c>true</c> AND a listener is bound, every HTTP/UDP tracker
    /// announce includes the listener's actual port in the BEP 3 <c>port=</c>
    /// field; trackers then put us in their compact peer list and other
    /// clients dial us in. Mirrors
    /// <see cref="WebTorrentClientOptions.AdvertiseTcpListenerToTrackers"/>;
    /// can be flipped at runtime.
    /// </summary>
    public bool AdvertiseTcpListenerToTrackers { get; set; }

    /// <summary>The port to advertise to HTTP/UDP trackers, or 0 if no
    /// advertising should happen. Returns 0 in the browser, when no listener
    /// is bound, or when <see cref="AdvertiseTcpListenerToTrackers"/> is false.
    /// Used by <see cref="Torrent"/> at announce time.</summary>
    public int AdvertisedTcpPort
    {
        get
        {
            if (!AdvertiseTcpListenerToTrackers) return 0;
            if (TcpListener == null) return 0;
            return TcpListener.LocalEndPoint.Port;
        }
    }

    /// <summary>
    /// Bind a TCP peer-wire listener and start accepting inbound BitTorrent
    /// connections. Idempotent; calling twice with the same port is a no-op.
    /// Closes the seed-C# / leech-mainline interop path - mainline clients
    /// (qBittorrent, libtorrent, Transmission) can dial in by IP+port and
    /// our listener routes by info_hash to the matching torrent. Desktop
    /// only - browser cannot bind a listening socket.
    /// </summary>
    /// <param name="port">TCP port to bind. 0 = kernel-assigned ephemeral
    /// (read <see cref="TcpListener"/>.LocalEndPoint.Port back to learn the
    /// actual port); &gt;0 = specific port.</param>
    /// <param name="address">Local address to bind. Defaults to
    /// <see cref="System.Net.IPAddress.Any"/> so external peers can reach
    /// the listener; pass <see cref="System.Net.IPAddress.Loopback"/> for
    /// localhost-only test harnesses.</param>
    public Task EnsureTcpListenerAsync(int port = 0, System.Net.IPAddress? address = null)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        if (OperatingSystem.IsBrowser()) return Task.CompletedTask;
        if (TcpListener != null) return Task.CompletedTask;

        var bindAddr = address ?? System.Net.IPAddress.Any;
        TcpListener = new TcpListenerService(this, bindAddr, port);
        return TcpListener.StartAsync();
    }

    public async Task<Torrent?> AddBtpkAsync(byte[] publicKey, byte[]? salt = null,
        IDhtSigner? signer = null, AddTorrentOptions? opts = null, CancellationToken ct = default)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        if (Dht == null && !OperatingSystem.IsBrowser())
        {
            // Auto-start DHT if not running. For callers that need a non-default
            // port (e.g. running multiple clients on one host) call EnsureDhtAsync
            // with a DhtOptions first - this lazy path uses default port 6881.
            await EnsureDhtAsync(ct: ct);
        }

        if (Dht == null)
        {
            OnWarning?.Invoke("BEP 46 requires DHT (desktop only) or tracker relay (browser)");
            return null;
        }

        // Create signer for verification - prefer explicit signer, then ReadOnlyEd25519Verifier, then NoOpSigner (test only)
        IDhtSigner resolvedSigner;
        if (signer != null)
        {
            resolvedSigner = signer;
        }
        else if (Crypto != null)
        {
            resolvedSigner = await ReadOnlyEd25519Verifier.CreateAsync(Crypto, publicKey);
        }
        else
        {
            if (VerboseLogging)
                Console.WriteLine("[WebTorrentClient] WARNING: No IPortableCrypto configured - BEP 46 signature verification disabled. Set WebTorrentClientOptions.Crypto for production use.");
            resolvedSigner = new NoOpSigner(publicKey);
        }

        // Resolve the current infohash from DHT
        var items = Dht.CreateMutableItems(resolvedSigner);
        items.AsyncFileSystem = AsyncFileSystem;
        await items.RestoreSequenceAsync();
        var result = await items.GetAsync(publicKey, salt, ct);

        Torrent? torrent = null;
        if (result.HasValue)
        {
            var infoHashHex = Convert.ToHexString(result.Value.value).ToLowerInvariant();
            torrent = Add(infoHashHex, opts);
            torrent.BtpkPublicKey = publicKey;
        }

        // Subscribe for updates — fires OnMutableUpdate when publisher pushes new version
        _ = Task.Run(async () =>
        {
            items.OnItemUpdated += (key, itemSalt, value, seq) =>
            {
                // a key can publish several salted torrents: only the one this torrent was resolved from may update it
                if (!key.AsSpan().SequenceEqual(publicKey) || !(itemSalt ?? Array.Empty<byte>()).AsSpan().SequenceEqual(salt ?? Array.Empty<byte>())) return;
                var newInfoHash = Convert.ToHexString(value).ToLowerInvariant();
                if (torrent != null && newInfoHash != torrent.InfoHash)
                {
                    torrent.NotifyMutableUpdate(newInfoHash);
                    OnMutableUpdate?.Invoke(torrent, newInfoHash);
                }
            };
            await items.SubscribeAsync(publicKey, salt, ct: ct);
        }, ct);

        return torrent;
    }

    /// <summary>
    /// Add a torrent from a .torrent file (byte array).
    /// Metadata is immediately available — no ut_metadata needed.
    /// </summary>
    public Torrent Add(byte[] torrentBytes, AddTorrentOptions? opts = null)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        opts ??= new AddTorrentOptions();

        var metadata = TorrentParser.Parse(torrentBytes);
        // Merge default trackers for maximum peer discovery
        if (metadata.AnnounceUrls != null)
            metadata.AnnounceUrls = metadata.AnnounceUrls.Union(DefaultTrackers).ToArray();
        else
            metadata.AnnounceUrls = DefaultTrackers.ToArray();

        var torrent = new Torrent();
        torrent.InitFromMetadata(metadata, this, opts);

        // Duplicate check: match by WireInfoHashHex so pure-v2 torrents (empty v1
        // InfoHash) still dedup. Previous code matched only on InfoHash which meant
        // two calls with the same pure-v2 .torrent bytes would create two Torrents.
        var existing = Torrents.FirstOrDefault(t =>
            t != torrent &&
            !string.IsNullOrEmpty(torrent.WireInfoHashHex) &&
            string.Equals(t.WireInfoHashHex, torrent.WireInfoHashHex, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;

        Torrents.Add(torrent);
        torrent.OnReady += () => OnTorrentReady?.Invoke(torrent);
        OnAdd?.Invoke(torrent);
        return torrent;
    }

    // ========================
    // PERSISTENCE (restore from OPFS)
    // ========================

    /// <summary>
    /// Restore persisted torrents, then migrate them to the configured <see cref="StorageLayout"/>.
    /// Every subsequent <see cref="AddAsync(string, AddTorrentOptions?, CancellationToken)"/> waits for it.
    /// </summary>
    /// <remarks>
    /// ⚠️ PREFER THIS OVER CALLING <see cref="RestoreFromStorageAsync"/> DIRECTLY. Restore is async and
    /// callers fire it and forget; an <c>AddAsync</c> that beats it to the list creates a second torrent
    /// with an empty bitfield and re-downloads a cached model. Registering the startup work here is what
    /// lets adds wait for it. Idempotent - the second call returns the first call's task.
    /// </remarks>
    public Task InitStorageAsync()
    {
        // Assigned BEFORE the first await so an AddAsync on the next line already sees the gate.
        return _storageInit ??= RunAsync();

        async Task RunAsync()
        {
            if (_asyncFileSystem is SpawnDev.AsyncFileSystem.BrowserWASM.AsyncFSFileSystemDirectoryHandle fs) await fs.Ready.ConfigureAwait(false);
            if (RefusedFileSystem is { } why)
                Console.WriteLine($"[WebTorrentClient] the browser gives this page no file system ({why.Message}): torrents are kept in memory and are gone after a reload.");
            await RestoreFromStorageAsync().ConfigureAwait(false);
            await MigrateStorageLayoutAsync().ConfigureAwait(false);
            if (ResumeRestoredTorrents)
            {
                Torrent[] resume;
                lock (_restoredUnpaused) { resume = _restoredUnpaused.ToArray(); _restoredUnpaused.Clear(); }
                foreach (var t in resume)
                    if (!t.Destroyed && t.Paused && Torrents.Contains(t)) t.Resume();
            }
        }
    }

    /// <summary>The startup restore+migrate task, once <see cref="InitStorageAsync"/> has been called.</summary>
    private Task? _storageInit;

    /// <summary>
    /// Restore previously persisted torrents from async file system storage, every one paused.
    /// Prefer <see cref="InitStorageAsync"/>, which also migrates the layout and gates later adds on the restore.
    /// </summary>
    public async Task RestoreFromStorageAsync()
    {
        if (AsyncFileSystem == null) return;
        var stateDir = StateDir;
        try
        {
            if (!await AsyncFileSystem.DirectoryExists(stateDir)) return;
            var files = await AsyncFileSystem.GetFiles(stateDir);
            foreach (var file in files)
            {
                if (!file.EndsWith(".torrent")) continue;
                try
                {
                    // The _state filename IS the PersistKey (== WireInfoHashHex for normal torrents, == the
                    // provisional URL-key for Lazy-Hash torrents). The store dir + state.json are keyed by it, so
                    // restore must re-key by the FILENAME — not the .torrent's infohash, which for a finalized lazy
                    // torrent differs from the provisional dir its pieces actually live in.
                    var fileKey = file.Substring(0, file.Length - ".torrent".Length);
                    // 🔴 A CORRUPT STATE ENTRY IS NOT A MISSING ONE - SAY SO, AND CLEAR IT.
                    // This used to `continue` in silence, so a zero-length .torrent meant the torrent simply
                    // never came back and the model re-downloaded, with nothing anywhere saying why. That is
                    // indistinguishable from "it was never cached". Persistence is verified after write now
                    // (Torrent.PersistMetadataAsync), so reaching this means the entry was torn by something
                    // else - a reload mid-write, or a crash. Removing it lets the next add rebuild it
                    // cleanly instead of tripping over it on every load forever.
                    var statePath = $"{stateDir}/{file}";
                    var torrentBytes = await AsyncFileSystem.ReadBytes(statePath);
                    if (torrentBytes == null || torrentBytes.Length == 0)
                    {
                        Console.WriteLine($"[WebTorrentClient] restore: {statePath} is "
                            + $"{(torrentBytes == null ? "unreadable" : "EMPTY")} - a torn persist. Removing it "
                            + "so it is rebuilt on the next add; this torrent will NOT restore from cache.");
                        try { await AsyncFileSystem.Remove(statePath); } catch { }
                        continue;
                    }
                    var metadata = TorrentParser.Parse(torrentBytes);
                    metadata.OriginalTorrentBytes = torrentBytes;
                    // The same trackers Add gives it. It also repairs entries saved before 4.2.25 from a magnet link, which hold no trackers
                    // at all. A private torrent (BEP 27) uses only its own.
                    if (!metadata.IsPrivate)
                        metadata.AnnounceUrls = (metadata.AnnounceUrls ?? Array.Empty<string>()).Union(DefaultTrackers).ToArray();

                    // Skip if already loaded (compare on wire hash so pure-v2 torrents don't
                    // collide on empty v1 InfoHash)
                    var metaKey = metadata.WireInfoHashHex;
                    if (string.IsNullOrEmpty(metaKey)) continue;
                    if (Torrents.Any(t => t.WireInfoHashHex == metaKey)) continue;

                    // Read state BEFORE initializing so Paused is set before discovery starts
                    var restoreOpts = new AddTorrentOptions();
                    bool pausedByUser = false;
                    try
                    {
                        var stateFile = $"{stateDir}/{fileKey}.state.json";
                        if (await AsyncFileSystem.FileExists(stateFile))
                        {
                            var stateBytes = await AsyncFileSystem.ReadBytes(stateFile);
                            if (stateBytes != null)
                            {
                                using var state = System.Text.Json.JsonDocument.Parse(stateBytes);
                                if (state.RootElement.TryGetProperty("paused", out var pausedEl) && pausedEl.GetBoolean())
                                    restoreOpts.Paused = pausedByUser = true;
                            }
                        }
                    }
                    catch { }

                    var torrent = new Torrent();
                    torrent.SetPersistKey(fileKey); // store dir = {StorageRoot}/{fileKey} (matches where the pieces were persisted)
                    // Restore PAUSED: a reload must NOT auto-download or auto-seed every cached model. A demo that
                    // actually needs a model resumes its torrent via the Add(url)/Add(magnet) dedup path. Paused
                    // also means SetMetadata does not start a download, so the piece-presence check below can't race
                    // a re-fetch of already-cached pieces (the "it re-downloads on load" bug).
                    restoreOpts.Paused = true;
                    // Discovery starts after the piece check below, so the first announce reports the cached pieces.
                    torrent.InitFromMetadata(metadata, this, restoreOpts, startDiscovery: false);

                    // Add + notify FIRST so the torrent is visible on the cache page IMMEDIATELY. The piece check
                    // below is not instant for a multi-GB model, and doing it before Add left the torrent HIDDEN
                    // until every piece was checked (it "popped in" only when complete).
                    Torrents.Add(torrent);
                    OnAdd?.Invoke(torrent);

                    // Mark which pieces are already stored — metadata-only existence check (no byte reads). Updates
                    // progress live now that the torrent is already in the list.
                    if (torrent._store is Storage.IJSChunkStore afsStore)
                    {
                        for (int i = 0; i < torrent.PieceCount; i++)
                        {
                            if (await afsStore.PieceExistsAsync(i))
                            {
                                torrent.Bitfield[i] = true;
                                torrent.Pieces[i] = new Piece(0);
                            }
                        }
                        torrent.RebuildCompletionAccounting();
                        if (torrent.PieceCount > 0 && torrent.Bitfield.All(b => b))
                        {
                            torrent.Done = true;
                            torrent.MarkCompletionNotificationRaised();
                        }
                    }
                    torrent.StartDiscoveryWithLocalData();
                    // Remembered so InitStorageAsync can resume it after the layout migration (ResumeRestoredTorrents).
                    if (!pausedByUser) lock (_restoredUnpaused) _restoredUnpaused.Add(torrent);
                    if (VerboseLogging) Console.WriteLine($"[WebTorrentClient] Restored: {torrent.Name} ({torrent.CompletedPieces}/{torrent.PieceCount} pieces, paused)");
                }
                catch (Exception ex)
                {
                    if (VerboseLogging) Console.WriteLine($"[WebTorrentClient] Failed to restore {file}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            if (VerboseLogging) Console.WriteLine($"[WebTorrentClient] Restore error: {ex.Message}");
        }
    }

    /// <summary>
    /// Migrate every restored torrent's cached pieces into the content-file layout, locally.
    /// </summary>
    /// <remarks>
    /// ⚠️ Call this AFTER <see cref="RestoreFromStorageAsync"/> and BEFORE anything asks a torrent for
    /// data. A restored torrent under <see cref="TorrentStorageLayout.ContentFiles"/> starts with an empty
    /// bitfield, because its pieces are still sitting in the old <c>webtorrent/{key}</c> directory - so
    /// anything that reads it first sees 0% and starts downloading what is already on disk.
    /// </remarks>
    /// <param name="progress">Called with (torrentName, copied, total).</param>
    /// <param name="ct">Cancellation. Partial progress is kept and finished on the next call.</param>
    /// <returns>Total pieces copied across all torrents.</returns>
    public async Task<int> MigrateStorageLayoutAsync(Action<string, int, int>? progress = null,
        CancellationToken ct = default)
    {
        if (StorageLayout != TorrentStorageLayout.ContentFiles || AsyncFileSystem == null) return 0;
        int total = 0;
        foreach (var t in Torrents.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                total += await t.MigrateStorageLayoutAsync(
                    progress == null ? null : (c, n) => progress(t.Name ?? "", c, n), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (t.Destroyed && !ct.IsCancellationRequested) { } // removed meanwhile: the others go on
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // One torrent failing to migrate must not block the others; it simply re-downloads.
                Console.WriteLine($"[WebTorrentClient] could not migrate '{t.Name}': {ex.Message}");
            }
        }
        return total;
    }

    // ========================
    // SEED TORRENT
    // ========================

    /// <summary>
    /// Create a torrent from in-memory data and begin seeding it.
    /// Returns the Torrent immediately, already marked as Done with all pieces stored.
    /// </summary>
    public async Task<Torrent> SeedAsync(string name, byte[] data, TorrentCreatorOptions? options = null, AddTorrentOptions? addOpts = null)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        options ??= new TorrentCreatorOptions();
        addOpts ??= new AddTorrentOptions();

        var (torrentBytes, metadata) = TorrentCreator.CreateFromBytes(name, data, options);
        return await SeedFromMetadataAsync(metadata, new[] { data }, addOpts);
    }

    /// <summary>
    /// Create a multi-file torrent and begin seeding it.
    /// </summary>
    public async Task<Torrent> SeedAsync(string torrentName, (string path, byte[] data)[] files, TorrentCreatorOptions? options = null, AddTorrentOptions? addOpts = null)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        options ??= new TorrentCreatorOptions();
        addOpts ??= new AddTorrentOptions();

        var (torrentBytes, metadata) = TorrentCreator.CreateFromMultipleFiles(torrentName, files, options);

        // The creator puts the files of a v2 or hybrid torrent in the order of the file tree.
        IEnumerable<(string path, byte[] data)> ordered = metadata.MetaVersion == 2 ? files.OrderBy(f => f.path, TorrentCreator.FileTreeOrder) : files;
        return await SeedFromMetadataAsync(metadata, ordered.Select(f => f.data).ToArray(), addOpts);
    }

    /// <summary>
    /// Add a torrent from .torrent file bytes and begin seeding if we have data.
    /// </summary>
    public Torrent AddFromTorrentFile(byte[] torrentFileBytes, AddTorrentOptions? opts = null)
    {
        return Add(torrentFileBytes, opts);
    }

    /// <summary>
    /// Get a torrent by info hash hex. Matches on v1 InfoHash when present; for pure-v2
    /// torrents (v1 empty) matches against the first 20 bytes of V2InfoHash — the wire-
    /// compat convention used by incoming BT handshakes and tracker announce routing.
    /// Also matches exact V2InfoHash (64 hex chars) so callers with only the v2 hash can
    /// look up their pure-v2 torrent.
    /// </summary>
    public Torrent? Get(string infoHash)
    {
        if (string.IsNullOrEmpty(infoHash)) return null;
        return Torrents.FirstOrDefault(t =>
            string.Equals(t.InfoHash, infoHash, StringComparison.OrdinalIgnoreCase)
            || string.Equals(t.V2InfoHash, infoHash, StringComparison.OrdinalIgnoreCase)
            || string.Equals(t.WireInfoHashHex, infoHash, StringComparison.OrdinalIgnoreCase));
    }

    /// <param name="metadata">The torrent.</param>
    /// <param name="contents">The content of each of <see cref="TorrentMetadata.Files"/>, in that order.</param>
    /// <param name="addOpts">Options.</param>
    internal async Task<Torrent> SeedFromMetadataAsync(TorrentMetadata metadata, byte[][] contents, AddTorrentOptions addOpts)
    {
        var files = metadata.Files;
        if (contents.Length != files.Length || contents.Where((c, i) => c.Length != files[i].Length).Any())
            throw new InvalidOperationException("the content does not have the lengths the torrent was made for");
        var torrent = new Torrent();
        // Discovery starts in RegisterSeededAsync, once every piece is stored: the first announce must say "seed".
        torrent.InitFromMetadata(metadata, this, addOpts, startDiscovery: false);

        int file = 0;
        for (int i = 0; i < metadata.PieceCount; i++)
        {
            long start = (long)i * metadata.PieceLength;
            int length = torrent.PieceLengthAt(i);
            ReadOnlyMemory<byte> piece = default;
            byte[]? joined = null; // a v1 piece can cross files
            for (int filled = 0; filled < length;)
            {
                while (file < files.Length && files[file].Offset + files[file].Length <= start + filled) file++;
                if (file == files.Length) throw new InvalidOperationException($"the files end before piece {i} of {metadata.PieceCount}");
                int from = checked((int)(start + filled - files[file].Offset));
                int count = Math.Min(length - filled, contents[file].Length - from);
                var part = contents[file].AsMemory(from, count);
                if (count == length) piece = part;
                else
                {
                    piece = joined ??= new byte[length];
                    part.Span.CopyTo(joined.AsSpan(filled));
                }
                filled += count;
            }
            await torrent.WriteStoreAsync(() => torrent._store!.PutAsync(i, piece));

            // A bitfield bit is a PROMISE that the store can serve the piece.
            // Mark piece as verified and done - only now that the store has it.
            torrent.Bitfield[i] = true;
            torrent.Pieces[i] = new Piece(0);
        }

        torrent.RebuildCompletionAccounting();
        return await RegisterSeededAsync(torrent);
    }

    /// <summary>
    /// Create a multi-file torrent from files ON DISK and begin seeding it, streaming: the files are hashed and then stored piece by piece through one piece-sized buffer, so memory use does
    /// not depend on the size of the content (<c>SeedAsync(name, (path, data)[])</c> needs every byte in memory). With a file
    /// system on the client (<see cref="WebTorrentClientOptions.AsyncFileSystem"/>, e.g. a native one) the pieces are stored on disk; without one they are held in memory regardless.
    /// </summary>
    /// <param name="files">In torrent order: <c>path</c> inside the torrent (forward slashes) and <c>fullPath</c> on disk.</param>
    public async Task<Torrent> SeedFilesAsync(string torrentName, (string path, string fullPath)[] files, TorrentCreatorOptions? options = null, AddTorrentOptions? addOpts = null, CancellationToken ct = default)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        var (_, metadata) = await TorrentCreator.CreateFromFilePathsAsync(torrentName, files, options, ct);
        var torrent = new Torrent();
        // Discovery starts in RegisterSeededAsync, once every piece is stored: the first announce must say "seed".
        torrent.InitFromMetadata(metadata, this, addOpts ?? new AddTorrentOptions(), startDiscovery: false);

        var lengths = files.Select(f => new FileInfo(f.fullPath).Length).ToArray();
        await using var pieces = new FilePieceReader(files.Select(f => f.fullPath).ToArray(), lengths, metadata.PieceLength);
        for (int i = 0; i < metadata.PieceCount; i++)
        {
            if (await pieces.ReadNextAsync(ct) == 0) throw new InvalidOperationException($"the files ended before piece {i} of {metadata.PieceCount}");
            await torrent.WriteStoreAsync(() => torrent._store!.PutAsync(i, pieces.Piece, ct));
            // a bitfield bit is a promise that the store can serve the piece: set only after the store has taken it
            torrent.Bitfield[i] = true;
            torrent.Pieces[i] = new Piece(0);
        }
        torrent.RebuildCompletionAccounting();
        return await RegisterSeededAsync(torrent);
    }

    /// <summary>
    /// Create a torrent from a JS <see cref="SpawnDev.SpawnJS.JSObjects.Blob"/> or <c>File</c> (a picker, a drop, OPFS) and
    /// begin seeding it, without the content ever entering the .NET heap: the pieces are hashed in JS by SubtleCrypto
    /// (<see cref="TorrentCreator.CreateFromBlobAsync"/>), then read again a piece at a time and handed to the store as JS
    /// Uint8Arrays. Memory is a few pieces however large the file. v1, v2 or hybrid by <paramref name="options"/>.
    /// </summary>
    /// <remarks>Browser only (SubtleCrypto). The Blob is read twice - once to hash, once to store - because the store's
    /// location is keyed on the info hash, which is not known until every piece is hashed.</remarks>
    public async Task<Torrent> SeedAsync(string name, SpawnDev.SpawnJS.JSObjects.Blob blob, TorrentCreatorOptions? options = null, AddTorrentOptions? addOpts = null, CancellationToken ct = default)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        var (_, metadata) = await TorrentCreator.CreateFromBlobAsync(name, blob, options, ct);
        return await SeedFromBlobAsync(metadata, blob, addOpts ?? new AddTorrentOptions(), ct);
    }

    /// <summary>
    /// Create a multi-file v1 torrent from JS Blobs or Files and begin seeding it, without the content entering the
    /// .NET heap (see <see cref="SeedAsync(string, SpawnDev.SpawnJS.JSObjects.Blob, TorrentCreatorOptions?, AddTorrentOptions?, CancellationToken)"/>).
    /// </summary>
    /// <param name="files">In torrent order: <c>path</c> inside the torrent (forward slashes) and the file's Blob.</param>
    public async Task<Torrent> SeedAsync(string torrentName, (string path, SpawnDev.SpawnJS.JSObjects.Blob blob)[] files, TorrentCreatorOptions? options = null, AddTorrentOptions? addOpts = null, CancellationToken ct = default)
    {
        if (Destroyed) throw new InvalidOperationException("Client is destroyed");
        var (_, metadata) = await TorrentCreator.CreateFromBlobsAsync(torrentName, files, options, ct);
        // v1 pieces run straight through the concatenated files; a Blob of Blobs concatenates by reference, no copy.
        using var all = new SpawnDev.SpawnJS.JSObjects.Blob(files.Select(f => f.blob));
        return await SeedFromBlobAsync(metadata, all, addOpts ?? new AddTorrentOptions(), ct);
    }

    private async Task<Torrent> SeedFromBlobAsync(TorrentMetadata metadata, SpawnDev.SpawnJS.JSObjects.Blob blob, AddTorrentOptions addOpts, CancellationToken ct)
    {
        var torrent = new Torrent();
        // Discovery starts in RegisterSeededAsync, once every piece is stored: the first announce must say "seed".
        torrent.InitFromMetadata(metadata, this, addOpts, startDiscovery: false);

        // A store that takes JS arrays gets them as they are. Anything else is a managed store (memory, native disk),
        // which holds .NET bytes by nature: the one copy into it is the store itself, not a hop on the way.
        var jsStore = torrent._store as Storage.IJSChunkStore;
        bool zeroCopy = jsStore != null && jsStore.SupportsUint8Array;
        long total = metadata.TotalLength;
        int count = metadata.PieceCount;

        // Read the next piece while the current one is written.
        Task<SpawnDev.SpawnJS.JSObjects.Uint8Array>? next = count > 0 ? BlobPieces.ReadPieceAsync(blob, total, metadata.PieceLength, 0) : null;
        try
        {
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var current = next!;
                next = null;
                using var piece = await current;
                next = i + 1 < count ? BlobPieces.ReadPieceAsync(blob, total, metadata.PieceLength, i + 1) : null;
                long expected = Math.Min(metadata.PieceLength, total - (long)i * metadata.PieceLength);
                if (piece.Length != expected)
                    throw new InvalidOperationException($"piece {i} read {piece.Length} bytes, expected {expected}: the Blob changed after it was hashed");

                await torrent.WriteStoreAsync(() => zeroCopy ? jsStore!.PutUint8ArrayAsync(i, piece, ct) : torrent._store!.PutAsync(i, piece.ReadBytes(), ct));

                // a bitfield bit is a promise that the store can serve the piece: set only after the store has taken it
                torrent.Bitfield[i] = true;
                torrent.Pieces[i] = new Piece(0);
            }
        }
        finally
        {
            // a failure mid-way leaves the read-ahead piece in flight: release its JS buffer
            if (next != null) { try { (await next).Dispose(); } catch { } }
        }
        torrent.RebuildCompletionAccounting();
        return await RegisterSeededAsync(torrent);
    }

    /// <summary>The end of seeding, shared by every seed path: mark the torrent done, unpack if the layout wants it, de-duplicate against a torrent already held, and announce it.</summary>
    private async Task<Torrent> RegisterSeededAsync(Torrent torrent)
    {
        torrent.Done = true;
        torrent.MarkCompletionNotificationRaised();

        // 🔴 SEEDING COMPLETES A TORRENT WITHOUT EVER GOING THROUGH CheckDone, so the unpack has to be
        // started here too. Without this a seeded torrent under the ContentFiles layout sits in piece files
        // until some later restart happens to run MigrateStorageLayoutAsync - meaning "seed these bytes"
        // never produces the torrent's real files on disk, which is the one thing the unpack exists for.
        torrent.StartUnpackIfNeeded();

        // Check for duplicate (WireInfoHashHex handles pure-v2 dedup)
        var existing = Torrents.FirstOrDefault(t =>
            t != torrent &&
            !string.IsNullOrEmpty(torrent.WireInfoHashHex) &&
            string.Equals(t.WireInfoHashHex, torrent.WireInfoHashHex, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;

        Torrents.Add(torrent);
        torrent.OnReady += () => OnTorrentReady?.Invoke(torrent);
        OnAdd?.Invoke(torrent);

        // Every piece is stored and Done is set, so the first announce is "started" with left 0: a seed.
        torrent.StartDiscoveryWithLocalData();
        return torrent;
    }

    // ========================
    // SERVICE WORKER STREAMING
    // ========================

    /// <summary>Register a ServiceWorkerStreamHandler to enable media streaming via service worker.</summary>
    public void RegisterStreamHandler(ServiceWorkerStreamHandler handler)
    {
        StreamHandler = handler;
        handler.OnRequest += HandleStreamRequest;
    }

    /// <summary>Handle incoming stream requests from the service worker.</summary>
    private void HandleStreamRequest(StreamRequest request)
    {
        if (request.Handled) return;

        // GetStreamUrl emits WireInfoHashHex (v1 when present, first 20 bytes of v2
        // for pure-v2), so the lookup here must match on WireInfoHashHex too.
        var torrent = Torrents.FirstOrDefault(t =>
            t.HasMetadata && string.Equals(t.WireInfoHashHex, request.InfoHash, StringComparison.OrdinalIgnoreCase));

        if (torrent?.Files == null || request.FileIndex < 0 || request.FileIndex >= torrent.Files.Length)
            return;

        request.RespondWithStream(torrent, request.FileIndex);
    }

    // ========================
    // REMOVE TORRENT
    // ========================

    /// <summary>Remove a torrent from the client.</summary>
    public async Task RemoveAsync(Torrent torrent)
    {
        Torrents.Remove(torrent);
        // PersistKey is the dir/file the torrent was ACTUALLY persisted under: WireInfoHashHex for normal torrents,
        // the provisional URL-key for Lazy-Hash torrents. Keying on WireInfoHashHex deleted a non-existent file for
        // a lazy torrent (its state lives under the provisional key), so the torrent SURVIVED remove and
        // RestoreFromStorageAsync re-added it on the next load — the "Stop doesn't work / it comes back" bug.
        var key = torrent.PersistKey;

        // 🔴 DISPOSE FIRST, THEN DELETE. Deleting first (so a throwing dispose could not skip it) let work still
        // running on the torrent - the ContentFiles unpack - write the files straight back. Dispose stops that
        // work and closes the store; it cannot skip the delete because it is caught here.
        // Also when it is disposed already or just now: that may still be writing.
        try { await torrent.DisposeAsync(); } catch { }

        if (AsyncFileSystem != null && !string.IsNullOrEmpty(key))
        {
            try
            {
                var stateFile = $"{StateDir}/{key}.state.json";
                if (await AsyncFileSystem.FileExists(stateFile))
                    await AsyncFileSystem.Remove(stateFile);
                var metaFile = $"{StateDir}/{key}.torrent";
                if (await AsyncFileSystem.FileExists(metaFile))
                    await AsyncFileSystem.Remove(metaFile);
                // Delete the cached data too - otherwise remove leaks the bytes AND a future add restores it
                // complete (the .NET-string overload already did this; the Torrent overload did not). Both roots:
                // a ContentFiles torrent's real files live in {root}-files/{key}, which remove used to leave behind.
                foreach (var dataDir in new[] { PieceDir(key), ContentDir(key) })
                    if (await AsyncFileSystem.DirectoryExists(dataDir))
                        await AsyncFileSystem.Remove(dataDir, recursive: true);
            }
            catch { }
        }

        OnRemove?.Invoke(torrent);
    }

    /// <summary>Remove a torrent by info hash (v1, full v2, or wire truncation).</summary>
    public async Task RemoveAsync(string infoHash)
    {
        var torrent = Get(infoHash);
        if (torrent != null) await RemoveAsync(torrent);
    }

    /// <summary>Remove a torrent and delete all associated data from storage.</summary>
    public async Task RemoveWithDataAsync(Torrent torrent)
    {
        // WireInfoHashHex so pure-v2 data dir ({StorageRoot}/<v2-prefix>) is actually removed
        var infoHash = torrent.WireInfoHashHex;
        await RemoveAsync(torrent);
        if (!string.IsNullOrEmpty(StorageFolder) && !string.IsNullOrEmpty(infoHash) && Directory.Exists(Path.Combine(StorageFolder, infoHash)))
        {
            try { Directory.Delete(Path.Combine(StorageFolder, infoHash), true); } catch (IOException) { }
        }
        if (AsyncFileSystem != null && !string.IsNullOrEmpty(infoHash))
        {
            // Delete piece data and content files
            foreach (var dataDir in new[] { PieceDir(infoHash), ContentDir(infoHash) })
                if (await AsyncFileSystem.DirectoryExists(dataDir))
                    await AsyncFileSystem.Remove(dataDir, recursive: true);
            // Delete persisted .torrent metadata
            var metaFile = $"{StateDir}/{infoHash}.torrent";
            if (await AsyncFileSystem.FileExists(metaFile))
                await AsyncFileSystem.Remove(metaFile);
        }
    }

    /// <summary>Remove a torrent (v1, full v2, or wire truncation) and delete all associated data.</summary>
    public async Task RemoveWithDataAsync(string infoHash)
    {
        var torrent = Get(infoHash);
        if (torrent != null) await RemoveWithDataAsync(torrent);
    }

    // ========================
    // PEER FACTORY (for tracker to create WebRTC peers)
    // ========================

    /// <summary>Factory for creating WebRTC peers. Override for platform-specific implementations.</summary>
    public Func<bool, SimplePeer>? PeerFactory { get; set; }

    /// <summary>Create a SimplePeer instance for use by trackers.</summary>
    public SimplePeer CreatePeer(bool initiator)
    {
        SimplePeer peer;
        if (PeerFactory != null)
            peer = PeerFactory(initiator);
        // RtcPeer is cross-platform via SpawnDev.RTC - works on both browser and desktop.
        // With tracker TURN credentials, the ICE servers are resolved when the peer initializes, after any credentials
        // request in flight: a tracker can hand this client an offer (and create a responder here) between the
        // registering announce and the credentials answer.
        else if (UseTrackerTurnCredentials)
            peer = new RtcPeer(initiator, GetIceServerConfigsAsync, IceTransportPolicy, trickle: false);
        else if (IceTransportPolicy != null)
            peer = new RtcPeer(initiator, GetIceServerConfigs(), IceTransportPolicy, trickle: false);
        else
            peer = new RtcPeer(initiator, IceServers, trickle: false);
        OnPeerCreated?.Invoke(peer);
        return peer;
    }

    // ========================
    // DESTROY
    // ========================

    public async ValueTask DisposeAsync()
    {
        if (Destroyed) return;
        Destroyed = true;

        foreach (var torrent in Torrents.ToArray())
        {
            try { await torrent.DisposeAsync(); } catch { }
        }
        Torrents.Clear();

        // Release the DHT UDP socket + routing-table worker. Without this,
        // the socket leaks across tests on the same port, and any call to
        // EnsureDhtAsync from a subsequent client collides on bind.
        if (Dht != null)
        {
            try { await Dht.DisposeAsync(); } catch { }
            Dht = null;
        }

        // Release the inbound TCP listener if one was started. Same rationale
        // as DHT: the listening socket leaks across tests if not explicitly
        // closed and the next bind on the same port fails.
        if (TcpListener != null)
        {
            try { await TcpListener.DisposeAsync(); } catch { }
            TcpListener = null;
        }

        _http.Dispose();
    }
}

// ========================
// OPTIONS
// ========================

/// <summary>How a persistent store lays a torrent's data out on disk.</summary>
public enum TorrentStorageLayout
{
    /// <summary>
    /// One file per PIECE (<c>{basePath}/piece_{index}</c>). The original layout.
    /// </summary>
    /// <remarks>
    /// ⚠️ Every read of a piece pays a per-file open. MEASURED 2026-09-09 in a dedicated worker
    /// (<c>OpfsLayoutProbe</c>): 681 x 64 KiB entries cost 1733 ms against 66 ms for the same bytes in one
    /// file, and the gap GROWS with piece count (22.5x at 128 entries, 33.3x at 1362) because the one-file
    /// cost is flat. Kept as the default so existing caches are not orphaned.
    /// </remarks>
    PieceFiles = 0,

    /// <summary>
    /// The torrent's own files and folders, written literally (<c>{basePath}/files/{path}</c>), the way a
    /// desktop torrent client does. Pieces are written into their content files at the right offsets.
    /// </summary>
    /// <remarks>
    /// ⚠️ Requires the file list, so a torrent gets this layout only once metadata is known. It also needs
    /// a persisted bitfield, because a piece no longer has a file whose existence can be tested - see
    /// <see cref="Storage.AsyncFSFileStore"/>.
    /// </remarks>
    ContentFiles = 1,
}

public class WebTorrentClientOptions
{
    /// <summary>
    /// How persistent stores lay data out. Defaults to <see cref="TorrentStorageLayout.PieceFiles"/>.
    /// </summary>
    /// <remarks>
    /// 🔴 CHANGING THIS ORPHANS AN EXISTING CACHE. The two layouts use different store directories
    /// (<c>webtorrent/{key}</c> vs <c>webtorrent-files/{key}</c>) precisely so they can never be read as
    /// each other - a piece store's <c>piece_0</c> interpreted as content bytes would be silent corruption.
    /// A torrent cached under the other layout is moved over, not downloaded again, by
    /// <see cref="WebTorrentClient.InitStorageAsync"/> (<see cref="WebTorrentClient.MigrateStorageLayoutAsync"/>).
    /// </remarks>
    public TorrentStorageLayout StorageLayout { get; set; } = TorrentStorageLayout.PieceFiles;

    /// <summary>See <see cref="WebTorrentClient.StorageRoot"/>. Default <see cref="WebTorrentClient.DefaultStorageRoot"/>;
    /// give each app on a shared web origin its own.</summary>
    public string StorageRoot { get; set; } = WebTorrentClient.DefaultStorageRoot;

    /// <summary>See <see cref="WebTorrentClient.ResumeRestoredTorrents"/>. Default false.</summary>
    public bool ResumeRestoredTorrents { get; set; }

    public string? PeerId { get; set; }
    public int MaxConns { get; set; } = WebTorrentClient.DefaultMaxConns;
    /// <summary>Enable BEP 19 web seeds. Default true.</summary>
    public bool EnableWebSeeds { get; set; } = true;
    /// <summary>Enable trackers (WebSocket + HTTP + UDP). Default true.</summary>
    public bool EnableTrackers { get; set; } = true;
    /// <summary>Enable DHT peer discovery (BEP 5, desktop only). Default true.</summary>
    public bool EnableDht { get; set; } = true;
    /// <summary>Enable Local Service Discovery (BEP 14, desktop only). Default true.</summary>
    public bool EnableLsd { get; set; } = true;
    /// <summary>Enable Peer Exchange (BEP 11). Default true.</summary>
    public bool EnableUtPex { get; set; } = true;
    /// <summary>DHT node ID (20 bytes). Auto-generated if null.</summary>
    public byte[]? NodeId { get; set; }
    /// <summary>Download speed limit in bytes/sec. -1 = unlimited.</summary>
    public long DownloadLimit { get; set; } = -1;
    /// <summary>Upload speed limit in bytes/sec. -1 = unlimited.</summary>
    public long UploadLimit { get; set; } = -1;
    public string[]? IceServers { get; set; }
    /// <summary>
    /// Ask every WebSocket tracker for short-lived TURN credentials (SpawnDev.RTC tracker-issued credentials; hub.spawndev.com
    /// issues them) and give them to every WebRTC peer this client creates, so two peers that cannot reach each other
    /// directly (symmetric NATs) can relay through the tracker's TURN server. The credentials are minted for this client's
    /// peer id and work only while it stays announced; they are re-requested before they expire. Off by default: relayed
    /// torrent traffic costs the TURN server's bandwidth, and a tracker that does not issue credentials only produces a warning.
    /// </summary>
    public bool UseTrackerTurnCredentials { get; set; }
    /// <summary>
    /// ICE transport policy for this client's WebRTC peers: null or "all" (default), or "relay" to use relay (TURN)
    /// candidates only. "relay" is a test and diagnostic switch (proves a path through TURN); with no TURN server it
    /// gathers no candidates and nothing connects.
    /// </summary>
    public string? IceTransportPolicy { get; set; }
    /// <summary>Default WSS trackers merged into every torrent for peer discovery. Set to empty array to disable.</summary>
    public string[]? DefaultTrackers { get; set; }
    /// <summary>
    /// Bind a TCP peer-wire listener at this port and auto-start it on construction.
    /// `null` (default) = no listener (back-compat). `0` = kernel-assigned ephemeral
    /// port; read <see cref="WebTorrentClient.TcpListener"/>.LocalEndPoint.Port back to
    /// learn the actual port. `&gt;0` = bind that specific port. Desktop only -
    /// browser-side ignores. Lets mainline clients (qBittorrent, libtorrent,
    /// Transmission) dial in by IP+port to leech torrents we're seeding.
    /// </summary>
    public int? TcpListenPort { get; set; }
    /// <summary>Local address to bind <see cref="TcpListenPort"/> to. Defaults to
    /// <see cref="System.Net.IPAddress.Any"/> so external peers can reach the
    /// listener. Pass <see cref="System.Net.IPAddress.Loopback"/> for localhost-only
    /// test harnesses. Ignored when <see cref="TcpListenPort"/> is null.</summary>
    public System.Net.IPAddress? TcpListenAddress { get; set; }
    /// <summary>
    /// When <c>true</c> AND a <see cref="WebTorrentClient.TcpListener"/> is
    /// running, every HTTP / UDP tracker announce includes the listener's
    /// actual port in the BEP 3 <c>port=</c> field so trackers put us in their
    /// compact peer list and other clients (mainline + ours) can dial in.
    /// Default <c>false</c> = legacy behavior (HTTP tracker advertised
    /// <c>port=0</c>, UDP tracker advertised <c>6881</c>). WebSocket/WebRTC
    /// tracker signaling is unaffected. Desktop only - has no effect in the
    /// browser since browsers can't bind a listener anyway. Only relevant when
    /// the listener is reachable from outside (port-forwarded, public IP, or
    /// local subnet) - advertising a port that nobody can reach is harmless
    /// but useless.
    /// </summary>
    public bool AdvertiseTcpListenerToTrackers { get; set; }
    public HttpClient? HttpClient { get; set; }
    /// <summary>Async file system for persistent storage: OPFS in the BROWSER. (The piece stores need a browser file system; a native <c>IAsyncFS</c> does not work as a piece store, use <see cref="StorageFolder"/> on desktop.)</summary>
    public SpawnDev.AsyncFileSystem.IAsyncFS? AsyncFileSystem { get; set; }
    /// <summary>Desktop: keep each torrent's pieces as files under this folder instead of in memory. See <see cref="WebTorrentClient.StorageFolder"/>.</summary>
    public string? StorageFolder { get; set; }
    /// <summary>Service worker stream handler for media streaming.</summary>
    public ServiceWorkerStreamHandler? StreamHandler { get; set; }
    /// <summary>IP addresses to block from connecting.</summary>
    public HashSet<string>? Blocklist { get; set; }
    /// <summary>Portable crypto for Ed25519 verification (BEP 44/46). Required for secure mutable DHT operations.</summary>
    public IPortableCrypto? Crypto { get; set; }
    /// <summary>Optional piece-hash engine override. Default
    /// <see cref="SystemCryptoPieceHashEngine"/> (System.Security.Cryptography).
    /// Provide a custom <see cref="IPieceHashEngine"/> here to route piece
    /// verification through a GPU / batched implementation.</summary>
    public IPieceHashEngine? PieceHashEngine { get; set; }

    /// <summary>
    /// High-level upload bandwidth policy. <see cref="BandwidthPolicy.Unlimited"/>
    /// (default) preserves legacy behavior. Other values translate to a
    /// concrete <see cref="WebTorrentClient.UploadRateLimiter"/> rate via
    /// <see cref="BandwidthPolicyExtensions.ToUploadBytesPerSec"/>. When
    /// <see cref="UploadLimit"/> is set explicitly (>= 0), it wins over the
    /// policy - the policy is the convenience layer for callers who want to
    /// say "be reasonable on a metered connection" without picking a number.
    /// </summary>
    public BandwidthPolicy BandwidthPolicy { get; set; } = BandwidthPolicy.Unlimited;
}

public class AddTorrentOptions
{
    public bool DisableWebSeeds { get; set; }
    public string Strategy { get; set; } = "rarest";
    public string? Path { get; set; }
    /// <summary>
    /// Add torrent in paused state. Metadata will download (via ut_metadata),
    /// but no piece data downloads until files are selected or a read/stream is requested.
    /// </summary>
    public bool Paused { get; set; }
    /// <summary>
    /// Start with no pieces selected (but still connect to peers, unlike Paused).
    /// Files must be individually selected before their pieces download.
    /// </summary>
    public bool Deselect { get; set; }
    /// <summary>Skip piece verification on start (trust existing store data).</summary>
    public bool SkipVerify { get; set; }
    /// <summary>Max simultaneous web seed connections for this torrent.</summary>
    public int MaxWebConns { get; set; } = 4; // parallel HTTP web-seed range requests. Kept <= the browser's ~6/origin HTTP/1.1 cap to avoid queueing; browser throughput is bounded by single-thread per-piece processing, not connection count.
    /// <summary>Seconds between "no peers" event checks. Default 30.</summary>
    public int NoPeersIntervalTime { get; set; } = 30;
}
