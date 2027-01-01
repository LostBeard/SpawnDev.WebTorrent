using SpawnDev.RTC;
using SpawnDev.RTC.Signaling;
using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// LIVE: hub.spawndev.com's tracker-issued TURN credentials, used by the runtime under test. On the BROWSER lane this is
/// the only test where a real browser TURN client (Chrome's) allocates, creates permissions and relays through
/// SpawnDev.RTC's TurnServer: a local test TURN server listens on loopback, and Chrome sends TURN from a socket bound to
/// the LAN interface, so it cannot reach one ("701 TURN allocate request timed out"). The hub is the real path, and the
/// one SpawnGen's browsers use. The desktop lane runs the same flow through SIPSorcery's TURN client.
/// </summary>
public abstract partial class WebTorrentTestBase
{
    private const string LiveHubAnnounceUrl = "wss://hub.spawndev.com:44365/announce";

    /// <summary>
    /// Two peer connections in this runtime, each on its own announce socket with its own peer id, get TURN credentials
    /// from the hub and open a data channel with ICE limited to RELAY candidates: the only possible path is through the
    /// hub's TURN server (relay to relay on the same server, which needs RTC 2.5.8+ on the hub). A message must cross.
    /// </summary>
    [TestMethod(Timeout = 120000)]
    public async Task HubTurn_TrackerIssuedCredentials_RelayOnlyDataChannel()
    {
        var room = new byte[20];
        System.Security.Cryptography.RandomNumberGenerator.Fill(room);
        var trackers = new List<WebSocketTracker>();
        var pcs = new List<IRTCPeerConnection>();
        try
        {
            async Task<TrackerTurnCredentials> JoinAsync()
            {
                var peerId = new byte[20];
                System.Security.Cryptography.RandomNumberGenerator.Fill(peerId);
                var t = WebSocketTracker.GetOrCreate(LiveHubAnnounceUrl, peerId,
                    _ => throw new InvalidOperationException("this test creates no tracker peers"));
                trackers.Add(t);
                await t.AnnounceAsync(room, new AnnounceOptions { Numwant = 0, Left = 0, Event = "started" });
                TrackerTurnCredentials creds;
                try { creds = await t.RequestTurnCredentialsAsync(); }
                catch (TimeoutException ex) { throw new UnsupportedTestException($"hub tracker unreachable ({ex.Message}) - needs internet"); }
                Console.WriteLine($"hub issued: username={creds.Username} ttl={creds.TtlSeconds} urls={string.Join(" ", creds.Urls)}");
                if (!creds.Username.EndsWith(":" + Convert.ToHexString(peerId).ToLowerInvariant()))
                    throw new Exception($"the username must end with this peer's hex id: {creds.Username}");
                return creds;
            }

            IRTCPeerConnection RelayOnly(TrackerTurnCredentials c)
            {
                var pc = RTCPeerConnectionFactory.Create(new RTCPeerConnectionConfig
                {
                    // Both transports: the browser may use either; desktop's TURN client uses udp.
                    IceServers = new[] { new RTCIceServerConfig { Urls = c.Urls.ToArray(), Username = c.Username, Credential = c.Credential } },
                    IceTransportPolicy = "relay",
                });
                pcs.Add(pc);
                return pc;
            }

            var c1 = await JoinAsync();
            var c2 = await JoinAsync();
            var pc1 = RelayOnly(c1);
            var pc2 = RelayOnly(c2);

            var candidates = new System.Collections.Concurrent.ConcurrentQueue<string>();
            pc1.OnIceCandidate += c => { if (c != null && !string.IsNullOrEmpty(c.Candidate)) { candidates.Enqueue("1 " + c.Candidate); _ = pc2.AddIceCandidate(c); } };
            pc2.OnIceCandidate += c => { if (c != null && !string.IsNullOrEmpty(c.Candidate)) { candidates.Enqueue("2 " + c.Candidate); _ = pc1.AddIceCandidate(c); } };
            // Once, on 2027-01-01, neither connection had a relay address after 60 s, and nothing said why.
            var said = new System.Collections.Concurrent.ConcurrentQueue<string>();
            pc1.OnIceCandidateError += e => said.Enqueue($"1 {e.ErrorCode} {e.ErrorText} {e.Url}");
            pc2.OnIceCandidateError += e => said.Enqueue($"2 {e.ErrorCode} {e.ErrorText} {e.Url}");
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pc2.OnDataChannel += ch => ch.OnStringMessage += m => received.TrySetResult(m);
            var dc1 = pc1.CreateDataChannel("hub-turn");
            var dc1Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dc1.OnOpen += () => dc1Open.TrySetResult();

            var offer = await pc1.CreateOffer();
            await pc1.SetLocalDescription(offer);
            await pc2.SetRemoteDescription(offer);
            var answer = await pc2.CreateAnswer();
            await pc2.SetLocalDescription(answer);
            await pc1.SetRemoteDescription(answer);
            if (dc1.ReadyState == "open") dc1Open.TrySetResult();

            var opened = await Task.WhenAny(dc1Open.Task, Task.Delay(60000)) == dc1Open.Task;
            foreach (var c in candidates) Console.WriteLine($"candidate {c}");

            // 1. Allocation: the runtime's TURN client was accepted by the hub's tracker-gated TURN server.
            if (!candidates.Any(c => c.StartsWith("1 ") && c.Contains(" typ relay")) || !candidates.Any(c => c.StartsWith("2 ") && c.Contains(" typ relay")))
                throw new Exception($"both peers must gather a relay candidate from the hub (got: {string.Join(" | ", candidates)}; gathering {pc1.IceGatheringState}, {pc2.IceGatheringState}; "
                    + $"trackers connected {string.Join(", ", trackers.Select(t => t.Connected))}; errors: {string.Join(" | ", said)})");
            if (candidates.Any(c => !c.Contains(" typ relay")))
                throw new Exception("relay-only ICE gathered a non-relay candidate");
            // 2. Relay to relay through the hub.
            if (!opened)
                throw new Exception($"a relay-only data channel through the hub's TURN server did not open within 60 s (pc1 {pc1.ConnectionState}, pc2 {pc2.ConnectionState})");
            const string text = "relayed through hub.spawndev.com TURN";
            dc1.Send(text);
            var got = await Task.WhenAny(received.Task, Task.Delay(15000)) == received.Task ? await received.Task : null;
            if (got != text) throw new Exception($"the message did not arrive over the relayed channel (got '{got}')");
            Console.WriteLine($"relay-only data channel through the hub: OK on {(OperatingSystem.IsBrowser() ? "browser" : "desktop")}");
        }
        finally
        {
            foreach (var pc in pcs) pc.Dispose();
            foreach (var t in trackers) await t.DisposeAsync();
        }
    }

