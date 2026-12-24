using System.Security.Cryptography;
using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>Periodic announces do not add connections to a peer we are already connected to.</summary>
/// <remarks>
/// Found 2026-12-15 by TJ in the live demo: three browsers holding one finished torrent counted 13 to 17 peers each, still climbing.
/// Every announce round carries fresh offers; the tracker handed them to the same peers, who answered, and every duplicate was kept.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    [TestMethod(Timeout = 180000, RetryCount = 1)]
    public async Task Torrent_RepeatedAnnounces_DoNotPileUpConnectionsToTheSamePeer()
    {
        const string hub = "wss://hub.spawndev.com:44365/announce";
        var data = RandomNumberGenerator.GetBytes(40_000);   // unique torrent: only these two clients are in the room
        var options = new TorrentCreatorOptions { Trackers = new[] { hub } };
        var (bytes, _) = TorrentCreator.CreateFromBytes("dup-peers.bin", data, options);

        await using var seedClient = new WebTorrentClient(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false });
        await using var leechClient = new WebTorrentClient(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false });
        var seed = await seedClient.SeedAsync("dup-peers.bin", data, options);
        var leech = leechClient.Add(bytes);

        var until = DateTime.UtcNow.AddSeconds(60);
        while (!(leech.Done && seed.PeerCount > 0 && leech.PeerCount > 0) && DateTime.UtcNow < until) await Task.Delay(100);
        if (!leech.Done) throw new Exception($"fixture: the download did not finish in 60 s (peers seed={seed.PeerCount} leech={leech.PeerCount})");

        // Up to two connections per peer are kept (PeerConnectGate): announce until they are there, then settle before the baseline.
        for (int i = 0; i < 2; i++) { await Task.WhenAll(seed.AnnounceNowAsync(), leech.AnnounceNowAsync()); await Task.Delay(4000); }
        int seedBefore = seed.GetWires().Length, leechBefore = leech.GetWires().Length;
        if (seedBefore < 1 || leechBefore < 1) throw new Exception($"fixture: not connected after settling (seed {seedBefore}, leech {leechBefore} wires)");

        const int rounds = 4;
        int attemptedBefore = seed.PeersConnected + leech.PeersConnected;
        for (int i = 0; i < rounds; i++)
        {
            await Task.WhenAll(seed.AnnounceNowAsync(), leech.AnnounceNowAsync());
            await Task.Delay(4000);
        }
        int seedAfter = seed.GetWires().Length, leechAfter = leech.GetWires().Length;
        int routed = seed.PeersConnected + leech.PeersConnected - attemptedBefore;
        var counts = $"wires seed {seedBefore} -> {seedAfter}, leech {leechBefore} -> {leechAfter} after {rounds} more announce rounds; connections attempted {routed}";
        Console.WriteLine(counts);
        if (seedAfter > seedBefore || leechAfter > leechBefore || routed > 0)
            throw new Exception($"announcing again opened new connections to a peer that was already connected: {counts}");
        if (seed.PeerCount != 1 || leech.PeerCount != 1)
            throw new Exception($"each side has exactly one peer, but PeerCount reads seed {seed.PeerCount}, leech {leech.PeerCount} ({counts})");
    }

    /// <summary>
    /// A peer that removes a torrent and adds it again (same client, so the same peer id) reconnects at once. The other side may
    /// still hold the old connection for a while; refusing the new one because of it would leave the peer with nothing until then.
    /// </summary>
    [TestMethod(Timeout = 180000)]
    public async Task Torrent_PeerThatLeavesAndRejoins_ReconnectsPromptly()
    {
        const string hub = "wss://hub.spawndev.com:44365/announce";
        var data = RandomNumberGenerator.GetBytes(40_000);
        var options = new TorrentCreatorOptions { Trackers = new[] { hub } };
        var (bytes, _) = TorrentCreator.CreateFromBytes("rejoin.bin", data, options);
        await using var seedClient = new WebTorrentClient(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false });
        await using var leechClient = new WebTorrentClient(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false });
        await seedClient.SeedAsync("rejoin.bin", data, options);

        async Task<double> JoinAsync(int round)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var leech = leechClient.Add(bytes);
            while (!leech.Done && sw.Elapsed < TimeSpan.FromSeconds(50)) await Task.Delay(50);
            if (!leech.Done) throw new Exception($"join {round}: not done after 50 s (peers {leech.PeerCount}, connections tried {leech.PeersConnected})");
            await leechClient.RemoveWithDataAsync(leech);
            return sw.Elapsed.TotalSeconds;
        }
        var times = new List<double>();
        for (int i = 0; i < 3; i++) times.Add(await JoinAsync(i + 1));
        var report = $"rejoin times: {string.Join(", ", times.Select(t => t.ToString("0.0")))} s";
        Console.WriteLine(report);
        if (times.Max() > 15) throw new Exception($"a rejoining peer waited for its old connection to die on the other side: {report}");
    }

    /// <summary>A peer that removes a torrent disappears from the other side's list at once, and one staying peer is unaffected.</summary>
    [TestMethod(Timeout = 120000, RetryCount = 1)]
    public async Task Torrent_PeerThatLeaves_DisappearsFromTheOtherSide()
    {
        const string hub = "wss://hub.spawndev.com:44365/announce";
        var data = RandomNumberGenerator.GetBytes(40_000);
        var options = new TorrentCreatorOptions { Trackers = new[] { hub } };
        var (bytes, _) = TorrentCreator.CreateFromBytes("leaver.bin", data, options);
        WebTorrentClient NewClient() => new(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false });
        await using var seedClient = NewClient();
        await using var stayClient = NewClient();
        await using var leaveClient = NewClient();
        var seed = await seedClient.SeedAsync("leaver.bin", data, options);
        var stay = stayClient.Add(bytes);
        var leave = leaveClient.Add(bytes);

        async Task<bool> Until(Func<bool> ok, int seconds)
        {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (!ok()) { if (DateTime.UtcNow > end) return false; await Task.Delay(50); }
            return true;
        }
        bool SeedHas(WebTorrentClient c) => seed.IsConnectedToPeer(c.PeerId);
        if (!await Until(() => stay.Done && leave.Done && SeedHas(stayClient) && SeedHas(leaveClient), 45))
            throw new Exception($"fixture: not all connected after 45 s (seed peers {seed.PeerCount}, stay done {stay.Done}, leave done {leave.Done})");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await leaveClient.RemoveWithDataAsync(leave);
        if (!await Until(() => !SeedHas(leaveClient), 10))
            throw new Exception($"a peer that left is still on the seeder's list after 10 s (seed counts {seed.PeerCount} peers, {seed.GetWires().Length} wires)");
        Console.WriteLine($"the leaver was gone after {sw.Elapsed.TotalSeconds:0.0} s");
        await Task.Delay(3000);
        if (!SeedHas(stayClient)) throw new Exception("the peer that stayed was dropped when another one left");
    }

    /// <summary>
    /// One connection gives one wire, and a healthy connection is left alone. In Chromium every incoming data channel connected twice:
    /// two wires on one channel, and an orphaned handshake timer that destroyed it 25 s after a successful handshake, over and over.
    /// </summary>
    [TestMethod(Timeout = 150000, RetryCount = 1)]
    public async Task Torrent_Connection_HasOneWire_AndOutlivesTheHandshakeTimeout()
    {
        const string hub = "wss://hub.spawndev.com:44365/announce";
        var data = RandomNumberGenerator.GetBytes(40_000);
        var options = new TorrentCreatorOptions { Trackers = new[] { hub } };
        var (bytes, _) = TorrentCreator.CreateFromBytes("onewire.bin", data, options);
        await using var seedClient = new WebTorrentClient(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false });
        await using var leechClient = new WebTorrentClient(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false });
        var seed = await seedClient.SeedAsync("onewire.bin", data, options);
        var leech = leechClient.Add(bytes);
        var until = DateTime.UtcNow.AddSeconds(45);
        while (!(leech.Done && seed.PeerCount > 0 && leech.PeerCount > 0) && DateTime.UtcNow < until) await Task.Delay(50);
        if (!leech.Done) throw new Exception("fixture: the download did not finish in 45 s");
        await Task.Delay(3000);   // connections made in parallel at the start settle

        foreach (var (who, t) in new[] { ("seed", seed), ("leech", leech) })
        {
            var wires = t.GetWires();
            var transports = wires.Select(w => w.SimplePeer).Where(p => p != null).Distinct().Count();
            if (wires.Length != transports) throw new Exception($"{who}: {wires.Length} wires on {transports} connections: a connection was set up more than once");
        }
        var before = new[] { seed.GetWires(), leech.GetWires() };
        await Task.Delay(Peer.HandshakeTimeoutMs + 7_000);
        var dead = before.SelectMany(x => x).Count(w => w.Destroyed);
        if (dead > 0) throw new Exception($"{dead} of {before.Sum(x => x.Length)} healthy wires were destroyed within {Peer.HandshakeTimeoutMs / 1000 + 7} s (recent drops: {string.Join(", ", Peer.RecentDrops.TakeLast(8))})");
    }

    /// <summary>
    /// A peer found through two trackers gets at most two connections, also when both sides join at the same moment, and counts as one peer.
    /// TJ saw two connections to each peer in the live demo (2026-12-16): one per tracker, with no limit. Two are kept on purpose, see
    /// <see cref="PeerConnectGate"/>.
    /// </summary>
    [TestMethod(Timeout = 180000, RetryCount = 1)]
    public async Task Torrent_PeerFoundThroughTwoTrackers_HasAtMostTwoConnections()
    {
        // The retry's failure hides the first one, and once (2026-12-24) no connection came about for 60 s: say what is known of both.
        try { await PeerFoundThroughTwoTrackers(); _twoTrackersFailed = null; }
        catch (Exception ex) when (_twoTrackersFailed == null) { _twoTrackersFailed = ex.Message; throw; }
        catch (Exception ex) { throw new Exception($"{ex.Message} || first attempt: {_twoTrackersFailed}", ex); }
    }
    private static string? _twoTrackersFailed;

    private async Task PeerFoundThroughTwoTrackers()
    {
        var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
        // The hub and the ServerApp PlaywrightMultiTest runs.
        var trackers = new[] { "wss://hub.spawndev.com:44365/announce", "ws://localhost:5561/announce" };
        var results = new List<string>();
        bool over = false;
        // Round 0: a newcomer joins a seeder (all offers go one way). Then both join at the same moment (offers cross).
        for (int round = 0; round < 4; round++)
        {
            var data = RandomNumberGenerator.GetBytes(40_000);
            var options = new TorrentCreatorOptions { Trackers = trackers };
            var (bytes, _) = TorrentCreator.CreateFromBytes("two-trackers.bin", data, options);
            WebTorrentClient NewClient() => new(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false, DefaultTrackers = System.Array.Empty<string>() });
            await using var seedClient = NewClient();
            await using var leechClient = NewClient();
            Torrent seed, leech;
            if (round == 0)
            {
                seed = await seedClient.SeedAsync("two-trackers.bin", data, options);
                var up = DateTime.UtcNow.AddSeconds(20);
                while (trackers.Any(t => !seed.TrackerStats.ContainsKey(t)) && DateTime.UtcNow < up) await Task.Delay(50);
                var missing = trackers.Where(t => !seed.TrackerStats.ContainsKey(t)).ToArray();
                if (missing.Length > 0) throw new Exception($"fixture: no answer from {string.Join(", ", missing)}");
                leech = leechClient.Add(bytes);
            }
            else
            {
                var seeding = seedClient.SeedAsync("two-trackers.bin", data, options);
                leech = leechClient.Add(bytes);
                seed = await seeding;
            }
            foreach (var (who, t) in new[] { ("seed", seed), ("leech", leech) }) t.OnWarning += w => warnings.Enqueue($"{who}: {w}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int openAtStart = RtcPeer.OpenSince(0);
            while (!leech.Done && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(50);
            if (!leech.Done) throw new Exception($"round {round}: not done after 30 s (offers and answers made: seed {seed.PeersAttempted}, leech {leech.PeersAttempted}; connections tried: seed {seed.PeersConnected}, "
                + $"leech {leech.PeersConnected}; open in this process: {openAtStart} at the start, {RtcPeer.OpenSince(0)} now, {RtcPeer.LastNumber} made so far; drops: {string.Join(" | ", Peer.RecentDrops)}; warnings: {string.Join(" | ", warnings.TakeLast(8))}; "
                + $"before: {string.Join("; ", results)})");
            var doneAt = sw.Elapsed.TotalSeconds;
            // More announces bring more offers through both trackers.
            for (int i = 0; i < 2; i++) { await Task.WhenAll(seed.AnnounceNowAsync(), leech.AnnounceNowAsync()); await Task.Delay(3000); }
            int s = seed.GetWires().Length, l = leech.GetWires().Length;
            over |= s > PeerConnectGate.MaxPerPeer || l > PeerConnectGate.MaxPerPeer || s < 1 || l < 1 || seed.PeerCount != 1 || leech.PeerCount != 1;
            results.Add($"round {round}: {s}/{l} connections, {seed.PeerCount}/{leech.PeerCount} peers, done in {doneAt:0.0} s");
        }
        var report = string.Join("; ", results);
        Console.WriteLine(report);
        if (over) throw new Exception($"one peer, one or two connections expected on each side: {report}");
    }

    /// <summary>
    /// A client that ends while its offers are still being made closes them too. They used to stay open for another 50 s, and a page can only
    /// have so many connections.
    /// </summary>
    [TestMethod(Timeout = 60000)]
    public async Task Client_DisposedWhileMakingOffers_ClosesThem()
    {
        var options = new TorrentCreatorOptions { Trackers = new[] { "ws://localhost:5561/announce" } };
        long before = RtcPeer.LastNumber;
        await using (var client = new WebTorrentClient(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false, DefaultTrackers = System.Array.Empty<string>() }))
        {
            await client.SeedAsync("offers.bin", RandomNumberGenerator.GetBytes(40_000), options);
            for (int i = 0; i < 2000 && RtcPeer.LastNumber == before; i++) await Task.Delay(5);
        }
        if (RtcPeer.LastNumber == before) throw new Exception("fixture: no offer was being made in 10 s");
        for (int i = 0; i < 100 && RtcPeer.OpenSince(before) > 0; i++) await Task.Delay(100);
        if (RtcPeer.OpenSince(before) is var open && open > 0) throw new Exception($"{open} of {RtcPeer.LastNumber - before} connections are still open 10 s after the client was disposed");
    }

    /// <summary>
    /// The torrents of a client share one socket per tracker, and it closes with the last of them (as in the JS client). Every client that ended
    /// used to leave its tracker sockets open for as long as the page or process lived.
    /// </summary>
    [TestMethod(Timeout = 60000)]
    public async Task Tracker_ClosesWithTheLastTorrentOfTheClient()
    {
        const string url = "ws://localhost:5561/announce";
        var options = new TorrentCreatorOptions { Trackers = new[] { url } };
        await using var client = new WebTorrentClient(new WebTorrentClientOptions { EnableDht = false, EnableLsd = false, DefaultTrackers = System.Array.Empty<string>() });
        var id = client.PeerIdBuffer;
        async Task<WebSocketTracker> Connected(string when)
        {
            for (int i = 0; i < 200 && WebSocketTracker.Find(url, id) is not { Connected: true }; i++) await Task.Delay(50);
            return WebSocketTracker.Find(url, id) is { Connected: true } t ? t : throw new Exception($"{when}: not connected to the tracker after 10 s");
        }
        var one = await client.SeedAsync("one.bin", RandomNumberGenerator.GetBytes(20_000), options);
        var two = await client.SeedAsync("two.bin", RandomNumberGenerator.GetBytes(20_000), options);
        var tracker = await Connected("two torrents");
        await client.RemoveAsync(one);
        if (tracker.Destroyed || !tracker.Connected) throw new Exception("removing one of two torrents closed the tracker the other one uses");
        await client.RemoveAsync(two);
        if (!tracker.Destroyed || WebSocketTracker.Find(url, id) != null) throw new Exception("the tracker is still open after the last torrent was removed");
        await client.SeedAsync("three.bin", RandomNumberGenerator.GetBytes(20_000), options);
        var again = await Connected("a torrent added later");
        if (ReferenceEquals(again, tracker)) throw new Exception("the closed tracker was handed out again");
        await client.DisposeAsync();
        if (!again.Destroyed || WebSocketTracker.Find(url, id) != null) throw new Exception("the tracker is still open after the client was disposed");
    }

    /// <summary>The rules of <see cref="PeerConnectGate"/>, without a network: who waits, who goes ahead, and when a waiting one may go.</summary>
    [TestMethod]
    public async Task PeerConnectGate_TwoPerPeer_AndCrossedOffersDoNotBlockEachOther()
    {
        await Task.CompletedTask;
        const string small = "1111111111111111111111111111111111111111", large = "9999999999999999999999999999999999999999";
        var gate = new PeerConnectGate(small);
        var first = gate.TryBegin(large, weInitiated: false);
        var second = gate.TryBegin(large, weInitiated: false);
        if (first == null || second == null) throw new Exception("two connections to one peer are allowed");
        if (gate.TryBegin(large, weInitiated: false) != null) throw new Exception("a third offer from the same peer must wait");
        if (gate.TryBegin("5555555555555555555555555555555555555555", weInitiated: false) == null) throw new Exception("another peer must not wait");
        gate.End(large, first);
        if (gate.TryBegin(large, weInitiated: false) == null) throw new Exception("after a failed attempt the waiting offer must be used");
        gate.End(large, first);
        if (gate.TryBegin(large, weInitiated: false) != null) throw new Exception("ending an attempt twice must not release another one");

        bool tcp = true;
        var other = new PeerConnectGate(small, _ => tcp);
        if (other.TryBegin(large, weInitiated: false) != null) throw new Exception("a peer connected another way needs no WebRTC connection");
        tcp = false;
        if (other.TryBegin(large, weInitiated: false) == null) throw new Exception("once the other connection is gone the offer must be used");

        // Two trackers, both sides joining at once: each answers the other's two offers, then gets the answers to its own two.
        var atSmall = new PeerConnectGate(small);
        var atLarge = new PeerConnectGate(large);
        for (int i = 0; i < 2; i++)
            if (atSmall.TryBegin(large, weInitiated: false) == null || atLarge.TryBegin(small, weInitiated: false) == null) throw new Exception("fixture: both answer two");
        int smallGoes = 0, largeGoes = 0;
        for (int i = 0; i < 2; i++)
        {
            if (atSmall.TryBegin(large, weInitiated: true) != null) smallGoes++;
            if (atLarge.TryBegin(small, weInitiated: true) != null) largeGoes++;
        }
        if (smallGoes != 2 || largeGoes != 0) throw new Exception($"crossed offers: the smaller id's two connections must go ahead and only those (small {smallGoes}, large {largeGoes})");
        if (atSmall.TryBegin(large, weInitiated: true) != null) throw new Exception("a third answer must wait");
    }

    /// <summary>The send queue follows the connection's speed, within its limits.</summary>
    [TestMethod]
    public async Task RtcPeer_SendQueue_FollowsTheSpeed()
    {
        await Task.CompletedTask;
        foreach (var (speed, expected) in new[] { (0.0, 64 * 1024), (500_000.0, 64 * 1024), (5_000_000.0, 500_000), (100_000_000.0, 1024 * 1024) })
            if (RtcPeer.SendQueueFor(speed) != expected) throw new Exception($"{speed} B/s: queue {RtcPeer.SendQueueFor(speed)}, expected {expected}");
    }
}
