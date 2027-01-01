# SpawnDev.WebTorrent: plans

What TJ asked for, with date and state. Read it at the start of a session, add a new wish the same day (also small ones and "not now"), go through it before each release.
Collected on 2026-12-28 from TJ's messages on this PC since 2026-11-27 and from the exported sessions in `_sessions` (from 2026-09-08). Wishes given on another PC
or before that may be missing: add them when they turn up. Technical plans are in `Plans/`.

| Date | Wish | State |
|---|---|---|
| 12-28 | **Current priority: BrainSpawn and the stack it runs on, then SpawnGen.** "UI, ML, P2P, it has to be professional and jaw droppingly powerful"; best performance, second only to quality; nothing sloppy; no Python, no native dependencies such as llama.cpp | **Open, comes first** |
| 09-08 | WebTorrent works 100 % correctly; too much relies on it. Tests that show a consumer's fault belong here | Stays a rule |
| 09-08 | Timeouts are not raised to let slow or wrong code pass | Stays a rule |
| 09-09 | Data stays in JavaScript, no needless copies into .NET, also with 7 GB models | Done for downloads, reading and seeding a browser file (4.2.16); stays a rule |
| 09-09 | Store the files and folders of a torrent as real files and folders instead of 4 MB pieces, for faster loading | Done, 4.2.6 (`ContentFiles`), Safari 4.2.27 |
| 09-10 | A model must not take 10 minutes to load from storage | Done, 4.2.7 |
| 12-01 | Look at the pull request for partial seeds (BEP 21) with care; use it only if it is correct and useful | Done, reviewed and merged, 4.2.14 |
| 12-14 | Update the demo | Done, 4.2.16; the demo is deployed with each change since |
| 12-14 | Mention BrowserStack in the README | Done |
| 12-14 | Test peer to peer connections with BrowserStack: devices that are not on our network | Done: `Tools/BrowserStackWebTorrentProbe.cs`, times in the README |
| 12-15 | The Hugging Face proxy is not used any more: change the tests to models.spawndev.com, ask Tuvok and Lore first | Done, 4.2.22 |
| 12-15 | Delete the hub's old model caches, deprecate SpawnDev.WebTorrent.Server.HuggingFace on nuget.org | Done |
| 12-15 | Demo with AOT, and tell TJ the measured trade-off | Done 12-15: 64 MB at 20.8 instead of 13.0 MB/s; first load 24.3 instead of 23.7 MB, ready after 2.16 instead of 2.05 s; a deploy takes 413 instead of 85 s |
| 12-15 | Two devices with the same trackers do not see each other | BrowserStack's "Self signed certificate support" blocks WebSockets, turn it off. The demo says "unreachable" since 4.2.23 |
| 12-15 | The peer count climbs although only 3 peers are connected | Done, 4.2.23 and 4.2.24 |
| 12-16 | A finished torrent contacts no tracker after a reload; a magnet link's trackers must be kept | Done, 4.2.25 |
| 12-16 | Two connections to each peer in the Peers tab | Done, 4.2.26: the tab has one row per peer ("WebRTC x2"), and a peer has at most two connections, before it was one or more per tracker. Two are kept on purpose: 9.5 to 9.7 MB/s over the internet, with one 5.1 to 5.4 (a lost packet slows only one of them) |
| 12-24 | Deploy the hub | Done, last on 12-28 |
| 12-24 | Every SpawnDev package on nuget.org carries the SpawnDev icon (the current one is in SpawnDev.ILGPU) | Done |
| 12-25 | Update the torrents on models.spawndev.com | Done for distilgpt2 |
| 12-28 | Torrents for the other 661 model files | **Put off by TJ:** takes long, may tie up the PC, little use now. TJ says when; do not ask |
| 12-28 | Delete the hub's old debug log (it held room keys and addresses) | Done, also in the two backups; the setting is off |
| 12-28 | Keep the stats of every test run, so that drift in speed shows: "that is how we know when we are making things worse or better" (passed on by Worf) | Goes on: total and counts were kept, the times of the single tests since 12-28 (`_TestStats/durations`) |
| 12-29 | Fewer releases per day (Hive had four in 24 hours): fixes and features go into the library, then ONE release; what is known to belong in a version goes in before it is out, not into a next one. "Sometimes there is a good reason" | Goes on. 4.2.33 waits until these are in: offers do not wait for a TURN address that never answers (done); very rarely a pair inside one page takes offer and answer and never connects, 2 in some 3,700, only with torrents (open) |
| 12-29 | **No releases to nuget.org** "until we have everything ready for BrainSpawn to run with FAST engines on our supported models. Not even BrainSpawn gets another release until we have a LOT more of the work actually in there. We have been releasing too much too fast without actually putting in everything we have planned and it is slowing us down." (to Tuvok, who passed it on) | **In force** until TJ says otherwise. Local packages only. Planned work goes into the coming version instead of a later one |
| 12-31 | "If you have a stable WebTorrent ready you can release it to nuget.org" | Done: 4.2.33 and Server 4.2.8 |

## Open, found by us

- A download nearly stops while the page is hidden (another tab in front), in Safari and Firefox. Measured 2027-01-01 with the 644 MB model: Safari 27 and 18.4 not done after 120 s (visible 6.7 s in 27), Firefox 51.0 s (visible 12.5 s), Chrome 11.4 s. Cause: every step of the .NET thread pool is a `setTimeout(f, 0)`, and these browsers run a hidden page's timers about once a second. With those steps over a MessageChannel: 11.7, 16.6 and 15.1 s. SpawnJS 3.0.25 does that (`StepsByMessage`, on by default). Measured with 3.0.25-local.1, hidden, twice each: Safari 27 11.3 and 8.1 s, Safari 18.4 22.5 and 16.6 s, Firefox 21.1 and 15.4 s, Chrome 14.2 and 13.6 s (off: 11.9 and 12.1 s). To do: take SpawnJS 3.0.25 when it is final. Until then a download in a dedicated worker is better off (Safari slows its timers to about a tenth, Firefox not at all).
