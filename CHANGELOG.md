# Changelog

## 4.2.35 (2027-01-01)

SpawnDev.RTC 2.5.31 -> 2.5.32.

- **Fix: in Safari 16 and 17 no torrent video or other `/webtorrent/` address worked.** Those Safaris lose a `let` of a block that a function of the same block uses, so the service worker threw
  before it answered, and the request went to the network. It is a `var` now.
- **Fix: in Safari 16 and 17 a WebM did not play through the service worker.** They go by the end of the path, so `StreamURL` ends in the file's name now: `/webtorrent/{infoHash}/{index}/{name}`.
  Addresses without the name work as before. From a blob these Safaris play no WebM at all.
- **Fix: a web seed that fails was asked again at once, without end.** A server that answered 404, was down or sent wrong bytes got as many requests as it could answer (7800 per second on one PC).
  Now it rests 250 ms after the first failure and twice as long after each further one, up to 10 s, and is used again as soon as it works.
- **Fix: a web seed downloaded far more than the file** when the pieces are smaller than 1 MiB and .NET holds them (desktop, or a browser without file storage): 388 MB for a file of 8 MB in pieces of
  16 KiB. It reads 1 MiB ahead, and the next piece was taken from somewhere else. Now it goes on where it is, and reads ahead only what is missing.
- **Fix: one wrong piece from a web seed could stop a download for good,** because the same bytes were taken again from what was read ahead.
- **Fix: with a web seed the page stood still most of the time in Safari 16 and 17,** and a jump in a video took longer than 30 s. The search for the next piece went through the whole torrent
  thousands of times although the web seed had all its requests open.
- **Fix: a torrent removed during its download could leave data behind.** A piece that was being written at that moment created the deleted folder again. Removing waits for it now, and a
  removed torrent writes nothing any more, its saved state included: after `Pause()` on a removed torrent it was back after the next start.
- **Fix: a page did not start when the connection broke for a moment while it loaded,** as on a phone that changes its network. The service worker answered every open request with a 502, and
  Blazor asks only once. It asks again now, for about two seconds.
- **Fix: lines on the console that nobody asked for** (`[RtcPeer]`, `[Discovery]`). They come with `VerboseLogging` only.
- **Fix: when the first connection to a peer failed, nothing tried again before the tracker's next regular announce,** up to two minutes later with our hub. Now the client asks the tracker again
  after about 8, 16 and 30 s, as long as a peer was tried and not reached, or the tracker counts others and none was heard of.

## 4.2.34 (2026-12-31)

SpawnDev.RTC 2.5.30 -> 2.5.31. SpawnDev.WebTorrent.Server stays at 4.2.8.

- **Fix (Safari, every browser on an iPhone): peers now and then did not connect for up to a minute or more.** Safari loses connections that are made at the same moment, as the offers to a tracker are.
- **Fix (Safari up to 18, iPhone): a peer that left could stay on the other side's list for a while.**

## 4.2.33 (2026-12-31)

SpawnDev.RTC 2.5.27 -> 2.5.30, SpawnDev.RTC.Server with it. SpawnDev.WebTorrent.Server 4.2.8 (no code change, brings this version).

- **Fix (desktop): a peer could stay connected without ever giving or getting data,** when one of the two PCs was very busy while they connected.
- **Fix: a torrent added while its tracker was away was never offered to anyone, not even when the tracker was back.** Trackers that were away for a minute
  are also back in use sooner: at most 20 s between attempts for the first minutes.
- **Fix (server): the STUN server told every client the server's address instead of its own,** so devices behind different routers could hardly connect directly and
  their data went through the relay. If you run your own hub, update it.
- **Fix (browser): two pages in one network now and then did not connect,** and the torrent dropped the peer after 25 s. Chrome looks up a page's hidden address only once, and that can fail.
  It is looked up again now, so such a pair takes about 3.5 s.
- **Fix (server): the hub stops at once,** not after 30 s, so an update takes seconds.
- **Fix: with a TURN server that has an address which does not answer, every connection of a browser waited five seconds before it began.** Safari on an iPhone waited
  that long with our own hub. The offer now goes out as soon as it has the addresses it needs.
- **Fix (Safari, also on iPhones): a web seed whose URL redirects gave wrong pieces, and the whole file for each of them.** Safari forgets which part it was asked for
  when a server redirects it, as Hugging Face does. The part is now asked for again where the redirect leads. Every browser goes there directly after the first request.
- **Fix: a web seed on a server that cannot send a part of a file** gave wrong pieces, except the first. Small files (up to 16 MB) work now, for bigger ones there is a clear error
  instead of a download of the whole file for every piece.
- **Fix (browser): a web seed that stopped answering held up its pieces for good.** There is a time limit now, as on the desktop.

## 4.2.32 (2026-12-28)

SpawnDev.RTC 2.5.26 -> 2.5.27, SpawnDev.WebTorrent.Server 4.2.7 (no code change, brings this version).

- **Security (desktop): a process could end with a stack overflow while it received.** A TURN server that ended its TCP connection, for example at a restart, was
  enough, and so were many empty UDP packets in a row at an open port. All earlier versions are affected; browsers are not.
- **Fix (SpawnDev.WebTorrent.ServerApp): a browser's connection through the TURN server went silent after nine minutes.** If you run your own server, update it.

## 4.2.31 (2026-12-28)

- **A page that was in the background, or a phone that was locked, is connected to its trackers again within seconds** (SpawnDev.RTC 2.5.25 -> 2.5.26). The line
  could be dead without a sign, and a page that the system had frozen did not notice that it goes on.
- **SpawnDev.WebTorrent.Server 4.2.6: no code change.** 4.2.5 asked for SpawnDev.WebTorrent 4.2.15 or later, so whoever installed only the server package got that one, without
  the security fixes since then.

- **New (SpawnDev.WebTorrent.ServerApp): the tracker also answers BitTorrent clients such as qBittorrent**, over HTTP (`RTC__HttpTracker__Enabled=true`) and UDP
  (`RTC__UdpTracker__Port=6969`). Both are off by default.
- **Security (SpawnDev.WebTorrent.ServerApp): `/stats` no longer shows the keys of the rooms** (info hashes). Whoever knows a key can join that room,
  and the page is open to everyone. It still counts the peers of each room. hub.spawndev.com has this since 2026-12-28; if you run your own server, update it.

## 4.2.30 - WebRTC transfers that use the line

- **Security (desktop, SpawnDev.RTC 2.5.24 -> 2.5.25): one malformed acknowledgement from a connected peer could stop a data channel connection for good, with one processor core at full load.** Everybody in a swarm
  is such a peer. Browsers are not affected.
- **Fix (desktop): sending to WebRTC peers used only a small part of the line** when acknowledgements came close together,
  as they do over Wi-Fi. On a simulated line of 100 Mbit/s with a round trip of 50 ms that delivers every 5 ms, 6 MB take 1.5 s instead of 69 s;
  between two connections on one computer 26 -> 37 MB/s. In front of a full line a third of the packets were copies; now almost none.
- **Fix (desktop): a packet lost at the start of a connection held it up for 3 seconds and more.** Now about half a second.

## 4.2.29 - WebRTC connections on a busy computer

- `RtcPeer` with `trickle: true`: an address that arrives before the offer or answer it belongs to is kept until that is there, as simple-peer does.
  Until now `Signal` threw in a browser and the address was lost, so two peers could stay unconnected. Trickle is off by default, and a tracker
  never uses it; this matters if you carry the signals yourself.
- **Fix (desktop, SpawnDev.RTC 2.5.21 -> 2.5.24): a busy WebRTC connection lost packets,** and lost ones were sent again only after up to 15 seconds.
  A peer that left also kept a thread for the life of the process.
- SpawnDev.SpawnJS.Cryptography 2.2.1 -> 2.2.3.

## 4.2.28 - v2 and hybrid torrents that other clients accept

- **v2 and hybrid torrents (BEP 52) made here had hashes that no other client computes**, except for files of exactly 16, 32, 64, 128... KiB.
  The end of a file was hashed as if it went on with zeros; the standard hashes the last block as it is and puts 32 zero bytes in the place of
  each block that is missing. Other clients refuse such a torrent or its v2 part; hybrid torrents worked with clients that only know v1.
  Torrents made from now on are right, checked against torrents made by libtorrent.
  **The same content gets another info hash than before.** Torrents made by older versions go on working between clients of this library; to
  offer them to other v2 clients, make them again.
  **Versions before 4.2.28 cannot finish a correct v2 or hybrid torrent**, made by this version or by another client: the piece at the end of a file
  never passes their check, and the download stands still. Before you publish torrents made with 4.2.28, update the apps that load them. v1 torrents
  are not affected. (This paragraph was added after the release.)
- **The piece hashes in a v2 .torrent are checked against the root of their file.** They are not covered by the info hash, so whoever hands out the
  file could change them. A v2 torrent with wrong ones is refused; a hybrid torrent is then checked by its v1 hashes.
- **v2 and hybrid torrents of several files**: `SeedAsync` with the files in memory failed or put them in the wrong pieces, the browser's
  `ContentFiles` layout lost the last ones, and a browser never finished one from a web seed. Clients that only know v1 now also get the zeros
  between two files of a hybrid torrent, which they need to check the piece.
- **Magnet links with only a v2 hash work, with other clients too.** The metadata of a peer was not accepted unless it was this library, and the piece
  hashes, which are not in it, were never asked for. A magnet link of a hybrid torrent without the address of its .torrent file worked only when
  every file fits in one piece; now it always does.
- Requests for hashes are counted as in the standard, so that other clients get an answer they accept, also in libtorrent's blocks of 512.
- File names in a v2 torrent are sorted by their UTF-8 bytes. An emoji next to a full-width letter gave a torrent that others refuse. An empty file has no
  root. Two files with the same content were entered twice in the piece hashes; an entry may be there once.
- A web seed for a v2 torrent whose first folder is named like the torrent was asked for the wrong address.
- A torrent announced itself twice when its tracker connected, and made ten connections for it instead of five.
- **The library can be trimmed and compiled ahead of time**: a published app keeps only what it uses of it. With it
  SpawnDev.AsyncFileSystem 2.3.0 -> 2.4.0, which can be too.
- **Where the browser refuses the page a file system, as some private windows do, torrents are kept in memory.** Before, the app ended at the
  start; with the newer SpawnDev.AsyncFileSystem alone, every piece would have failed to store.
- A trimmed app without reflection in its JSON serializer did not save that a torrent was paused, nor read it.

## 4.2.27 - Safari: right files and no full disk; interrupted downloads go on

- **Safari left a copy of every stored file on the disk, and in the `ContentFiles` layout it could fill the visitor's disk.** It does so each
  time a page finishes writing to a file (https://bugs.webkit.org/show_bug.cgi?id=337393), and removing the torrent does not give the space
  back. Moving a finished download into its files did that with the whole file once per 64 pieces. Now nothing is left behind.
- **A finished `ContentFiles` torrent is moved into its files without copying them**, in a page of any browser. Until now the browser copied
  each file before every 64 pieces. Only a shared worker in Chrome, which cannot start the worker that is needed, still does it that way.
  In a Safari page whose content security policy forbids `blob:` workers a torrent stays in its piece files.
- **Safari stored torrents of several files wrongly in the `ContentFiles` layout** when the store ran in a page: a piece
  that crosses from one file into the next was written whole to both, so one file was too long and the next one began with the
  wrong bytes. Files stored that way before are recognised by their length when the torrent is restored, and only the pieces they
  spoiled are fetched again.
- **A `ContentFiles` download that was interrupted twice started from zero.** One missing or bad piece in a finished torrent did the same.
  Each piece is now read from where it is.
- Two tabs with the same torrent: when one has moved it into its files, the other one reads them there. Before, it found its piece files gone
  and downloaded the torrent again.
- When a content file could not be finished, for example on a full disk, the piece files were removed all the same. They stay now.
- In a worker, a file that another tab had open made the store give up fast file access until the page was reloaded.
- **Tracker connections close with the last torrent that uses them.** Every client that ended left its WebSocket to each tracker open, and
  reconnecting, for as long as the page or process lived. `WebSocketTracker.GetOrCreate` after a dispose no longer hangs.
- A torrent or client that was removed while its connection offers were being made left them open for another 50 seconds.
- **A page that stayed open could not connect to new peers any more after 500 connections**, closed ones and unanswered offers included.
  - SpawnDev.RTC 2.5.21 lets go of closed connections. Chrome still counts them until its garbage collector has run.
  - An announce makes only as many offers as there are peers to take them, going by the tracker's last count, and at least one. Every offer is a
    connection, and it was always five per tracker, also for a torrent that was alone or connected to everybody.
  - When no offer could be made, the torrent announces again after 10 seconds, not at the next regular announce minutes later.
- A published browser app is about 10 MB smaller before compression: SpawnDev.RTC 2.5.21 leaves the desktop WebRTC code out.
- SpawnDev.SpawnJS 3.0.14 -> 3.0.22, SpawnDev.RTC 2.5.20 -> 2.5.21.

## 4.2.26 - no more stalls from a desktop seeder; two connections per peer, not one per tracker

- **A browser downloading from a desktop seeder could stall for seconds to minutes after one lost packet**, mostly past the first
  60 MB. The desktop's SCTP receiver threw away nearly all block requests that followed the lost one (SpawnDev.SIPSorcery 10.0.22
  through SpawnDev.RTC 2.5.20). 128 MB to Chrome on one PC: 3 s to more than 55 s before, 3 to 4 s every time now.
- **At most two connections per peer, across all trackers of a torrent.** Each tracker delivered its own offers and all were
  accepted, so five trackers could mean five connections to one peer. Two are kept on purpose: over the internet a browser sent
  9.5 to 9.7 MB/s to a BrowserStack Windows machine with two and 5.1 to 5.4 MB/s with one, because a lost packet halves the rate of
  one connection while the other keeps going. Offers beyond the limit wait and are used if a connection fails.
- A browser's send queue follows the connection's speed (100 ms of it, 64 KB to 1 MB; it was always 64 KB, which ran dry between
  events): about 11 to 20 MB/s for one connection between two Chromes on one PC.
- `Discovery.IsConnectedToPeer` now means "connected another way than WebRTC"; the WebRTC limit needs no callback.
- Demo: the Peers tab has one row per peer and says how many connections it has ("WebRTC x2").

## 4.2.25 - torrents keep working after a page reload

- **A torrent added from a magnet link kept no trackers.** Its metadata comes from a peer and has no tracker list, and that is
  what was saved, so after a reload it said "seeding" and never contacted a tracker. The magnet's trackers and web seeds are now
  saved with it. Torrents already saved without any get the client's default trackers on restore (private torrents do not).
- **A v1 multi-file torrent created in the browser could not serve after a reload** (`ContentFiles` layout). Its files were stored
  as `one.mp4` and looked up as `TorrentName/one.mp4`: 100%, seeding, and every downloader stalled at 0%. Created torrents now
  have the same `TorrentFileInfo.Path` as parsed ones, and files saved under the old path are found.
- A stored content file that is missing is no longer claimed: its pieces are fetched again. A piece that is marked as stored but
  cannot be read raises `Torrent.OnWarning`.
- `TorrentFileInfo.Path` uses forward slashes on every platform (parsed v1 multi-file torrents had backslashes on Windows), and
  `Name` is set for a parsed single-file torrent.
- Hybrid and v2 multi-file torrents use the BEP 52 file tree order for everything. A hybrid torrent made from files not already in
  that order, or either kind with a folder next to a similar name (`data/x.bin`, `data-1.bin`), had piece offsets that did not match its own file tree.

## 4.2.24 - browsers stop dropping and remaking healthy connections

- Fix: **in Chromium every incoming data channel connected twice.** It arrives already `open` (handled by a deferred connect) and
  raises `onopen` afterwards. The torrent then had two wires on one channel and two 25 s handshake timers, of which only the newer
  was cancelled: the other destroyed the connection 25 s after a successful handshake, both sides reconnected, and so on for as
  long as the page was open. This was the main engine behind the climbing peer count 4.2.23 set out to fix; 4.2.23's distinct-peer
  count hid it. `RtcPeer` connects once, `Torrent.AddPeer` runs its wire-up once, and starting a handshake timer cancels the last.
  Test `Torrent_Connection_HasOneWire_AndOutlivesTheHandshakeTimeout` (red on 4.2.23 in the browser: 2 wires on 1 connection).
- MEASURED, three Chrome browsers and a desktop seeder, all finished, seven minutes: connections per browser 5 -> 16 on 4.2.23,
  unchanged throughout (8 to 9) on 4.2.24. A closed browser leaves the others' lists in under 20 s (was over 35 s).

## 4.2.23 - the peer count is right: no pile-up, no ghosts

- Fix: **the peer count climbed for as long as a torrent stayed open.** Every periodic announce carries fresh WebRTC offers; the
  tracker handed them to peers already connected, they answered, and `Torrent.OnHandshake` keeps duplicates. Three browsers
  holding one finished torrent counted 13-17 peers each and rising (TJ, live demo, 2026-12-15), up to `MaxConns`. A WebSocket
  tracker now holds an offer or answer from a peer the torrent has a live, handshaken wire to
  (`WebSocketTracker.Subscribe(..., isConnectedToPeer)`, `Discovery.IsConnectedToPeer`, `Torrent.IsConnectedToPeer`): it is used
  the moment that wire dies, and expires unused otherwise. Nothing established is closed. Held rather than dropped because a peer
  that removes a torrent and adds it again offers while our side still has its old wire: dropping that offer stalled the rejoin
  until the next announce (test `Torrent_PeerThatLeavesAndRejoins_ReconnectsPromptly`). Test `Torrent_RepeatedAnnounces_DoNotPileUpConnectionsToTheSamePeer` (live hub, browser and desktop);
  red-checked: 2 -> 14 and 4 -> 15 wires in four announce rounds without the fix.
- Fix: **a peer that removed a torrent stayed on everyone else's list as a ghost.** `Peer.Destroy` dropped its records but left the
  RTCPeerConnection open, on the belief that closing one aborts its siblings to the same remote in Chromium and that an abandoned
  one expires in about 30 s. Both are false: in plain JavaScript (Chrome 159) closing one of three connections left the other two
  passing messages, and an abandoned one was still connected after 50 s. Dropped peers now close their transport, so the remote
  sees them go at once. Test `Torrent_PeerThatLeaves_DisappearsFromTheOtherSide` (red-checked).
- Change: `Torrent.PeerCount` and `NumPeers` count distinct peers, not wires. Two peers that offer to each other at the same
  moment can still hold parallel wires; `Wires` has them all.
- Fix (hub.spawndev.com, deployed 2026-12-16): the tracker asks for an announce every 120 s but dropped any peer quiet for 60 s,
  cutting its socket, as soon as anyone else announced. A seeder shared for over a minute could not be found by the next
  downloader. The limit is now twice the interval.
- On SpawnDev.RTC / RTC.Server 2.5.19: that limit is the library default too, and a dropped tracker socket reconnects after 1-5 s
  (was 20 s to 5.5 min).