    /// <summary>
    /// One of two TURN addresses never answers, so the browser does not say that it has all its addresses. The offer and the answer must not wait for
    /// that: on an iPhone each took the full 5 s (2026-12-29). The addresses of the offer are left out for the answering side: on one machine the two
    /// connect within milliseconds, and the browser stops looking for more then.
    /// </summary>
    [TestMethod(Timeout = 60000)]
    public async Task HubTurn_SilentRelay_OfferAndAnswerDoNotWait()
    {
        var room = System.Security.Cryptography.RandomNumberGenerator.GetBytes(20);
        await using var tracker = WebSocketTracker.GetOrCreate(LiveHubAnnounceUrl, System.Security.Cryptography.RandomNumberGenerator.GetBytes(20),
            _ => throw new InvalidOperationException("this test creates no tracker peers"));
        await tracker.AnnounceAsync(room, new AnnounceOptions { Numwant = 0, Left = 0, Event = "started" });
        TrackerTurnCredentials c;
        try { c = await tracker.RequestTurnCredentialsAsync(); }
        catch (TimeoutException ex) { throw new UnsupportedTestException($"hub tracker unreachable ({ex.Message}) - needs internet"); }
        var servers = new[]
        {
            new RTCIceServerConfig { Urls = c.Urls.ToArray(), Username = c.Username, Credential = c.Credential },
            // 203.0.113.0/24 is for documentation: nobody answers there.
            new RTCIceServerConfig { Urls = new[] { "turn:203.0.113.1:3478?transport=udp" }, Username = "nobody", Credential = "nobody" },
        };
        await using var a = new RtcPeer(initiator: true, servers);
        await using var b = new RtcPeer(initiator: false, servers);
        SignalData? offer = null, answer = null;
        a.OnSignal += d => offer ??= d;
        b.OnSignal += d => answer ??= d;
        await b.InitAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await a.InitAsync();
        var offered = sw.Elapsed.TotalSeconds;
        if (offer?.Sdp?.Contains(" typ relay") != true) throw new Exception($"the offer does not have the relay's address, after {offered:0.0} s");
        sw.Restart();
        await b.Signal(new SignalData { Type = "offer", Sdp = string.Join("\n", offer.Sdp.Split('\n').Where(l => !l.StartsWith("a=candidate:") && !l.StartsWith("a=end-of-cand"))) });
        var answered = sw.Elapsed.TotalSeconds;
        if (answer?.Sdp?.Contains(" typ relay") != true) throw new Exception($"the answer does not have the relay's address, after {answered:0.0} s");
        Console.WriteLine($"offer {offered:0.00} s, answer {answered:0.00} s");
        // Desktop: SIPSorcery decides in CreateOffer / CreateAnswer when it has its addresses, so the browser lane is the one that shows the fault.
        if (offered > 3 || answered > 3) throw new Exception($"the offer took {offered:0.0} s, the answer {answered:0.0} s");
    }
}
