using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SpawnDev.RTC.Server;
using SpawnDev.WebTorrent;
using TrackerTurnCredentials = SpawnDev.RTC.Signaling.TrackerTurnCredentials;

namespace PlaywrightMultiTest;

/// <summary>
/// Tracker-issued TURN credentials through WebTorrent's <see cref="WebSocketTracker"/>, against a real in-process
/// SpawnDev.RTC.Server tracker configured the way SpawnDev.WebTorrent.ServerApp configures hub.spawndev.com
/// (<see cref="EphemeralTurnCredentials.Issuer"/> on the tracker, <see cref="EphemeralTurnCredentials.TrackerGatedResolver"/>
/// on the TURN side). The TURN allocation itself is covered by SpawnDev.RTC's
/// TrackerIssuedTurnCredentials_E2E_RequestAllocateRefreshAndGate; this covers WebTorrent's surface over it.
/// </summary>
[TestFixture]
public class DesktopTurnCredentialsTest
{
    private const string Secret = "webtorrent-turn-credentials-test-secret";
    private const string Realm = "spawndev-rtc";
    private static readonly string[] Urls =
    {
        "turn:127.0.0.1:3478?transport=udp",
        "turn:127.0.0.1:3478?transport=tcp",
    };

    /// <summary>What SpawnDev.RTC's client throws when the tracker answers with a failure reason.</summary>
    private const string TrackerRefusal = "TURN credentials refused by the tracker";