- New: `Torrent.GetTrackerConnectionState(url)` (`Connecting`, `Connected`, `Unreachable`, `Unknown`). The demo's tracker list says
  "connecting" or "unreachable" instead of "---", and says so when no tracker can be reached (a proxy that blocks WebSockets).
- PlaywrightMultiTest: a browser lane that does not start now FAILS the run. It was logged and the run reported Passed with no
  browser test in it.

## 4.2.22 - a torrent made from a URL can download from it; the hub's model proxy is retired

- Fix: **`TorrentCreator.CreateFromUrlAsync` gave a torrent a web seed that could serve nothing.** Without explicit `WebSeeds` it
  added the file's PARENT DIRECTORY with no trailing slash; a BEP 19 client (ours, JS WebTorrent) appends the torrent name only
  to an entry ending in `/`, so it fetched the directory URL as-is and got a 404. Now the exact file URL. `url-list` is outside the
  info dict, so info-hashes are unchanged. Test `TorrentCreator_CreateFromUrl_DefaultWebSeedServesTheFile` (red-checked).
- Models: `hub.spawndev.com` no longer proxies Hugging Face, Ollama or other sources (TJ, 2026-12-15). Models come from
  `models.spawndev.com` (Cloudflare R2) with a hybrid `.torrent` beside each mirrored file, built with the same options the hub
  used (identical info-hashes). The hub's old `/hf`, `/ollama`, `/src` paths answer a 307 to models.spawndev.com when the file is
  mirrored there and 410 Gone otherwise; `/magnet`, `/torrent`, `/model`, `/hf-stats` are 410. The tracker, STUN and
  tracker-issued TURN are unchanged. The `SpawnDev.WebTorrent.Server.HuggingFace` project is removed (its last package stays on
  nuget.org); `ModelsRedirect` moved into the ServerApp. New `Docs/model-delivery.md` replaces `Docs/huggingface.md`.
- Tests: the web-seed tests (zero-copy OPFS download, tail-seek, deselected reads, lazy hash, storage quota) build their torrent
  from a models.spawndev.com file instead of the hub's `/magnet`; the `xs=` exact-source test serves its `.torrent` from loopback
  (desktop). The 7 source-proxy tests are removed; `ModelsRedirect_FilesNotMirroredAreGone_Desktop` checks the 410.
- `SpawnDev.WebTorrent.Demo.Shared` no longer references `SpawnDev.WebTorrent.Server` (only a doc comment used it); it put a
  server DLL into the browser demo.

## 4.2.21 - the piece picker no longer slows a download down as it fills in

- Fix (performance): **the rarest-first picker tried pieces it could not request.** Its filter let through pieces already
  verified and pieces with every block already requested; `RequestBlock` refused them one per iteration, and every iteration is
  a full `GetRarestPiece` scan. So a request pass cost about one scan of the whole piece list per verified piece: O(pieces^2),
  run after every block, growing as the download filled in. Found timing BrowserStack downloads from a desktop seeder: on a
  4-core Windows VM the rate fell from 3.4 to 0.85 MB/s while the seeder's SCTP sender sat nearly idle (22 ms RTT, 181 KB
  congestion window, 14-50 KB in flight), and a local Chrome under a 4x CPU throttle reproduced it (8.2 -> 1.6 MB/s), with most of
  the profile in the .NET interpreter. The filter now skips verified pieces, and (outside hotswap and critical pieces) pieces
  with no block left to reserve (`Piece.HasUnreservedBlock`). Test `Picker_RarestScansPerPiece_StayFlat_AsTheDownloadFillsIn`
  (512 pieces over loopback TCP, at most 16 scans per piece; counted, not timed); red-checked against the old filter.

## 4.2.20 - desktop to browser 6-8x faster; a desktop peer no longer loses a browser's handshake

Measured with a desktop seeder here and a headless Chrome downloading 128 MB on one machine (`Tools/BrowserStackWebTorrentProbe.cs`,
local mode). Before: 1.4 MB/s, and runs that collapsed or stalled with bigger send buffers.

- Fix: **a desktop responder lost the browser's BitTorrent handshake.** Its connect is emitted a tick late when the data channel is
  already open on arrival, and Peer subscribes to data only in its connect handler, so a message in that gap went nowhere. The wire
  then read the next message as the handshake ("first byte not 19") and destroyed itself, while the browser kept its side: a dead
  connection the browser went on requesting from. `RtcPeer` now holds received messages until the connect has been emitted, then
  delivers them in order. 1 such loss per connection before, 0 after; throughput doubled on its own. New `Torrent.InvalidHandshakes`
  / `Wire.OnInvalidHandshake` count them; `Interop_DesktopSeeder_BrowserDownloadsAndVerifies` now requires the desktop seeder's
  count to be 0 (red-checked: 82).
- Performance: on **SpawnDev.RTC 2.5.18 / SpawnDev.SIPSorcery 10.0.21**, where a desktop data channel's `OnBufferedAmountLow` is
  raised natively instead of polled every 20 ms. `RtcPeer.Send` waits on it at a 64 KB threshold: 128 MB desktop to Chrome went from
  2.8 to 17.5-23.1 MB/s. (A larger threshold was measured too and is slower on the native event, 5.3-7.3 MB/s at 1 MB: it stays 64 KB.)
- Dependencies: SpawnDev.RTC / RTC.Server 2.5.16 -> 2.5.18.

## 4.2.19 - a new downloader is served at once; trackers without TURN no longer slow anything down

Found by timing the BrowserStack off-network runs and the demo: 20 s from opening a `?magnet=` link to the first byte.

- Fix: **a seeder unchoked a new interested peer only at the next rechoke**, every 10 s, so every new downloader waited up to
  10 s for its first piece (measured: first unchoke at 10.01 s, the 64 KB download done 0.1 s after it). A peer that becomes
  interested is now unchoked at once when an upload slot is free; the rechoke still rebalances on its schedule. Test
  `Seeder_UnchokesANewInterestedPeer_WithoutWaitingForTheRechokeTimer` (real TCP peers, done in 0.37 s; 10 s red-checked).
- Fix: **with `UseTrackerTurnCredentials`, a tracker without the turn_credentials extension held every new peer for 10 s**
  (tracker.openwebtorrent.com ignores the request; the demo's magnets list it beside the hub). `GetIceServerConfigsAsync` now
  stops waiting at the first credentials and skips the wait once any tracker has issued them.
- Fix: **every announce to such a tracker repeated the 10 s wait**, a "stopped" announce included, so disposing a client took
  ~10 s, and each re-announce sent a duplicate. Only an announce that asks for peers goes through the TURN step now, and a
  tracker that never answered is not asked again on that connection. Test
  `WebTorrentClient_UseTrackerTurnCredentials_SilentSecondTracker_DoesNotDelayPeers` (first peer 0.12 s, done 0.98 s, dispose
  0.0 s; red-checked: 10.2 s, and dispose 8.6 / 10.0 s).
- Fix: **`Torrent.Wires` was changed from several threads without a lock.** On desktop two wires closing at once threw out of
  `List.Remove` on a thread-pool thread and ended the process (seen in this release's tests). Every change to it is now under
  `lock (Wires)`, the library reads `GetWires()` (a snapshot, new), and `RarityMap` no longer enumerates the live list.
- Demo: `?verbose=1` turns on the library's console logging.

## 4.2.18 - removing a downloading torrent leaves nothing behind

- Fix: **`RemoveAsync` / `RemoveWithDataAsync` on a torrent that was still downloading left its data.** Remove deleted the files
  and only then disposed the torrent, so the download went on writing pieces in between; on the live demo Big Buck Bunny,
  removed with "Delete Data" mid-download, finished downloading anyway and unpacked into a fresh content root (all 276 MB stayed).
  Remove now disposes first, then deletes. Test `RemoveWithData_DuringDownload_NothingComesBack` (a real WebRTC pair in the page,
  32 MB in 16 KiB pieces, removed at 16 of 2048 pieces); red-checked against the old order.
- `Torrent.DisposeAsync` now cancels and awaits (bounded, 30 s) the ContentFiles unpack and disposes the torrent's store. It did
  neither, so the store's files were only released when collected.

## 4.2.17 - StorageRoot: apps on one web origin keep separate stores; remove deletes ContentFiles data

- **Added: `WebTorrentClientOptions.StorageRoot` / `WebTorrentClient.StorageRoot`** (default `"webtorrent"`, unchanged). Every
  persisted path (`{root}/_state`, `{root}/{key}`, `{root}-files/{key}`) now comes from it. Every page of one web origin shares
  one OPFS, so two apps with the same root restore, migrate, resume and remove each other's torrents. Found on lostbeard.github.io,
  where the WebTorrent and ILGPU.ML demos are one origin: the WebTorrent demo on ContentFiles + `ResumeRestoredTorrents` (4.2.16)
  would have migrated the ML demo's cached models out of the piece layout it reads and seeded them from its own tab. The 4.2.16
  demo deploy was pulled back to the shared-root-safe settings within the hour; no model cache was touched on the machine that
  found it. Tests `StorageRoot_IsolatesAppsOnOneOrigin`, `StorageRoot_RejectsPathsThatEscapeOrAreEmpty`.
- Fix: **removing a ContentFiles torrent leaked its files.** `RemoveAsync` / `RemoveWithDataAsync` deleted `{root}/{key}` and the
  state, never `{root}-files/{key}`, where the unpacked real files live. Test `RemoveWithData_ContentFiles_DeletesTheRealFilesToo`.
- Demo: its own root (`webtorrent-demo`), back on ContentFiles and `ResumeRestoredTorrents`.

## 4.2.16 - seed a browser File or Blob without copying it into .NET; ResumeRestoredTorrents; demo refresh

- **Added: seeding straight from a JS `Blob` / `File`.** `WebTorrentClient.SeedAsync(name, blob)` and
  `SeedAsync(torrentName, (path, blob)[])`, over `TorrentCreator.CreateFromBlobAsync` / `CreateFromBlobsAsync`. Each piece is a
  `blob.slice().arrayBuffer()` in JS, hashed there by SubtleCrypto (v1 digests, and the BEP 52 16 KiB leaf hashes for v2 and
  hybrid), then read again a piece at a time and handed to the store as a Uint8Array: only the 20/32-byte digests cross into
  .NET, and memory is a few pieces however large the file. Before this the only browser seed path was `SeedAsync(name, byte[])`,
  so seeding a picked file meant reading all of it into the managed heap. Single file: v1 (SHA-1 or SHA-256), v2 and hybrid.
  Several files: v1, like `CreateFromFilePathsAsync`. The v2 leaf hashes go through the new internal
  `IncrementalMerkleHasher.AddLeafHash`, so `Finish` is the same code for both paths. Tests: byte-identical to
  `CreateFromStreamAsync` / `CreateFromMultipleFiles` for every format at leaf and piece boundary sizes and at 48 MB with the default
  piece length; a 64 MB Blob seeded with 16 MB or less allocated in .NET and read back exactly (79 MB with the store copy forced
  back on, red-checked); the ContentFiles layout; multi-file read-back.
- **Added: `WebTorrentClientOptions.ResumeRestoredTorrents`** (default false). When true, `InitStorageAsync` resumes every
  restored torrent the user had not paused, after the layout migration. The default is unchanged: a reload restores everything
  paused, so an app caching models does not start downloading or seeding all of them. Test
  `InitStorage_ResumeRestoredTorrents_ResumesOnlyWhatTheUserHadNotPaused`.
- Fix: `Torrent.Pause()` / `Resume()` persisted their state fire-and-forget, outside `WhenPersistedAsync()`, so a reload right
  after a pause could lose it. They now go through the tracked persistence queue.
- Docs: `WebTorrentClientOptions.StorageLayout` no longer says a cache under the other layout re-downloads (`InitStorageAsync`
  migrates it); `RestoreFromStorageAsync`'s summary was stacked on `InitStorageAsync`.
- Demo (GitHub Pages): new home page; Stats page fixed (it read `swarms`, which the hub renamed to `rooms`, and failed with
  `Arg_KeyNotFound`) and now shows the hub's version and STUN/TURN status; client on `InitStorageAsync` (it called
  `RestoreFromStorageAsync` directly), the ContentFiles layout and `ResumeRestoredTorrents`; Seed File and Create Torrent seed from
  the picked `File` objects (several at once; Create Torrent offers v2 and hybrid, fetches URLs into a Blob, and saves the
  `.torrent` when not seeding); file download, media fallback and `.torrent` export use `BlobAsync` / `Blob.StartDownload` instead
  of `ReadFileAsync` byte arrays and `eval`; the version and storage shown are the real ones.

## 4.2.15 - security: on SpawnDev.RTC 2.5.16 (CVE-2026-136568); Server + Server.HuggingFace 4.2.5

- Security: SpawnDev.RTC / RTC.Server 2.5.15 -> 2.5.16. RTC 2.5.15 referenced `Microsoft.AspNetCore.Components.Web` 10.0.2, whose
  `Microsoft.Extensions.Validation` 10.0.2 is affected by CVE-2026-136568 / GHSA-rqwp-67g9-2w53 (ASP.NET Core denial of service,
  `>= 10.0.0 < 10.0.16`); every consumer's restore warned NU1903. RTC 2.5.16 is on Components.Web 10.0.16 and SpawnDev.MultiMedia 2.6.2.
- SpawnDev.SpawnJS 3.0.12 -> 3.0.14 (the version RTC 2.5.16 requires). Demo: `Microsoft.AspNetCore.Components.WebAssembly`
  (+ DevServer) 10.0.4 -> 10.0.16.
- SpawnDev.WebTorrent.Server and SpawnDev.WebTorrent.Server.HuggingFace 4.2.4 -> 4.2.5: no code change; they depended on
  SpawnDev.WebTorrent 4.2.4, so a consumer referencing only a server package still resolved the vulnerable path. They now depend
  on 4.2.15.

## 4.2.14 - BEP 21 partial seeding; seeds announce as seeds; on SpawnDev.RTC 2.5.15

- Dependencies: SpawnDev.RTC / RTC.Server 2.5.12 -> 2.5.15 (2.5.13: the tracker and signaling client side of BEP 21: paused peers
  stay in the swarm, per-announce seeder state, the `downloaders` count; 2.5.14: an announce whose offers took time sends the
  newest stats, so it cannot undo a "completed"; 2.5.15: such an announce is dropped when the torrent was removed meanwhile, so a
  removed torrent no longer reappears on the tracker).
- Fix: **a seed's first announce said "leecher".** Every seed path (`SeedAsync`, `SeedFilesAsync`) and the cache restore started
  discovery inside `InitFromMetadata`, BEFORE the pieces were stored or checked, so the first announce was `started` with
  left = the whole length, and the torrent counted as "started incomplete". Over WebSocket only a connect-time re-announce that
  happened to run after the data was in corrected it. Discovery now starts once the bitfield holds the local data. Found in this
  release's gate on SpawnDev.RTC.Server 2.5.13 (`Downloader_IsASeederOnTheTracker_AfterItCompletes`: 1 seeder of 2, where 2.5.12's
  sticky seeder flag had hidden it). Tests `Seeder_FirstAnnounce_IsStartedWithLeftZero` (real HTTP tracker, desktop) and
  `Restore_CompleteTorrent_FirstAnnounceIsASeed` (OPFS restore, browser).

