namespace SpawnDev.WebTorrent;

/// <summary>
/// Peer discovery orchestrator — manages trackers (WebSocket, HTTP, UDP).
/// Direct 1:1 port of torrent-discovery/index.js.
/// </summary>
public class Discovery : IAsyncDisposable
{
    public const int DefaultIntervalMs = 15 * 60 * 1000;  // 15 minutes

    public string InfoHashHex { get; }
    public byte[] InfoHash { get; }
    public byte[] PeerId { get; }
    public bool Destroyed { get; private set; }

    private readonly List<WebSocketTracker> _wsTrackers = new();
    private readonly List<(WebSocketTracker tracker, Action handler)> _announceHandlers = new();
    private readonly List<HttpTracker> _httpTrackers = new();
    private readonly List<UdpTrackerClient> _udpTrackers = new();
    private readonly Func<bool, SimplePeer> _createPeerFunc;
    private readonly HttpClient _http;
    private readonly bool _requestTurnCredentials;
    private readonly Func<AnnounceOptions>? _currentStats;
    private AnnounceOptions _lastOptions = new();

    internal static AnnounceOptions PeriodicOptions(AnnounceOptions current) => new()
    {
        Port = current.Port,
        Uploaded = current.Uploaded,
        Downloaded = current.Downloaded,
        Left = current.Left,
        Numwant = current.Numwant,
        Event = current.Event == "paused" ? "paused" : null
    };

    private AnnounceOptions GetPeriodicOptions()
    {
        var current = _currentStats?.Invoke() ?? _lastOptions;
        var periodic = PeriodicOptions(current);
        if (periodic.Port == 0) periodic.Port = _lastAdvertisedPort;
        return periodic;
    }

    /// <summary>
    /// The torrent's CURRENT uploaded / downloaded / left, merged into every announce, periodic ones included - as
    /// bittorrent-tracker's <c>_defaultAnnounceOpts</c> merges the torrent's <c>_getAnnounceOpts()</c>. Without it the
    /// re-announces went out as <c>new AnnounceOptions { Port }</c>: left=0, so a peer still downloading was reported
    /// as a seed (and SpawnDev.RTC.Server marks a left=0 peer a seeder for good).
    /// </summary>
    private AnnounceOptions WithCurrentStats(AnnounceOptions opts)
    {
        var s = _currentStats?.Invoke();
        if (s == null) return opts;
        return new AnnounceOptions
        {
            Event = opts.Event, Port = opts.Port > 0 ? opts.Port : s.Port, Numwant = opts.Numwant,
            Uploaded = s.Uploaded, Downloaded = s.Downloaded, Left = s.Left,
        };
    }

    /// <summary>The WebSocket (WebRTC signaling) trackers this torrent announces to. Shared connections: the same
    /// instance serves every torrent of the client that uses that tracker URL.</summary>
    public IReadOnlyList<WebSocketTracker> WebSocketTrackers => _wsTrackers;

    /// <summary>Port advertised on the most recent explicit announce. The
    /// tracker-scheduled re-announce callbacks read this so the BEP 3
    /// <c>port=</c> field stays consistent across the announce cycle (otherwise
    /// the first announce would advertise our TcpListener and every periodic
    /// follow-up would advertise port 0).</summary>
    private int _lastAdvertisedPort;

    // ========================
    // EVENTS
    // ========================

    /// <summary>Peer discovered (SimplePeer for WebRTC, or "ip:port" string for TCP).</summary>
    public event Action<SimplePeer>? OnWebRtcPeer;
    public event Action<string>? OnTcpPeer;  // "ip:port"
    public event Action? OnTrackerAnnounce;
    public event Action<string>? OnWarning;

    /// <summary>Given a peer id (lowercase hex), true when no WebRTC connection to that peer is wanted, because it is connected another way:
    /// WebSocket trackers then hold its offers and answers, and use them only if that changes. WebRTC connections themselves are limited to
    /// two per peer without this. Set by <see cref="Torrent"/>.</summary>
    public Func<string, bool>? IsConnectedToPeer { get; set; }
    public event Action<TrackerUpdate>? OnTrackerUpdate;

    // ========================
    // CONSTRUCTOR
    // ========================

