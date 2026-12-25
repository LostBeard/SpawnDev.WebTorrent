// Generates three .torrent files for manual qBittorrent interop:
//   - spawndev_v1.torrent   (v1-only, SHA-1 piece hashes)
//   - spawndev_v2.torrent   (pure v2, BEP 52 Merkle only)
//   - spawndev_hybrid.torrent (v1+v2 hybrid)
// plus a shared data file (`payload.bin`, 1 MiB and 12,345 bytes, deterministic).
//
// What to check in qBittorrent after loading each:
//   1. File opens without error.
//   2. Info Hash v1 (spawndev_v1 + spawndev_hybrid): matches the SHA1 printed by this script.
//   3. Info Hash v2 (spawndev_v2 + spawndev_hybrid): matches the SHA256 printed by this script.
//   4. File size / piece count / piece length match the printed manifest.
//   5. Add payload.bin to the same folder and verify qBittorrent piece-hashes it clean
//      (Force Recheck → 100% after recheck; no pieces marked bad).
//
// Run in this folder: dotnet run gen_qbittorrent_test.cs

#:project ../SpawnDev.WebTorrent/SpawnDev.WebTorrent.csproj

using SpawnDev.WebTorrent;

var outDir = Path.Combine(Directory.GetCurrentDirectory(), "output"); // where the other scripts here look for it
Directory.CreateDirectory(outDir);

// Deterministic payload so qBittorrent can hash-verify against our printed hashes. Not a round size: with exactly 1 MiB the v2 hashes were right
// although the end of a file was hashed wrongly (fixed in 4.2.28).
var rng = new Random(0x5E3DC0DE);
var payload = new byte[1024 * 1024 + 12_345];
rng.NextBytes(payload);
File.WriteAllBytes(Path.Combine(outDir, "payload.bin"), payload);

var trackers = new[]
{
    "wss://tracker.openwebtorrent.com",
    "wss://hub.spawndev.com:44365/announce",
};

// v1-only: classic SHA-1 piece hashes.
{
    var (bytes, meta) = TorrentCreator.CreateFromBytes("payload.bin", payload,
        new TorrentCreatorOptions
        {
            PieceLength = 65536,
            Trackers = trackers,
            HashAlgorithm = "SHA-1",
            Comment = "SpawnDev.WebTorrent v1 interop test",
        });
    File.WriteAllBytes(Path.Combine(outDir, "spawndev_v1.torrent"), bytes);
    Console.WriteLine($"spawndev_v1.torrent: v1={meta.InfoHash}, pieces={meta.PieceCount}, pieceLen={meta.PieceLength}, totalLen={meta.TotalLength}");
}

// Pure v2: BEP 52 Merkle only, no v1 piece list.
{
    var (bytes, meta) = TorrentCreator.CreateFromBytes("payload.bin", payload,
        new TorrentCreatorOptions
        {
            PieceLength = 65536,
            Trackers = trackers,
            MetaVersion = 2,
            Hybrid = false,
            Comment = "SpawnDev.WebTorrent pure-v2 interop test",
        });
    File.WriteAllBytes(Path.Combine(outDir, "spawndev_v2.torrent"), bytes);
    Console.WriteLine($"spawndev_v2.torrent: v2={meta.V2InfoHash}, pieces={meta.PieceCount}, pieceLen={meta.PieceLength}, totalLen={meta.TotalLength}");
}

// Hybrid v1+v2: both in one info dict.
{
    var (bytes, meta) = TorrentCreator.CreateFromBytes("payload.bin", payload,
        new TorrentCreatorOptions
        {
            PieceLength = 65536,
            Trackers = trackers,
            MetaVersion = 2,
            Hybrid = true,
            Comment = "SpawnDev.WebTorrent hybrid v1+v2 interop test",
        });
    File.WriteAllBytes(Path.Combine(outDir, "spawndev_hybrid.torrent"), bytes);
    Console.WriteLine($"spawndev_hybrid.torrent: v1={meta.InfoHash}, v2={meta.V2InfoHash}, pieces={meta.PieceCount}, pieceLen={meta.PieceLength}, totalLen={meta.TotalLength}");
}

Console.WriteLine($"\nAll output written to: {outDir}");
Console.WriteLine("payload.bin: 1060921 bytes, deterministic (seed=0x5E3DC0DE)");