- **BEP 21 partial seeding** (PR #1, by jasminsehic, merged 19e8e85). A torrent whose selected files are all verified, but
  which does not have the whole torrent, is a partial seed (`Torrent.IsPartialSeed`): it announces `event=paused` with the
  torrent-wide `left` (HTTP, WebSocket, and UDP event 4 as libtorrent does), sets `upload_only=1` in the BEP 10 extended
  handshake (`Wire.SetUploadOnlyAsync`, re-sent live when it changes), and keeps uploading. Transitions are debounced (5 s) so
  streaming reads do not flap it. Completion is tracked with counters as pieces are verified (O(1) per piece; stream-range
  selections update only their own range). `OnDone` fires again when a later selection completes, as in JS WebTorrent.
  `TrackerUpdate.Downloaders` / `TrackerAnnounceResponse.Downloaders` carry the tracker's optional BEP 21 count.
  `Torrent.CurrentAnnounceStats` is replaced by `Torrent.CurrentAnnounceOptions()` (left stays -1 before metadata).
  A connected UDP tracker gets every event (paused, completed), and `stopped` exactly once.
- Tests: shared `Bep21_*` (both lanes) and `DesktopAnnounceStatsTest` BEP 21 cases (real HTTP, UDP and WebSocket trackers, real
  TCP and WebRTC peers). Red-checked (Seven, 2026-12-08): left=-1, OnDone re-fire and single UDP stopped each fail with their fix
  reverted.
- Follow-up (Seven): removed `Torrent.MigrateStorageLayoutAsync`'s direct `AsyncFSFileStore` migration branch. It was unreachable
  since 5875487 (a ContentFiles torrent is always on `ChunkThenContentStore`, whose piece root is the piece layout's root, so an
  existing piece cache is unpacked instead); the reflection test for it went with it. The browser lane now reports
  `Bep21_RealTcpPeers_TransferDataAndToggleUploadOnly` as unsupported instead of passing it empty; duplicate desktop copies of
  two shared tests removed; tidy-ups and doc comments.

## 4.2.13 - trackers see what this client really has; on SpawnDev.RTC 2.5.12

Found reviewing PR #1 (BEP 21 partial seeding, by jasminsehic; not merged, see the PR for why). Checked against our code and against a real tracker (SpawnDev.RTC.Server, the hub's):

- 🔴 **Every re-announce reported the client as a finished seed.** The WebSocket tracker's connect-time announce and the HTTP tracker's periodic announce were built as `new AnnounceOptions { Port }`: uploaded=0, downloaded=0, **left=0**. A client still downloading was a seed in the swarm stats, and SpawnDev.RTC.Server marks a left=0 peer a seeder for good. `Discovery` now takes the torrent's current stats (`Torrent.CurrentAnnounceStats`: uploaded, downloaded, left = length - downloaded, or unknown before the metadata) and merges them into EVERY announce, periodic ones included, as bittorrent-tracker's `_defaultAnnounceOpts` merges the torrent's `_getAnnounceOpts()`. `UdpTrackerClient` uses them for its own start / periodic / stop announces (it sent 0 / 0 / unknown).
- 🔴 **"completed" was never announced.** `Discovery.CompleteAsync` existed but nothing called it, and SpawnDev.RTC's periodic WebSocket re-announce repeats the last options it was given, so a finished download kept re-announcing its "started" left forever: a seed counted as a leecher. A download that started incomplete now announces "completed" once when the WHOLE torrent is done (not a selection; a torrent that started complete never sends it), to WebSocket, HTTP and, newly, already-connected UDP trackers.
- Unknown left (a magnet before its metadata) goes out as unknown, never 0: null on WebSocket, all-ones on UDP, an empty value on HTTP (as bittorrent-tracker does).
- Dependencies: SpawnDev.RTC / RTC.Server 2.5.10 -> 2.5.12 (2.5.12: an intermittent desktop ICE failure, a responder race that sent a binding error, is fixed; 2.5.11: a client that asked for tracker TURN credentials with keepFresh re-asks at once after a reconnect).
- Tests (`DesktopAnnounceStatsTest`, real in-process SpawnDev.RTC.Server tracker, announce interval 1 s, read from the tracker's own room state): `Downloader_StaysALeecherOnTheTracker_ThroughReannounces` (red before: seeders=1 for a client at 0%) and `Downloader_IsASeederOnTheTracker_AfterItCompletes` (red without the "completed" announce: the finished downloader stays a leecher; NOT red with both fixes reverted, because the left=0 bug masks it, so each fix was red-checked on its own).

## 4.2.12 - tracker-issued TURN credentials; on SpawnDev.RTC 2.5.10 and SpawnJS 3

hub.spawndev.com has run a tracker-gated TURN server (only a peer currently announced to the tracker may allocate a relay), but nothing handed out the short-lived credentials it accepts, and a browser cannot mint them without the shared secret. SpawnGen and SpawnWear needed TURN for peers behind symmetric NATs (requested by Lore).

- New on `WebSocketTracker`: `RequestTurnCredentialsAsync(keepFresh, timeout, ct)`, `OnTurnCredentials`, `TurnCredentials`, over SpawnDev.RTC 2.5.10's `TrackerSignalingClient`. The peer sends `{"action":"turn_credentials"}` on its OWN announce socket and the tracker answers on that socket with `{urls, username, credential, ttl}` minted for that socket's peer id. Holding the socket is the proof of identity; it is deliberately not an HTTP endpoint keyed by peer id, because a peer id is public in every announce. With `keepFresh` the credentials are re-requested at 3/4 of each lifetime. Call it after announcing: the tracker refuses a peer that is not announced.
- **WebTorrent's own peers can relay through TURN now.** New `WebTorrentClientOptions.UseTrackerTurnCredentials` (off by default: relayed torrent traffic costs the TURN server's bandwidth): every WebSocket tracker is asked for credentials (kept fresh) and every new WebRTC peer gets them beside the STUN urls (`WebTorrentClient.GetIceServerConfigs()`). Before, `RtcPeer` took ICE servers as url strings only, so a TURN server's username and credential could not be passed at all. Order matters: the offers in an announce are peers created on the spot and a tracker issues credentials only to an announced peer, so `Discovery` first registers with an announce that carries no offers (numwant 0), then asks for credentials, then announces for real. Concurrent announces (the initial one and the one on socket connect) await the SAME credentials request, and a peer resolves its ICE servers when it initializes (`RtcPeer(initiator, Func<Task<RTCIceServerConfig[]>>, ...)`, `WebTorrentClient.GetIceServerConfigsAsync`), after any request still in flight. New `WebTorrentClient.OnPeerCreated`. New `WebTorrentClientOptions.IceTransportPolicy` ("relay" = relay candidates only, a test/diagnostic switch) and `RtcPeer(initiator, RTCIceServerConfig[], iceTransportPolicy)`.
- New `WebSocketTracker.Connected` (the socket connects asynchronously after `GetOrCreate`). Since RTC 2.5.7 a credentials request made before the socket is up waits for it and goes out after the queued announce, so announce-then-request works on a fresh tracker.
- `SpawnDev.WebTorrent.ServerApp`: `RTC__StunTurn__TrackerCredentialUrls` (the TURN urls handed out; unset = not issued) and `RTC__StunTurn__TrackerCredentialLifetimeSeconds` (default 3600; the hub uses 86400, safe because the tracker gate revokes, see below). Refuses to start when urls are set without TURN enabled and the shared secret. `/` reports `stunTurn.trackerIssuesCredentials`.
- SpawnDev.RTC 2.5.8 / SpawnDev.SIPSorcery 10.0.17 close three gaps found here. (1) A request for credentials on a socket that is still connecting waits for it (2.5.6 threw "not connected" while the announce was quietly queued), the client re-announces its rooms after a reconnect (before, the tracker did not know the peer until the next interval, so its TURN credentials were refused), and sends are serialized. (2) Two relays on the SAME TURN server could not reach each other: the server sent data for its own allocation to its own public address, which a router without UDP hairpin (the hub's) drops; it now delivers internally. Found by the live test below. (3) the TURN server authenticated only Allocate, so Refresh, CreatePermission and ChannelBind went through unauthenticated with an uncapped lifetime, and a peer that left the tracker kept its relay indefinitely. They are now authenticated (and a refresh is capped at 3600 s), so leaving the tracker revokes a relay within one refresh.
- 🔴 **SpawnDev.RTC 2.5.10 / SIPSorcery 10.0.18: one malformed UDP datagram stopped the hub's TURN server for every client until a restart** (found by Seven through Swarm's TURN tests): the server's receive loop handled each datagram inside its only try, so a parse error ended the loop while the process kept running (systemd's Restart=always never fired). Now caught and dropped per datagram. The hub runs 2.5.10.
- 🔴 **The hub's TURN shared secret was committed in plain text in this public repo** (`deploy/spawndev_hub/spawndev_hub.service`, since 2026-04-24). It is rotated, and the unit file now reads it from `EnvironmentFile=/home/zed/.config/spawndev_hub/secrets.env` on the VM, which is never in git; `deploy-hub.bat` refuses to deploy when that file is missing (TrackerGated without the secret would crash-loop the hub).
- Dependencies: SpawnDev.RTC / RTC.Server 2.2.4 -> 2.5.10, SpawnDev.SpawnJS 2.1.17 -> 3.0.12, SpawnDev.SpawnJS.Cryptography 2.0.2 -> 2.2.1, SpawnDev.AsyncFileSystem 2.2.0 -> 2.3.0. Consumers were already on SpawnJS 3.0.12 against WebTorrent builds compiled for 2.1.17; `check-abi-drift` over such an output (ILGPU.ML.Demo: WebTorrent 4.2.8 + SpawnJS 3.0.12) resolves all 205 references, so they were not broken, and this build is now compiled against what they load.
- Tests: `DesktopTurnCredentialsTest` (real in-process tracker with `EphemeralTurnCredentials.Issuer` and a `TrackerGatedResolver`, a peer id containing 0x3A and 0xE9): refused by the tracker before announcing; after announcing the urls, ttl, hex-peer-id username and HMAC credential are right, the gated resolver accepts them and refuses another peer's signed username, and the event and `TurnCredentials` come through the wrapper; a tracker that does not issue refuses. Red-checked: without the event forwarding the test fails. `WebTorrentClient_UseTrackerTurnCredentials_RelayOnlyDownloadCompletes`: two relay-only clients (no STUN, web seeds, DHT or LSD) download a 128 KiB torrent through a tracker-gated TURN server and the SHA-256 matches (12 s). Red-checked: with the credentials fetched after the first offers it gets 0 peers in 60 s (the test pins the tracker's announce interval at 600 s; with the default interval a re-announce rescued it after ~40 s, which is why). The same test requires EVERY peer either client created to carry a relay candidate (24 of 24): with a second announce returning before the credentials arrived (the first version), 11 of 24 went out without TURN, and the download only survived on the others. `Hub_Live_TrackerIssuedCredentials_RelayOnlyDataChannelConnects` (category LiveHub): two peers get credentials from hub.spawndev.com and connect a data channel with ICE limited to relay candidates, so the only path is the hub's TURN server; on RTC 2.5.6 both allocated but relay-to-relay failed (32 checks sent, none received), which found the hairpin bug.

## Unreleased - the hub no longer serves models: its model endpoints redirect to models.spawndev.com, and every hit is counted

hub.spawndev.com runs on a VM on a LAN and cannot carry multi-GB files under load (TJ, 2026-10-20). Models now live on `https://models.spawndev.com` (Cloudflare R2: free egress, same path layout as Hugging Face; setup, layout and upload tools in `Projects\models.spawndev.com`). The hub keeps its old endpoints for clients already in the wild:

- New `ModelsRedirect` middleware (`SpawnDev.WebTorrent.Server.HuggingFace`, wired in `ServerApp` after `UseCors`): every hit on a deprecated endpoint (`/hf`, `/ollama`, `/src`, `/model`, `/torrent`, `/magnet`) is counted and logged once per client and path as `[Deprecated] ...`, and `GET /deprecated-stats` shows who still uses them and how each request ended (`redirected`, `legacy-not-mirrored`, `legacy-check-failed`, `legacy-disabled`, `legacy-no-mapping`, `legacy-no-equivalent`).
- `/hf/{org}/{repo}/{file}`, `/ollama/{model}/{tag}/{layer}` and `/src?url=...[&member=...]` answer **307** to the matching models.spawndev.com object when a HEAD there proves it exists (cached 1 h when present, 2 min when missing); the 307 carries CORS, `Deprecation: true`, a `Link: rel=successor-version` and `Cache-Control: max-age=3600` so a browser pays for the redirect once, not once per Range request. A file that is NOT mirrored falls through to the old proxy untouched, so nothing that worked stops working.
- `/src` archive members map to plain files (an archive cannot be range-read): `.../tts-models/<archive>.tar.bz2` + `member=<top>/<path>` becomes `github.com/.../tts-models/<archive>/<path>`. Only the `main` revision is mirrored.
- `ModelsRedirect:Enabled` / `ModelsRedirect:BaseUrl` in appsettings; disabling stops the 307s and keeps the counting.
- Tests: `WebTorrentTestBase.ModelsRedirectTests` (real hub, real models host; desktop reads the 307 itself, the browser lane proves a cross-origin Range request through the redirect still gets a 206 with a readable Content-Range). Red-checked: with `ModelsRedirect__Enabled=false` the same mirrored request is served by the old proxy.
- 🔴 **A file that does not exist upstream answered 502, not 404.** `PartialFileCache` (the shared core of the `/hf`, `/ollama` and `/src` proxies) treated every failed size probe as "origin unreachable", including the origin answering 404, so callers were told to retry a file that will never appear. It now remembers what the origin said: 404/401/403 (Hugging Face uses 401/403 for a repo or file that is not public) become 404, only a probe that never got an answer is 502. Found while deploying the redirect; red-checked by `ModelsRedirect_FilesNotMirroredFallThroughToTheOldProxy_Desktop` demanding 404 against the old build.
- The 4.2.4 hub log's `Could not load file or assembly 'SpawnDev.RTC, Version=1.1.7.0'` was from before RTC 2.2.4 was deployed; the current log shows announces answered normally.

## 4.2.11 - a DHT node no longer goes deaf after sending to a dead node; hand on another publisher's BEP 44 item

🔴 **On Windows a DHT node stopped receiving after it sent a datagram to a node that was gone.** The OS answers such a send with an ICMP "port unreachable", which the next receive on the same socket reports as a connection reset, and `DhtDiscovery.ReceiveLoopAsync` had one `catch { }` around the WHOLE loop: the first reset ended it for good, and the node silently answered nothing and heard nothing afterwards (its sends still worked, so it looked alive). The real DHT is full of dead nodes, so a long-running node (a seeder, a tray sharer) would go deaf within a short time. The socket now switches the Windows reset report off (`SIO_UDP_CONNRESET`), and the loop survives these socket errors per datagram instead of ending.

- New `DhtMutableItems.RepublishAsync(publicKey, salt, refresh)`: hands on a mutable item this node has SEEN without being its creator. A BEP 44 item carries the creator's signature and any node may write a signed item to the nodes near its target, so a node that has fetched a pointer can keep it alive after its creator goes offline (a DHT forgets an item a couple of hours after its last write). It looks the item up again first (`refresh`; `shouldHandOn` sees the value found and can decline it), stores it locally (answers get queries for it) and writes the creator's own signature to the nearest nodes; it returns false for an item it never saw. The signature of each accepted get response is now kept beside the value (`PublishAsync` keeps its own too). The write loop of `PublishAsync` is now `PutToNearestAsync`, shared by both.
- Tests: `Bep46_Loopback_RepublishAsync_KeepsSomeoneElsesItemAliveAfterItsCreatorIsGone` (four real DHT nodes over loopback: A publishes, B sees it, A and B both leave, a node that only knows C still finds it). Red-checked both ways: with the write removed the late node finds nothing; without the receive-loop fix the republish after the creator left reaches no node at all.
- Found by SpawnDarkly while building a background world sharer.

## 4.2.10 - large torrents on desktop: disk storage and streaming seeding

🔴 **On desktop every torrent was held entirely in memory.** Without a browser `AsyncFileSystem` the piece store was a `MemoryChunkStore`, for seeds and downloads alike, and the options doc's claim that `AsyncFileSystem` means "native FS on desktop" was wrong: the AsyncFS piece stores throw "PutAsync requires a browser file system (OPFS)" on a native file system. A multi-gigabyte torrent could not be seeded or downloaded on a desktop machine.
- New `WebTorrentClientOptions.StorageFolder` (and `WebTorrentClient.StorageFolder`): each torrent keeps its pieces as files under `{folder}/{infoHash}/piece_N.bin` (`FileChunkStore`, which existed but was never used). They are a session cache, not read back as downloaded pieces after a restart; `RemoveWithDataAsync` deletes the torrent's folder.
- `FileChunkStore` hardened: a piece is written to a temporary file and moved into place (a reader or a crash never sees a half-written piece); readers open with `FileShare.Delete` so a piece can be replaced while it is being read (on Windows the move failed with "Access denied" against a plain `ReadAllBytes` reader, which the new test found); a range read reads just the range instead of loading the whole piece; no extra copy on write.
- **Streaming seeding:** `TorrentCreator.CreateFromFilePathsAsync` makes a multi-file v1 torrent by streaming files from disk (byte-for-byte what `CreateFromMultipleFiles` makes for the same files) and `WebTorrentClient.SeedFilesAsync(name, (path, fullPath)[])` seeds them, storing piece by piece through ONE piece-sized buffer. The in-memory `SeedAsync(name, (path, byte[])[])` needs every byte in memory and then concatenates them (twice the content). A file that changes length while being read fails loudly.
- Tests: `CreateFromFilePaths_MakesExactlyTheTorrentTheInMemoryCreatorMakes` (piece-boundary sizes, an empty file), `CreateFromFilePaths_DoesNotHoldTheContentInMemory_AndNamesAMissingFile` (300 MB sparse file: allocations under 60 MB; red-checked by allocating per piece: "allocated 300 MB"), `SeedFilesAsync_SeedsFromDisk_AndAPeerDownloadsEveryFileIntact`, `StorageFolder_KeepsPiecesOnDisk_ForSeederAndDownloader_AndRemoveWithDataDeletesThem` (red-checked by disabling the store selection), `FileChunkStore_ReadsRanges...` (a reader polling while a 48 MB piece is replaced never sees a partial one; red-checked: direct writes fail it).
- Found by SpawnDarkly while making worlds streamable (a world is a torrent of files; a visitor reads the manifest and one room by random access and fetches only the model files it needs).

## 4.2.9 - BEP 44/46 works on the real DHT (salted items, bare info hashes, iterative lookup)

🔴 **A salted BEP 44/46 item could be published but never found.** One key publishing several torrents (one per salt, the normal BEP 46 pattern) was broken on the GET side:

- A BEP 44 get response carries `v`, `k`, `seq` and `sig` but NOT the salt (the salt is signed, and the requester is the one who knows it). `DhtMutableItems.HandleGetResponse` verified every response as if there were no salt, so the signature of any salted item failed and the value was dropped. It now tries the salts this instance was asked about (`GetAsync` / `SubscribeAsync` / `PublishAsync` register them) and accepts the one under which the signature verifies.
- The value cache was keyed by public key alone, so a second item under the same key replaced the first and `GetAsync(key, saltB)` returned salt A's value. It is keyed by the item's target (SHA-1 of key + salt) now.
- New event `DhtMutableItems.OnItemUpdated(publicKey, salt, value, seq)` says WHICH item changed; `OnValueUpdated` still fires, unchanged, but cannot tell salted items apart. `AddBtpkAsync` now listens to `OnItemUpdated` and only reacts to its own (key, salt), so a publisher's other torrents no longer trigger it. `IsNewerSequence` takes an optional salt.
- Tests: `Bep46_Loopback_SaltedItems_UnderOneKey_AreFoundSeparatelyAndVerified` and `Bep46_Loopback_SaltedItem_Republish_IsSeenByANewSubscriber_WithTheNewValue` (two real DHT nodes over loopback UDP). Red-checked: without the salt candidates both fail ("not found"); with verification fixed but the cache keyed by public key, the first fails ("salt B returned A's value").

🔴 **`Add(infoHash)` never parsed a bare info hash.** The docs say `Add` accepts "magnet URI or info hash hex string", but `ParseMagnet` returned as soon as it saw no `?`, so the torrent had no info hash: its handshakes carried a 0-byte hash (the `ArgumentException` was swallowed, so nothing was ever sent on the wire) and `AddBtpkAsync`, which calls `Add(infoHashHex)`, produced a torrent that could never connect to anyone. `Add` now turns a bare 40-hex (or 32-base32) hash into `magnet:?xt=urn:btih:HASH`.
- A malformed magnet used to fault inside the fire-and-forget `InitFromMagnetAsync` (nobody observed it) and `Add` returned a dead torrent. `Add` now throws "Malformed magnet: no info hash" (a BEP 46 key-only magnet is still fine: the DHT supplies the hash later). Two existing tests added pure-v2 magnets with a 66-character multihash (68 needed); they relied on the silent failure and are corrected.
- Tests: `Add_BareInfoHash_IsParsed_AndAMalformedOneThrowsInsteadOfReturningADeadTorrent`, `Magnet_ByInfoHashOnly_WithManualTcpPeer_FetchesMetadataAndDownloads` (two real clients over loopback TCP: metadata through ut_metadata, then the download). Both halves red-checked. Full desktop run: 533 tests, none failing.

- New `DhtMutableItems.EnsureSequenceAtLeast(long)`: a publisher with no persistent storage restarts at sequence 1 and a DHT node ignores a put that is not higher than the one it holds, so a restarted publisher's updates silently vanished. Raising the floor to the Unix time in milliseconds makes the sequence rise across restarts; it never lowers. Test: `Bep46_EnsureSequenceAtLeast_RaisesNeverLowers_AndPublishGoesAboveIt` (red-checked).

