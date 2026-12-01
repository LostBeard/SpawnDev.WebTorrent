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
            await WaitConnectedAsync(tracker);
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