    /// <summary>The tracker socket connects asynchronously after GetOrCreate; a credentials request before that throws
    /// locally ("not connected") instead of reaching the tracker.</summary>
    private static async Task WaitConnectedAsync(WebSocketTracker tracker)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!tracker.Connected && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.That(tracker.Connected, Is.True, "the tracker socket did not connect within 10 s");
    }

    [Test, CancelAfter(30000)]
    public async Task WebSocketTracker_TurnCredentials_RefusedBeforeAnnounce_IssuedAndGatedAfter()
    {
        await using var fixture = await LocalTrackerFixture.StartAsync(new TrackerServerOptions
        {
            TurnCredentials = EphemeralTurnCredentials.Issuer(Secret, Urls, TimeSpan.FromMinutes(10)),
        });
        var resolver = EphemeralTurnCredentials.TrackerGatedResolver(Secret, Realm, fixture.Tracker);

        // A raw peer id with ':' (0x3A) and a non-ASCII byte (0xE9): neither can ride in a TURN username as is,
        // which is why the issuer encodes the peer id as hex.
        var peerId = new byte[20];
        System.Security.Cryptography.RandomNumberGenerator.Fill(peerId);
        peerId[3] = 0x3A;
        peerId[7] = 0xE9;
        var infoHash = new byte[20];
        System.Security.Cryptography.RandomNumberGenerator.Fill(infoHash);

        var tracker = WebSocketTracker.GetOrCreate(fixture.WsAnnounceUrl, peerId,
            _ => throw new InvalidOperationException("this test creates no peers"));
        try
        {
            var raised = new List<TrackerTurnCredentials>();
            tracker.OnTurnCredentials += c => { lock (raised) raised.Add(c); };

            await WaitConnectedAsync(tracker);

            // Connected but not announced yet: the TRACKER refuses on the socket (not a local "not connected" throw).
            var refused = Assert.ThrowsAsync<InvalidOperationException>(async () => await tracker.RequestTurnCredentialsAsync());
            Console.WriteLine($"Before announce: {refused!.Message}");
            Assert.That(refused.Message, Does.StartWith(TrackerRefusal), "the refusal must come from the tracker");
            Assert.That(tracker.TurnCredentials, Is.Null, "no credentials may be held before the tracker issued any");

            await tracker.AnnounceAsync(infoHash, new AnnounceOptions { Numwant = 0, Left = 0, Event = "started" });

            var creds = await tracker.RequestTurnCredentialsAsync();
            Console.WriteLine($"Issued: username={creds.Username} ttl={creds.TtlSeconds} urls={string.Join(" ", creds.Urls)}");

            Assert.That(creds.Urls, Is.EqualTo(Urls), "the tracker must hand out the configured TURN urls");
            Assert.That(creds.TtlSeconds, Is.InRange(590, 600), "ttl must be the configured lifetime");
            Assert.That(creds.Username, Does.EndWith(":" + Convert.ToHexString(peerId).ToLowerInvariant()),
                "the username's user id must be THIS socket's peer id, in lower-case hex");
            Assert.That(EphemeralTurnCredentials.Validate(Secret, creds.Username, creds.Credential), Is.True,
                "the credential must be the HMAC of the username under the TURN server's shared secret");
            Assert.That(resolver(creds.Username), Is.Not.Null,
                "a tracker-gated TURN server must accept the credentials while this peer is announced");

            // WebTorrent's surface: the latest set and the event both come through the wrapper.
            Assert.That(tracker.TurnCredentials, Is.EqualTo(creds), "TurnCredentials must expose the latest issued set");
            lock (raised) Assert.That(raised, Is.EqualTo(new[] { creds }), "OnTurnCredentials must fire once with the issued set");

            // A different peer id's username, even correctly signed, is refused: that peer is not announced.
            var stranger = Convert.ToHexString(new byte[20]).ToLowerInvariant();
            var (strangerUser, _) = EphemeralTurnCredentials.Generate(Secret, stranger, TimeSpan.FromMinutes(10));
            Assert.That(resolver(strangerUser), Is.Null, "credentials for a peer that is not announced must be refused");
        }
        finally
        {
            await tracker.DisposeAsync();
        }
    }

    /// <summary>
    /// LIVE: hub.spawndev.com end to end. Two peers, each on its own announce socket with its own peer id, get credentials from
    /// the hub's tracker and connect a data channel with ICE limited to RELAY candidates, so the only possible path is through
    /// the hub's tracker-gated TURN server (turn:hub.spawndev.com:3478). Proves the deployed hub issues credentials that its
    /// own TURN server accepts, for udp, from a real client.
    /// </summary>
    [Test, CancelAfter(90000), Category("LiveHub")]
    public async Task Hub_Live_TrackerIssuedCredentials_RelayOnlyDataChannelConnects()
    {
        const string hub = "wss://hub.spawndev.com:44365/announce";
        var room = new byte[20];
        System.Security.Cryptography.RandomNumberGenerator.Fill(room);

        async Task<(WebSocketTracker Tracker, TrackerTurnCredentials Creds)> JoinAsync()
        {
            var peerId = new byte[20];
            System.Security.Cryptography.RandomNumberGenerator.Fill(peerId);
            var t = WebSocketTracker.GetOrCreate(hub, peerId, _ => throw new InvalidOperationException("this test creates no tracker peers"));
            await WaitConnectedAsync(t);
            await t.AnnounceAsync(room, new AnnounceOptions { Numwant = 0, Left = 0, Event = "started" });
            var c = await t.RequestTurnCredentialsAsync();
            Console.WriteLine($"hub issued: username={c.Username} ttl={c.TtlSeconds} urls={string.Join(" ", c.Urls)}");
            Assert.That(c.Username, Does.EndWith(":" + Convert.ToHexString(peerId).ToLowerInvariant()));
            return (t, c);
        }

        static SpawnDev.RTC.IRTCPeerConnection RelayOnly(TrackerTurnCredentials c) => SpawnDev.RTC.RTCPeerConnectionFactory.Create(
            new SpawnDev.RTC.RTCPeerConnectionConfig
            {
                // udp only: the desktop TURN client relays over udp; tcp TURN is exercised by browsers.
                IceServers = new[] { new SpawnDev.RTC.RTCIceServerConfig
                {
                    Urls = c.Urls.Where(u => u.EndsWith("transport=udp")).ToArray(),
                    Username = c.Username, Credential = c.Credential,
                } },
                IceTransportPolicy = "relay",
            });

        var (t1, c1) = await JoinAsync();
        var (t2, c2) = await JoinAsync();
        var pc1 = RelayOnly(c1);
        var pc2 = RelayOnly(c2);
        try
        {
            var candidates = new System.Collections.Concurrent.ConcurrentBag<string>();
            pc1.OnIceCandidate += c => { if (c != null) { candidates.Add("1 " + c.Candidate); _ = pc2.AddIceCandidate(c); } };
            pc2.OnIceCandidate += c => { if (c != null) { candidates.Add("2 " + c.Candidate); _ = pc1.AddIceCandidate(c); } };
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pc2.OnDataChannel += ch => ch.OnStringMessage += m => received.TrySetResult(m);
            var dc1 = pc1.CreateDataChannel("turn-live");
            var dc1Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dc1.OnOpen += () => dc1Open.TrySetResult();

            var offer = await pc1.CreateOffer();
            await pc1.SetLocalDescription(offer);
            await pc2.SetRemoteDescription(offer);
            var answer = await pc2.CreateAnswer();
            await pc2.SetLocalDescription(answer);
            await pc1.SetRemoteDescription(answer);
            if (dc1.ReadyState == "open") dc1Open.TrySetResult();

            var opened = await Task.WhenAny(dc1Open.Task, Task.Delay(45000)) == dc1Open.Task;
            foreach (var c in candidates) Console.WriteLine($"candidate {c}");
            string Diag(SpawnDev.RTC.IRTCPeerConnection pc) => (pc as SpawnDev.RTC.Desktop.DesktopRTCPeerConnection)?.GetIceDiagnostics() ?? "(no diagnostics)";
            if (!opened)
            {
                Console.WriteLine($"pc1 ICE: {Diag(pc1)}");
                Console.WriteLine($"pc2 ICE: {Diag(pc2)}");
            }
            // Allocation first: both peers' hub-issued credentials were accepted by the hub's tracker-gated TURN server.
            Assert.That(candidates.All(c => c.Contains(" typ relay")), Is.True, "only relay candidates may be gathered");
            Assert.That(candidates.Any(c => c.StartsWith("1 ")) && candidates.Any(c => c.StartsWith("2 ")), Is.True,
                "both peers must have allocated a relay on the hub with the credentials its tracker issued");
            // Then relay <-> relay on the same hub. On RTC 2.5.6 this failed (32 checks sent, none received): the hub's
            // router does not hairpin UDP and the TURN server sent data for its own allocation to its public address.
            // RTC 2.5.8 / SIPSorcery 10.0.17 delivers to its own allocations internally; passes since (678 ms).
            Assert.That(opened, Is.True, "a relay-only data channel through the hub's TURN server did not open within 45 s");

            const string text = "relayed through hub.spawndev.com TURN";
            dc1.Send(text);
            var got = await Task.WhenAny(received.Task, Task.Delay(10000)) == received.Task ? await received.Task : null;
            Assert.That(got, Is.EqualTo(text), "the message did not arrive over the relayed channel");
        }
        finally
        {
            pc1.Dispose();
            pc2.Dispose();
            await t1.DisposeAsync();
            await t2.DisposeAsync();
        }
    }

    /// <summary>
    /// A full torrent download between two WebTorrentClients whose WebRTC peers may use RELAY candidates only, through a
    /// real tracker-gated TURN server, with credentials the tracker issued (<see cref="WebTorrentClientOptions.UseTrackerTurnCredentials"/>).
    /// No web seeds, no DHT/LSD, no STUN: the only path between the two clients is the TURN relay.
    /// </summary>
    [Test, CancelAfter(90000)]
    public async Task WebTorrentClient_UseTrackerTurnCredentials_RelayOnlyDownloadCompletes()
    {
        var turnPort = FreeUdpPort();
        var turnUrl = $"turn:127.0.0.1:{turnPort}?transport=udp";
        await using var fixture = await LocalTrackerFixture.StartAsync(new TrackerServerOptions
        {
            TurnCredentials = EphemeralTurnCredentials.Issuer(Secret, new[] { turnUrl }, TimeSpan.FromMinutes(10)),
            // No re-announce inside the test: the FIRST offers must already carry the TURN credentials. (With the
            // credentials fetched only after the first offers went out, a re-announce rescued the download after ~40 s.)
            AnnounceIntervalSeconds = 600,
        });
        using var turn = new SIPSorcery.Net.TurnServer(new SIPSorcery.Net.TurnServerConfig
        {
            ListenAddress = System.Net.IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false,
            RelayAddress = System.Net.IPAddress.Loopback, Realm = Realm,
            ResolveHmacKey = EphemeralTurnCredentials.TrackerGatedResolver(Secret, Realm, fixture.Tracker),
        });
        turn.Start();

        WebTorrentClientOptions RelayOnly() => new()
        {
            UseTrackerTurnCredentials = true,
            IceTransportPolicy = "relay",
            IceServers = Array.Empty<string>(),
            DefaultTrackers = Array.Empty<string>(),
            EnableDht = false,
            EnableLsd = false,
        };

        var payload = new byte[131072];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 13 + 5) & 0xFF);
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));

        await using var seeder = new WebTorrentClient(RelayOnly());
        await using var downloader = new WebTorrentClient(RelayOnly());
        var created = new System.Collections.Concurrent.ConcurrentBag<(string Who, RtcPeer Peer)>();
        seeder.OnPeerCreated += p => { if (p is RtcPeer r) created.Add(("seeder", r)); };
        downloader.OnPeerCreated += p => { if (p is RtcPeer r) created.Add(("downloader", r)); };
        try
        {
            var seed = await seeder.SeedAsync("turn-relay-dl.bin", payload,
                new TorrentCreatorOptions { PieceLength = 16384, Trackers = new[] { fixture.WsAnnounceUrl } });
            var dl = downloader.Add(seed.ComputedMagnetUri, new AddTorrentOptions { DisableWebSeeds = true });

            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!dl.Done && DateTime.UtcNow < deadline) await Task.Delay(250);
            var peerIce = downloader.GetIceServerConfigs();
            Console.WriteLine($"downloader ICE servers: {string.Join(" | ", peerIce.Select(s => string.Join(",", s.Urls) + (s.Username != null ? " (with credentials)" : "")))}");
            Assert.That(peerIce.Any(s => s.Urls.Contains(turnUrl) && s.Username != null), Is.True,
                "the downloader's peers must carry the tracker-issued TURN credentials");
            Assert.That(dl.Done, Is.True,
                $"relay-only download did not complete in 60 s: progress={dl.Progress:P1}, downloaded={dl.Downloaded}/{payload.Length}, " +
                $"dlPeers={dl.PeerCount}, seedPeers={seed.PeerCount}, hasMeta={dl.HasMetadata}");

            var file = dl.Files!.First();
            var actual = await file.ReadAsync(0, (int)file.Length);
            Assert.That(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(actual)), Is.EqualTo(expected),
                "the bytes downloaded through the relay must match the seed");

            // EVERY peer either client created must have gone out with the TURN credentials. In relay-only mode a peer
            // created without them has no candidates at all: its offer or answer is wasted, and the download only
            // survives because other peers carry relays. (Found 2026-12-01: one client's first 10 offers and one answer
            // had none - a concurrent announce returned before the credentials arrived, and an offer could create a
            // responder between the registering announce and the credentials answer.)
            var described = created.Select(c => (c.Who, Sdp: c.Peer.PeerConnection?.LocalDescription?.Sdp))
                .Where(c => !string.IsNullOrEmpty(c.Sdp)).ToList();
            var withoutRelay = described.Where(c => !c.Sdp!.Contains(" typ relay")).Select(c => c.Who).ToList();
            Console.WriteLine($"peers created: {created.Count}, with a local description: {described.Count}, without a relay candidate: {withoutRelay.Count}");
            Assert.That(described.Count(c => c.Who == "seeder"), Is.GreaterThan(0), "no seeder peer was observed");
            Assert.That(described.Count(c => c.Who == "downloader"), Is.GreaterThan(0), "no downloader peer was observed");
            Assert.That(withoutRelay, Is.Empty,
                $"{withoutRelay.Count} peer(s) went out without the TURN credentials ({string.Join(", ", withoutRelay.GroupBy(w => w).Select(g => g.Key + " x" + g.Count()))})");
        }
        finally
        {
            turn.Stop();
        }
    }

    /// <summary>
    /// A torrent that ALSO lists a tracker without the turn_credentials extension (one that accepts the WebSocket and never
    /// answers, as tracker.openwebtorrent.com does) must not hold the peers back: the first peer goes out as soon as the
    /// issuing tracker's credentials arrive, with them, instead of after the 10 s wait for the silent tracker.
    /// Found 2026-12-14 in the demo: 10.5 s from discovery to the first peer.
    /// </summary>
    [Test, CancelAfter(90000)]
    public async Task WebTorrentClient_UseTrackerTurnCredentials_SilentSecondTracker_DoesNotDelayPeers()
    {
        var turnPort = FreeUdpPort();
        var turnUrl = $"turn:127.0.0.1:{turnPort}?transport=udp";
        await using var fixture = await LocalTrackerFixture.StartAsync(new TrackerServerOptions
        {
            TurnCredentials = EphemeralTurnCredentials.Issuer(Secret, new[] { turnUrl }, TimeSpan.FromMinutes(10)),
            AnnounceIntervalSeconds = 600,
        });
        using var turn = new SIPSorcery.Net.TurnServer(new SIPSorcery.Net.TurnServerConfig
        {
            ListenAddress = System.Net.IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false,
            RelayAddress = System.Net.IPAddress.Loopback, Realm = Realm,
            ResolveHmacKey = EphemeralTurnCredentials.TrackerGatedResolver(Secret, Realm, fixture.Tracker),
        });
        turn.Start();
        await using var silent = await SilentWebSocketTracker.StartAsync();

        WebTorrentClientOptions RelayOnly() => new()
        {
            UseTrackerTurnCredentials = true, IceTransportPolicy = "relay", IceServers = Array.Empty<string>(),
            DefaultTrackers = Array.Empty<string>(), EnableDht = false, EnableLsd = false,
        };
        var payload = new byte[65536];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 7 + 3) & 0xFF);

        await using var seeder = new WebTorrentClient(RelayOnly());
        await using var downloader = new WebTorrentClient(RelayOnly());
        // OnPeerCreated fires BEFORE the peer initializes; the TURN wait happens inside its initialization (the ICE server
        // provider), so the moment that matters is when the first peer connection exists.
        var dlPeers = new System.Collections.Concurrent.ConcurrentBag<RtcPeer>();
        downloader.OnPeerCreated += p => { if (p is RtcPeer r) dlPeers.Add(r); };
        DateTime? firstDownloaderPeer = null;
        try
        {
            var seed = await seeder.SeedAsync("turn-silent-second.bin", payload,
                new TorrentCreatorOptions { PieceLength = 16384, Trackers = new[] { fixture.WsAnnounceUrl, silent.WsAnnounceUrl } });
            var added = DateTime.UtcNow;
            var dl = downloader.Add(seed.ComputedMagnetUri, new AddTorrentOptions { DisableWebSeeds = true });
            var deadline = DateTime.UtcNow.AddSeconds(60);
            double? wireAt = null, metaAt = null, unchokedAt = null;
            while (!dl.Done && DateTime.UtcNow < deadline)
            {
                if (firstDownloaderPeer == null && dlPeers.Any(r => r.PeerConnection != null)) firstDownloaderPeer = DateTime.UtcNow;
                if (wireAt == null && dl.NumPeers > 0) wireAt = (DateTime.UtcNow - added).TotalSeconds;
                if (metaAt == null && dl.HasMetadata) metaAt = (DateTime.UtcNow - added).TotalSeconds;
                if (unchokedAt == null && dl.GetWires().Any(w => !w.PeerChoking)) unchokedAt = (DateTime.UtcNow - added).TotalSeconds;
                await Task.Delay(20);
            }
            Console.WriteLine($"timeline: first wire {wireAt:0.00} s, metadata {metaAt:0.00} s, first unchoked by the seeder {unchokedAt:0.00} s, done {(dl.Done ? (DateTime.UtcNow - added).TotalSeconds.ToString("0.00") : "no")} s; downloader peers created {dlPeers.Count}");

            Assert.That(silent.Connections, Is.GreaterThan(0), "fixture: the silent tracker was never connected to, so this tests nothing");
            Assert.That(firstDownloaderPeer, Is.Not.Null, "no downloader peer connection was ever created");
            var wait = (firstDownloaderPeer!.Value - added).TotalSeconds;
            Console.WriteLine($"first downloader peer connection {wait:0.00} s after Add; done={dl.Done} at {(DateTime.UtcNow - added).TotalSeconds:0.0} s");
            Assert.That(wait, Is.LessThan(5), $"the first peer waited {wait:0.0} s: the silent tracker held it back");
            Assert.That(dl.Done, Is.True, $"relay-only download did not complete: progress={dl.Progress:P1}");

            // Teardown timing: a client must not hang on a tracker that never completes the WebSocket close.
            var t0 = Stopwatch.StartNew();
            await downloader.DisposeAsync();
            var dlDispose = t0.Elapsed.TotalSeconds; t0.Restart();
            await seeder.DisposeAsync();
            var seedDispose = t0.Elapsed.TotalSeconds;
            Console.WriteLine($"dispose: downloader {dlDispose:0.0} s, seeder {seedDispose:0.0} s");
            // Each used to take ~10 s: the "stopped" announce asked the silent tracker for TURN credentials first.
            Assert.That(Math.Max(dlDispose, seedDispose), Is.LessThan(4), $"dispose took {dlDispose:0.0} s / {seedDispose:0.0} s: a tracker without the TURN extension held the stop announce");
        }
        finally { turn.Stop(); }
    }

    /// <summary>A WebSocket "tracker" that accepts connections and never sends anything, like a tracker that ignores an action.</summary>
    private sealed class SilentWebSocketTracker : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _connections;
        public int Connections => _connections;
        public string WsAnnounceUrl { get; }
        private SilentWebSocketTracker(WebApplication app, string url) { _app = app; WsAnnounceUrl = url; }

        public static async Task<SilentWebSocketTracker> StartAsync()
        {
            var port = FreeTcpPort();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(System.Net.IPAddress.Loopback, port));
            var app = builder.Build();
            app.UseWebSockets();
            SilentWebSocketTracker? self = null;
            app.Map("/announce", async ctx =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                if (self != null) Interlocked.Increment(ref self._connections);
                var buffer = new byte[16384];
                try
                {
                    while (ws.State == System.Net.WebSockets.WebSocketState.Open)
                    {
                        var r = await ws.ReceiveAsync(buffer, ctx.RequestAborted);
                        if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                    }
                }
                catch { }
            });
            await app.StartAsync();
            self = new SilentWebSocketTracker(app, $"ws://127.0.0.1:{port}/announce");
            return self;
        }

        private static int FreeTcpPort()
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            try { return ((System.Net.IPEndPoint)l.LocalEndpoint).Port; } finally { l.Stop(); }
        }

        public async ValueTask DisposeAsync()
        {
            try { await _app.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token); } catch { }
            await _app.DisposeAsync();
        }
    }

    private static int FreeUdpPort()
    {
        using var probe = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        return ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    [Test, CancelAfter(30000)]
    public async Task WebSocketTracker_TurnCredentials_RefusedWhenTrackerDoesNotIssue()
    {
        // A tracker with no issuer (the default, and the hub without RTC__StunTurn__TrackerCredentialUrls).
        await using var fixture = await LocalTrackerFixture.StartAsync();
        var peerId = new byte[20];
        System.Security.Cryptography.RandomNumberGenerator.Fill(peerId);
        var infoHash = new byte[20];
        System.Security.Cryptography.RandomNumberGenerator.Fill(infoHash);

        var tracker = WebSocketTracker.GetOrCreate(fixture.WsAnnounceUrl, peerId,
            _ => throw new InvalidOperationException("this test creates no peers"));
        try
        {
            // Deliberately NO wait for the socket: announce then ask on a brand-new tracker connection must reach the
            // tracker (SpawnDev.RTC 2.5.7+). On 2.5.6 the request threw "The tracker socket is not connected." locally.
            await tracker.AnnounceAsync(infoHash, new AnnounceOptions { Numwant = 0, Left = 0, Event = "started" });
            var refused = Assert.ThrowsAsync<InvalidOperationException>(async () => await tracker.RequestTurnCredentialsAsync());
            Console.WriteLine($"No issuer: {refused!.Message}");
            Assert.That(refused.Message, Does.StartWith(TrackerRefusal), "the refusal must come from the tracker");
            Assert.That(tracker.TurnCredentials, Is.Null);
        }
        finally
        {
            await tracker.DisposeAsync();
        }
    }
}