🔴 **BEP 44/46 on the REAL DHT: lookups did not converge, so a published item could not be found.** It worked between two loopback nodes and nowhere else. Tried against the public network (a node publishing a salted item, a second node with a fresh routing table looking it up) it found nothing; after the fixes below it found and matched the item in most runs (publish about 6-8 s, get about 5-8 s). Four causes:
- `GetAsync` asked 3 nodes for 3 rounds and stopped. `DhtDiscovery.LookupAsync(target)` now walks toward the target Kademlia-style with its own candidate pool (the routing table is organised around THIS node's id and its 8-node buckets drop the nodes near an arbitrary target, so it cannot serve as the shortlist): it asks the nearest unasked candidates 8 at a time and stops when the nearest live candidates have all answered (or after 15 s). A candidate only counts as answered if it answered THIS get with a token or value, and an error reply or a 2 s silence marks it dead (about half of the nodes named in answers on the real DHT never answer; the bootstrap routers answer `get` with error 203; some nodes answer 204/202). It returns the nearest nodes that answered; `GetAsync` is now a thin wrapper.
- `PublishAsync` wrote to the routing table's 8 nearest nodes, mostly secondhand names with no token, so it often sent 0 puts. It now writes once to each of the nodes the lookup found, as their tokens arrive.
- Bootstrap asked only the first address of each router once and left 2-3 nodes in the table. It now asks every IPv4 address and then walks outward with `find_node` until there are 40 nodes (or 8 s).
- New counters on `DhtDiscovery` (`ResponsesReceived`, `ErrorsReceived`, `TokensReceived`, `LastError`, `HasResponded`) and `DhtMutableItems.PutsSent`, because "found nothing" could not be told apart from "unreachable", "no BEP 44 support" and "no tokens"; `WebTorrentClient.VerboseLogging` also traces each lookup round.
- Tests: `Bep46_Loopback_Chain_LookupWalksThroughNodesItWasNeverIntroducedTo` (12 loopback nodes in a line, publisher at one end and subscriber at the other; red-checked with a one-round lookup: "publisher sent 1 puts, not found"). The older loopback and `EnsureDhtAsync` tests now pass `BootstrapNodes = Array.Empty<string>()` (their comments said no bootstrap; they were quietly using the public network, which the new bootstrap explores for up to 8 s).

Found by SpawnDarkly, which shares each world as a salted BEP 46 torrent under its creator's key.

## 4.2.8 - rebuilt against SpawnDev.SpawnJS 2.1.17

🔴 **No source change. A recompile IS the fix, and 4.2.7 is broken without it.**

4.2.7 was compiled against SpawnJS 2.1.7, where `FileSystemWritableFileStream.Seek` and `.Truncate` took a
`ulong`. SpawnJS 2.1.17 takes a `long`. That change is **source-compatible and binary-breaking**: C#
recompiles against either signature, so every build, restore and publish of every consumer stayed green,
while the shipped IL kept calling the `ulong` overloads. NuGet resolves the highest version, so 2.1.17
loads next to that IL and the call throws `MissingMethodException` - in the browser, at runtime, only on
the code path that reaches it.

### Scope: the real piece-write path, not only the probes

Both call sites are in `AsyncFSFileStore`:

- `WriteViewViaWritableAsync` -> `writable.Seek(fileOffset)`
- `GetWritableAsync` -> `w.Truncate(file.Length)`

That is the `createWritable` store path a normal visitor takes, so any download using it threw. An earlier
note recorded the blast radius as the OPFS layout/contention benchmark probes only; that was wrong,
because those probes were simply the first callers a test happened to run.

`Truncate` was **not** one of the two observed failures - it was found by checking the artifact rather than
by waiting for a second bug report.

### How it was found, and the gate that now catches it

Resolving every SpawnJS member reference in the shipped `SpawnDev.WebTorrent.dll` against the
`SpawnDev.SpawnJS.dll` that actually loads. The check is `tools/check-abi-drift.cs` in SpawnDev.AI, run
before its suite; it is red-checked against this exact break, and it reports the whole graph, so a
package that drifts is named at build time instead of surfacing as somebody else's regression.

Consumers on 4.2.7 should move to 4.2.8. Nothing else in this package changed.

## 4.2.7 - the shared-worker path, which no gate could see

🔴 **Every defect below is in 4.2.6 and only bites in a SHARED worker** - the default for a normal
visitor. `createSyncAccessHandle` is DEDICATED-worker only, so this store's `createWritable`/Blob fallback
runs exactly where a shared worker runs, and a shared worker's console does not reach the page. Every gate
in the stack passes `?worker=dedicated` simply to be able to read anything, so the gates were selecting
the configuration in which none of this can happen. Upgrade from 4.2.6.

### Fixed - `createWritable` was opened once per PIECE, and it copies the whole file

MEASURED inside a live shared worker, by wrapping the browser's own `FileSystemFileHandle.prototype`:

```
opens:  5   openMs: 25850   -> 5.2 SECONDS each
writes: 4   bytes: 16 MiB   writeMs: 65.8   -> 16 ms per 4 MiB piece
closes: 4   closeMs: 476.6
```

`createWritable({keepExistingData:true})` copies the ENTIRE existing file into a swap file before you may
touch it - 2.5 GB at ~480 MB/s. Opened per piece, a 1.8 GB model pays roughly 450 x 5.2 s: about forty
minutes of file copying to write sixteen milliseconds of data each time, **quadratic in file size**. The
writing itself was never the cost. One writable is now held open per content file and committed every 64
writes.

⚠️ Data in a writable is not readable until `close()`, and this store is read WHILE it is written - hence
batching rather than holding it open indefinitely. 🔴 A piece's bit is set only once its bytes are
READABLE, so `MarkStored` is deferred to the commit; a bit set at write time would advertise a piece
still sitting in a swap file, and a bitfield that over-reports is the one failure mode that matters. The
tail commits as soon as the last piece is pending, or a finished torrent would report itself incomplete.

### Fixed - a content file was sized by how much had ARRIVED

`GetSyncHandleAsync` creates each file at its full length "so `GetSize()` means what it says"; the
writable path did not. Under `ContentFiles` a consumer reads the content file DIRECTLY, so a
half-downloaded model was not detectably incomplete - just a shorter file. MEASURED: whisper-tiny's
`encoder_model.onnx` at 29,360,128 bytes, exactly 7 x 4 MiB, against a true 32,909,539. The ONNX parser
ran off the end and threw `Unknown wire type: 6` (protobuf wire types stop at 5), surfacing to the user as
`POST /api/transcribe -> 500`. Now truncated to the file's length on first write.

### Fixed - a cached `File` snapshot went stale on every read

`getFile()` returns a snapshot the browser invalidates the moment the file changes. Caching one per
content file therefore did not save a read - it made every read throw, be caught, re-acquire and redo the
work, reported by the browser as "permission problems ... after a reference to a file was acquired". A
snapshot is now cached only once `PiecesStored >= _pieceCount`; while the file is still arriving the
handle is taken fresh per read. The stale notice is logged once per file, not once per read.

### Added - `AsyncFSFileStore.ForceWritableFallback`

Forces the fallback where sync handles exist, so it can be exercised in a DEDICATED worker whose console
is visible and where a gate can assert on it. Diagnostic; never set it in production.

## 4.2.6 - store a torrent's files AS files, and say when the fast read path is off

### Added - `TorrentStorageLayout.ContentFiles` / `AsyncFSFileStore`

A persistent store that writes a torrent's own files and folders literally
(`webtorrent-files/{key}/files/{path}`), writing each piece into its content file at the right offset -
what a desktop torrent client does - instead of one file per piece.

**Why, measured rather than assumed.** `OpfsLayoutProbe` (new, `Storage/OpfsLayoutProbe.cs`) lays the same
bytes out both ways and times reading them back through the API production uses. Dedicated worker, warm:

```
  128 x   65536 B, 8 held: pieces   346 ms (0.51 ms/open) | one file  15 ms | 22.50x
  341 x   65536 B, 8 held: pieces   884 ms (0.49 ms/open) | one file  40 ms | 21.99x
  681 x   65536 B, 8 held: pieces  1733 ms (0.46 ms/open) | one file  66 ms | 26.18x
 1362 x   65536 B, 8 held: pieces  3336 ms (0.44 ms/open) | one file 100 ms | 33.27x
  681 x   65536 B, 0 held: pieces  1684 ms (0.42 ms/open) | one file  56 ms | 30.28x
   64 x 4194304 B, 8 held: pieces   191 ms (0.42 ms/open) | one file  30 ms |  6.40x
```

The per-piece tax is `createSyncAccessHandle` (1.66 ms) + `getFileHandle` (0.46 ms) + `close` (0.28 ms).
One file pays each ONCE, which is why its column is flat and the ratio GROWS with piece count. The reads
themselves were never the problem: 256 MB in 27 ms (9.5 GB/s) at the real 4 MB piece size.

⚠️ Three plausible causes were KILLED by the sweep, and are recorded so nobody re-proposes them:
**directory size** (0.514 ms/open at 128 entries -> 0.442 ms at 1362 - 10.6x the entries, cost slightly
DOWN), **held exclusive locks** (311 ms vs 285 ms of `getFileHandle`, 1.09x), and **entry size**
(0.42 ms/open at 4 MB vs 0.43 ms at 64 KB).

⚠️ **Still unexplained:** the probe's 0.46 ms/open does not reproduce the 172 ms/open measured on a real
COLD qwen3:4b load with pieces still downloading. The probe is warm and has no concurrent writer. Write
contention is an untested candidate - do not state it as the cause. The design does not rest on it: 681
opens becoming 1 wins whatever the per-open cost turns out to be.

**End-to-end A/B**, same model, same machine, cached both ways, only `StorageLayout` differing
(qwen2.5:0.5b-instruct-q8_0, 638.5 MB of weights, dedicated worker):

| | `PieceFiles` | `ContentFiles` |
|---|---|---|
| stream READ (OPFS) | 3745 ms (170.5 MB/s) | **647 ms (986.5 MB/s)** |
| sync-handle OPENS | 171, costing 2835 ms | one per content file |
| model-load to ready | 20.6 s | **8.8 s** |

2835 of the 3745 ms were the 171 opens. Host-materialised stayed 0.3 MB of 638.7 MB in both - no bulk
data through the .NET heap either way.

⚠️ Per-open cost was 16.6 ms here and 172 ms on a cold qwen3:4b load with pieces still downloading. It
varies with conditions; the reliable quantity is the open COUNT going from one-per-piece to one-per-file.

Opt in with `WebTorrentClientOptions.StorageLayout = TorrentStorageLayout.ContentFiles`. Default is
unchanged (`PieceFiles`).

🔴 The layouts use SEPARATE ROOTS (`webtorrent/{key}` vs `webtorrent-files/{key}`) so neither can ever
open the other's directory - a `piece_0` read as content bytes is silent corruption. A torrent cached
under one layout re-downloads once under the other.

🔴 `ContentFiles` PERSISTS THE BITFIELD (`{base}/bitfield.bin`), because the piece layout got that for
free and this one cannot. `RestoreFromStorageAsync` rebuilds a restored torrent's bitfield by asking
whether each piece FILE exists; here a piece has no file of its own. Bytes are flushed to their content
file BEFORE the bit is set: a bitfield that under-reports costs a re-download, one that over-reports makes
the torrent advertise pieces it cannot serve.

### Changed - `OpfsLayoutProbe` runs without sync access handles, and measures the Blob path too

It used to THROW when `createSyncAccessHandle()` was unavailable - so the one context whose cost most
needed measuring, the shared worker a normal visitor actually gets, was the one context it refused to run
in. It now detects the API once up front, writes via `createWritable` when sync is absent, and times the
Blob fallback for BOTH layouts alongside the sync passes.

MEASURED 2026-09-09, 64 KiB entries, warm:

```
         sync (dedicated worker)     Blob (shared worker)
  128    pieces  325 / file  10      pieces  171 / file   90
  681    pieces 1471 / file  50      pieces 1025 / file  540
 1362    pieces 2953 / file  96      pieces 2046 / file 1076
```

⭐ Two findings. The content layout is worth 29-32x WITH sync handles but only **1.9x** without them:
under Blob, `getFile` drops from 483 ms (one per piece) to 0.6 ms (one, reused), but `slice` +
`arrayBuffer` per read becomes the floor and does not care about layout. And **losing the sync API costs
10.8x on the read path even after the layout is fixed** (540 ms vs 50 ms for 681 reads of the same single
file) - so for a host that can choose, worker kind now matters more than layout.

### Added - `Torrent.MigrateStorageLayoutAsync` / `WebTorrentClient.MigrateStorageLayoutAsync`

Copies an existing piece-per-file cache into the content-file layout OPFS-to-OPFS, so switching layouts
does not mean re-downloading. Every piece moves as a JS `Uint8Array` - no managed copies. VERIFIED
2026-09-09 against a real model cache: **13 torrents, 3030 pieces, ~12 GB, zero network fetches** -
including gemma4 at 1760 pieces and Qwen3-4B at 596 - and all 13 old directories reclaimed
(13 removed, 0 kept, 0 failures).

🔴 The old directory is removed ONLY after every piece it held is verified readable from the new store.
Migration copies rather than moves (a partial copy has to be able to fall back), so without that step a
7 GB model occupies 14 GB of quota; and without the verification, an interrupted migration would become
permanent data loss.

### Fixed - an `AddAsync` that overtakes restore re-downloads a cached model

`RestoreFromStorageAsync` is async and every caller fires it and forgets. `Add` dedups against torrents
already in the list, so an add that wins the race creates a SECOND torrent with an empty bitfield and
fetches what is already in OPFS. New `InitStorageAsync()` runs restore + layout migration and gates every
later `AddAsync` on itself; without it, MEASURED 2026-09-09, migration finished AFTER a model load had
already completed. Callers should use it instead of calling `RestoreFromStorageAsync` directly.

### Added - `IJSChunkStore`, replacing eight concrete `is AsyncFSChunkStore` checks

The download and read paths tested for the concrete store type in eight places, and the ELSE branch of the
download one is `_store.PutAsync(p, pieceUa.ReadBytes())` - a full JS->.NET copy of every 4 MB piece. A
second OPFS-backed store behind a concrete check would therefore have silently routed a multi-GB model
through the managed heap. The capability now lives in a contract; check `SupportsUint8Array`, not a type.

### Fixed - a silent fallback that cost ~100x on every read, with nothing saying why

`AsyncFSChunkStore.GetSyncHandleAsync` caught every failure and set `_syncUnavailable = true` in silence.
The fallback is `getFile()+slice()+arrayBuffer()` - 23 MB/s cold against ~2.2 GB/s for a sync handle.

⚠️ **The usual cause is not an error at all.** MEASURED 2026-09-09, same code, one variable:
`createSyncAccessHandle()` exists ONLY in a **dedicated** worker - in a shared worker it is `undefined`.
So a host running its loader in a shared worker (SpawnDev.AI's demo default) took the slow path every
time, by design, invisibly. It now logs the reason once.

## 4.2.5 (unreleased) - remove a zero-copy counter that could only ever report 0

### Fixed - `Torrent.ZcPieces` was a dead public counter (REMOVED, source-breaking)

`ZcPieces` was declared, zeroed by `ResetZcProfile`, and **never incremented anywhere**. A full-tree grep
across every SpawnDev repo found exactly three references: the declaration, the reset, and one CONSUMER
reading it. The span-coalescing rewrite (`ced9d17`) replaced the per-piece loop the counter belonged to and
left it behind, so it reported a constant 0 while downloads worked correctly.

⚠️ It was not harmless, because a consumer was reporting it as a measurement.
`SpawnDev.ILGPU.ML`'s `WebTorrent_Measure_DistilGpt2_Download` printed `zeroCopyPieces={ZcPieces}` and
DERIVED `~{fetchedMB}MB fetched` from it, so a real 313 MB download that zero-copied 312 MB was reported as
`zeroCopyPieces=0 (~0MB fetched)` - two figures that could never be anything but zero, in a report used to
judge download performance. MEASURED 2026-09-08 on all six backends.

**Use `Torrent.ZeroCopyPiecesVerified`** (public instance property, incremented in `ProcessSpanPieceAsync`
at the point a piece is verified AND stored). This library's own `HuggingFaceProxyTests` already gate on it.
`ZcSpanCount` / `ZcSpanPiecesTotal` remain `internal` span-level counters.

Removed rather than repaired: a second counter for a quantity `ZeroCopyPiecesVerified` already reports
correctly would be two mechanisms for one job, and nobody would know which is authoritative.

## 4.2.4 (2026-09-08) - a cleared OPFS cache is a re-download, not a fatal error

### Fixed - a restored torrent whose pieces are gone now re-fetches them

**OPFS is not ours alone.** The browser evicts origin storage under pressure, the user can clear site
data, and any other holder of the same origin can remove the directory. When that happens every restored
torrent is instantly lying about what it holds - and the only symptom was an `InvalidOperationException`
from the first read: unrecoverable, for a condition whose correct answer is simply "download it again".

`Torrent.TryRecoverUnservablePiece` now handles it. When a read finds the bitfield claiming a piece the
store cannot serve it clears the bit, re-arms the piece, resumes the torrent if it was restored paused,
marks the piece critical and re-fetches it - **at most once per piece per read**, so a store that genuinely
cannot hold the piece still fails loudly instead of looping. Both read paths use it: `ReadFileAsync`
(`byte[]`) and the zero-copy `ReadFileUint8ArrayAsync`.

Recovery also **re-persists the `.torrent`**: the pieces are not the whole cache entry, and without that
file a reload cannot restore the torrent at all.

### Fixed - `state.json` without a `.torrent` is a cache entry restore cannot use

`PersistStateAsync` runs on pause, on resume and on selection changes, not only after
`PersistMetadataAsync` - so it could (re)create `{key}.state.json` while `{key}.torrent` was missing.
MEASURED: after the pieces were cleared behind a live torrent, the next `Add()` deduped onto it and called
`Resume()`, which wrote `state.json`; the `.torrent` was never rewritten because `FinalizeLazyHash` runs
once. The cache then looked half-present forever and every reload re-downloaded the model. It now writes
the `.torrent` too whenever we hold the bytes and the file is missing or short.

### Fixed - a conditional write under an unconditional bit

Both piece-completion paths set `Bitfield[i] = true` whether or not anything reached the store. The
zero-copy span path wrote only `if (_store is AsyncFSChunkStore)`; the wire path only `if (_store != null)`.
Every store now gets the bytes, and a completion that cannot be stored keeps the bit clear so the piece is
re-fetched rather than trusted. This was the third instance of that exact shape (after the seed-from-data
path fixed in 4.2.3).

### Diagnostics that ended a two-day investigation

- `AsyncFSChunkStore.PiecesWritten` - pieces this store has successfully written since construction. **Zero
  on a store whose torrent claims completed pieces means the bits were set without ever storing them**, which
  "no file at &lt;path&gt;" alone can never tell you. A store that downloaded and later lost its files
  reports a non-zero count.
- `DescribePieceAsync` asks `DirectoryExists` **before** `GetFiles`, which throws on a missing directory.
  The message that used to surface was a bare `Arg_NullReferenceException` - which reads as a bug in the
  diagnostic rather than as the fact it was actually reporting.

Together they named the cause in one run: *"the store directory DOES NOT EXIST ... this store has written 0
piece(s) since it was created"*.

### Tests

`LazyHash_StoreClearedBehindOurBack_ReadRefetchesInsteadOfThrowing` - downloads a torrent to completion,
deletes its piece directory behind its back, and reads. **Red-checked**: with the recovery disabled it fails
with the exact production message; with it enabled it passes and returns byte-identical bytes.

### Verification

Full PMT sweep: **1016 passed, 0 failed, 33 skipped**. SpawnDev.ILGPU.ML's
`WebTorrent_OpfsReloadPersistence`, which failed roughly one run in three for two days, is **6/6 green**.

## 4.2.3 (2026-09-08) - OPFS chunk store correctness, and a desktop DTLS fix that unblocked the live swarm

Requires **SpawnDev.RTC 2.2.3** (which carries **SpawnDev.SIPSorcery 10.0.8**).

### Fixed - the OPFS chunk store could mark a piece verified that it could not serve

`WebTorrent_OpfsReloadPersistence` failed three different ways on three runs of the **unchanged**
library, which read as cause and effect and was not. A two-run control on stock 4.2.2 is the only
reason we know that. Underneath two of the three modes was one fact nothing accounted for:

**`_browserFs.Write` TRUNCATES before it writes**, and nothing verified the result or tolerated a
concurrent writer - and the ML test that found this runs two live clients over one OPFS store.

- `AsyncFSChunkStore.PutUint8ArrayAsync` **and** `PutAsync` now verify the size that landed and remove a
  short file, raising `IOException` so the download loop's existing transient backoff retries.
  (The first attempt put this only on `PutAsync`, which is not the browser download path.)
- `GetAsync(index, offset, length)` recovers from a stale snapshot: an OPFS `File` is a **snapshot**, and
  reading its Blob later can throw `NotFoundError`. It drops the cached handle, re-opens and retries once.
  ⚠️ Do not cache a `File` per piece during restore - that is the same bug with more steps.
- `PieceExistsAsync` checks **size**, via a transient handle. It used to check mere existence while the
  read path needs bytes, so a zero-length piece made a restored bitfield lie.
- Persistence is queued and awaitable (`Torrent.WhenPersistedAsync`), verified, flushed on dispose, and
  **logs** instead of `catch { }`. A read-back straight after a write can legitimately observe less than
  was written, so it retries rather than condemning the file.
- `RestoreFromStorageAsync` reports and removes a torn `.torrent` instead of silently continuing.
- Both `"marked as verified but data not in store"` throws now call `DescribePieceAsync` and say what the
  store actually holds: no file / empty file / N bytes.

### Fixed - a bitfield bit is a promise the store can serve that piece

`WebTorrentClient`'s seed-from-data path wrote each piece **conditionally** and set `Bitfield[i]`
**unconditionally**, so a torrent could advertise a piece it had never stored. `Torrent.SetMetadata`
silently fell back to a `MemoryChunkStore` when `PersistKey` was empty even with OPFS available - a
"cache that never persists". Both now fail loudly.

### Fixed - the desktop lane could not reach half the swarm (via SpawnDev.RTC 2.2.3)

The desktop DTLS client offered only the cipher suites matching **its own** certificate's signature
algorithm. A TLS client's suite list describes the certificate it will accept **from the peer**, so this
rejected every peer with the other certificate type and died with `handshake_failure(40)` *after* ICE had
connected - which reads as a network problem and is not one. It surfaced here as
`Interop_LiveSwarm_Sintel_DownloadsPieces` intermittently finding zero peers on the desktop lane while the
browser lane passed every time against the same swarm.

### Fixed - PlaywrightMultiTest destroyed the evidence on every desktop failure

The desktop lane ran each test with a flat 120 s timeout and, on no result line, threw the four words
`"Test run failed"` - discarding the exit code and the child's entire output. The live-swarm test waits
60 s for metadata and then 60 s for the first byte, so it was **always** killed before it could report;
every diagnostic it carefully writes was unreachable by construction, and `[2 m 1 s]` was the cap rather
than a verdict. The message now names the test, says whether the harness killed it and after how long,
gives the exit code otherwise, and prints the last 40 lines from the child. Deadline is 180 s, overridable
with `PMT_DESKTOP_TEST_TIMEOUT_MS`.

### Server

- One allowlisted source proxy replaces the per-origin proxy classes.
- The extraction cache is bounded, and in-flight extractions count toward the cap.
- A large archive no longer blocks the fetch that triggered it.
- CORS is asserted by its **effect**, not by reading headers a browser hides from script.

### Verification

Full PMT sweep on these bits: **1003 passed, 0 failed, 29 skipped** (16 m 58 s). All 29 skips are
capability skips - desktop-only features (TCP, DHT, LSD, `HttpListener`) in the browser lane and
browser-only features (OPFS, service worker, `Blob`, `Uint8Array`) in the desktop lane.

## 4.2.0 (2026-08-18) - SpawnJS port completed across the solution; browser OPFS persistence restored

**The BlazorJS -> SpawnJS port reached the demo/test projects, and finishing it uncovered three
`HeapView` bugs in SpawnJS that had silently disabled every browser OPFS write.** Requires
**SpawnDev.SpawnJS 2.1.7** (pinned to `2.1.7-local.1`/`-local.2` on the local feed until it ships).

### Fixed - the solution would not produce a browser test run at all

`PlaywrightMultiTest` reported "2 errors" and ran only the desktop lane, with no browser window,
because its publish of `SpawnDev.WebTorrent.Demo` failed:

- `SpawnDev.WebTorrent.Demo.Shared.csproj` carried `Version=` on its `SpawnDev.UnitTesting.Browser`
  reference while the solution uses central package management (`NU1008`). The version moved to
  `Directory.Packages.props`, which replaced the now-unused `SpawnDev.UnitTesting.Blazor` entry.
- `Demo/Program.cs` still had `using SpawnDev.BlazorJS;` and `Pages/Tests.razor` still had
  `@using SpawnDev.UnitTesting.Blazor` (the SpawnJS component namespace is `SpawnDev.UnitTesting.Browser`).
- `Demo/Program.cs` called `host.StartBackgroundServices()`, the BlazorJS shape. On SpawnJS it is
  `host.Services.StartBackgroundServices()` - plain `RunAsync()` does NOT start `IBackgroundService` /
  `IAsyncBackgroundService`, so a naive swap drops background-service startup silently.

The dead `SpawnDev.BlazorJS` / `SpawnDev.BlazorJS.Cryptography` entries were dropped from
`Directory.Packages.props`; nothing in the solution references BlazorJS any more.

### Fixed - every browser OPFS write (upstream, SpawnJS 2.1.7)

`Storage/AsyncFSChunkStore.PutAsync` goes through `HeapView.CreateCopy(ReadOnlyMemory<byte>)`, and
that entire SpawnJS lane was dead - it threw `InvalidOperationException: InvalidOperation_NoValue`
before the view was built. Corroborating evidence: the test Chrome profile had **no
`Default\File System\` directory at all**; nothing had ever been persisted.

Worse, the resulting half-built `HeapView` was still finalized, and SpawnJS's finalizer dereferenced a
null field. An exception escaping a finalizer is fatal on the .NET WASM runtime: it exits with 255 and
every later interop call fails with `Assert failed: .NET runtime already exited with 255` - hundreds of
them. A third bug then surfaced once writes could run: the non-generic `HeapView.CreateCopy` overloads
handed out a view they still owned, so collecting the temporary released the caller's slot mid-write
(`Failed to execute 'write' on 'FileSystemWritableFileStream': The provided value is not of type
'WriteParams'`). All three are fixed in SpawnJS 2.1.7; see its CHANGELOG.

Two WebTorrent tests were failing purely as a consequence and now pass with no WebTorrent code change:
`Storage_Persist_MetadataWritten` and `StorageQuota_WriteThrows_PausesTorrent_NoRunawayRefetch` (the
runaway-refetch guard was reacting to spurious non-quota store failures).

### Fixed - PMT counted every skipped test a second time as a failure

`PlaywrightMultiTest/UnitTest1.cs` wrote a "Skip" row and then called `Assert.Ignore`, which reports by
THROWING - so the general `catch` recorded a second "Fail" row for the same test. A run with 28 skips
reported 28 phantom failures on top of the real ones. `IgnoreException` / `SuccessException` /
`InconclusiveException` are now rethrown ahead of the failure handler. (Same fix already carried by
SpawnDev.RTC's harness.)


## 3.2.12 (2026-07-04) — storage-quota runaway fix

**A browser download whose OPFS piece store failed used to re-request the same piece forever.** On the zero-copy web-seed span path (browser model downloads), a verified piece is stored to OPFS. Under Lazy-Hash the hash always "matches" (the first downloader computes it), so the *only* way a delivered piece fails to complete is a throw in the store — most importantly the browser's `QuotaExceededError` when the origin is out of space. The old catch left the piece unflagged, so the picker re-requested it, re-fetched, re-stored, threw again: an infinite hot loop (169 identical range GETs observed live on a 1.5 GB model), which also — before the paired SpawnDev.BlazorJS 3.5.15 fix — leaked an OPFS swap file per attempt, accelerating the storage exhaustion.

`Torrent.ZeroCopySpanAsync` now classifies the failure: a quota error (or a span that has failed `ZeroCopyMaxSpanStrikes = 5` times running) surfaces a new **`Torrent.OnError`** event and **pauses** the torrent (`StorageQuotaExceeded` is set; `Resume()` clears it and the strike map), instead of burning bandwidth on an unrecoverable loop. A transient (non-quota) store failure backs off exponentially (250 ms → 8 s) and retries, and the strike streak is cleared on the span's first success. Pairs with **SpawnDev.BlazorJS 3.5.15** (OPFS writable abort-on-throw — no swap-file leak) and **SpawnDev.AsyncFileSystem 1.5.1**.

New regression tests (`WebTorrentTestBase.StorageQuotaTests`, browser/OPFS, fault-injected store): `StorageQuota_WriteThrows_PausesTorrent_NoRunawayRefetch` (quota → pause + OnError + GETs stop climbing after the pause) and `StorageQuota_TransientWriteFault_RecoversWithoutPausing`.

## 3.2.10 (2026-06-09) — web-seed range over-EOF clamp (RFC 7233)

**Fixes a server-side HTTP range bug that truncated 206 responses when a client requested past EOF.** Both web-seed servers — `WebSeedServer` (BEP 17/19) and the HuggingFace proxy (`HuggingFaceProxy`) — set a 206 `Content-Length` from the requested byte count but used an explicit last-byte-pos verbatim. When that `end` ran past the file, the server promised more bytes than it could stream, the body closed short, and a browser `fetch()` rejected the whole response with `net::ERR_CONTENT_LENGTH_MISMATCH` — so the web-seed piece never verified. Reproduced live against the hub: a 1,059,962-byte file asked for `bytes=1059952-1060961` promised `Content-Length: 1010` but streamed 10.

Both servers now route range parsing through a new shared, unit-tested `HttpByteRange.ParseSingle` helper (core lib) that, per RFC 7233 §4.1: clamps an over-long last-byte-pos to `length-1`, returns 416 (Range Not Satisfiable) for a first-byte-pos at/after EOF, supports suffix ranges (`bytes=-N`), and uses `long` lengths (the prior `(int)` cast overflowed for files > 2 GB). New `WebTorrentTestBase.HttpByteRangeTests` covers clamp / in-bounds / suffix / unsatisfiable / malformed cases.

Note: our own `WebConn` client already clamps last-piece requests to the real file length (verified: all hub model torrents declare lengths matching disk), so this fix hardens against *any* over-EOF client (JS WebTorrent, external tools, future code) rather than a regression in our own download path. **Deployed + verified live on `hub.spawndev.com`** (over-EOF now clamps to `Content-Length: 10` / 10 bytes; start-past-EOF returns 416; in-bounds + suffix ranges correct).

## 3.2.9 (2026-06-08) — faster browser model download + IJSReadStream (stable)

Browser model download/load made dramatically faster (measured: cold read-driven load of a 313MB model on WebGPU **202.9s → 35.4s**, now network-bound), plus the `IJSReadStream` zero-copy primitive. Full PMT sweep GREEN (978 pass; the lone fail was a load-contention desktop-WebRTC timeout that passes clean isolated). Depends on `SpawnDev.BlazorJS 3.5.12`.

### Single-marshal Merkle leaf-hash readback — the core download win
The zero-copy v2 (Merkle) verify read each 4 MB piece's 256 16 KiB-leaf hashes back into .NET one 32-byte `ReadBytes` at a time. Profiling the full download showed this **readback phase was 165.7s of the 202.9s load** — the cost is the high fixed per-call overhead of a data-carrying JS↔.NET marshal, paid 256× per piece (~20k tiny marshals), *not* the crypto (the SubtleCrypto wait was 2.2s). Now each leaf digest is `Set` into one `Uint8Array` JS-side (no marshal) and the whole ~8 KB is `ReadBytes`'d **once**; the .NET Merkle tree then runs on the collective `byte[]`. Readback phase **165.7s → 2.1s** (~80×). Leaf hashes are byte-identical; only the dispatch changed.

### Bounded leaf-digest concurrency
`Torrent.MaxConcurrentLeafDigests` (default 32) caps how many of a piece's ~256 SubtleCrypto leaf digests fire concurrently. Firing all of them (across any concurrently-verifying pieces) queued a large burst on the single WASM thread and starved the download request loop (fetch a batch fast, then stall ~15-20s verifying before the next fetch). Capping keeps each piece's verify responsive.

### IJSReadStream support (client)
`TorrentReadStream` implements `SpawnDev.BlazorJS.IJSReadStream` — a browser consumer reads piece data while it stays in JS (a `Uint8Array` via `ReadUint8ArrayAsync`, downloading on demand) instead of copying it into the .NET heap, e.g. streaming model weights straight into a GPU buffer via `IBrowserMemoryBuffer.CopyFromJS` (zero JS→.NET→GPU copy). `CanReadSync` = false in the browser (sync `Read` throws), true on desktop. Requires `SpawnDev.BlazorJS 3.5.12`.

### Polite web-seed default
`MaxWebConns` default **4 → 1**. A web seed is a fallback HTTP source, not a CDN; several parallel range requests per client is greedy and degrades the seed/tracker for other peers. One polite connection saturates near the link now that per-piece verify is cheap. A consumer that owns its seed can raise it.

### Diagnostics
Per-phase zero-copy verify/store profiling (fetch / digest-fire / digest-wait / readback / tree / store) is available behind `Torrent.EnableZcProfiling` (default false — `Stopwatch` can itself be an interop crossing in WASM, so production pays nothing).

## 3.2.8 (2026-06-07) — zero-copy browser download + service-worker seek-while-downloading (stable)

Stable cut. Rolls up the zero-copy download + OPFS store work (3.2.8-local.2 through local.7) plus the service-worker media-streaming unlock and the demo polish, all verified end to end against the live hub and live Sintel. Full PMT sweep GREEN browser+desktop. Depends on `SpawnDev.RTC 1.1.10` + `SpawnDev.BlazorJS 3.5.11`.

### Zero-copy browser web-seed download (client) — the core of this release
A single-file torrent on a browser OPFS store now keeps each piece's bytes in JS end to end: browser fetch (`BlazorJSRuntime.Fetch`) → JS `Uint8Array` → SubtleCrypto 16 KiB-leaf hashes → .NET Merkle tree over **only** the 32-byte leaf hashes (`MerkleHasher.ComputePieceRootFromLeafHashes`, byte-identical to `ComputePieceLayer`, verified) → OPFS write. The piece data never enters the .NET/WASM heap; per-piece verification is preserved. Desktop is unaffected (keeps the `byte[]` path). Surfaced via a `ZeroCopyPiecesVerified` counter so a consumer can confirm the path actually fires.

Extended to **multi-file** torrents in this release — the service-worker streaming case (Sintel is multi-file). Multi-file zero-copy was the dominant download-speed win there (~35× vs the prior .NET block path).

### Service-worker media streaming: seek-while-downloading (client)
SW streaming of a still-downloading torrent now works (verified 8/8 cold live-Sintel runs in real Chrome). The fixes, all ours vs the JS WebTorrent reference:
- `Critical()` → `UpdateWires` debounce: marking the seek target critical now kicks the request loop coalesced instead of per-call, so the `moov` atom actually arrives (it never did before, so playback never started).
- `_critical` leak-on-cancel: a cancelled streaming read no longer leaves pieces pinned critical forever.
- Last-piece stranding + FIFO/idle-drain fixes in the request pipeline.
- PMT launches Chromium with `Channel="chrome"` so the H.264/AAC Sintel fixture actually demuxes (bundled Playwright Chromium lacks those codecs).

### OPFS `AsyncFSChunkStore` performance (client)
- **Read cache:** `GetAsync(index, offset, length)` cached the last whole-piece read, so a streaming parser reading a piece in many small chunks does one OPFS read per piece instead of re-reading the whole piece 16–64× (the SD-Turbo model-load crawl).
- **`PutAsync` via `HeapView`:** pins the `ReadOnlyMemory`'s underlying array (one async-safe pinned memcpy) instead of `data.ToArray()` plus the `byte[]`→JS interop serialize — two copies + GC down to one memcpy. OPFS-only; requires `SpawnDev.BlazorJS 3.5.11` (`HeapView` `ReadOnlyMemory`/`ArraySegment` support).
- **Concurrent leaf hashing:** the 16 KiB SubtleCrypto leaf digests for a piece run via one `Task.WhenAll` (native crypto overlaps) instead of being awaited one-by-one.

### O(pieces²) picker fix on the zero-copy path (client)
The zero-copy web-seed path returns from `RequestBlock` before `wire.Request`, so `wire.Requests.Count` stays 0 and the rarest-piece picker's brakes (all keyed on it) never fired; the `_zeroCopyInFlight >= MaxWebConns` gate was only checked at `TrySelectWire` entry. So after **each** piece completion the picker re-scanned every piece (`GetRarestPiece` is O(pieces)) → O(pieces²), ~750 ms/piece on a ~1700-piece model on the single WASM thread → ~2.3 MB/s. The budget check now also runs **inside** the rarest/sequential walk loops (the three break points), so the walk stops the instant the fetches are back in flight (O(pieces) per completion). `MaxWebConns` 8→4 (at/under the browser's ~6/origin HTTP/1.1 cap).

### Web-seed download concurrency (client)
Web seeds pipeline a **fixed** number of parallel range requests (`MaxWebConns`) instead of the prior speed-based pipeline that was chicken-and-egg for HTTP web seeds (started at ~1 in flight → serial → low measured speed → stayed at ~1). Saturates the link (measured ~118 MB/s sustained on a 1 GB LAN).

### Dependency: SpawnDev.RTC 1.1.10
Periodic re-announce at the **tracker-given** interval. `TrackerSignalingClient`'s announce-interval timer body was empty (announce-once), so a cold-start swarm never grew; `ReAnnounceAll` re-sends a periodic announce (fresh offers per room) at the tracker cadence. Already shipped to nuget.org.

### Demo polish
- `Torrents.razor` re-rendered per verified piece; the piece-map render is O(pieceCount), so the endgame burst was O(pieceCount²) flooding the WASM UI thread (severe completion lag). Removed the per-piece `StateHasChanged`; the 1 s refresh timer drives the UI. (The lib verifies each piece once on arrival — it does not re-hash on completion.)

### Companion packages
- `SpawnDev.WebTorrent.Server 3.2.8`: version-sync, no source changes.
- `SpawnDev.WebTorrent.Server.HuggingFace 3.2.8`: **real fix** — never cache a partial/truncated download. `GetOrFetchAsync` downloaded straight to the final cache path with the body copy bound to the **caller's** `CancellationToken`; when the `/magnet` poll's client/gateway timed out on a long multi-GB fetch and disconnected, `CopyToAsync` cancelled mid-stream and left a partial file (SD-Turbo's 1.73 GB U-Net truncated at ~746 MB). The cache check is `File.Exists` only, so that partial was served as "complete" forever → a truncated torrent every consumer failed to parse mid-graph (broke SpawnDev.ILGPU.ML `/generate`). Now the body downloads to a `.part` temp on a fetch-owned 30-min timeout (decoupled from the client request), is size-verified against `Content-Length`, and is atomically renamed into place only on a verified-complete copy; a failed/short fetch deletes the temp and is never cached.

## 3.2.7 (2026-06-05) — Piece thread-safety (multi-threaded download race fix)

`Piece` (the per-piece block-download state machine) is a 1:1 port of JS `torrent-piece`, which runs on a single-threaded event loop. The C# client drives downloads from MULTIPLE threads — the download loop calls `Reserve()`/`ReserveRemaining()` while a wire-arrival callback on another thread calls `Set()`/`Flush()` (which null `_buffer`/`_cancellations`). That raced: `Init()` returned true, then a concurrent `Flush()` nulled `_cancellations` before the caller dereferenced it → `NullReferenceException` in `Piece.ReserveRemaining()`/`Reserve()` (`Piece.cs:79`). It surfaced loading a large multi-piece torrent (a 2.5GB SD-Turbo model via SpawnDev.ILGPU.ML); the smaller models exercised before never hit the timing window.

Fix: all eight `Piece` state mutators (`Init`, `Reserve`, `ReserveRemaining`, `Cancel`, `CancelRemaining`, `Get`, `Set`, `Flush`) are now serialized on a per-`Piece` re-entrant lock (`_gate`). It is a no-op on single-threaded Blazor WASM and makes the state machine atomic on desktop. No public API change; `Piece.cs` only. No deadlock risk (a single re-entrant lock, no nested foreign locks).

New test guards the concurrent path; **Gate:** full PMT sweep GREEN browser+desktop. `Server` / `Server.HuggingFace` are version-sync companions (no source changes).

## 3.2.6 (2026-06-04) - zero-copy JS-typed range read (ReadUint8ArrayAsync)

Adds `TorrentFileInfo.ReadUint8ArrayAsync(offset, length)` - a random-access read that returns a JS `Uint8Array` instead of a .NET `byte[]`. On the OPFS path the bytes never marshal through .NET: the GPU upload (`writeBuffer`) use case in SpawnDev.ILGPU.ML wants a JS `Uint8Array` anyway, so a `byte[]` would be a wasted JS->.NET->JS round-trip. It shares `ReadFileAsync`'s exact piece selection + `Critical()` prioritization - factored into shared `EnsureReadSelection` + `EnsurePieceAsync` helpers used by both the `byte[]` and `Uint8Array` readers, so download behavior is identical. Browser-only (returns a JS type, like `BlobAsync`); throws `PlatformNotSupportedException` on desktop - use `ReadFileAsync` there. Foundation for zero-copy GPU model loading.

New tests `File_ReadUint8ArrayAsync_MatchesReadAsync_InBrowser` + `_WholeFile_InBrowser`: byte-for-byte parity with `ReadAsync` across piece boundaries + whole file (browser), skipped on desktop. **Gate:** full PMT sweep GREEN browser+desktop. `Server` / `Server.HuggingFace` are version-sync companions (no source changes).

## 3.2.5 (2026-06-02) — critical-piece prioritization + on-demand inspect

Closes the latency + on-demand follow-ups noted under 3.2.4. Both fixes are client-only; `Server` / `Server.HuggingFace` are version-sync companions (no source changes). Covered by two new live-hub tests in `WebTorrentTestBase.HuggingFaceProxyTests`; full no-regression sweep clean (966/0/16, browser+desktop).

### Critical-piece read prioritization (client)
A streaming/seek read marks the pieces it needs `Critical()`, but those were not fetched ahead of the normal rarest/sequential walk, so a cold first read over a web seed stalled (~21s browser vs ~0.7s desktop). Two fixes:
- `Torrent.Critical()` now calls `UpdateWires()` so marking a piece critical kicks the request loop immediately. The public `Select()` already did this; a cold read over a web seed (which has no handshake) had nothing else driving requests.
- `TrySelectWire` gains a critical-first pass that requests read-awaited pieces (with hotswap, so they can steal block reservations from lower-priority in-flight pieces) before the normal rarest/sequential walk.

New test `HuggingFaceProxy_TailSeekRead_IsPrioritized`: a tail-seek read (worst case for sequential order) resolves well under the old stall, browser+desktop.

### On-demand inspect — read only touched pieces (client)
`ReadFileAsync` auto-selected the whole file whenever no selection existed, so a torrent added with `AddTorrentOptions { Deselect = true }` (for inspect-by-URL) still downloaded the entire model. It no longer auto-selects in deselect mode — `Critical()` + critical-first picking fetch only the pieces a read touches, so structure inspection of a multi-GB checkpoint never pulls weights.

New test `HuggingFaceProxy_DeselectedRead_DownloadsOnlyTouchedPieces`: a deselected add + 4 KiB header read downloads ~1 piece (asserts `Downloaded` ≤ 3 pieces), not the full file.

### Test harness — desktop drain-bug fix (not the library)
The PMT desktop lane runs `DemoConsole` as a subprocess and parses stdout for the final `TEST:` line; `SpawnDev.UnitTesting 2.5.2`'s `ProcessRunner` could return before draining stdout to EOF, intermittently losing that line under concurrent load → spurious generic "Test run failed" (`ProjectRunner.cs:362`). Bumped `PlaywrightMultiTest` + `DemoConsole` to `SpawnDev.UnitTesting 2.5.6`, `Demo.Shared` to `SpawnDev.UnitTesting.Blazor 2.5.6`, `WpfDemo` to `SpawnDev.UnitTesting.Desktop 2.5.3` (drain-to-EOF fix landed in 2.5.3).

### Companion bumps
- `SpawnDev.WebTorrent.Server 3.2.5`: version-sync.
- `SpawnDev.WebTorrent.Server.HuggingFace 3.2.5`: version-sync.

## 3.2.4 (2026-06-02) — web-seed-only download + magnet metadata bootstrap (stable)

Stable cut. Rolls up the web-seed/magnet fixes below over the prior 3.2.4-rc line. All four gaps were found and fixed during the first end-to-end run of the HuggingFace-proxy delivery path.

First end-to-end exercise of the HuggingFace-proxy delivery path (magnet from hub → metadata → web-seed download with no peers) surfaced four real gaps. All fixed; covered by new live-hub tests in `WebTorrentTestBase.HuggingFaceProxyTests` (4/4 PASS browser+desktop; full no-regression sweep clean).

### HTTP `xs=` exact-source metadata bootstrap (client)
`Torrent.ParseMagnet` previously honored only `xs=urn:btpk:` (BEP 46). It now captures an HTTP(S) `xs=` into `Torrent.ExactSourceUrl`, and `InitFromMagnetAsync` fetches that `.torrent` directly (`FetchMetadataFromExactSourceAsync`) to resolve metadata with **zero peers** — verifying the fetched info-hash against the magnet before trusting it. This lets the first client on a web-seed-only swarm (the HuggingFace proxy / a CDN cache) get metadata without a ut_metadata peer.

### `WebTorrentClient.AddAsync(magnet, opts?, ct?)` (client)
Added the awaitable add documented in the README + `Docs/huggingface.md` but never implemented. Returns the `Torrent` once metadata resolves (via `xs=` fetch or ut_metadata).

### Web-seed-only download now actually downloads (client) — the core fix
`SetMetadata`'s internal default-select inserted selections via `_selections.Insert(...)` **without calling `UpdateWires()`**. Real peers self-start their request cycle from their bitfield/unchoke handshake; a web seed has no handshake, so the swarm selected every piece yet issued zero requests and stalled forever. Added `UpdateWires()` after the default-select (the public `Select()` already did this). Web-seed-only download now works. Also replaced two silent `catch {}` blocks in the web-seed request path with `VerboseLogging`-gated logging, and added gated `WebConn` fetch diagnostics (URL / range / status / bytes).

### `BuildWebSeedUrl` emits the full file URL (server — SpawnDev.WebTorrent.Server.HuggingFace)
Previously returned the parent directory of the file, expecting the client to append the torrent name — but BEP 19 clients only append when the URL ends with `/`, so the emitted `ws=` 404'd. Now emits the complete URL-encoded file URL.

### Companion bumps
- `SpawnDev.WebTorrent.Server 3.2.4`: version-sync.
- `SpawnDev.WebTorrent.Server.HuggingFace 3.2.4`: `BuildWebSeedUrl` fix above.

### Known follow-ups (not in this build)
- Critical-piece prioritization: `ReadAsync` marks `Critical()` but the rarest picker doesn't fetch those pieces first (browser first-read ~21s vs desktop ~0.7s). Functionally correct, latency-suboptimal for seeking.

## 3.2.3 (2026-05-03) — stable rollup of rc.1 + rc.2

Stable cut. Phantom-alive wire detection (synthesis-aware). End-to-end verified against SpawnDev.ILGPU.P2P's `P2PSwarm.TwoTab_PeerDiscovery` (PASS 1m 37s standalone, was 90s timeout in the 4.9.2-rc.34 EOD known issue) AND `LargeBuffer_100MB_DispatchedOverRealWebRtc_BitExact` (PASS 3m 37s standalone, no regression).

Companion bumps: `SpawnDev.WebTorrent.Server 3.2.3` and `SpawnDev.WebTorrent.Server.HuggingFace 3.2.3` (version-sync, no source changes). See the rc.2 section below for the full surface description.

## 3.2.3-rc.2 (2026-05-03) (superseded by 3.2.3 stable)

### Phantom-alive wire detection (synthesis-aware)

New `SimplePeer.IsTransportDead` virtual property (default `false`), overridden in `RtcPeer` to return `true` when the underlying transport is no longer reachable. `Wire` exposes a `SimplePeer` back-reference set in `Peer.OnConnected` so consumers walking `torrent.Wires` (notably `SpawnDev.ILGPU.P2P.P2PWebRtcBridge`) can detect transport death without scanning a separate collection.

`RtcPeer.IsTransportDead` consults a new `_lastObservedPcState` field FIRST (captured inside the `_pc.OnConnectionStateChange` event handler, which fires for both real native transitions AND synthesised `"failed"` from `SpawnDev.RTC.Browser.BrowserRTCPeerConnection`'s 15s iceDisconnected debounce poller). Falls back to the native `_pc.ConnectionState` query only if the field hasn't been populated yet. The native query lies on Chromium-under-Playwright: when the poller invokes `OnConnectionStateChange("failed")` synthetically, the underlying JS native `connectionState` stays stuck at `"connected"` indefinitely.

`_dcEverOpen` is set inside `WireDataChannel`'s `channel.OnOpen` (and the defensive "already open at subscribe time" branch), enabling `IsTransportDead` to distinguish "channel never opened (handshake)" from "channel was open and closed (terminal)" — when the data channel transitioned away from `"open"` after once being open, the transport is dead.

### What this closes

The 4.9.2-rc.34 known-issue from the SpawnDev.ILGPU.P2P 2026-04-29 EOD: `P2PSwarm.TwoTab_PeerDiscovery` failed at the 90s timeout because the bridge filter `wireSet.RemoveWhere(w => w.Destroyed)` couldn't distinguish phantom-alive wires (whose underlying transport was gone but whose `Destroyed` flag had not yet been set, because the close-event chain was still propagating) from real live wires. Result: peer never unregisters, `coord.peerCount` stuck at 1, test times out.

With the new accessor, the bridge can walk `torrent.Wires` and skip `wire.SimplePeer?.IsTransportDead == true` alongside the existing `Destroyed` skip. Verified: `TwoTab_PeerDiscovery` PASS in 1m 37s standalone (was failing in rc.34); `LargeBuffer_100MB_DispatchedOverRealWebRtc_BitExact` PASS in 3m 37s standalone (no regression vs rc.34).

### Companion bumps

- `SpawnDev.WebTorrent.Server 3.2.3-rc.2`: version-sync bump only.
- `SpawnDev.WebTorrent.Server.HuggingFace 3.2.3-rc.2`: version-sync bump only.

## 3.2.2 (2026-04-28)

Stable rollup of `3.2.2-rc.1`, `3.2.2-rc.2`, `3.2.2-rc.3`, and the polling-based SCTP backpressure fix shipped in commit `7fd70c5`. Five SCTP / wire correctness improvements over `3.2.1`. **No breaking changes.** Verified via SpawnDev.ILGPU.P2P real-WebRTC integration tests (1MB / 10MB / 100MB / multi-peer scenarios).

Pulls in **SpawnDev.RTC 1.1.8 stable** which is the OTHER half of the SCTP backpressure story (Desktop `OnBufferedAmountLow` now actually fires; was silent in 1.1.7). Without RTC 1.1.8 the backpressure wait pattern below has nothing to wait on.

### SCTP backpressure shared-TCS multi-awaiter fix (rc.2 origin)

`_bufferedAmountLowTcs` is now a SHARED `TaskCompletionSource` that every concurrent `Send` caller references at the time of their await. `OnBufferedAmountLow` completes the shared TCS to release ALL awaiters at once, then atomically installs a fresh TCS for the next round. Replaces the rc.1 `Interlocked.Exchange` pattern that orphaned all but the latest concurrent awaiter and timed out at 30s in P2P's 8-chunk pipeline.

### `RtcPeer.Send` polling-based SCTP backpressure wait (commit `7fd70c5`)

`OnBufferedAmountLow` is best-effort even with the rc.2 multi-awaiter fix. `DesktopRTCDataChannel`'s 20ms-tick poller fires only on a strict above-then-below transition observed between consecutive ticks; rapid SCTP drains miss the transition entirely and the event never fires for the next wait cycle.

`Send` now races the event TCS against a 50ms `Task.Delay`:

```csharp
await Task.WhenAny(tcs.Task, Task.Delay(50)).ConfigureAwait(false);
```

The event is still honored (resolves promptly when it fires); the 50ms poll guarantees forward progress when the event is missed. The loop's top-of-iteration `BufferedAmount` re-check then either breaks out (drained) or installs a new TCS for the next round. The 120-second wall-clock ceiling now covers genuinely-stalled SCTP rather than relying on an event we can't trust.

Diagnosed via `[RtcPeer][BACKPRESSURE-DIAG]` against `LargeBuffer_100MB_DispatchedOverRealWebRtc_BitExact`: `BufferedAmount=0` at the prior 30s/120s timeout, `ReadyState=open` - buffer drained, no event fired. After the fix: 100MB PASSES in ~5 min (was failing reliably with `TimeoutException` at 1m37s-7m7s across 3 prior runs).

### Duplicate-handshake hardening (rc.1 origin)

Phantom destroyed-wire entries no longer inflate `isLastWireForCanonical` to `false` indefinitely. The bridge filter `wireSet.RemoveWhere(w => w.Destroyed)` runs before counting in `wire.OnClose`. Closes the SpawnDev.ILGPU.P2P `P2PSwarm.TwoTab_PeerDiscovery` regression where `coord.peerCount` stayed at 1 for the full 90s budget after the worker tab closed.

### SpawnDev.RTC 1.1.8 stable dep bump

Replaces the prior 1.1.8-rc.4 transitive. RTC 1.1.8 has three additive fixes:
- Desktop `OnBufferedAmountLow` now actually fires (was silent in 1.1.7)
- `BrowserRTCPeerConnection` connection-state polling fallback (Chromium-under-Playwright)
- Opt-in `BrowserRTCPeerConnection.DiagnosticsEnabled` flag

## 3.2.2-rc.7 (2026-04-29) (superseded by 3.2.2 stable)

### Polling-based SCTP backpressure wait closes LargeBuffer_100MB regression

`RtcPeer.Send` no longer relies solely on the `OnBufferedAmountLow` event to wake from a backpressure wait. The event is best-effort on desktop - `DesktopRTCDataChannel`'s poller fires only on a strict above-then-below transition observed between 20ms polls. If `BufferedAmount` overshoots threshold and drains back BETWEEN poll ticks (rapid SCTP drain on 100MB+ transfers), the poller's `wasAboveThreshold` flag stays false and the event NEVER fires for the next wait cycle.

The previous 30s/120s `WaitAsync` would then fire a TimeoutException despite `BufferedAmount=0` and `ReadyState=open`. The exception cascaded into `Peer.SendRaw` -> `peer.Destroy(null)` -> wire close cascade -> dispatcher `HandlePeerLost` -> "P2P dispatch failed, no peers for retry: Peer X disconnected".

Diagnosed 2026-04-29 against SpawnDev.ILGPU.P2P's `LargeBuffer_100MB_DispatchedOverRealWebRtc_BitExact` via `[RtcPeer][BACKPRESSURE-DIAG]` instrumentation:

```
Wait timeout iter=1 BufferedAmount=0 MaxBuffered=65536 elapsed=120.0s
ReadyState=open dataLen=261663 bufferDelta=1
```

Buffer fully drained, channel healthy, event never fired.

**Fix:** `Send` races the event TCS against a 50ms `Task.Delay`:

```csharp
await Task.WhenAny(tcs.Task, Task.Delay(50)).ConfigureAwait(false);
```

The event is still honored (resolves promptly when it fires); the 50ms poll guarantees forward progress when the event is missed. The loop's top-of-iteration `BufferedAmount` re-check then either breaks out (drained) or installs a new TCS for the next round. The 120-second wall-clock ceiling now covers genuinely-stalled SCTP rather than relying on an event we can't trust. `BACKPRESSURE-STALL` diagnostic fires only on the rare 120s stall (real wire failure).

**Result:** `LargeBuffer_100MB_DispatchedOverRealWebRtc_BitExact` PASSES in ~5 min (was failing reliably at 1m37s-7m7s with `TimeoutException` across 3 prior runs).

## 3.2.2-rc.6 (2026-04-29)

SpawnDev.RTC 1.1.8-rc.4 dep bump. No code changes. Pulls in the opt-in `BrowserRTCPeerConnection.DiagnosticsEnabled` flag for debugging the polling-fallback path. Used by SpawnDev.ILGPU.Demo for PMT P2PSwarm.TwoTab_PeerDiscovery diagnostics.

## 3.2.2-rc.3 (2026-04-29)

SpawnDev.RTC dep bump to 1.1.8-rc.1. The rc.2 SCTP backpressure multi-awaiter fix was correct on its own but turned out to be insufficient on desktop because `SpawnDev.RTC` 1.1.7's `DesktopRTCDataChannel.OnBufferedAmountLow` was declared but never fired (SipSorcery has no native event hook). 1.1.8-rc.1 emulates the spec'd edge-triggered semantics via a 20ms-tick poller. Together the two fixes:

- rc.2: shared TCS pattern releases ALL concurrent `Send()` callers when OnBufferedAmountLow fires (was orphaning all but the most recent via Interlocked.Exchange).
- 1.1.8-rc.1: actually emits OnBufferedAmountLow on desktop (was silent in 1.1.7).

Without 1.1.8-rc.1 the rc.2 multi-awaiter improvement was a no-op on desktop because there was no signal to wait on; the 30-second WaitAsync timeout fired regardless of how clever the awaiter pattern was. Diagnosed via `[RtcPeer-DIAG]` instrumentation on `SpawnDev.ILGPU.P2P`'s `LargeBuffer_1MB_DispatchedOverRealWebRtc_BitExact`: the timeout fired with `BufferedAmount=0` and `ReadyState=open`, proving SCTP had drained and the only thing missing was the signal.

After both fixes: 1MB transfer passes 3/3 standalone in ~135s; 10MB passes (eventually) in 155-260s. Browser side unchanged - JS WebRTC fires OnBufferedAmountLow natively.

Cleanup: also reverts the temporary `[Peer] Destroy` stack-trace logging that was added during rc.2 diagnosis.

## 3.2.2-rc.2 (2026-04-29)

Critical follow-up to rc.1's SCTP backpressure work. The rc.1 implementation correctly added the `OnBufferedAmountLow` wait gate but used `Interlocked.Exchange` to install the awaiter's TCS into a single shared slot - which meant every concurrent `Send()` caller orphaned the previous one. Diagnosed against `SpawnDev.ILGPU.P2P`'s `LargeBuffer_1MB_DispatchedOverRealWebRtc_BitExact` reproduction: the test hung for 109s across 3 retries with "No healthy peers available for dispatch", traced via stack-trace instrumentation to `RtcPeer.Send` line 336 (`tcs.Task.WaitAsync`) firing `TimeoutException` after 30 seconds when the OnBufferedAmountLow signal never arrived for the orphaned awaiters.

### The race in rc.1

```csharp
// In Send (rc.1)
var tcs = new TaskCompletionSource<bool>(...);
System.Threading.Interlocked.Exchange(ref _bufferedAmountLowTcs, tcs);  // overwrite
await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));

