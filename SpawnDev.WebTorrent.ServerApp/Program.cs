using Microsoft.AspNetCore.HttpOverrides;
using SIPSorcery.Net;
using SpawnDev.RTC.Server;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.WebTorrent.Server;
using SpawnDev.WebTorrent.ServerApp;
using System.Net;

// Optional STUN/TURN + abuse-protection features (all disabled by default):
//   RTC__AllowedOrigins                         Semicolon-separated Origin allowlist on /announce
//   RTC__HttpTracker__Enabled                   Also answer BitTorrent clients over HTTP (GET /announce, /scrape).
//                                               Behind a proxy it must send X-Forwarded-For
//   RTC__HttpTracker__AnnounceIntervalSeconds   How often HTTP and UDP clients come back (default 600)
//   RTC__UdpTracker__Port                       Also answer BitTorrent clients over UDP on this port (6969 is usual; 0 = off)
//   RTC__StunTurn__Enabled                      Run an embedded STUN/TURN server
//   RTC__StunTurn__Port                         UDP port (default 3478)
//   RTC__StunTurn__ListenAddress                IP to bind (default 0.0.0.0)
//   RTC__StunTurn__RelayAddress                 Public IP advertised in XOR-RELAYED-ADDRESS (set when NAT'd)
//   RTC__StunTurn__Realm                        TURN auth realm (default "spawndev-rtc")
//   RTC__StunTurn__Username                     Long-term credential username
//   RTC__StunTurn__Password                     Long-term credential password
//   RTC__StunTurn__EphemeralCredentialSharedSecret  HMAC secret for RFC 8489 §9.2 ephemeral creds
//   RTC__StunTurn__TrackerGated                 Only tracker-announced peers can allocate (requires shared secret)
//   RTC__StunTurn__RelayPortRangeStart          Low bound of per-allocation relay ports (inclusive, for NAT)
//   RTC__StunTurn__RelayPortRangeEnd            High bound. Constrains relay sockets to a forwardable range
//   RTC__StunTurn__TrackerCredentialUrls        Semicolon/comma-separated TURN urls the tracker hands out with
//                                               credentials ({"action":"turn_credentials"} on /announce), e.g.
//                                               turn:hub.spawndev.com:3478?transport=udp;turn:hub.spawndev.com:3478?transport=tcp
//                                               Unset = the tracker does not issue credentials. Requires the shared secret.
//   RTC__StunTurn__TrackerCredentialLifetimeSeconds  Lifetime of each issued credential (default 3600, min 10).
//                                               Clients re-ask at 3/4 of it.

var builder = WebApplication.CreateBuilder(args);

// In production (behind haproxy), ASPNETCORE_URLS env var controls binding.
// For local dev: HTTPS 5560 + HTTP 5561
if (!builder.Environment.IsProduction())
    builder.WebHost.UseUrls("https://localhost:5560", "http://localhost:5561");

// Trust forwarded headers from reverse proxy (haproxy) so ctx.Request.Scheme
// reflects the original HTTPS scheme, not the internal HTTP connection.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// Enable WebSockets for tracker
// Configuration from appsettings.json (falls back to defaults if not present)
var config = builder.Configuration;

// Tracker moved from SpawnDev.WebTorrent.Server.TorrentTracker to
// SpawnDev.RTC.Server.TrackerSignalingServer in 3.1.0 - same wire protocol,
// generic room signaling, WebTorrent-compatible. The server instance is wired
// after `app.Build()` via `app.UseRtcSignaling(...)`.
var announceInterval = config.GetValue("Tracker:AnnounceInterval", 120);
var trackerOptions = new TrackerServerOptions
{
    AnnounceIntervalSeconds = announceInterval,
    // Must exceed the interval: eviction aborts the peer's socket. SpawnDev.RTC.Server's default was a fixed 60 s up to 2.5.18, so
    // this hub cut off every peer that was between two announces whenever anyone else announced (found 2026-12-15).
    PeerTimeoutSeconds = Math.Max(config.GetValue("Tracker:PeerTimeout", 2 * announceInterval), announceInterval + 30),
    MaxPeersPerAnnounce = config.GetValue("Tracker:MaxPeersPerAnnounce", 50),
    HttpTracker = config.GetValue("RTC:HttpTracker:Enabled", false),
    BitTorrentAnnounceIntervalSeconds = config.GetValue("RTC:HttpTracker:AnnounceIntervalSeconds", 600),
};

