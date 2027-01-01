using System.Collections.Concurrent;
using System.Security.Cryptography;
using SpawnDev.RTC.Signaling;
using RtcAnnounceOptions = SpawnDev.RTC.Signaling.AnnounceOptions;

namespace SpawnDev.WebTorrent;

/// <summary>
/// WebSocket BitTorrent tracker client. Thin adapter over
/// <see cref="TrackerSignalingClient"/> from <c>SpawnDev.RTC.Signaling</c>.
/// Keeps the source-compatible pre-3.1.0 public surface (<see cref="GetOrCreate"/>,
/// <see cref="Subscribe"/>, <see cref="AnnounceAsync"/>, events) but delegates the
/// wire protocol, socket pool, reconnect logic, and announce framing to the
/// generic signaling client. WebTorrent-specific logic (<see cref="SimplePeer"/>
/// factories, offer_id/peer bookkeeping) lives in <see cref="SimplePeerRoomHandler"/>.
/// </summary>
public class WebSocketTracker : IAsyncDisposable
{
    // Wire constants - kept for source-compat with consumers that reference them.
    public const int ReconnectMinimum = TrackerSignalingClient.ReconnectMinimum;
    public const int ReconnectMaximum = TrackerSignalingClient.ReconnectMaximum;
    public const int ReconnectVariance = TrackerSignalingClient.ReconnectVariance;
    public const int OfferTimeout = TrackerSignalingClient.OfferTimeout;
    public const int DefaultAnnounceInterval = TrackerSignalingClient.DefaultAnnounceInterval;
    public const int MaxOffers = TrackerSignalingClient.MaxOffers;

    // ========================
    // SHARED POOL
    // One WebSocketTracker per (announceUrl, peerId). Wraps one shared
    // TrackerSignalingClient (which has its own pool - we do not double-pool the
    // underlying socket).
    // ========================
    private static readonly ConcurrentDictionary<string, WebSocketTracker> _pool = new();
    private static readonly object _poolLock = new();
    private readonly string _poolKey;
    private int _users;          // torrents that hold it (Acquire / ReleaseAsync)
    private bool _callerOwned;   // handed out by GetOrCreate: whoever asked for it disposes it

    /// <summary>Dispose and drop every pooled tracker client. Also clears the
    /// underlying <see cref="TrackerSignalingClient"/> pool.</summary>
    public static void ClearPool()
    {
        foreach (var t in _pool.Values)
            _ = t.DisposeAsync();
        _pool.Clear();
        TrackerSignalingClient.ClearPool();
    }

    /// <summary>
    /// Get or create a shared <see cref="WebSocketTracker"/> for the given URL and
    /// peer id. The first call with a given (url, peerId) pair wins - subsequent
    /// calls return the cached instance, and the <paramref name="createPeerFunc"/>
    /// from later calls is ignored (matches pre-3.1.0 behaviour). It stays connected until <see cref="DisposeAsync"/> or
    /// <see cref="ClearPool"/>; the ones a client's torrents use close with the last torrent that uses them.
    /// </summary>
    public static WebSocketTracker GetOrCreate(string announceUrl, byte[] peerId, Func<bool, SimplePeer> createPeerFunc)
    {
        lock (_poolLock)
        {
            var tracker = Take(announceUrl, peerId, createPeerFunc);
            tracker._callerOwned = true;
            return tracker;
        }
    }

    /// <summary>For one torrent, which gives it back with <see cref="ReleaseAsync"/>.</summary>
    internal static WebSocketTracker Acquire(string announceUrl, byte[] peerId, Func<bool, SimplePeer> createPeerFunc)
    {
        lock (_poolLock)
        {
            var tracker = Take(announceUrl, peerId, createPeerFunc);
            tracker._users++;
            return tracker;
        }
    }

    /// <summary>
    /// The torrent is done with this tracker. The last one closes the socket, as the JS bittorrent-tracker client does. Up to 4.2.26 nothing
    /// did: every client that ended left its tracker sockets open, reconnecting when they dropped, for as long as the page or process lived.
    /// </summary>
    internal ValueTask ReleaseAsync()
    {
        lock (_poolLock)
        {
            if (--_users > 0 || _callerOwned) return ValueTask.CompletedTask;
            _pool.TryRemove(new KeyValuePair<string, WebSocketTracker>(_poolKey, this));
        }
        return DisposeAsync();
    }

