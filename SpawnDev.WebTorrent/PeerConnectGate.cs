namespace SpawnDev.WebTorrent;

/// <summary>
/// At most <see cref="MaxPerPeer"/> WebRTC connections to one peer, across every tracker of a torrent. A peer found through several trackers
/// sends an offer through each; all were answered, so the number of connections was whatever the trackers made of it (TJ, 2026-12-16).
/// Offers and answers beyond the limit wait, and are used if a connection fails or closes. Nothing established is ever closed.
/// </summary>
/// <remarks>
/// Two, not one, because it is faster. A lost packet halves the rate of an SCTP connection, which then climbs back slowly; the other one keeps
/// going meanwhile. Measured 2026-12-16, 86 MB from a browser here to BrowserStack: Windows 9.5 to 9.7 MB/s with two, 5.1 to 5.4 with one.
/// </remarks>
internal sealed class PeerConnectGate
{
    internal const int MaxPerPeer = 2;

    /// <summary>An attempt that has not connected counts for this long. A slower one (a distant relay) gets company rather than holding the peer up.</summary>
    internal const int AttemptMs = 10_000;

    internal sealed class Attempt
    {
        internal bool WeInitiated;
        internal bool Connected;
        internal long Started;
        internal SimplePeer? Peer;
        internal bool Counts => Connected ? Peer?.IsTransportDead != true : Environment.TickCount64 - Started < AttemptMs;
    }

    private readonly string _ownId;
    private readonly Func<string, bool>? _unneeded;
    private readonly Dictionary<string, List<Attempt>> _peers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unreached = new(StringComparer.Ordinal); // tried, and not connected since

    /// <param name="ownId">This client's peer id, lowercase hex.</param>
    /// <param name="unneeded">Given a peer id (lowercase hex), true while no WebRTC connection to it is wanted (it is connected another way).</param>
    public PeerConnectGate(string ownId, Func<string, bool>? unneeded = null)
    {
        _ownId = ownId;
        _unneeded = unneeded;
    }

    /// <summary>Starts a connection, or returns null while there are <see cref="MaxPerPeer"/> to this peer already, made or being made.</summary>
    /// <param name="weInitiated">True for an answer to our own offer, false for an offer from the peer.</param>
    public Attempt? TryBegin(string remoteId, bool weInitiated)
    {
        if (_unneeded?.Invoke(remoteId) == true) return null;
        lock (_peers)
        {
            if (!_peers.TryGetValue(remoteId, out var list)) _peers[remoteId] = list = new();
            list.RemoveAll(a => !a.Counts);
            if (list.Count >= MaxPerPeer)
            {
                // Both sides can answer each other's offers at the same moment, and each then holds the answers to its own. Waiting for the
                // other would stop both, so the connections offered by the smaller peer id go ahead. Both sides compare the same two ids.
                int theirs = weInitiated && string.CompareOrdinal(_ownId, remoteId) < 0 ? list.FindIndex(a => !a.WeInitiated && !a.Connected) : -1;
                if (theirs < 0) return null;
                list.RemoveAt(theirs);
            }
            var attempt = new Attempt { WeInitiated = weInitiated, Started = Environment.TickCount64 };
            if (!list.Exists(a => a.Connected)) _unreached.Add(remoteId);
            list.Add(attempt);
            return attempt;
        }
    }

    /// <summary>How many peers were tried and never connected, or are being tried: for these it is worth asking the tracker again soon.</summary>
    public int Unreached()
    {
        string[] ids;
        lock (_peers) ids = _unreached.ToArray();
        return ids.Count(id => _unneeded?.Invoke(id) != true);
    }

    /// <summary>Connections to this peer, made or being made; as many as there may be when it is connected another way.</summary>
    public int Count(string remoteId)
    {
        if (_unneeded?.Invoke(remoteId) == true) return MaxPerPeer;
        lock (_peers) return _peers.TryGetValue(remoteId, out var list) ? list.Count(a => a.Counts) : 0;
    }

    /// <summary>Ties the attempt to its connection: it counts for as long as that is open.</summary>
    public void Attach(string remoteId, Attempt attempt, SimplePeer peer)
    {
        attempt.Peer = peer;
        peer.OnConnect += () => { attempt.Connected = true; lock (_peers) _unreached.Remove(remoteId); };
        peer.OnClose += () => End(remoteId, attempt);
    }

    /// <summary>The attempt failed or its connection closed.</summary>
    public void End(string remoteId, Attempt attempt)
    {
        attempt.Connected = false;
        lock (_peers)
        {
            if (!_peers.TryGetValue(remoteId, out var list)) return;
            list.Remove(attempt);
            if (list.Count == 0) _peers.Remove(remoteId);
        }
    }
}