// Optional Origin allowlist for the /announce WebSocket endpoint. When unset,
// no Origin check runs (backward compatible). Accepts exact match and
// wildcard subdomain form (`https://*.example.com`). See SpawnDev.RTC.Server
// TrackerServerOptions.AllowedOrigins for full semantics.
var allowedOriginsRaw = config.GetValue<string?>("RTC:AllowedOrigins");
if (!string.IsNullOrWhiteSpace(allowedOriginsRaw))
{
    trackerOptions.AllowedOrigins = allowedOriginsRaw
        .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToArray();
}

// Tracker-issued TURN credentials. A peer asks on its OWN announce socket, so holding the socket is the proof of
// identity: the credentials are minted for that socket's peer id, and the tracker-gated TURN resolver below
// accepts them only while that peer stays announced. Must be set before UseRtcSignaling consumes the options.
// A peer id is public in every announce, which is why this is NOT an HTTP endpoint keyed by peer id.
var turnCredentialUrls = (config.GetValue<string?>("RTC:StunTurn:TrackerCredentialUrls") ?? "")
    .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var turnCredentialLifetimeSeconds = config.GetValue("RTC:StunTurn:TrackerCredentialLifetimeSeconds", 3600);
if (turnCredentialUrls.Length > 0)
{
    var issuerSecret = config.GetValue<string?>("RTC:StunTurn:EphemeralCredentialSharedSecret");
    if (!config.GetValue("RTC:StunTurn:Enabled", false) || string.IsNullOrEmpty(issuerSecret))
        throw new InvalidOperationException(
            "RTC__StunTurn__TrackerCredentialUrls requires RTC__StunTurn__Enabled=true and RTC__StunTurn__EphemeralCredentialSharedSecret: " +
            "the credentials are signed with that secret and only this process's TURN server can accept them.");
    trackerOptions.TurnCredentials = EphemeralTurnCredentials.Issuer(
        issuerSecret, turnCredentialUrls, TimeSpan.FromSeconds(turnCredentialLifetimeSeconds));
}

builder.Services.AddSingleton(new WebSeedServer(config.GetValue("WebSeed:Directory", "seed-data")!));
builder.Services.AddSingleton(new ComputeRequestBoard());

// CORS for browser clients.
// Web-seed piece fetches carry a Range header, which makes them "non-simple" cross-origin
// requests — the browser issues a CORS preflight (OPTIONS) before EACH one. A large model is
// thousands of piece GETs, so without preflight caching the browser re-issues an OPTIONS before
// every single Range GET (observed: ~1300 preflight+GET pairs to load one 330MB model). Setting
// a long preflight Max-Age lets the browser cache the preflight result and skip the per-piece
// OPTIONS entirely — the single biggest latency win for streaming a model from the web seed.
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()
              // EXPOSE the range/size headers to BROWSER clients. Content-Range and Accept-Ranges are NOT
              // CORS-safelisted, so without this a cross-origin fetch (the Blazor demo + ML in-browser model
              // load) cannot READ them — a 0-0 size probe then sees only the safelisted Content-Length (= the
              // 1 returned byte) and concludes the file is 1 byte long, breaking every streamed model load.
              // (Desktop .NET HttpClient has no CORS and was unaffected, which is why this only bit the browser.)
              .WithExposedHeaders("Content-Range", "Accept-Ranges", "Content-Length")
              .SetPreflightMaxAge(TimeSpan.FromHours(24));
    });
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseWebSockets();
app.UseCors();

// The hub no longer serves models (2026-10-20, TJ): hub.spawndev.com runs on a LAN VM and cannot carry large files
// under load. Models live on https://models.spawndev.com (Cloudflare R2, free egress, same path layout as
// Hugging Face), with a .torrent beside each mirrored file (models.spawndev.com tools/make_torrents.cs). The
// Hugging Face, Ollama and source proxies were REMOVED on 2026-12-15 (TJ): their old paths (/hf, /ollama, /src,
// /model, /torrent, /magnet) still answer a 307 to models.spawndev.com when the file is mirrored there, and 410 Gone
// otherwise. Each hit is counted and logged ([Deprecated] ... in the journal, totals at /deprecated-stats).
// Must sit AFTER UseCors so the 307 carries Access-Control-Allow-Origin.
var modelsRedirect = new ModelsRedirect(
    new ModelsRedirectOptions
    {
        Enabled = config.GetValue("ModelsRedirect:Enabled", true),
        BaseUrl = config.GetValue("ModelsRedirect:BaseUrl", "https://models.spawndev.com")!,
    },
    new HttpClient { DefaultRequestHeaders = { UserAgent = { new System.Net.Http.Headers.ProductInfoHeaderValue("SpawnDev-Hub", "1.0") } } });
app.Use((ctx, next) => modelsRedirect.InvokeAsync(ctx, () => next(ctx)));
app.MapGet("/deprecated-stats", () => modelsRedirect.Snapshot());