    private static string PoolKey(string announceUrl, byte[] peerId) => announceUrl + ":" + Convert.ToHexString(peerId);

    /// <summary>The live tracker of this peer in the pool, or null (tests).</summary>
    internal static WebSocketTracker? Find(string announceUrl, byte[] peerId)
        => _pool.TryGetValue(PoolKey(announceUrl, peerId), out var t) && !t.Destroyed ? t : null;

    // Under _poolLock.
    private static WebSocketTracker Take(string announceUrl, byte[] peerId, Func<bool, SimplePeer> createPeerFunc)
    {
        var key = PoolKey(announceUrl, peerId);
        if (_pool.TryGetValue(key, out var existing) && !existing.Destroyed) return existing;
        return _pool[key] = new WebSocketTracker(announceUrl, peerId, createPeerFunc);
    }

    // ========================
    // STATE
    // ========================
    public string AnnounceUrl => _signal.AnnounceUrl;
    public bool Destroyed => _signal.Destroyed;
    public bool Reconnecting => _signal.Reconnecting;
    public int Retries => _signal.Retries;
    /// <summary>True while the tracker WebSocket is open. The socket connects asynchronously after
    /// <see cref="GetOrCreate"/>; announces and credentials requests made before that wait for it.</summary>
    public bool Connected => _signal.IsConnected;

    private readonly TrackerSignalingClient _signal;
    private readonly Func<bool, SimplePeer> _defaultFactory;
    private readonly ConcurrentDictionary<string, SimplePeerRoomHandler> _handlers = new();

    // ========================
    // EVENTS
    // ========================
    /// <summary>A WebRTC peer is ready (offer received and answered, or our offer was answered).</summary>
    public event Action<SimplePeer>? OnPeer;

    /// <summary>Tracker response with swarm stats.</summary>
    public event Action<TrackerUpdate>? OnUpdate;

    /// <summary>Non-fatal warning.</summary>
    public event Action<string>? OnWarning;

    /// <summary>Socket (re)connected - a good moment to announce.</summary>
    public event Action? OnAnnounce;

    /// <summary>
    /// Raised for every set of TURN credentials the tracker issues to this peer, including each refresh
    /// requested by <see cref="RequestTurnCredentialsAsync"/> with <c>keepFresh</c>.
    /// </summary>
    public event Action<TrackerTurnCredentials>? OnTurnCredentials;

    /// <summary>The latest TURN credentials the tracker issued to this peer, or null.</summary>
    public TrackerTurnCredentials? TurnCredentials => _signal.TurnCredentials;

    /// <summary>
    /// Asks the tracker for TURN credentials over this peer's own announce socket (<c>{"action":"turn_credentials"}</c>).
    /// The tracker mints them for this socket's peer id only, and a tracker-gated TURN server (hub.spawndev.com) accepts
    /// them only while this peer stays announced, so call it after <see cref="AnnounceAsync"/>. With
    /// <paramref name="keepFresh"/> the credentials are re-requested at three quarters of each lifetime and
    /// <see cref="OnTurnCredentials"/> fires with every new set. Throws <see cref="InvalidOperationException"/> when the
    /// tracker refuses (not announced yet, or the tracker does not issue credentials) and <see cref="TimeoutException"/>
    /// when it does not answer within <paramref name="timeout"/> (default 10 s).
    /// </summary>
    public Task<TrackerTurnCredentials> RequestTurnCredentialsAsync(bool keepFresh = false, TimeSpan? timeout = null, CancellationToken ct = default)
        => _signal.RequestTurnCredentialsAsync(keepFresh, timeout, ct);

    private readonly object _turnLock = new();
    private Task<TrackerTurnCredentials>? _turnInFlight;