// In OnBufferedAmountLow (rc.1)
var tcs = System.Threading.Interlocked.Exchange(ref _bufferedAmountLowTcs, null);
tcs?.TrySetResult(true);  // only signals the LATEST awaiter
```

Send_1 installs `tcs1`. Send_2 fires concurrently (e.g. P2P's 8-chunk pipeline), installs `tcs2`, displacing `tcs1` into limbo. When `OnBufferedAmountLow` fires it grabs `tcs2` from the slot and signals it; `tcs1` is unreachable and times out 30s later. The `TimeoutException` propagates out of `Send`, the AsyncTaskMethodBuilder calls `SetException` on the consuming wire's pending task, the wire's `OnConnected` await chain catches it and calls `Peer.Destroy(err)`, which calls `Wire.Destroy()` and fires `wire.OnClose`. Consumers (e.g. `P2PWebRtcBridge.AttachToSwarm`) interpret the close as a real peer departure and unregister the peer mid-buffer-transfer. Net: every multi-MB tensor send that fanned out concurrent chunks broke the wire, which manifested upstack as "No healthy peers available for dispatch."

### The fix

`_bufferedAmountLowTcs` is now a SHARED TCS that every concurrent awaiter references at the time of their await. `OnBufferedAmountLow` completes that shared TCS to release ALL awaiters at once, then atomically installs a fresh TCS for the next round of waiters. New helper `EnsureBufferedAmountLowTcs()` lazily creates the slot the first time `Send` hits the threshold (before any drain has occurred), guarded by `Interlocked.CompareExchange`.

```csharp
// Send (rc.2)
var tcs = EnsureBufferedAmountLowTcs();
if (_dc.BufferedAmount <= MaxBufferedAmount) break;
await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));