// Server info. Built-time version string gets bumped alongside each deploy so
// the `/` endpoint can verify "the new code is actually running" (the old
// hardcoded "2.0.0" was static across all builds and useless for that).
var serverVersion = typeof(SpawnDev.WebTorrent.WebTorrentClient).Assembly.GetName().Version?.ToString(3) ?? "unknown";
var stunTurnPort = config.GetValue("RTC:StunTurn:Port", 3478);
var stunTurnEnabledView = config.GetValue("RTC:StunTurn:Enabled", false);
var ephemeralCredsSet = !string.IsNullOrEmpty(config.GetValue<string?>("RTC:StunTurn:EphemeralCredentialSharedSecret"));
var trackerGatedView = config.GetValue("RTC:StunTurn:TrackerGated", false);

var udpTrackerPort = config.GetValue("RTC:UdpTracker:Port", 0);

app.MapGet("/", () => new
{
    name = "SpawnDev.WebTorrent.Server",
    version = serverVersion,
    stunTurn = new
    {
        enabled = stunTurnEnabledView,
        port = stunTurnEnabledView ? (int?)stunTurnPort : null,
        authMode = stunTurnEnabledView
            ? (ephemeralCredsSet ? (trackerGatedView ? "ephemeral + tracker-gated" : "ephemeral") : "long-term")
            : null,
        trackerIssuesCredentials = trackerOptions.TurnCredentials != null,
        trackerCredentialLifetimeSeconds = trackerOptions.TurnCredentials != null ? (int?)turnCredentialLifetimeSeconds : null,
    },
    originAllowlistEnabled = trackerOptions.AllowedOrigins is { Count: > 0 },
    endpoints = new
    {
        tracker = trackerOptions.HttpTracker ? "/announce (WebSocket and HTTP), /scrape" : "/announce (WebSocket)",
        udpTrackerPort = udpTrackerPort > 0 ? (int?)udpTrackerPort : null,
        webSeed = "/seed/{infoHash}/{filePath}",
        models = "https://models.spawndev.com/{org}/{repo}/resolve/main/{file} (+ .torrent); old /hf, /ollama, /src paths redirect there or answer 410",
        deprecatedStats = "/deprecated-stats",
        stats = "/stats",
        computeRequests = "/compute/requests",
        computeStats = "/compute/stats",
        postComputeRequest = "POST /compute/request",
    }
});

// Register endpoints
var tracker = app.UseRtcSignaling("/announce", trackerOptions);
if (udpTrackerPort > 0) app.UseRtcUdpTracker(tracker, udpTrackerPort);
var webSeed = app.Services.GetRequiredService<WebSeedServer>();
app.MapWebSeedServer(webSeed);

// Optional embedded STUN/TURN server. Inline (rather than AddRtcStunTurn) so
// the tracker-gated resolver can close over the tracker instance just created.
TurnServer? turnServer = null;
var turnEnabled = config.GetValue("RTC:StunTurn:Enabled", false);
if (turnEnabled)
{
    var turnListen = config.GetValue("RTC:StunTurn:ListenAddress", "0.0.0.0");
    var turnRelay = config.GetValue<string?>("RTC:StunTurn:RelayAddress");
    var turnRealm = config.GetValue("RTC:StunTurn:Realm", "spawndev-rtc");
    var turnConfig = new TurnServerConfig
    {
        ListenAddress = IPAddress.Parse(turnListen),
        Port = config.GetValue("RTC:StunTurn:Port", 3478),
        EnableTcp = config.GetValue("RTC:StunTurn:EnableTcp", true),
        EnableUdp = config.GetValue("RTC:StunTurn:EnableUdp", true),
        RelayAddress = !string.IsNullOrWhiteSpace(turnRelay)
            ? IPAddress.Parse(turnRelay)
            : IPAddress.Parse(turnListen),
        Username = config.GetValue("RTC:StunTurn:Username", "turn-user"),
        Password = config.GetValue("RTC:StunTurn:Password", "turn-pass"),
        Realm = turnRealm,
        DefaultLifetimeSeconds = config.GetValue("RTC:StunTurn:DefaultLifetimeSeconds", 600),
        RelayPortRangeStart = config.GetValue("RTC:StunTurn:RelayPortRangeStart", 0),
        RelayPortRangeEnd = config.GetValue("RTC:StunTurn:RelayPortRangeEnd", 0),
    };

    var sharedSecret = config.GetValue<string?>("RTC:StunTurn:EphemeralCredentialSharedSecret");
    var trackerGated = config.GetValue("RTC:StunTurn:TrackerGated", false);

    if (!string.IsNullOrEmpty(sharedSecret))
    {
        turnConfig.ResolveHmacKey = trackerGated
            ? EphemeralTurnCredentials.TrackerGatedResolver(sharedSecret, turnRealm, tracker)
            : username => EphemeralTurnCredentials.ResolveLongTermKey(sharedSecret, turnRealm, username);
    }
    else if (trackerGated)
    {
        throw new InvalidOperationException(
            "RTC__StunTurn__TrackerGated=true requires RTC__StunTurn__EphemeralCredentialSharedSecret to also be set.");
    }

    turnServer = new TurnServer(turnConfig);
    turnServer.Start();
    app.Lifetime.ApplicationStopping.Register(() =>
    {
        try { turnServer.Stop(); } catch { /* best-effort */ }
        turnServer.Dispose();
    });
}