    /// <summary>
    /// Requests kept-fresh TURN credentials once for this (shared) tracker connection. Concurrent and later callers await
    /// the SAME request (a caller that returned early would create peers before the credentials arrived). A refusal (the
    /// tracker does not issue them, or the peer is not announced yet) is reported through <see cref="OnWarning"/> and lets
    /// a later call try again. Used by <see cref="Discovery"/> when
    /// <see cref="WebTorrentClientOptions.UseTrackerTurnCredentials"/> is on.
    /// </summary>
    internal async Task EnsureTurnCredentialsAsync()
    {
        if (TurnCredentials != null) return;
        Task<TrackerTurnCredentials> request;
        lock (_turnLock) request = _turnInFlight ??= RequestTurnCredentialsAsync(keepFresh: true);
        try
        {
            await request.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_turnLock) if (ReferenceEquals(_turnInFlight, request)) _turnInFlight = null;
            // A tracker that does not answer at all does not speak the turn_credentials extension (tracker.openwebtorrent.com
            // ignores it). Asking again on every announce cost a 10 s wait each time, a stop included. A refusal is an answer
            // ("not announced yet" is temporary), so only a timeout marks the tracker.
            if (ex is TimeoutException) TurnUnavailable = true;
            OnWarning?.Invoke($"No TURN credentials from {AnnounceUrl}: {ex.Message}");
        }
    }

    /// <summary>True once this tracker connection did not answer a TURN credentials request at all: it is not asked again.</summary>
    internal bool TurnUnavailable { get; private set; }

    /// <summary>The credentials request in flight, if any (completed once credentials were issued or refused).</summary>
    internal Task? TurnCredentialsRequest { get { lock (_turnLock) return _turnInFlight; } }

    // ========================
    // CONSTRUCTOR
    // ========================
    private readonly string _ownId;

    private WebSocketTracker(string announceUrl, byte[] peerId, Func<bool, SimplePeer> createPeerFunc)
    {
        _defaultFactory = createPeerFunc;
        _poolKey = PoolKey(announceUrl, peerId);
        _ownId = Convert.ToHexString(peerId).ToLowerInvariant();
        _signal = TrackerSignalingClient.GetOrCreate(announceUrl, peerId);

        _signal.OnConnected += () => OnAnnounce?.Invoke();
        _signal.OnWarning += w => OnWarning?.Invoke(w);
        _signal.OnTurnCredentials += c => OnTurnCredentials?.Invoke(c);
        _signal.OnSwarmStats += (room, stats) =>
        {
            var update = new TrackerUpdate
            {
                AnnounceUrl = announceUrl,
                Complete = stats.Complete,
                Incomplete = stats.Incomplete,
            };
            if (_handlers.TryGetValue(room.ToWireString(), out var h))
                h.RaiseUpdate(update);
            OnUpdate?.Invoke(update);
        };
    }

    /// <summary>
    /// How many offers an announce needs. Each is a whole connection, open until somebody answers or it expires, and Chrome refuses a page
    /// more than 500, closed ones included until its garbage collector has run. A torrent that was alone, or connected to everybody there,
    /// still made five for each tracker with every announce. One is always made: the count may be old, and a newcomer brings its own.
    /// </summary>
    internal static int OffersNeeded(int asked, int peersInSwarm, int connections)
        => peersInSwarm < 1 ? asked : Math.Clamp(PeerConnectGate.MaxPerPeer * (peersInSwarm - 1) - connections, Math.Min(1, asked), asked);

    /// <summary>How long after an announce whose offers could not be made it is sent again.</summary>
    internal int RetryOffersMs { get; set; } = 10_000;

    // ========================
    // SUBSCRIBE / UNSUBSCRIBE (per-torrent)
    // ========================
    /// <summary>Subscribe to events for a specific info_hash on this shared tracker connection.</summary>
    public void Subscribe(byte[] infoHash, Action<SimplePeer> onPeer, Func<bool, SimplePeer>? peerFactory = null, Action<TrackerUpdate>? onUpdate = null, Action<string>? onWarning = null)
        => Subscribe(infoHash, onPeer, peerFactory, onUpdate, onWarning, (Func<string, bool>?)null);

    /// <summary>Subscribe to events for a specific info_hash on this shared tracker connection.</summary>
    /// <param name="isConnectedToPeer">Given a peer id (lowercase hex), true when the subscriber already has a live connection to
    /// that peer: its offers and answers are then held, and used only if that connection dies, so periodic announces do not pile up
    /// duplicate connections.</param>
    public void Subscribe(byte[] infoHash, Action<SimplePeer> onPeer, Func<bool, SimplePeer>? peerFactory, Action<TrackerUpdate>? onUpdate, Action<string>? onWarning, Func<string, bool>? isConnectedToPeer)
        => Subscribe(infoHash, onPeer, peerFactory, onUpdate, onWarning, new PeerConnectGate(_ownId, isConnectedToPeer));

    /// <param name="gate">Shared by all trackers of one torrent: it limits the connections to a peer found through several.</param>
    internal void Subscribe(byte[] infoHash, Action<SimplePeer> onPeer, Func<bool, SimplePeer>? peerFactory, Action<TrackerUpdate>? onUpdate, Action<string>? onWarning, PeerConnectGate gate)
    {
        var room = RoomKey.FromBytes(infoHash);
        var wire = room.ToWireString();
        var handler = new SimplePeerRoomHandler(peerFactory ?? _defaultFactory, onPeer, onUpdate, onWarning, OnWarning, gate);
        handler.AnnounceAgain = () => handler.LastAnnounce is { Event: not "stopped" } last
            ? AnnounceAsync(infoHash, new AnnounceOptions { Uploaded = last.Uploaded, Downloaded = last.Downloaded, Left = last.Left, Numwant = last.Numwant, Port = last.Port, Event = last.Event == "paused" ? "paused" : null })
            : Task.CompletedTask;
        handler.RetryMs = RetryOffersMs;
        _handlers[wire] = handler;
        _signal.Subscribe(room, handler);
    }

    /// <summary>Unsubscribe a torrent from this shared tracker connection.</summary>
    public void Unsubscribe(byte[] infoHash)
    {
        var room = RoomKey.FromBytes(infoHash);
        var wire = room.ToWireString();
        if (_handlers.TryRemove(wire, out var handler))
            handler.DisposePending();
        _signal.Unsubscribe(room);
    }

    // ========================
    // ANNOUNCE
    // ========================
    /// <summary>Send announce to tracker with WebRTC offers for a specific info_hash.</summary>
    public async Task AnnounceAsync(byte[] infoHash, AnnounceOptions opts, byte[]? peerId = null)
    {
        // peerId arg is ignored - the pre-3.1.0 implementation accepted it but always
        // used the tracker's constructor peerId on the wire. Keeping the parameter for
        // source-compat with any consumer that passes it explicitly.
        _ = peerId;

        var room = RoomKey.FromBytes(infoHash);
        if (_handlers.TryGetValue(room.ToWireString(), out var handler))
        {
            handler.LastAnnounce = opts;
            if (!_signal.IsConnected && !_signal.Reconnecting) handler.WaitsForConnect = true;
        }
        var signalingOpts = new RtcAnnounceOptions
        {
            Event = opts.Event,
            NumWant = opts.Numwant,
            Uploaded = opts.Uploaded,
            Downloaded = opts.Downloaded,
            // WebTorrent's AnnounceOptions.Left is non-nullable long - a negative value
            // historically meant "don't send" but opts.Left is always >= 0 in practice.
            Left = opts.Left >= 0 ? opts.Left : null,
        };
        await _signal.AnnounceAsync(room, signalingOpts).ConfigureAwait(false);
    }

    /// <summary>True, once, when an announce of this torrent has waited for the first connect: the connection sends that one by itself.</summary>
    internal bool TakeWaitingAnnounce(byte[] infoHash)
    {
        if (!_handlers.TryGetValue(RoomKey.FromBytes(infoHash).ToWireString(), out var handler) || !handler.WaitsForConnect) return false;
        handler.WaitsForConnect = false;
        return true;
    }

    // ========================
    // BINARY STRING ENCODING (source-compat helpers)
    // ========================
    /// <summary>
    /// Convert bytes to a "binary string" - each byte becomes a latin1 char. Matches
    /// JS <c>hex2bin()</c> / <c>String.fromCharCode()</c> used by bittorrent-tracker.
    /// </summary>
    public static string ToBinaryString(byte[] bytes)
        => new string(bytes.Select(b => (char)b).ToArray());

    /// <summary>Convert a "binary string" back to hex.</summary>
    public static string BinaryStringToHex(string binaryString)
        => Convert.ToHexString(binaryString.Select(c => (byte)c).ToArray()).ToLowerInvariant();

    // ========================
    // DISPOSE
    // ========================
    public async ValueTask DisposeAsync()
    {
        _pool.TryRemove(new KeyValuePair<string, WebSocketTracker>(_poolKey, this));
        foreach (var h in _handlers.Values) h.DisposePending();
        _handlers.Clear();
        await _signal.DisposeAsync().ConfigureAwait(false);
    }

    // ========================
    // SIGNALING ROOM HANDLER
    // Maps the generic ISignalingRoomHandler callbacks onto WebTorrent's SimplePeer flow.
    // Each Subscribe() creates one of these; it owns the per-torrent pending-offer table.
    // ========================
    private sealed class SimplePeerRoomHandler : ISignalingRoomHandler
    {
        // ⚠️ 2026-12-15: the cascade described here does NOT exist (measured in plain JavaScript, see Peer.Destroy).
        // The history below is kept as a record; the 4.2.23 note at its end is the current behavior.
        //
        // Pre-rc.2 baseline restored in 3.2.4-rc.6. The rc.2-rc.5 offer-relay dedup
        // experiment ("first-claim wins, tiebreaker only on conflict, dispose the
        // loser at the signaling layer") had a fatal interaction with Chromium:
        // disposing a pending offerer-side SimplePeer (one that has already had
        // `RtcPeer.InitAsync` run, so `_pc` is non-null with offer SDP applied)
        // calls `_pc.Close()` in `RtcPeer.DisposeAsync`, and Chromium emits
        // `sctp-failure | User-Initiated Abort | sctpCauseCode=12` on the SURVIVING
        // PC's data channel — the exact bug we set out to fix. Verified by Captain's
        // RenderMandelbrot live repro 2026-05-03 against rc.5: cascade still fired
        // because the dedup itself was the trigger.
        //
        // The correct dedup layer is at the BT-handshake (`Torrent.OnHandshake`'s
        // DUP-OBSERVED branch, rc.1, line 949+ in Torrent.cs): when a duplicate
        // peerId arrives via a second wire, KEEP BOTH wires alive — never call
        // Destroy()/Close(). The bridge layer (`SpawnDev.ILGPU.P2P.P2PWebRtcBridge`)
        // dedupes by canonical BT peerId so consumer-level state stays correct, and
        // when the remote disconnects both wires close naturally. Cost: a small
        // amount of duplicate keepalive traffic per logical peer (one canonical
        // peer with N PCs). Net negligible compared to dispatch payloads.
        //
        // The rc.2-rc.5 experiment is documented in
        // `Docs/protocol-reference/08-offer-pairing-and-dedup.md` for archaeology;
        // the registry-based dedup approach is intentionally NOT in this file.
        //
        // 4.2.23: what IS here is a refusal BEFORE a connection exists. Every periodic announce carries fresh offers, the
        // tracker hands them to peers we are already connected to, they answered, and "keep both" kept them all: three
        // browsers on two trackers counted 13-17 peers each and climbed toward MaxConns for as long as the tabs stayed
        // open (TJ, 2026-12-15). An offer or answer from a peer with a live, handshaken wire is now HELD: it is used the
        // moment that wire dies, and expires unused if the wire stays up. Held, not dropped: a peer that removes a torrent
        // and adds it again offers while our side still holds its old wire, and its next offer is a whole announce interval
        // away (dropping stalled a rejoin for 50 s and more). Nothing established is closed.
        //
        // 4.2.26: the limit is two connections per peer, made or being made, across all the torrent's trackers (PeerConnectGate says why two).
        private readonly PeerConnectGate _gate;
        private readonly Func<bool, SimplePeer> _factory;
        private readonly Action<SimplePeer> _onPeer;
        private readonly Action<TrackerUpdate>? _onUpdate;
        private readonly Action<string>? _onWarning;
        private readonly Action<string>? _trackerOnWarning;

        // Outstanding offers WE have generated. offer-id hex → (peer, timeout).
        // Concurrent because multiple offer-generation tasks race to add entries and
        // timer callbacks race to remove them.
        private readonly ConcurrentDictionary<string, (SimplePeer peer, Timer? timer)> _pendingOffers = new();

        public SimplePeerRoomHandler(Func<bool, SimplePeer> factory, Action<SimplePeer> onPeer, Action<TrackerUpdate>? onUpdate, Action<string>? onWarning, Action<string>? trackerOnWarning, PeerConnectGate gate)
        {
            _gate = gate;
            _factory = factory;
            _onPeer = onPeer;
            _onUpdate = onUpdate;
            _onWarning = onWarning;
            _trackerOnWarning = trackerOnWarning;
        }

        public void RaiseUpdate(TrackerUpdate update) { _swarm = update; _onUpdate?.Invoke(update); }

        // The tracker's last word on how many peers it has for this torrent, and the peers that reached us through it.
        private volatile TrackerUpdate? _swarm;
        private readonly ConcurrentDictionary<string, byte> _metHere = new();

        // A swarm has more peers than anybody connects to, so only these make the client ask again soon: peers that were tried and not reached, or nobody having been heard of although
        // the tracker counts others. Without it a first connection that failed was made up for with the next regular announce only, 30 s to some minutes later.
        public int Missing(int others) => _closed || others <= 0 ? 0 : _metHere.IsEmpty ? 1 : Math.Min(others, _gate.Unreached());

        /// <summary>The options of the newest announce, for <see cref="AnnounceAgain"/>.</summary>
        public volatile AnnounceOptions? LastAnnounce;
        /// <summary>See <see cref="TakeWaitingAnnounce"/>.</summary>
        public volatile bool WaitsForConnect;
        public Func<Task>? AnnounceAgain;
        public int RetryMs = 10_000;
        private int _retrying;

        public void DisposePending()
        {
            _closed = true;
            // One by one, no Clear: an offer added meanwhile is either taken here or closed by GenerateOneAsync, never dropped open.
            foreach (var id in _pendingOffers.Keys)
            {
                if (!_pendingOffers.TryRemove(id, out var entry)) continue;
                entry.timer?.Dispose();
                _ = entry.peer.DisposeAsync();
            }
        }

        public async Task<IReadOnlyList<SignalingOffer>> CreateOffersAsync(int count, CancellationToken ct)
        {
            if (_swarm is { } swarm) count = OffersNeeded(count, swarm.Complete + swarm.Incomplete, _metHere.Keys.Sum(_gate.Count));
            // Match JS WebTorrent: generate all offers in parallel.
            var tasks = new Task<SignalingOffer?>[count];
            for (int i = 0; i < count; i++)
                tasks[i] = GenerateOneAsync(ct);

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var offers = results.Where(r => r is not null).Cast<SignalingOffer>().ToList();
            // Not one could be made (the browser refuses connections, for example): do not leave the torrent without peers until the next announce.
            if (offers.Count == 0 && count > 0 && !_closed && !ct.IsCancellationRequested && Interlocked.Exchange(ref _retrying, 1) == 0) _ = AnnounceLaterAsync();
            return offers;
        }

        private async Task AnnounceLaterAsync()
        {
            await Task.Delay(RetryMs).ConfigureAwait(false);
            _retrying = 0;
            if (_closed || AnnounceAgain == null) return;
            try { await AnnounceAgain().ConfigureAwait(false); }
            catch (Exception ex) { _onWarning?.Invoke($"Announcing again failed: {ex.Message}"); }
        }

        private async Task<SignalingOffer?> GenerateOneAsync(CancellationToken ct)
        {
            SimplePeer? peer = null;
            try
            {
                peer = _factory(true); // initiator
                var offerIdBytes = RandomNumberGenerator.GetBytes(20);
                var offerIdHex = Convert.ToHexString(offerIdBytes).ToLowerInvariant();

                var tcs = new TaskCompletionSource<SignalData>(TaskCreationOptions.RunContinuationsAsynchronously);
                peer.OnSignal += OnSignal;
                void OnSignal(SignalData s)
                {
                    if (s.Type == "offer") tcs.TrySetResult(s);
                }

                await peer.InitAsync().ConfigureAwait(false);

                using var timeout = new CancellationTokenSource(15_000);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                var signal = await tcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);

                if (string.IsNullOrEmpty(signal.Sdp))
                {
                    await peer.DisposeAsync().ConfigureAwait(false);
                    return null;
                }

                var offerTimer = new Timer(static s =>
                {
                    var (dict, hex) = ((ConcurrentDictionary<string, (SimplePeer, Timer?)>, string))s!;
                    if (dict.TryRemove(hex, out var entry))
                        _ = entry.Item1.DisposeAsync();
                }, (_pendingOffers, offerIdHex), OfferTimeout, Timeout.Infinite);

                _pendingOffers[offerIdHex] = (peer, offerTimer);
                // Unsubscribed while this offer was being made: DisposePending has been, so it would stay open until its timer.
                if (_closed && _pendingOffers.TryRemove(offerIdHex, out _))
                {
                    offerTimer.Dispose();
                    await peer.DisposeAsync().ConfigureAwait(false);
                    return null;
                }
                return new SignalingOffer(offerIdBytes, signal.Sdp);
            }
            catch (OperationCanceledException)
            {
                if (peer is not null) await peer.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                _onWarning?.Invoke($"Offer generation failed: {ex.Message}");
                _trackerOnWarning?.Invoke($"Offer generation failed: {ex.Message}");
                if (peer is not null) await peer.DisposeAsync().ConfigureAwait(false);
                return null;
            }
        }

        // Newest held offer / answer per remote peer (hex id): a newer one replaces the older.
        private readonly ConcurrentDictionary<string, object> _heldOffers = new();
        private readonly ConcurrentDictionary<string, object> _heldAnswers = new();
        private volatile bool _closed;

        /// <summary>
        /// An attempt to connect, as soon as the peer is below its connection limit (at once, normally). Null when it stayed at the limit for
        /// the rest of the signal's useful life, a newer signal from the same peer replaced this one, or the torrent unsubscribed.
        /// </summary>
        private async Task<PeerConnectGate.Attempt?> WaitForTurnAsync(string id, bool weInitiated, ConcurrentDictionary<string, object> held, Func<bool> stillUseful)
        {
            if (_gate.TryBegin(id, weInitiated) is { } now) return now;
            var ticket = new object();
            held[id] = ticket;
            var started = Environment.TickCount64;
            try
            {
                // 10 s less than the offer lives on the remote side, so an answer sent at the end still finds it.
                while (Environment.TickCount64 - started < OfferTimeout - 10_000)
                {
                    await Task.Delay(200).ConfigureAwait(false);
                    if (_closed || !stillUseful() || !held.TryGetValue(id, out var latest) || !ReferenceEquals(latest, ticket)) return null;
                    if (_gate.TryBegin(id, weInitiated) is { } attempt) return attempt;
                }
                return null;
            }
            finally { held.TryRemove(new KeyValuePair<string, object>(id, ticket)); }
        }

        public async Task<string?> HandleOfferAsync(byte[] remotePeerId, byte[] offerId, string offerSdp, CancellationToken ct)
        {
            // Held past its useful life = no answer: the remote's offer expires on its OfferTimeout, like any offer nobody took.
            var remoteId = Convert.ToHexString(remotePeerId).ToLowerInvariant();
            _metHere[remoteId] = 1;
            var attempt = await WaitForTurnAsync(remoteId, weInitiated: false, _heldOffers, () => true).ConfigureAwait(false);
            if (attempt == null) return null;

            SimplePeer? peer = null;
            try
            {
                peer = _factory(false); // responder

                var answerTcs = new TaskCompletionSource<SignalData>(TaskCreationOptions.RunContinuationsAsynchronously);
                peer.OnSignal += OnSignal;
                void OnSignal(SignalData s)
                {
                    if (s.Type == "answer") answerTcs.TrySetResult(s);
                }

                await peer.InitAsync().ConfigureAwait(false);
                _gate.Attach(remoteId, attempt, peer);

                // Route the peer to the consumer BEFORE signaling the offer so the
                // consumer can wire up OnData / OnConnect handlers before traffic
                // starts flowing. Per `Torrent.OnHandshake`'s rc.1 DUP-OBSERVED branch,
                // duplicate handshakes are tolerated at the BT layer without calling
                // Destroy/Close on either side. That is the entire dedup strategy —
                // signaling layer never closes a PC, BT layer accepts the duplicate.
                _onPeer(peer);

                _ = peer.Signal(new SignalData { Type = "offer", Sdp = offerSdp });

                using var timeout = new CancellationTokenSource(15_000);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                var signal = await answerTcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                return signal.Sdp;
            }
            catch (OperationCanceledException)
            {
                // 15s answer-wait timeout. Do NOT dispose `peer` here even though it
                // was created via `_factory(false)` and `InitAsync` ran — disposing
                // its underlying RTCPeerConnection (`_pc.Close()` in
                // `RtcPeer.DisposeAsync`) triggers Chromium's
                // `sctp-failure | User-Initiated Abort | sctpCauseCode=12` cascade
                // onto any other PC to the same remote. The peer was already routed
                // to the consumer via `_onPeer(peer)` before we awaited the answer,
                // so the BT-layer DUP-OBSERVED + handshake-timeout paths own the
                // lifecycle from here. Letting the PC sit idle until BT-layer or
                // ICE-disconnect cleans it up is correct.
                _gate.End(remoteId, attempt);
                return null;
            }
            catch (Exception ex)
            {
                _onWarning?.Invoke($"Answer generation failed: {ex.Message}");
                _trackerOnWarning?.Invoke($"Answer generation failed: {ex.Message}");
                // Same reasoning as the OperationCanceledException branch: disposal
                // here would trigger the SCTP cascade. Leave the peer for BT-layer
                // cleanup. If `_factory` itself threw before `_onPeer` was called,
                // `peer` is unrouted and will be GC'd; we accept the leak in
                // exchange for no cascade.
                _gate.End(remoteId, attempt);
                return null;
            }
        }

        public async Task HandleAnswerAsync(byte[] remotePeerId, byte[] offerId, string answerSdp, CancellationToken ct)
        {
            var offerIdHex = Convert.ToHexString(offerId).ToLowerInvariant();
            // While held, the offer stays in _pendingOffers: its OfferTimeout timer disposes it, as for every unanswered offer.
            var remoteId = Convert.ToHexString(remotePeerId).ToLowerInvariant();
            _metHere[remoteId] = 1;
            var attempt = await WaitForTurnAsync(remoteId, weInitiated: true, _heldAnswers, () => _pendingOffers.ContainsKey(offerIdHex)).ConfigureAwait(false);
            if (attempt == null) return;

            if (!_pendingOffers.TryRemove(offerIdHex, out var entry))
            {
                _gate.End(remoteId, attempt);
                return;
            }
            _gate.Attach(remoteId, attempt, entry.peer);

            entry.timer?.Dispose();

            // Route the peer to the consumer and signal the answer. No dedup here;
            // duplicate handshakes (same remote peerId via two simultaneous PCs)
            // are tolerated at the BT layer via `Torrent.OnHandshake`'s
            // DUP-OBSERVED branch (rc.1) without calling Close/Destroy. See the
            // class-level comment for the rationale.
            _onPeer(entry.peer);
            _ = entry.peer.Signal(new SignalData { Type = "answer", Sdp = answerSdp });
        }
    }
}