// OnBufferedAmountLow (rc.2)
var fresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var completed = System.Threading.Interlocked.Exchange(ref _bufferedAmountLowTcs, fresh);
completed?.TrySetResult(true);  // releases EVERY current awaiter
```

Verified: `LargeBuffer_1MB_DispatchedOverRealWebRtc_BitExact` passes with the surviving wire intact through the entire 1 MB transfer + dispatch + result return.

## 3.2.2-rc.1 (2026-04-28)

SCTP backpressure + duplicate-handshake hardening. Two bugs surfaced by Captain's deployed P2P compute demo on GitHub Pages, both in the wire-establishment / wire-teardown paths shared by every P2P consumer.

### 1. `RtcPeer.Send` now applies SCTP backpressure

Before: `RtcPeer.Send` called `_dc.Send(data)` synchronously with no check on `_dc.BufferedAmount`. WebRTC's `RTCDataChannel.send()` does not throw when the SCTP send buffer is saturated - it queues unbounded internally. Once the remote receive side detected the runaway buffer, it closed the channel with `sctpCauseCode=12` (User-Initiated Abort). Symptom in the demo: heavy buffer push-back during P2P compute (e.g. Mandelbrot strip auto-push, multi-MB tensor result buffers) intermittently killed the wire.

After: `Send` is now `async`. Before each `_dc.Send`, if `BufferedAmount > MaxBufferedAmount` (64 KB), `Send` awaits `OnBufferedAmountLow`. The data channel's `BufferedAmountLowThreshold` is set to 64 KB in `WireDataChannel`, so the event fires when the queue drops below the gate. A 30-second ceiling on the wait protects against deadlocks on a stalled wire. Sends after `Destroyed` or `ReadyState != "open"` throw a clear "Data channel closed during backpressure wait" error rather than silently failing.

### 2. `Torrent.OnHandshake` duplicate-detection skips when labels are not cross-side stable

Before: the duplicate-detection rule fell back to `peer.Id` (per-side local) when `SimplePeer.ChannelName` was empty. The responder's `ChannelName` starts as `""` and only fills in when `RtcPeer.OnDataChannel` fires. If `OnHandshake` fires inside that race window on one side and not the other, the two sides compare DIFFERENT label pairs (one with the real channel label, one with the per-side fallback `peer.Id`) and arrive at OPPOSITE keep/destroy decisions - bilaterally destroying both physical wires.

After: when either label is empty or fell back to the per-side `peer.Id`, the destroy is skipped and both wires live. Consumer-layer dedup (e.g. `P2PWebRtcBridge` deduping by remote BitTorrent peer id) collapses the duplication invisibly to the consumer; one of the wires closes naturally as `Wire.Destroy` / `Peer.Destroy` fire elsewhere.

## 3.2.0 (2026-04-25)

First minor cut since 3.1.0. Bundles five additive features on top of 3.1.7's wire-level seeder correctness fix. Zero behavior change for consumers who don't opt in to any of the new surfaces; existing 3.1.x code keeps running unchanged.

### 1. `TcpListenerService` first-class API + tracker advertising

The 3.1.8 internal cut wired `TcpListenerService` into `WebTorrentClient` as a first-class API with `WebTorrentClientOptions.TcpListenPort` / `TcpListenAddress` and `EnsureTcpListenerAsync(port, address)`. 3.2.0 keeps that surface and adds tracker advertising on top.

**New: `WebTorrentClientOptions.AdvertiseTcpListenerToTrackers`** (default `false`, opt-in). When enabled AND a `TcpListener` is bound, every HTTP / UDP tracker announce includes the listener's actual port in the BEP 3 `port=` field instead of the legacy hardcoded `0` / `6881`. Trackers put us in their compact peer list and mainline peers find us automatically.

```csharp
await using var client = new WebTorrentClient(new WebTorrentClientOptions
{
    TcpListenPort = 51413,
    AdvertiseTcpListenerToTrackers = true,   // mainline peers can find us via tracker
});
```

WebSocket trackers (WebRTC signaling) are unaffected - their peer-pairing model is SDP-based, not IP+port-based. Inspect the runtime decision via `WebTorrentClient.AdvertisedTcpPort` (returns 0 when not advertising; the actual listener port when on).

**Implementation:** new `Port` field on `AnnounceOptions`; `HttpTracker.AnnounceAsync` reads `opts.Port` (replaces hardcoded `&port=0`); `Discovery.AnnounceAsync` propagates the port to UDP / WebSocket trackers; `Discovery._lastAdvertisedPort` keeps the value consistent across periodic re-announces (otherwise the first announce would advertise our port and every periodic follow-up would silently revert).

Full doc: [`Docs/tcp-listener.md`](SpawnDev.WebTorrent/Docs/tcp-listener.md). Locked by `Desktop_AdvertiseTcpListenerToTrackers_PutsListenerPortInAnnounce` (stub HttpListener captures the announce URL and asserts the port field) and `Desktop_AdvertiseTcpListenerToTrackers_DefaultIsOff` (back-compat default).

### 2. Pluggable piece-hash engine — GPU acceleration ready

New `IPieceHashEngine` interface with `Sha1`, `Sha256`, and `BatchSha256`. Default = `SystemCryptoPieceHashEngine` (System.Security.Cryptography, byte-identical to 3.1.x). Slot-in via `WebTorrentClientOptions.PieceHashEngine` and / or `WebTorrentClient.PieceHashEngine` property.

**Why pluggable:** verifying every piece of a 100 GB torrent is 25,000+ independent SHA-256 calls. Batching them through ILGPU on a desktop GPU (CUDA / OpenCL / WebGPU on browser) can be ~10-30× faster than sequential CPU. `BatchSha256(IReadOnlyList<ReadOnlyMemory<byte>>)` is the API that future GPU implementations will dispatch as one kernel batch. SpawnDev.WebTorrent intentionally does NOT take a dependency on SpawnDev.ILGPU - the GPU engine ships as a separate package (`SpawnDev.WebTorrent.GpuHash`, planned).

The v1 / Phase-1 piece-verification path (`Torrent.VerifyPieceHash` flat SHA-256 / SHA-1 case) routes through the engine. The v2 Merkle path still uses `MerkleHasher` directly - integration follows in a future cut.

Locked by `Desktop_PieceHashEngine_RoutesThroughCustomEngine` (counting-engine wrapper proves the slot-in works) and `Desktop_PieceHashEngine_DefaultsToSystemCrypto`.

### 3. Bandwidth policy

New `BandwidthPolicy` enum: `Unlimited` (default, -1 bytes/sec), `Conservative` (256 KiB/sec), `Metered` (64 KiB/sec), `SeedingDisabled` (0, paused), `Custom` (paired with explicit `UploadLimit`). Set via `WebTorrentClientOptions.BandwidthPolicy`; flip at runtime via `WebTorrentClient.ApplyBandwidthPolicy(policy)`.

```csharp
await using var client = new WebTorrentClient(new WebTorrentClientOptions
{
    BandwidthPolicy = BandwidthPolicy.Metered,   // 64 KiB/sec ceiling
});
// ...later, on a wired connection again:
client.ApplyBandwidthPolicy(BandwidthPolicy.Unlimited);
```

Explicit `UploadLimit >= 0` always wins over the policy - the policy is the convenience layer for callers who want to say "be reasonable on a metered connection" without picking a number. `BandwidthPolicy.AutoDetect()` exists today as a hook (returns `Unlimited` until platform-specific signals are wired up - WinRT `IsConnectionCostMetered`, browser `navigator.connection.saveData`, NetworkInterface heuristics).

Locked by `Desktop_BandwidthPolicy_AppliesToUploadRateLimiter`, `_ExplicitUploadLimitWins`, and `_ApplyAtRuntimeSwitchesRate`.

### 4. SipSorcery fork: `MediaStreamTrack.StreamStatus` public setter

The bundled SipSorcery fork's `MediaStreamTrack.StreamStatus` setter is widened from `internal` to `public`. Consumers can now flip direction post-construction (e.g. `RecvOnly` → `SendRecv` after a remote DTLS handshake completes) without reflection or track recreation. Strict superset of the upstream surface - existing `internal` callers continue to work, public callers see what was already there.

Logged in [`UPSTREAM_BACKLOG.md`](SpawnDev.RTC/Src/sipsorcery/UPSTREAM_BACKLOG.md) for eventual upstream PR. Locked by `MediaStreamTrack_StreamStatus_PublicSetterWorks` in `SpawnDev.RTC.DemoConsole.UnitTests.DesktopForkApiTests` (the test simply uses the setter from outside the SIPSorcery assembly - if visibility ever regresses to `internal`, the test stops compiling, which is the signal we want).

### Test summary

8 new PlaywrightMultiTest tests across the five surfaces. All shipped tests + interop matrix (qBittorrent live-swarm both directions, JS WebTorrent live-swarm via local SpawnDev.RTC tracker) green.

## 3.1.8 (2026-04-25)

### `TcpListenerService` wired into `WebTorrentClient` as a first-class API

Purely additive on top of 3.1.7 - no behavior change for existing consumers, no breaking changes.

**New API surface:**

- `WebTorrentClient.TcpListener` property (`TcpListenerService?`).
- `WebTorrentClient.EnsureTcpListenerAsync(port, address)` method - idempotent; mirrors the existing `EnsureDhtAsync` precedent.
- `WebTorrentClientOptions.TcpListenPort` (`int?`) - `null` = no listener (default, back-compat); `0` = kernel-assigned ephemeral port (read `client.TcpListener.LocalEndPoint.Port` back); `> 0` = bind a specific port.
- `WebTorrentClientOptions.TcpListenAddress` (`IPAddress?`) - defaults to `IPAddress.Any` so external peers can reach the listener; pass `IPAddress.Loopback` for localhost-only test harnesses.
- Constructor fires `EnsureTcpListenerAsync` fire-and-forget when `TcpListenPort` is set.
- `client.DisposeAsync` releases the listening socket so back-to-back tests don't collide on the same port.

```csharp
// One-liner for a seeder that accepts inbound mainline-client connections:
await using var client = new WebTorrentClient(new WebTorrentClientOptions
{
    TcpListenPort = 0,                   // ephemeral
    TcpListenAddress = IPAddress.Any,    // external-reachable
});
await client.EnsureTcpListenerAsync(0, IPAddress.Any);
int port = client.TcpListener!.LocalEndPoint.Port;
```

Mainline-client interop (qBittorrent, libtorrent, Transmission) unchanged - dial in by IP+port and the listener routes by info_hash to the matching torrent.

**New test:** `Desktop_TcpListenerOption_AcceptsInboundLeech` in PlaywrightMultiTest. Two clients on loopback, A seeds via the option, B leeches via direct `TcpPeer.ConnectAsync` to A's kernel-assigned port. Full 64 KiB SHA-256 byte-identical round-trip in ~10s with no peer-discovery sources enabled (deterministic - no public swarm dependency).

**Reverse-direction interop test** (`interop_test/qbittorrent_reverse_liveswarm.cs`) simplified to use the option - drops the manual `TcpListenerService` construction + dispose.

PlaywrightMultiTest full sweep: **951 pass / 0 fail / 16 skip** (+1 from 3.1.7 baseline for the new test). All three interop tests still PASS.

## 3.1.7 (2026-04-24)

### Two seeder peer-wire correctness fixes + new `TcpListenerService`

**1. `Wire._message` byte-stream corruption fix.**

The old code framed a length-prefixed wire message followed by payload bytes as TWO separate writes:

```csharp
// BROKEN
await _push(header);
await _push(data);
```

Two `_push` acquisitions of the underlying transport's send lock let two concurrent `_message` calls (e.g. four pipelined `SendPiece` responses to a leecher's request messages) interleave bytes on the wire: `header_A | header_B | data_A | data_B`. Mainline clients (qBittorrent, libtorrent) then failed SHA-1 verification on the scrambled blocks and dropped the connection after one good piece.

Fixed by building the full frame (header + payload) into a single buffer and issuing one `_push` call. Plus a `SemaphoreSlim(1, 1)` around `_push` itself for any future paths that send multiple buffers serially.

This is wire-level and benefits every transport - TCP AND WebRTC. Any consumer seeding to a pipelining leecher (the normal case in BitTorrent) avoids byte-stream corruption.

**Why latent for so long:** every prior live-swarm test had the SpawnDev.WebTorrent client as the LEECH, not the seed. Leechers send tiny `request` / `interested` / `cancel` messages, never concurrent payloads. The bug only surfaces when WE are seeding to a pipelining downloader.

**2. `TcpPeer.AttachAsync` drop-on-floor race.**

When `TcpListenerService` (new, see below) accepted an inbound connection with the BT handshake already kernel-buffered, the old single-method attach started the read loop synchronously inline. `NetworkStream.ReadAsync` resolved immediately with the buffered bytes, `EmitData` fired before the caller had wired up `OnData -> Wire.DataReceived`, and the handshake was lost.

Fixed by splitting:
- `AttachAsync` - configure the socket, fire `EmitConnect`, return.
- `StartReadLoop` - actually start reading.

`TcpListenerService` calls `AddPeer` between the two so the wire is constructed and `OnData` is wired before any inbound read fires.

**3. New `TcpListenerService`.**

Accepts inbound BitTorrent peer-wire connections, peeks the 68-byte BT handshake via `MSG_PEEK` (non-destructive kernel-buffer read), routes by info_hash to the matching torrent in the client, hands the still-unconsumed socket to a responder-mode `TcpPeer`. Closes the last open audit item in `PLAN-BEP52-External-Interop.md` Step 4 (reverse direction: seed-C# / leech-qBittorrent).

New `interop_test/qbittorrent_reverse_liveswarm.cs` drives the full live-swarm: SpawnDev.WebTorrent C# seeds, qBittorrent leeches via WebUI `addPeers` API pointing at our listener, 1 MiB hybrid torrent SHA-256 byte-identical end-to-end.

PlaywrightMultiTest full sweep: **950 pass / 0 fail / 16 skip** in 8m 7s. Zero regressions vs 3.1.6.

## 3.1.6 (2026-04-24)

### JS WebTorrent live-swarm interop PASSING

New `interop_test/js_webtorrent_liveswarm.cs` drives a real Node.js `webtorrent@^2` seeder (via `@roamhq/wrtc` - the maintained Node.js WebRTC polyfill) paired against SpawnDev.WebTorrent C# as the leech through a local `SpawnDev.RTC.ServerApp` WebSocket tracker subprocess: 1 MiB hybrid torrent, real WebRTC offer/answer exchange, SHA-256 byte-identical end-to-end. Closes the "Pure JS-WebTorrent live interop" audit gap in `PLAN-BEP52-External-Interop.md`.

### Carries the SpawnDev.RTC 1.1.6 tracker-signaling fixes

3.1.6 pulls in SpawnDev.RTC 1.1.6, which fixes two tracker-signaling bugs:

1. **`TypeInfoResolver`** explicitly set on `BinaryJsonSerializer` (client outbound) and `TrackerSignalingServer._readOpts` (server inbound) so announce serialization works under .NET 10 file-based `dotnet run script.cs` hosts and AOT/trimmed publishes (which disable reflection-based serialization by default). The `_ = _discovery.AnnounceAsync(...)` fire-and-forget in `Torrent.StartDiscovery` was silently swallowing the resulting `InvalidOperationException` on those hosts - clients never registered with any tracker.
2. **Empty-Origin bypass** on the `AllowedOrigins` allowlist - non-browser clients (desktop C# `ClientWebSocket`, Node.js `ws`, curl) don't send Origin and shouldn't be subject to a browser-origin-abuse gate. Browser-origin enforcement is unchanged.

See SpawnDev.RTC 1.1.6 CHANGELOG for the full root-cause write-up.

### Test infrastructure

- New `LocalTrackerFixture` in PlaywrightMultiTest: spins up an in-process `SpawnDev.RTC.Server` Kestrel host on a free TCP port, used by `Desktop_TwoClients_DiscoverViaTracker` and `Desktop_SeedAndAnnounce_TrackerConnects` (previously depended on hub.spawndev.com - CI-brittle).
- Sintel magnets in network / interop tests reduced to `tracker.openwebtorrent.com` only (hub doesn't host Sintel peers).
- `RetryCount = 2` on 7 live-public-swarm tests (`Network_*`, `Interop_LiveSwarm_Sintel_DownloadsPieces`, `Bep46_Loopback_*`, `UseExtension_RegistersAndCreatesExtension`, `Torrent_OnWire_FiresOnPeerConnect`).
- `Bep46_Loopback_*` ports randomized per invocation to avoid TIME_WAIT collisions on retry / cross-run reuse.
- Old `JsInteropTest.cs` + `js-interop/` script directory removed; superseded by the new `interop_test/js_webtorrent_liveswarm.cs` harness which uses `@roamhq/wrtc` and a local tracker.
- SpawnDev.UnitTesting bumped 2.5.0 → 2.5.2 across the solution (for the new `RetryCount` attribute).

PlaywrightMultiTest full sweep: **950 pass / 0 fail / 16 skip** in 7m 43s (was 477 / 5 / 6 on 3.1.5).

## 3.1.3-rc.26 (2026-04-24)

### BEP 44/46 server-side completeness

- `DhtDiscovery.HandleQuery` now dispatches BEP 44 `get` and `put` queries via new `OnGetQuery` / `OnPutQuery` events. `DhtMutableItems` wires those events to a local `_storedItems` cache: verifies Ed25519 signatures on inbound puts (rejects forgeries), serves stored values on subsequent gets. Previously SpawnDev.WebTorrent could only be a BEP 44 client, never a server, so mutable items never propagated in small swarms.
- `DhtMutableItems.PublishAsync` now self-stores so a subscriber querying the publisher directly is served the value (required when the publisher is one of the K closest nodes to the target).
- `DhtMutableItems.SubscribeAsync` bypasses the cache short-circuit - keeps polling for newer sequences instead of returning the first cached value forever.
- BEP 5 learn-from-query: `DhtDiscovery.HandleQuery` now adds the querier's NodeId to the routing table (previously only query responses populated the table). Fixes small-swarm / bootstrap scenarios.
- `Ed25519Signer.VerifyAsync` now accepts raw 32-byte BEP 44 wire-format pubkeys and wraps them in SPKI internally. Previously verify silently failed on every incoming put because `ImportEd25519Key` expects SPKI, not raw bytes. **Real production-path bug, not a test-only issue** — any incoming signed mutable item was rejected.
- New public helpers: `DhtDiscovery.FindNodeAsync(endpoint)` + `PingAsync(endpoint)` for manual-bootstrap / LAN-discovery / unit-test scenarios. New public `BuildGetResponse(txId, nodeId, value, seq, signature, publicKey)` for custom get-query handlers.
- 2 new real-P2P loopback tests: `Bep46_Loopback_PublishSubscribe_DeliversValue` (~5s) + `Bep46_Loopback_Republish_BumpsSequence` (~14s). Two in-process `DhtDiscovery` instances on loopback UDP exercise the full BEP 44/46 round-trip; the first test is the first end-to-end proof the network path works (existing tests stubbed delivery with `NotifyMutableUpdate`).

SpawnDev.WebTorrent is now among the very few BitTorrent clients with a genuinely working BEP 46 implementation - libtorrent / qBittorrent / Transmission / Deluge / WebTorrent-JS all skip BEP 46 first-class (only RangerMauve's `mutable-webtorrent` JS library ships it).

## 3.1.3-rc.23 - rc.25 (2026-04-24)

### Pure-v2 feature parity across UI + streaming + HTTP browser

- **rc.23**: Pure-v2 torrents now work end-to-end through the service-worker media streaming path and the desktop `TorrentHttpServer` file browser. `ServiceWorkerStreamHandler.GetStreamUrl` was emitting `/webtorrent/{InfoHashHex}/{fileIdx}` which collapses to `/webtorrent//{fileIdx}` for pure-v2 (empty v1 InfoHash). Fixed to use `WireInfoHashHex` (first 20 bytes of v2 hash for pure-v2, v1 hash otherwise). `WebTorrentClient.HandleStreamRequest`'s lookup switched to match `WireInfoHashHex` case-insensitively.
- **rc.24**: Dep-bump `SpawnDev.RTC` rc.3 → rc.6 (transitively: PerfectNegotiator W3C glare-free renegotiation helper; BrowserRTCSctpTransport live JSRef reads; race fix). No WebTorrent source changes.
- **rc.25**: `Torrent.DisplayNameShort` narrow-cell helper (Name → first 12 chars of WireInfoHashHex → "unknown"). Blazor demo switches from an inline 3-level ternary to `@torrent.DisplayNameShort`.

