using System.Security.Cryptography;
using System.Text;
using SpawnDev.WebTorrent.Bencode;

namespace SpawnDev.WebTorrent;

/// <summary>
/// Parses .torrent files (bencoded dictionaries) into TorrentMetadata.
/// Adapted from original TorrentParser.cs to match our rewrite's type system.
/// </summary>
public static class TorrentParser
{
    /// <summary>Parses a .torrent file.</summary>
    /// <exception cref="InvalidOperationException">It is not a usable torrent. That includes a v2-only one whose piece layers are missing or do not
    /// lead to the roots of the files: they are not covered by the info hash.</exception>
    public static TorrentMetadata Parse(byte[] torrentBytes) => Parse(torrentBytes, infoDictOnly: false);

    private static TorrentMetadata Parse(byte[] torrentBytes, bool infoDictOnly)
    {
        var (dict, rawKeys, _) = BencodeDecoder.DecodeDictionaryWithRawKeys(torrentBytes, 0, "info", "piece layers");
        var metadata = new TorrentMetadata();

        // Announce
        if (dict.TryGetValue("announce", out var announce) && announce is byte[] announceBytes)
            metadata.AnnounceUrls = new[] { Encoding.UTF8.GetString(announceBytes) };

        // Announce-list (tiered)
        if (dict.TryGetValue("announce-list", out var announceList) && announceList is List<object> tiers)
        {
            var urls = new List<string>();
            foreach (var tier in tiers)
            {
                if (tier is List<object> tierUrls)
                    urls.AddRange(tierUrls.OfType<byte[]>().Select(u => Encoding.UTF8.GetString(u)));
            }
            if (urls.Count > 0)
                metadata.AnnounceUrls = urls.ToArray();
        }

        // Web seeds - BEP 19 (url-list)
        if (dict.TryGetValue("url-list", out var urlList))
        {
            if (urlList is List<object> urls)
                metadata.UrlList = urls.OfType<byte[]>().Select(u => Encoding.UTF8.GetString(u)).ToArray();
            else if (urlList is byte[] singleUrl)
                metadata.UrlList = new[] { Encoding.UTF8.GetString(singleUrl) };
        }

        // HTTP seeds - BEP 17 Hoffman-style (httpseeds)
        if (dict.TryGetValue("httpseeds", out var httpSeeds))
        {
            if (httpSeeds is List<object> seeds)
                metadata.HttpSeeds = seeds.OfType<byte[]>().Select(u => Encoding.UTF8.GetString(u)).ToArray();
            else if (httpSeeds is byte[] singleSeed)
                metadata.HttpSeeds = new[] { Encoding.UTF8.GetString(singleSeed) };
        }

        // Info dictionary
        if (!dict.TryGetValue("info", out var infoObj) || infoObj is not Dictionary<string, object> info)
            throw new InvalidOperationException("Missing or invalid 'info' dictionary");

        // BEP 52 v2 detection: info dict has a "meta version" key with value 2.
        // Hybrid torrents also carry this (alongside the v1 "pieces" key); v2-only torrents
        // do not. Detecting here lets later parsing decide which shape to read.
        bool isV2 = info.TryGetValue("meta version", out var metaVer) && metaVer is long mv && mv == 2;
        if (isV2) metadata.MetaVersion = 2;

        // Compute info hash(es) from raw bytes. v1 = SHA-1, v2 = SHA-256. Hybrid torrents get
        // both populated; v2-only torrents leave InfoHash empty.
        if (rawKeys.TryGetValue("info", out var infoRaw))
        {
            var infoBytes = new byte[infoRaw.length];
            Array.Copy(torrentBytes, infoRaw.offset, infoBytes, 0, infoRaw.length);
            metadata.InfoDictBytes = infoBytes;
            if (isV2)
            {
                metadata.V2InfoHash = Convert.ToHexString(SHA256.HashData(infoBytes)).ToLowerInvariant();
            }
            // v1 info hash is meaningful whenever the info dict carries a "pieces" key (v1 or
            // hybrid torrents). Pure v2 torrents skip it - an SHA-1 of a v2 info dict is not
            // the v1 infohash of anything and would be misleading to surface.
            if (info.ContainsKey("pieces"))
            {
                metadata.InfoHash = Convert.ToHexString(SHA1.HashData(infoBytes)).ToLowerInvariant();
            }
        }

        // Name
        if (info.TryGetValue("name", out var name) && name is byte[] nameBytes)
            metadata.Name = Encoding.UTF8.GetString(nameBytes);

        // Piece length
        if (info.TryGetValue("piece length", out var pieceLen) && pieceLen is long pl)
            metadata.PieceLength = (int)pl;

        // Private
        if (info.TryGetValue("private", out var priv) && priv is long privVal)
            metadata.IsPrivate = privVal != 0;

        // Total length (for hash size auto-detection)
        long totalLength = 0;
        if (info.TryGetValue("length", out var lengthVal) && lengthVal is long singleLen)
            totalLength = singleLen;
        else if (info.TryGetValue("files", out var filesVal) && filesVal is List<object> filesList)
            totalLength = filesList.OfType<Dictionary<string, object>>()
                .Sum(f => f.TryGetValue("length", out var fl) && fl is long flen ? flen : 0);

        // Pieces (concatenated hashes)
        if (info.TryGetValue("pieces", out var pieces) && pieces is byte[] piecesBytes)
        {
            int hashSize = 20; // SHA-1 default, and the only choice in a hybrid torrent
            if (isV2) { }
            else if (piecesBytes.Length % 32 == 0 && piecesBytes.Length % 20 != 0)
                hashSize = 32;
            else if (piecesBytes.Length % 32 == 0 && piecesBytes.Length % 20 == 0
                && metadata.PieceLength > 0 && totalLength > 0)
            {
                int expectedCount = (int)((totalLength + metadata.PieceLength - 1) / metadata.PieceLength);
                if (piecesBytes.Length / 32 == expectedCount)
                    hashSize = 32;
            }

            if (piecesBytes.Length % hashSize != 0)
                throw new InvalidOperationException($"Pieces length {piecesBytes.Length} not divisible by {hashSize}");

            int count = piecesBytes.Length / hashSize;
            metadata.PieceHashes = new byte[count][];
            metadata.PieceCount = count;
            for (int i = 0; i < count; i++)
            {
                metadata.PieceHashes[i] = new byte[hashSize];
                Array.Copy(piecesBytes, i * hashSize, metadata.PieceHashes[i], 0, hashSize);
            }
        }

        if (isV2 && metadata.PieceCount > 0) metadata.V1Length = totalLength;

        // Files
        if (info.TryGetValue("length", out var length) && length is long singleLength)
        {
            metadata.TotalLength = singleLength;
            metadata.Files = new[]
            {
                new TorrentFileInfo { Path = metadata.Name, Name = metadata.Name, Length = singleLength, Offset = 0 }
            };
        }
        else if (info.TryGetValue("files", out var files) && files is List<object> fileList)
        {
            var parsedFiles = new List<TorrentFileInfo>();
            long offset = 0;
            foreach (var fileObj in fileList)
            {
                if (fileObj is not Dictionary<string, object> fileDict) continue;
                long fileLength = fileDict.TryGetValue("length", out var fl) && fl is long fll ? fll : 0;
                string filePath = metadata.Name;
                string fileName = metadata.Name;
                if (fileDict.TryGetValue("path", out var pathObj) && pathObj is List<object> pathParts)
                {
                    var parts = pathParts.OfType<byte[]>().Select(p => Encoding.UTF8.GetString(p)).ToArray();
                    filePath = MultiFilePath(metadata.Name, parts);
                    if (parts.Length > 0) fileName = parts[^1].Split('/', '\\')[^1];
                }
                parsedFiles.Add(new TorrentFileInfo { Path = filePath, Name = fileName, Length = fileLength, Offset = offset });
                offset += fileLength;
            }
            metadata.TotalLength = offset;
            metadata.Files = parsedFiles.ToArray();
        }

        // BEP 52 v2 extensions: parse file tree, per-file Merkle roots, and piece layers.
        // Runs last so v2 data overrides any v1 Files[] populated above (hybrid torrents must
        // agree on file list between v1 and v2 anyway - v2 is the canonical source).
        if (isV2 && info.TryGetValue("file tree", out var fileTreeObj)
            && fileTreeObj is Dictionary<string, object> fileTree)
        {
            var v2Files = new List<TorrentFileInfo>();
            var v2Roots = new List<byte[]>();
            long cumulativeOffset = 0;
            // For multi-file v2 the virtual-stream offsets MUST include implicit zero-pad
            // between files (BEP 52 §"File tree"). Pass pieceLength so ParseV2FileTree rounds
            // each file's end up to the next piece boundary; single-file v2 where there's
            // only one entry is unaffected (no file after it to align).
            bool isMultiFileV2 = fileTree.Count > 1 || fileTree.Values.OfType<Dictionary<string, object>>().Any(n => !n.ContainsKey(""));
            int alignmentPieceLength = isMultiFileV2 ? metadata.PieceLength : 0;
            ParseV2FileTree(fileTree, currentPath: "", v2Files, v2Roots, ref cumulativeOffset, alignmentPieceLength);

            if (v2Files.Count > 0)
            {
                metadata.Files = v2Files.ToArray();
                metadata.FileRoots = v2Roots.ToArray();
                // TotalLength = sum of real file sizes (not padded stream length). The padded
                // value lives in the per-file Offsets + PieceCount.
                metadata.TotalLength = v2Files.Sum(f => f.Length);
            }
        }

        // piece layers lives at the TOP level of the torrent dict (not in info). Re-decode it
        // with raw-byte keys because the keys are 32-byte SHA-256 roots that generally are
        // not valid UTF-8 and would be corrupted by the string-keyed decoder.
        if (isV2 && rawKeys.TryGetValue("piece layers", out var pieceLayersRaw))
        {
            var (entries, _) = BencodeDecoder.DecodeDictionaryRawKeys(torrentBytes, pieceLayersRaw.offset);
            foreach (var kvp in entries)
            {
                if (kvp.Value is byte[] concat)
                    metadata.PieceLayers[kvp.Key] = concat;
            }
        }

        // Populate PieceHashes uniformly so PieceHashAlgorithm and downstream code see the same
        // shape as v1. For v2 multi-file we walk all files in the file-tree order (already
        // captured in metadata.FileRoots) and flatten per-file piece-layer hashes into one
        // contiguous array. Each file's section of the flat array corresponds to that file's
        // aligned run of pieces in the padded virtual stream - so globalPieceIndex ->
        // metadata.PieceHashes[globalPieceIndex] works for download/verify.
        if (isV2 && metadata.FileRoots.Length > 0)
        {
            var missing = SetPieceHashesFromLayers(metadata);
            if (missing != null && !infoDictOnly)
                throw new InvalidOperationException($"The .torrent has no piece hashes that lead to the root of '{missing}'.");
        }

        metadata.OriginalTorrentBytes = torrentBytes;
        return metadata;
    }

