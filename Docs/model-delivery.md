# Model delivery: models.spawndev.com + WebTorrent

How SpawnDev projects deliver large model files to browsers and desktops, and how to do the same with your own files.

## The pieces

| Piece | What it does |
|---|---|
| `https://models.spawndev.com` | Static file host (Cloudflare R2, free egress). Same layout as Hugging Face: `/<org>/<repo>/resolve/main/<file>`. Byte ranges work (206), CORS is open. |
| `<file>.torrent` beside each file | A BEP 52 hybrid torrent (v1 SHA-1 pieces + v2 SHA-256 Merkle tree) whose web seeds are the models.spawndev.com file URL, then the `huggingface.co` resolve URL. Not every file has one: so far only those of `Xenova/distilgpt2`. For any other file, add the file URL itself (`client.AddAsync(url)`), or make a torrent as shown below. |
| `wss://hub.spawndev.com:44365/announce` | The WebTorrent tracker (with STUN on 3478 and tracker-issued TURN credentials), so browsers that hold a model find each other. |

Before 2026-12-15 the hub also proxied Hugging Face (`/hf/`, `/magnet/`, `/torrent/`, `/ollama/`, `/src`) and generated each `.torrent`
on the first request. That proxy is retired: its old paths answer a 307 to models.spawndev.com when the file is mirrored there, and
410 Gone otherwise (counts at `https://hub.spawndev.com:44365/deprecated-stats`).

The torrents of `Xenova/distilgpt2` were made again with SpawnDev.WebTorrent 4.2.28 and replaced on 2026-12-27: the v2 half of the
earlier ones (and of those the hub generated) was wrong. The model files are the same, the info-hashes are new, so a copy cached
under an old info-hash is not found under the new one. Versions before 4.2.28 cannot finish the new torrents; use 4.2.28 or later.

## Download a model peer to peer

Plain HTTP works on its own: `https://models.spawndev.com/<org>/<repo>/resolve/main/<file>` with Range requests. To share the load
between users, add the torrent: every browser that downloads the model also serves it to the next, and the web seed fills whatever
peers cannot.

```csharp
// Fetch the .torrent (small) and add it. Its web seeds already point at models.spawndev.com.
var url = "https://models.spawndev.com/Xenova/distilgpt2/resolve/main/onnx/decoder_model.onnx";
var torrentBytes = await http.GetByteArrayAsync(url + ".torrent");
var torrent = client.Add(torrentBytes);                                       // downloads the whole file in the background
// var torrent = client.Add(torrentBytes, new AddTorrentOptions { Deselect = true });  // or: fetch only what reads touch
var bytes = await torrent.Files[0].ReadAsync(0, 4096);                        // a read's pieces are fetched first
```

Or as a magnet, which resolves metadata from the `.torrent` URL with no peers needed (`xs=`, exact source):

```
magnet:?xt=urn:btih:<v1 info-hash>&xt=urn:btmh:1220<v2 info-hash>&dn=<file name>
       &xs=<file URL>.torrent&ws=<file URL>&tr=wss%3A%2F%2Fhub.spawndev.com%3A44365%2Fannounce
```

The info-hashes are in the repo's `mirror-manifest.json` under `"torrents"`. `SpawnDev.ILGPU.ML.WebTorrent`'s `HubModelStream`
(1.0.8+) builds exactly this magnet.

## Torrents for your own files

`TorrentCreator.CreateFromUrlAsync(url, options)` streams any HTTP(S) file and hashes it in bounded memory (one piece buffer plus the
incremental Merkle state); the URL becomes the torrent's web seed. The options models.spawndev.com uses:

```csharp
var (torrentBytes, metadata) = await TorrentCreator.CreateFromUrlAsync(url, new TorrentCreatorOptions
{
    MetaVersion = 2, Hybrid = true,                                  // v1 + v2: readable by every BitTorrent client
    PieceLength = size >= 64L << 20 ? 4 << 20 : size >= 16L << 20 ? 2 << 20 : size >= 4L << 20 ? 1 << 20 : 0,  // 0 = automatic
    Trackers = new[] { "wss://hub.spawndev.com:44365/announce" },
    WebSeeds = new[] { url },                                        // the exact file URL (BEP 19)
});
```

Larger pieces for larger files mean fewer web-seed Range requests (one per piece). The mirror's own tool is
`models.spawndev.com/tools/make_torrents.cs`.