## 3.1.3-rc.20 - rc.22 (2026-04-24)

### Pure-v2 in-memory dedup, OPFS persistence, and demo UI polish

- **rc.20**: Duplicate check in `WebTorrentClient.Add(magnet)` / `Add(bytes)` / `SeedFromMetadataAsync` now uses `WireInfoHashHex` instead of raw `InfoHash`. Two calls with the same pure-v2 magnet or bytes previously created two separate Torrent entries (v1 InfoHash is empty for pure-v2 so the dedup check matched everything to everything). Plus `RemoveAsync(string)` and `RemoveWithDataAsync(string)` now delegate to `Get(string)` so callers can remove by v1, full v2, or wire-truncated hash.
- **rc.21**: Pure-v2 OPFS persistence. `Torrent.PersistMetadataAsync` / `PersistStateAsync` / the chunk-store path + `WebTorrentClient.RestoreFromStorageAsync` / `RemoveAsync(Torrent)` / `RemoveWithDataAsync(Torrent)` all key on `WireInfoHashHex` now. Pure-v2 torrents survive page reloads with pieces under `webtorrent/<v2-prefix>/` and metadata at `webtorrent/_state/<v2-prefix>.torrent`. v1-only / hybrid paths unchanged - byte-compatible with existing OPFS data. New `TorrentMetadata.WireInfoHashHex` computed property.
- **rc.22**: `Torrent.DisplayName` helper (Name → WireInfoHashHex → "unknown") so UI code can consume directly without `??` chains that silently miss pure-v2 torrents (`??` only triggers on null, not empty). Blazor + WPF demos updated. Blazor details pane now renders both `Info Hash` (v1) and `V2 Info Hash` (BEP 52) rows conditional on which hashes the torrent has.