// The key of a room is what lets a peer join it, so it is never shown here: only how many peers each room has.
app.MapGet("/stats", () => new
{
    rooms = tracker.Rooms.Count,
    totalPeers = tracker.TotalPeers,
    roomDetails = tracker.Rooms.Select(r => new
    {
        peers = r.Value.Peers.Count + r.Value.BitTorrentPeers.Count,
    }),
});

// Compute request board — authenticated endpoints
var computeBoard = app.Services.GetRequiredService<ComputeRequestBoard>();

// POST: signed request (requires OwnerFingerprint + PublicKey + Signature)
app.MapPost("/compute/request", (ComputeRequest request) =>
{
    var (posted, error) = computeBoard.PostSigned(request);
    if (posted != null)
        return Results.Ok(posted);
    return Results.BadRequest(new { error });
});

// GET: public — anyone can browse
app.MapGet("/compute/requests", () => computeBoard.GetActive());
app.MapGet("/compute/stats", () => computeBoard.GetStats());

// DELETE: requires fingerprint query param matching the owner
app.MapDelete("/compute/request/{id}", (string id, string? fingerprint) =>
{
    if (string.IsNullOrEmpty(fingerprint))
        return Results.BadRequest(new { error = "fingerprint query parameter required" });

    var (success, error) = computeBoard.RemoveAuthenticated(id, fingerprint);
    if (success) return Results.Ok();
    if (error == "not found") return Results.NotFound();
    return Results.Json(new { error }, statusCode: 403);
});

Console.WriteLine("SpawnDev.WebTorrent.Server starting...");
Console.WriteLine("  Tracker:      wss://localhost:5560/announce");
if (trackerOptions.HttpTracker) Console.WriteLine("                https://localhost:5560/announce");
if (udpTrackerPort > 0) Console.WriteLine($"                udp port {udpTrackerPort}");
Console.WriteLine("  Web Seed:     https://localhost:5560/seed/{infoHash}/{filePath}");
Console.WriteLine("  Stats:        https://localhost:5560/stats");
Console.WriteLine("  Deprecated:   https://localhost:5560/deprecated-stats (old /hf, /ollama, /src: 307 to models.spawndev.com or 410)");
Console.WriteLine("  Compute Board: https://localhost:5560/compute/requests");
if (trackerOptions.AllowedOrigins is { Count: > 0 } allowList)
    Console.WriteLine($"  Origin allowlist: {string.Join(", ", allowList)}");
if (turnEnabled && turnServer != null)
{
    var authMode = !string.IsNullOrEmpty(config.GetValue<string?>("RTC:StunTurn:EphemeralCredentialSharedSecret"))
        ? (config.GetValue("RTC:StunTurn:TrackerGated", false) ? "ephemeral + tracker-gated" : "ephemeral")
        : "long-term";
    Console.WriteLine($"  STUN/TURN:    UDP :{config.GetValue("RTC:StunTurn:Port", 3478)} (auth={authMode})");
    Console.WriteLine(trackerOptions.TurnCredentials != null
        ? $"  TURN creds:   issued on /announce ({{\"action\":\"turn_credentials\"}}), lifetime {turnCredentialLifetimeSeconds} s, urls {string.Join(" ", turnCredentialUrls)}"
        : "  TURN creds:   not issued by the tracker (set RTC__StunTurn__TrackerCredentialUrls)");
    var rangeStart = config.GetValue("RTC:StunTurn:RelayPortRangeStart", 0);
    var rangeEnd = config.GetValue("RTC:StunTurn:RelayPortRangeEnd", 0);
    if (rangeStart > 0 && rangeEnd >= rangeStart)
        Console.WriteLine($"  Relay ports:  UDP {rangeStart}-{rangeEnd} (forward this range at your NAT)");
    else
        Console.WriteLine("  Relay ports:  OS ephemeral (set RelayPortRangeStart/End when behind NAT)");
}

app.Run();
