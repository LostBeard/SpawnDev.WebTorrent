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

        // Offers already in flight when the first connection formed may still connect: settle before the baseline.
        await Task.Delay(8000);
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
}
