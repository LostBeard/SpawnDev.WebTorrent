# TURN relay through the tracker (tracker-issued credentials)

Two peers behind symmetric NATs cannot reach each other directly, even with STUN. A TURN server relays their traffic.
SpawnDev.WebTorrent (4.2.12+, on SpawnDev.RTC 2.5.10+) can relay through the **tracker's** TURN server, with short-lived
credentials the tracker issues, and hub.spawndev.com issues them.

## How the credentials work

- A peer sends `{"action":"turn_credentials"}` on **its own announce WebSocket**. The tracker answers on that socket with
  `{urls, username, credential, ttl}`, minted for that socket's peer id (`<expiry>:<peer id in lower-case hex>`).
- Holding the socket is the proof of identity. It is deliberately not an HTTP endpoint keyed by peer id: a peer id is
  public in every announce.
- The TURN server is **tracker-gated**: it accepts the credentials only while that peer id is announced. Once the peer
  leaves, its next Refresh / CreatePermission is refused (SpawnDev.RTC 2.5.6+), so the relay lapses within a refresh.
- The tracker refuses a peer that has not announced yet ("announce first") and a tracker that does not issue credentials
  says so ("this tracker does not issue TURN credentials").
- Credentials are re-requested at 3/4 of their lifetime, and at once after a reconnect (SpawnDev.RTC 2.5.11+).

## Using it in a WebTorrent client

```csharp
var client = new WebTorrentClient(new WebTorrentClientOptions
{
    UseTrackerTurnCredentials = true,   // off by default: relayed torrent traffic costs the TURN server's bandwidth
    // IceTransportPolicy = "relay",    // test / diagnostic switch: relay candidates only (proves the TURN path)
});
```

- Every WebSocket tracker is asked for credentials once (kept fresh), and every WebRTC peer the client creates gets them
  beside the STUN urls (`WebTorrentClient.GetIceServerConfigs()` / `GetIceServerConfigsAsync()`).
- A client first registers with an announce that carries no offers (numwant 0), then asks for credentials, then announces
  for real: the offers in an announce are peers created on the spot, and a tracker issues credentials only to an announced
  peer. A peer resolves its ICE servers when it initializes, after any credentials request still in flight, so even an
  answer created between the registering announce and the credentials reply carries them.
- `WebTorrentClient.OnPeerCreated` fires for every peer before it initializes (instrumentation; e.g. read
  `RtcPeer.PeerConnection` once it exists).

## Using it directly (one tracker connection)

```csharp
var tracker = WebSocketTracker.GetOrCreate("wss://hub.spawndev.com:44365/announce", peerId, createPeer);
await tracker.AnnounceAsync(infoHash, new AnnounceOptions { Event = "started" });
var creds = await tracker.RequestTurnCredentialsAsync(keepFresh: true);   // OnTurnCredentials fires on each refresh
var config = new RTCPeerConnectionConfig
{
    IceServers = new[] { new RTCIceServerConfig { Urls = creds.Urls.ToArray(), Username = creds.Username, Credential = creds.Credential } },
};
```

SpawnDev.RTC's `TrackerSignalingClient.RequestTurnCredentialsAsync` is the same call for apps that use RTC without
WebTorrent (SpawnDev.Swarm's `SwarmConnector` has its own option for it).

## Running a tracker that issues them (SpawnDev.WebTorrent.ServerApp)

| Environment variable | Meaning |
|---|---|
| `RTC__StunTurn__Enabled=true` | Run the embedded STUN/TURN server |
| `RTC__StunTurn__EphemeralCredentialSharedSecret` | HMAC secret the credentials are signed with. **Keep it out of git**: the hub reads it from a VM-only `EnvironmentFile` |
| `RTC__StunTurn__TrackerGated=true` | Only announced peers may use TURN |
| `RTC__StunTurn__TrackerCredentialUrls` | TURN urls handed out, e.g. `turn:hub.spawndev.com:3478?transport=udp;turn:hub.spawndev.com:3478?transport=tcp`. Unset = not issued |
| `RTC__StunTurn__TrackerCredentialLifetimeSeconds` | Credential lifetime (default 3600; the hub uses 86400, safe because the tracker gate revokes) |

`GET /` reports `stunTurn.trackerIssuesCredentials` and `trackerCredentialLifetimeSeconds`.

## Tests

- `DesktopTurnCredentialsTest` (PlaywrightMultiTest): refused before announcing, issued and gated after, refused by a
  tracker that does not issue; a relay-only 128 KiB download between two `WebTorrentClient`s through a tracker-gated TURN
  server where EVERY peer must carry a relay candidate; and (category LiveHub) a relay-only data channel through
  hub.spawndev.com.
- `WebTorrentTestBase.HubTurn_TrackerIssuedCredentials_RelayOnlyDataChannel` runs on BOTH lanes; on the browser lane
  Chrome is the TURN client against the live hub.