    /// <param name="requestTurnCredentials">Ask each WebSocket tracker for TURN credentials (kept fresh) so the peers
    /// this client creates can relay through the tracker's TURN server. See
    /// <see cref="WebTorrentClientOptions.UseTrackerTurnCredentials"/>.</param>
    /// <param name="currentStats">The torrent's current uploaded / downloaded / left (left &lt; 0 = unknown, before
    /// metadata), read for EVERY announce including the trackers' periodic ones. Null keeps the caller's values.</param>
    public Discovery(byte[] infoHash, byte[] peerId, string[] announceUrls,
                     Func<bool, SimplePeer> createPeerFunc, HttpClient http, bool requestTurnCredentials = false,
                     Func<AnnounceOptions>? currentStats = null)
    {
        _requestTurnCredentials = requestTurnCredentials;
        _currentStats = currentStats;
        InfoHash = infoHash;
        InfoHashHex = Convert.ToHexString(infoHash).ToLowerInvariant();
        PeerId = peerId;
        _createPeerFunc = createPeerFunc;
        _http = http;

        // One for all trackers: it limits the connections to a peer found through several.
        var gate = new PeerConnectGate(Convert.ToHexString(peerId).ToLowerInvariant(), id => IsConnectedToPeer?.Invoke(id) ?? false);

        if (WebTorrentClient.VerboseLogging) Console.WriteLine($"[Discovery] Creating for {InfoHashHex}, {announceUrls.Length} trackers");
        foreach (var url in announceUrls)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            if (WebTorrentClient.VerboseLogging) Console.WriteLine($"[Discovery] Tracker: {url}");

            if (url.StartsWith("wss://") || url.StartsWith("ws://"))
            {
                // Use shared tracker pool - one WebSocket per URL across all torrents, given back in DisposeAsync
                var tracker = WebSocketTracker.Acquire(url, peerId, createPeerFunc);
                // Subscribe this torrent's handlers to the shared connection
                tracker.Subscribe(infoHash,
                    onPeer: (peer) => OnWebRtcPeer?.Invoke(peer),
                    peerFactory: createPeerFunc,
                    onUpdate: (update) => OnTrackerUpdate?.Invoke(update),
                    onWarning: (msg) => OnWarning?.Invoke(msg),
                    gate: gate);
                Action announceHandler = () =>
                {
                    if (Destroyed) return;
                    // Once, not twice: each announce makes up to five connections.
                    if (!tracker.TakeWaitingAnnounce(infoHash)) _ = AnnounceWebSocketAsync(tracker, GetPeriodicOptions());
                    OnTrackerAnnounce?.Invoke();
                };
                tracker.OnAnnounce += announceHandler;
                _announceHandlers.Add((tracker, announceHandler));
                _wsTrackers.Add(tracker);
            }
            else if (url.StartsWith("http://") || url.StartsWith("https://"))
            {
                var tracker = new HttpTracker(url, infoHash, peerId, http);
                tracker.OnPeer += (addr) => OnTcpPeer?.Invoke(addr);
                tracker.OnWarning += (msg) => OnWarning?.Invoke(msg);
                tracker.OnAnnounce += () =>
                {
                    _ = tracker.AnnounceAsync(GetPeriodicOptions());
                    OnTrackerAnnounce?.Invoke();
                };
                _httpTrackers.Add(tracker);
            }
            else if (url.StartsWith("udp://") && !OperatingSystem.IsBrowser())
            {
                var tracker = new UdpTrackerClient(url, peerId);
                tracker.OnPeer += (addr) => OnTcpPeer?.Invoke(addr);
                tracker.OnWarning += (msg) => OnWarning?.Invoke(msg);
                tracker.OnAnnounce += () => OnTrackerAnnounce?.Invoke();
                _udpTrackers.Add(tracker);
            }
        }
    }

    // ========================
    // ANNOUNCE
    // ========================

    /// <summary>
    /// Send announce to all trackers. Per-tracker failures are isolated — one tracker
    /// going down (network unreachable, WSS handshake rejected, etc.) does NOT cancel
    /// announces to the others. Tracker failover: callers get whatever peer information
    /// is reachable rather than all-or-nothing on a single bad tracker. Failures surface
    /// via OnWarning for the caller to log / retry.
    /// </summary>
    public async Task AnnounceAsync(AnnounceOptions? opts = null)
    {
        if (Destroyed) return;
        var supplied = opts ?? new AnnounceOptions();
        opts = WithCurrentStats(supplied);

        // Capture the advertised port so periodic tracker-scheduled re-announces
        // (HttpTracker._announceTimer, WebSocketTracker.OnAnnounce) keep
        // advertising the same port as the initial AnnounceAsync call.
        _lastAdvertisedPort = opts.Port;
        _lastOptions = opts;

        var tasks = new List<Task>();
        foreach (var t in _wsTrackers)
        {
            tasks.Add(AnnounceWithIsolation(() => AnnounceWebSocketAsync(t, opts), $"ws:{t.AnnounceUrl}"));
        }
        foreach (var t in _httpTrackers)
        {
            tasks.Add(AnnounceWithIsolation(() => t.AnnounceAsync(opts), $"http:{t.AnnounceUrl}"));
        }
        foreach (var t in _udpTrackers)
        {
            // StopAsync owns the UDP stopped announce and closes the socket. Routing
            // "stopped" through AnnounceAsync and then disposing the tracker used to
            // send the same event twice.
            if (opts.Event == "stopped")
            {
                tasks.Add(AnnounceWithIsolation(() => t.StopAsync(), "udp"));
            }
            else if (!t.IsConnected)
            {
                // 6881 default = classic BitTorrent. opts.Port > 0 means we have
                // a TcpListenerService and want trackers to put us in their
                // compact peer list at our actual port. The reannounce loop
                // inside UdpTrackerClient reuses _currentPort, so this single
                // call locks the advertised port for the lifetime of the tracker.
                var advertisePort = opts.Port > 0 ? opts.Port : 6881;
                var initialEvent = opts.Event switch
                {
                    "completed" => UdpTrackerClient.AnnounceEvent.Completed,
                    "paused" => UdpTrackerClient.AnnounceEvent.Paused,
                    "started" => UdpTrackerClient.AnnounceEvent.Started,
                    _ => GetPeriodicOptions().Event == "paused"
                        ? UdpTrackerClient.AnnounceEvent.Paused
                        : UdpTrackerClient.AnnounceEvent.Started,
                };
                tasks.Add(AnnounceWithIsolation(() => t.StartAsync(InfoHash, advertisePort,
                    stats: GetPeriodicOptions, initialEvent: initialEvent), "udp"));
            }
            else
            {
                // Explicit state transitions (paused, resumed, completed) must reach
                // an already-connected UDP tracker as well as its periodic timer.
                var current = opts;
                tasks.Add(AnnounceWithIsolation(() => t.AnnounceAsync(InfoHash,
                    _lastAdvertisedPort > 0 ? _lastAdvertisedPort : 6881,
                    current.Uploaded, current.Downloaded, current.Left,
                    UdpTrackerClient.ParseEvent(current.Event)), "udp"));
            }
        }

        await Task.WhenAll(tasks);
        OnTrackerAnnounce?.Invoke();
    }

    /// <summary>
    /// Runs a tracker announce and catches any failure, surfacing it via OnWarning
    /// instead of propagating to the caller. Prevents one bad tracker from collapsing
    /// an `await Task.WhenAll(allTrackers)`.
    /// </summary>
    private async Task AnnounceWithIsolation(Func<Task> announce, string trackerLabel)
    {
        try { await announce().ConfigureAwait(false); }
        catch (Exception ex)
        {
            OnWarning?.Invoke($"Tracker announce failed [{trackerLabel}]: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Announce completion to all trackers.</summary>
    public async Task CompleteAsync()
    {
        var opts = PeriodicOptions(_currentStats?.Invoke() ?? _lastOptions);
        opts.Event = "completed";
        await AnnounceAsync(opts);
    }

    /// <summary>Announce stopped to all trackers.</summary>
    public async Task StopAsync()
    {
        var opts = PeriodicOptions(_currentStats?.Invoke() ?? _lastOptions);
        opts.Event = "stopped";
        await AnnounceAsync(opts);
    }

    // ========================
    // DISPOSE
    // ========================

    /// <summary>
    /// Announce to one WebSocket tracker. With TURN credentials requested and none held yet, the peer first registers with
    /// an announce that carries no offers (numwant 0), then asks for credentials, then announces for real: the offers in
    /// an announce are WebRTC peers created on the spot, and a tracker issues credentials only to an announced peer, so
    /// without this order the first offers of every session would go out with no TURN server.
    /// </summary>
    private async Task AnnounceWebSocketAsync(WebSocketTracker t, AnnounceOptions opts)
    {
        // Only an announce that brings in peers needs the credentials first: a "stopped" (or numwant 0) announce makes no
        // connections, and it used to wait the full 10 s request timeout on a tracker without the extension, at every dispose.
        bool wantsPeers = opts.Event != "stopped" && opts.Numwant > 0;
        if (_requestTurnCredentials && wantsPeers && t.TurnCredentials == null && !t.TurnUnavailable)
        {
            await t.AnnounceAsync(InfoHash, new AnnounceOptions
            {
                Uploaded = opts.Uploaded, Downloaded = opts.Downloaded, Left = opts.Left, Event = opts.Event, Port = opts.Port, Numwant = 0,
            }, PeerId).ConfigureAwait(false);
            await t.EnsureTurnCredentialsAsync().ConfigureAwait(false);
            // The registering announce already carried the event ("started"); the real one is a regular announce.
            opts = new AnnounceOptions
            {
                Uploaded = opts.Uploaded, Downloaded = opts.Downloaded, Left = opts.Left, Port = opts.Port, Numwant = opts.Numwant,
                Event = opts.Event == "started" ? null : opts.Event,
            };
        }
        await t.AnnounceAsync(InfoHash, opts, PeerId).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Destroyed) return;
        Destroyed = true;

        // Unsubscribe from shared trackers instead of disposing them (shared pool)
        foreach (var t in _wsTrackers)
            t.Unsubscribe(InfoHash);
        // Remove OnAnnounce handlers to prevent leaked re-announces
        foreach (var (tracker, handler) in _announceHandlers)
            tracker.OnAnnounce -= handler;
        _announceHandlers.Clear();
        // The last torrent on a tracker closes its socket. Waited for (briefly: a tracker may never answer the close), so a client that adds
        // the torrent again is not on the tracker twice under one peer id.
        await Task.WhenAny(Task.WhenAll(_wsTrackers.Select(t => t.ReleaseAsync().AsTask())), Task.Delay(2000)).ConfigureAwait(false);
        foreach (var t in _httpTrackers)
            await t.DisposeAsync();
        foreach (var t in _udpTrackers)
            await t.DisposeAsync();

        _wsTrackers.Clear();
        _httpTrackers.Clear();
        _udpTrackers.Clear();
    }
}