    /// <summary>
    /// Fills <see cref="TorrentMetadata.PieceHashes"/> of a v2 or hybrid torrent from its file roots and piece layers.
    /// </summary>
    /// <remarks>
    /// The piece layers are outside the info dict: metadata from peers has none, and nothing but the roots says whether they are right. A hybrid
    /// torrent without good ones is checked by its v1 hashes. A v2-only torrent has nothing else; its hashes have to be asked for
    /// (<see cref="Torrent"/> does it when it got the metadata from a peer).
    /// </remarks>
    /// <returns>The path of the first file without piece hashes, or null when there is a hash for every piece.</returns>
    internal static string? SetPieceHashesFromLayers(TorrentMetadata metadata)
    {
        int pieceLength = metadata.PieceLength;
        if (pieceLength < MerkleHasher.LeafSize || !System.Numerics.BitOperations.IsPow2(pieceLength))
            throw new InvalidOperationException($"A v2 torrent's piece length is a power of two of at least 16 KiB, not {pieceLength}.");

        var hashes = new List<byte[]>();
        string? missing = null;
        for (int fi = 0; fi < metadata.FileRoots.Length; fi++)
        {
            var file = metadata.Files[fi];
            if (file.Length <= 0) continue; // no pieces
            var root = metadata.FileRoots[fi];
            if (root.Length != MerkleHasher.HashSize) throw new InvalidOperationException($"'{file.Path}' has no root hash.");
            if (file.Length <= pieceLength) { hashes.Add(root); continue; } // one piece: the root is its hash

            int count = checked((int)((file.Length + pieceLength - 1) / pieceLength));
            if (metadata.PieceLayers.TryGetValue(root, out var layer) && MerkleHasher.IsPieceLayerOf(layer, root, file.Length, pieceLength))
            {
                for (int i = 0; i < count; i++) hashes.Add(layer.AsSpan(i * MerkleHasher.HashSize, MerkleHasher.HashSize).ToArray());
                continue;
            }
            metadata.PieceLayers.Remove(root);
            missing ??= file.Path;
            for (int i = 0; i < count; i++) hashes.Add(Array.Empty<byte>());
        }

        if (missing != null && metadata.V1Length > 0)
        {
            if (metadata.PieceCount != hashes.Count)
                throw new InvalidOperationException($"The v1 part of the torrent has {metadata.PieceCount} pieces and the v2 part {hashes.Count}.");
            return null; // PieceHashes are the v1 ones
        }
        metadata.PieceHashes = hashes.ToArray();
        metadata.PieceCount = hashes.Count;
        metadata.NeedsPieceLayers = missing != null;
        return missing;
    }