// ========================
// SUPPORTING TYPES (public surface preserved)
// ========================

public class AnnounceOptions
{
    public long Uploaded { get; set; }
    public long Downloaded { get; set; }
    public long Left { get; set; }
    public string? Event { get; set; }
    // JS bittorrent-tracker reference caps client-side numwant at 5
    // (lib/client/websocket-tracker.js:61: `numwant = Math.min(opts.numwant, 5)`).
    // Our previous default of 10 was double and inflated duplicate-PC formation 2x.
    // See `Docs/protocol-reference/08-offer-pairing-and-dedup.md` for the protocol details.
    public int Numwant { get; set; } = 5;
    /// <summary>
    /// TCP listener port to advertise to the tracker. Mainline trackers
    /// (HTTP/UDP) include this in their compact peer list so other clients can
    /// dial in by IP+port. <c>0</c> = no TCP listener (default; legacy behavior
    /// where <see cref="HttpTracker"/> hardcoded <c>port=0</c> and
    /// <see cref="UdpTrackerClient"/> hardcoded <c>6881</c>). WebRTC tracker
    /// signaling ignores this field. Set automatically by <see cref="Torrent"/>
    /// when <see cref="WebTorrentClientOptions.AdvertiseTcpListenerToTrackers"/>
    /// is true and a <see cref="TcpListenerService"/> is running.
    /// </summary>
    public int Port { get; set; }
}

public class TrackerUpdate
{
    public string AnnounceUrl { get; set; } = "";
    public int Complete { get; set; }
    public int Incomplete { get; set; }
    /// <summary>BEP 21 active downloaders, when the tracker provides the optional count.</summary>
    public int? Downloaders { get; set; }
}