## 3.1.3-rc.13 - rc.19 (2026-04-23 / 2026-04-24)

### Pure-v2 tracker + wire + ut_metadata + phantom-wire handshake fix

- **rc.13**: Pure-v2 tracker + wire handshake support (`Torrent.WireInfoHashHex` returns first 20 bytes of v2 SHA-256 for pure-v2 torrents, libtorrent / qBittorrent / rqbit convention). Removes the `NotSupportedException` on `magnet:?xt=urn:btmh:` magnets. `WebTorrentClient.Get(hash)` matches v1 / full v2 / wire-truncated forms. `TorrentCreator.CreateFromMultipleStreamsAsync` streaming multi-file creator (bounded memory for multi-GB HF model shards).
- **rc.14**: ut_metadata BEP 9 extension v2 variant - advertises `metadata_version: 2` in the BEP 10 extended handshake, SHA-256 verifies against the full v2 hash on receipt. Hybrid + v1-only stay on the v1 path unchanged.
- **rc.15**: Diagnostic build for Geordi's rc.12 two-popup mystery. `RtcPeer.OnDataChannel` responder path logs the ChannelName after assignment; `Torrent.OnHandshake` duplicate branch dumps full Wires state (all PeerIds + matching `_peers` + ChannelNames) before the tiebreaker decision.
- **rc.16**: `TorrentCreator.CreateFromMultipleStreamsAsync` now supports `Hybrid=true`. Single-pass streaming feeds each read to both the v2 IncrementalMerkleHasher AND the v1 SHA-1 piece buffer. End-of-file emits a zero-padded v1 piece for non-last files (matching pad-file-filled virtual stream) and a genuine partial piece for the last. Byte-identical to the in-memory BuildHybridMultiFile path.
- **rc.17**: Multi-tracker failover resilience. `Discovery.AnnounceAsync` isolates per-tracker failures - one unreachable WSS host / HTTP 5xx / UDP timeout no longer cancels the aggregate `Task.WhenAll`. Errors surface via `OnWarning`. Closes Gap 6 of Geordi's P2P audit on the WebTorrent side.
- **rc.18**: `WebTorrentClient.Add` wires the ut_metadata factory into v2 mode automatically when the magnet is pure-v2. New `TorrentParser.ParseInfoDictV2(bytes, expectedV2InfoHash)` helper.
- **rc.19**: Phantom-wire filter on the duplicate-peer tiebreaker. Geordi's rc.15 DUP-DIAG output identified orphan Wires entries from destroy-race as the two-popup peerCount=0 root cause. rc.19 filter requires `!w.Destroyed` AND a live backing peer in `_peers`. Closes the multi-iteration (rc.10 → rc.12 → rc.15 → rc.19) paired-debug effort with Geordi; verified GREEN by Geordi in 9s end-to-end via `WasmP2PBrowserTests.ComputeSwarm_Benchmark_RoundTrips_BetweenTwoPopups`.

## 3.1.3-rc.3 - rc.12 (2026-04-23)

- **rc.12**: Duplicate-peer tiebreaker on WebRTC channel Label (cross-side-stable). Replaces the rc.10-11 newcomer/existing axis which was per-side timing-dependent.
- **rc.11**: `RtcPeer` deferred `EmitConnect` when the data channel is already open at subscribe time (responder race).
- **rc.10**: First iteration of the duplicate-peer handshake tiebreaker (superseded by rc.12's correct axis).
- **rc.4**: `RtcPeer.PeerConnection` public getter - unblocked Geordi's MaxBurst consumer path for 10 MB WebRTC dispatch.
- **rc.3**: Dep-bump `SpawnDev.RTC` 1.1.3-rc.1 → 1.1.3-rc.2 (SCTP MaxBurst tunables).

## 3.1.3-rc.2 (2026-04-23)

### Pure-v2 multi-file download support

- **TorrentParser** now walks the whole v2 file tree and flattens each file's piece-layer hashes into `PieceHashes` in file-tree order. Previously only `FileRoots[0]`'s piece layer was emitted, leaving `_hashes[globalIndex]` wrong (or out of range) for any piece belonging to a file past the first. A pure-v2 multi-file torrent created by libtorrent or any external v2-first creator can now verify past file 0.
- **Per-file offsets** are now in the PADDED virtual stream — each file starts on a piece boundary with implicit zero-padding from the previous file's tail, per BEP 52 §"File tree". `TorrentFileInfo.Offset` reflects the virtual layout so the global-piece-index addressing used by BEP 3 wire request/piece messages is well-defined.
- **Per-piece length array** (`Torrent._pieceLengths[]`) replaces the old "every piece is `PieceLength` except the last" assumption. For pure-v2 multi-file, each file's last piece is `file.Length % PieceLength` bytes long; pieces straddling a file-end boundary are sized correctly so `Piece.Flush()` returns the right length and `VerifyPieceHash` hands an appropriately-short buffer to `MerkleHasher.ComputePieceLayer` (which handles leaf-level zero-padding internally).
- **TorrentCreator** (`BuildV2MultiFile`) now sorts input files by path into BEP 52 file-tree walk order before building per-file structures. Flat `PieceHashes` sequence matches what a parse round-trip produces.
- New NUnit test `VerifyPieceHashTests.V2_PureMultiFile_AllPiecesVerify_PastFile0`: creates a 3-file pure-v2 torrent (with partial last pieces on files 2 + 3), parses round-trip, walks every file's pieces and asserts `VerifyPieceHash(globalIdx, piece)` succeeds for all of them. Passes in 22ms. Mirror browser test `Bep52_PureV2MultiFile_AllPiecesVerify_PastFile0` added to the cross-platform suite.
- Existing test `TorrentCreatorV2MultiFileTests.MultiFile_V2_FlatFiles_ProducesFileTreeWithMultipleLeaves` updated: the second file's offset now asserts against the PADDED value (16384 instead of 500) since BEP 52 requires that layout for multi-file v2.
- Full NUnit regression: **256/0/0 in 5s** (from 255, +1 new test, 0 regressions).

### Wire._message + Rechoke timer hardening (concurrent work by Geordi's session)

- `Wire._message` now issues one `_push` per logical Wire message instead of two (header + data). Each BEP 10 extension message previously became two separate SCTP user messages on the WebRTC data channel; SCTP paced each independently, which stacked on top of SCTP `MAX_BURST` / `BURST_PERIOD` rate limiting and bottlenecked SpawnDev.ILGPU.P2P multi-MB tensor transfers at ~100 KB/s end-to-end despite the underlying pipe sustaining 5.4 MB/s on single-send payloads (see 3.1.3-rc.1 SctpDataSender fix).
- Hardens `Torrent.DisposeAsync` against late-firing Rechoke timer callbacks by using `Timer.DisposeAsync` to drain in-flight work, plus a defensive null filter + try/catch inside the callback.

## 3.1.3-rc.1 (2026-04-23)

### Dep-bump: SCTP sender throughput fix (via SpawnDev.RTC 1.1.3-rc.1)

- Dep-bump to `SpawnDev.RTC 1.1.3-rc.1` which transitively picks up `SpawnDev.SIPSorcery 10.0.5-rc.1` and its `SctpDataSender` lost-wakeup fix. **60x on the zero-RTT synthetic benchmark** (89.8 KB/s → 5.4 MB/s). **Real-world end-to-end throughput stays bounded by `MAX_BURST × MTU / RTT`** (~186 KB/s on loopback) until `MAX_BURST` is tunable — Geordi re-measured ~0.15–0.19 MB/s regardless of buffer size through a real DesktopRTCPeerConnection. The fix is correct; the headline 60x number only manifests when SACK RTT is effectively zero. See `SpawnDev.RTC/Docs/sctp-tuning.md` for the full analysis.
- No SpawnDev.WebTorrent source changes. Pure dep refresh.
- Full NUnit regression: **255/0/0 in 5s** (same as 3.1.2 stable since the WebTorrent library itself didn't change).
- Intended for SpawnDev.ILGPU.P2P to consume. Unblocks multi-MB tensor transfers over WebRTC data channels.

## 3.1.2 (2026-04-22 stable)

### BEP 52 v2 complete: peer-wire extension + Torrent integration + browser coverage

- **BEP 52 (BitTorrent v2) is feature-complete.** Merkle-tree piece verification, 16 KiB leaves with per-level pad-hash propagation, per-file Merkle roots, piece layers, SHA-256 info hash, `urn:btmh:` magnet URIs, hybrid v1+v2 info dicts, and the full peer-wire extension (messages 21 `hash_request` / 22 `hashes` / 23 `hash_reject`). See `Docs/bep52.md` for the walkthrough.
- Peer-wire state machine: `V2HashRequestCoordinator` allocated per v2 torrent, correlates outbound `hash_request` to inbound `hashes` on any connected wire (per-torrent, not per-wire). Handles timeout, cancellation, duplicate-key rejection, cryptographic verification, hash_reject as `HashRejectedException`.
- Seed path: `Torrent.OnV2HashRequest` uses `MerkleProofBuilder` to emit `hashes` payload from our `PieceLayers` dict, with self-check that the emitted proof re-climbs to the advertised pieces_root before transmission.
- Client path: `Torrent.RequestV2HashesAsync(req, ct, wire?)` routes through the coordinator + a picked peer Wire's `SendHashRequest`.
- Critical correctness: `Torrent.VerifyPieceHash` now branches on `MetaVersion`. v2 torrents verify against the Merkle piece-layer root (not a flat SHA-256 of the piece bytes) — this was a latent bug where large-piece-size v2 torrents would always mismatch. Caught and fixed before any user impact.
- Streaming hybrid single-file creation (`CreateHybridSingleFileFromStreamAsync`) for multi-GiB torrents in bounded memory. Multi-file hybrid inserts spec-correct pad files (`attr="p"`, `path=[".pad","N"]`).
- HuggingFaceProxy cutover to `Hybrid = true` by default. Every HF model torrent now carries both v1 SHA-1 and v2 SHA-256 infohashes.
- Cross-platform browser coverage via `WebTorrentTestBase.Bep52V2Tests.cs` — 16 tests × 2 projects through PlaywrightMultiTest. Peer-wire mirror added in the final step for 10 more browser-covered tests.
- **Test totals:** NUnit desktop 255/0/0 in 5s (from 68 pre-Phase-2 baseline + 187 new BEP 52 tests). Zero regressions on the v1 path anywhere.
- Full BEP coverage matrix: **19 BEPs** (added BEP 52). See `Docs/bep-support.md`.

### Contributing fork fixes (shipped in this version's transitive deps)

- SIPSorcery fork: `SortMediaCapability` priority-track inverted ternary fixed (upstream PR [sipsorcery-org/sipsorcery#1558](https://github.com/sipsorcery-org/sipsorcery/pull/1558)). Two peers with identical multi-codec audio lists now agree on a single negotiated format, instead of one side seeing PCMU and the other seeing Opus.

## 3.1.1 (2026-04-22)

### Packaging fix for CI / GitHub Pages consumers

- Dep-bump to `SpawnDev.RTC 1.1.1` (was `1.1.0`, which declared a dep on the un-published `SIPSorcery 10.0.4-pre` fork ID and failed to restore in external builds).
- `SpawnDev.RTC` is now a `PackageReference` (previously `ProjectReference`) so standalone WebTorrent checkouts build without the sibling RTC repo.
- `SpawnDev.WebTorrent.Server` reference to `SpawnDev.RTC.Server` similarly swapped from `ProjectReference` to `PackageReference`.
- No code changes from 3.1.0.

## 3.1.0 (2026-04-22 stable)

### Renamed fork consumption + tracker-signaling flow

- First stable cut after the WebTorrent 3.x restructure where the tracker moved to `SpawnDev.RTC.Server`. WebTorrent.Server is now web-seed-only.
- Captain manually verified bidirectional JS WebTorrent interop through hub.spawndev.com: JS seeder → JS downloader, AND JS seeder → SpawnDev.WebTorrent C# downloader. Both complete.
- Full PlaywrightMultiTest regression: 408/0/13 at this cut.

### Earlier 3.0.x development

- See git history for pre-stable 3.0.0-rc.* and 3.0.1-rc.* milestones (BEP 52 Phase 1 foundation, streaming piece flush, service worker range streaming, OPFS persistence, etc.).