    /// <summary>The most hashes to ask for in one message (BEP 52).</summary>
    internal const int MaxHashesPerRequest = 512;

    /// <summary>Asks for the piece hashes a v2 torrent's metadata came without (<see cref="TorrentMetadata.NeedsPieceLayers"/>) and fills them in.</summary>
    /// <param name="metadata">Parsed from an info dict.</param>
    /// <param name="request">Sends a request and returns the hashes, checked against the root it names.</param>
    internal static async Task FetchPieceLayersAsync(TorrentMetadata metadata, Func<Bep52WireMessages.HashRequest, Task<byte[][]>> request)
    {
        int level = System.Numerics.BitOperations.Log2((uint)(metadata.PieceLength / MerkleHasher.LeafSize));
        for (int fi = 0; fi < metadata.FileRoots.Length; fi++)
        {
            var root = metadata.FileRoots[fi];
            long length = metadata.Files[fi].Length;
            if (length <= metadata.PieceLength || metadata.PieceLayers.ContainsKey(root)) continue;
            int count = checked((int)((length + metadata.PieceLength - 1) / metadata.PieceLength));
            uint width = System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count);
            uint step = Math.Min(width, MaxHashesPerRequest);
            uint proofLayers = (uint)System.Numerics.BitOperations.Log2(width) - 1; // up to the root
            var layer = new byte[count * MerkleHasher.HashSize];
            for (uint index = 0; index < count; index += step)
            {
                var hashes = await request(new Bep52WireMessages.HashRequest(root, (uint)level, index, step, proofLayers)).ConfigureAwait(false);
                for (uint i = 0; i < step && index + i < count; i++) hashes[i].CopyTo(layer, (index + i) * MerkleHasher.HashSize);
            }
            metadata.PieceLayers[root] = layer;
        }
        if (SetPieceHashesFromLayers(metadata) is { } missing) throw new InvalidOperationException($"the piece hashes of '{missing}' do not lead to its root");
    }

    /// <summary>
    /// Recursively walks a BEP 52 file tree dict and appends discovered files to the given lists.
    /// File nodes are identified by the presence of an empty-string ("") key whose value is a
    /// dict with "length" and "pieces root"; directory nodes contain keyed child entries.
    /// </summary>
    private static void ParseV2FileTree(
        Dictionary<string, object> tree,
        string currentPath,
        List<TorrentFileInfo> files,
        List<byte[]> roots,
        ref long offset,
        int pieceLength = 0)
    {
        foreach (var entry in tree.OrderBy(kv => kv.Key, BencodeEncoder.ByteOrder))
        {
            if (entry.Value is not Dictionary<string, object> node) continue;

            if (node.TryGetValue("", out var leafObj) && leafObj is Dictionary<string, object> fileInfo)
            {
                // File leaf.
                long length = 0;
                byte[] root = Array.Empty<byte>();
                if (fileInfo.TryGetValue("length", out var lenObj) && lenObj is long len) length = len;
                if (fileInfo.TryGetValue("pieces root", out var rootObj) && rootObj is byte[] rootBytes) root = rootBytes;

                var filePath = string.IsNullOrEmpty(currentPath) ? entry.Key : $"{currentPath}/{entry.Key}";
                files.Add(new TorrentFileInfo
                {
                    Path = filePath,
                    Name = System.IO.Path.GetFileName(filePath),
                    Length = length,
                    Offset = offset,
                });
                roots.Add(root);
                offset += length;

                // Pad each file's end up to the next piece boundary in the VIRTUAL stream so
                // the next file starts aligned. BEP 52: "The piece index for data exchange is
                // based on the logical concatenation of files in the order they appear in the
                // file tree, with implicit zero-padding between files so that each file starts
                // at a piece boundary." pieceLength == 0 = caller doesn't care about alignment
                // (old behavior, kept for callers that only need unpadded offsets).
                if (pieceLength > 0 && length > 0)
                {
                    long rem = length % pieceLength;
                    if (rem != 0) offset += (pieceLength - rem);
                }
            }
            else
            {
                // Directory node - recurse.
                var subPath = string.IsNullOrEmpty(currentPath) ? entry.Key : $"{currentPath}/{entry.Key}";
                ParseV2FileTree(node, subPath, files, roots, ref offset, pieceLength);
            }
        }
    }

    /// <summary>
    /// Parse raw info dict bytes (from ut_metadata) with SHA-1 v1 hash verification.
    /// Use <see cref="ParseInfoDictV2"/> for v2 (SHA-256 against urn:btmh hash).
    /// </summary>
    public static TorrentMetadata? ParseInfoDict(byte[] infoDictBytes, byte[] expectedInfoHash)
    {
        var hash = SHA1.HashData(infoDictBytes);
        if (!hash.SequenceEqual(expectedInfoHash)) return null;
        return WrapAndParseInfoDict(infoDictBytes);
    }

    /// <summary>
    /// Parse raw v2 info dict bytes (from ut_metadata v2) with SHA-256 verification
    /// against the expected v2 info hash. Returns null if the hash doesn't match.
    /// </summary>
    public static TorrentMetadata? ParseInfoDictV2(byte[] infoDictBytes, byte[] expectedV2InfoHash)
    {
        var hash = SHA256.HashData(infoDictBytes);
        if (!hash.SequenceEqual(expectedV2InfoHash)) return null;
        return WrapAndParseInfoDict(infoDictBytes);
    }

    /// <summary>
    /// <see cref="TorrentFileInfo.Path"/> of a file in a v1 multi-file torrent: the torrent name, then the file's path, always with forward slashes.
    /// The creator and the parser both use it. When they differed ("a.mp4" when created, "Name/a.mp4" when parsed), a seeded torrent stored its
    /// files under one path and looked for them under the other after a reload: it reported 100% and could not serve a byte.
    /// </summary>
    internal static string MultiFilePath(string torrentName, IEnumerable<string> parts) => string.Join('/', parts.Prepend(torrentName));

    /// <summary>
    /// A .torrent for an info dict that came from peers (BEP 9), with the trackers and web seeds the torrent is using. The info dict alone has
    /// neither, so a torrent added from a magnet link came back from storage with no trackers and never announced again.
    /// </summary>
    /// <param name="infoDictBytes">The info dict as it was received.</param>
    /// <param name="announceUrls">Trackers.</param>
    /// <param name="urlList">Web seeds.</param>
    /// <param name="pieceLayers">The piece hashes of a v2 torrent (<see cref="TorrentMetadata.PieceLayers"/>).</param>
    internal static byte[] WrapInfoDict(byte[] infoDictBytes, string[] announceUrls, string[] urlList, IReadOnlyDictionary<byte[], byte[]>? pieceLayers = null)
    {
        using var ms = new MemoryStream();
        void Raw(string ascii) => ms.Write(Encoding.ASCII.GetBytes(ascii));
        void Str(string value) => ms.Write(BencodeEncoder.EncodeBytes(Encoding.UTF8.GetBytes(value)));
        Raw("d"); // keys in byte order: announce, announce-list, info, piece layers, url-list
        if (announceUrls.Length > 0)
        {
            Str("announce");
            Str(announceUrls[0]);
            Str("announce-list");
            Raw("l");
            foreach (var url in announceUrls) { Raw("l"); Str(url); Raw("e"); }
            Raw("e");
        }
        Str("info");
        ms.Write(infoDictBytes);
        if (pieceLayers is { Count: > 0 })
        {
            Str("piece layers");
            Raw("d");
            foreach (var (root, layer) in TorrentCreator.SortPieceLayers(pieceLayers.Select(kv => (kv.Key, kv.Value))))
            {
                ms.Write(BencodeEncoder.EncodeBytes(root));
                ms.Write(BencodeEncoder.EncodeBytes(layer));
            }
            Raw("e");
        }
        if (urlList.Length > 0)
        {
            Str("url-list");
            Raw("l");
            foreach (var url in urlList) Str(url);
            Raw("e");
        }
        Raw("e");
        return ms.ToArray();
    }

    /// <summary>Wraps bare info-dict bytes in `d4:info...e` and feeds through Parse.</summary>
    private static TorrentMetadata? WrapAndParseInfoDict(byte[] infoDictBytes)
    {
        var prefix = "d4:info"u8.ToArray();
        var suffix = "e"u8.ToArray();
        var torrentBytes = new byte[prefix.Length + infoDictBytes.Length + suffix.Length];
        prefix.CopyTo(torrentBytes, 0);
        infoDictBytes.CopyTo(torrentBytes, prefix.Length);
        suffix.CopyTo(torrentBytes, prefix.Length + infoDictBytes.Length);

        var metadata = Parse(torrentBytes, infoDictOnly: true);
        metadata.OriginalTorrentBytes = torrentBytes;
        metadata.IsInfoDictOnly = true;
        return metadata;
    }
}
