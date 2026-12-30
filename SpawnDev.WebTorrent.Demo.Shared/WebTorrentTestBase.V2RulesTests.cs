using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;
using SpawnDev.UnitTesting;
using SpawnDev.WebTorrent.Bencode;
using SpawnDev.WebTorrent.Storage;
using Array = System.Array; // not the one of JavaScript

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// BEP 52 as the other clients read it: hashes, file layout, piece hashes from peers, and torrents of several files moved between two clients.
/// </summary>
/// <remarks>
/// Until 4.2.27 the end of a file was hashed as if it went on with zeros, and all v2 tests compared our code with itself. These use torrents made by
/// libtorrent, values computed by another implementation, and a hash tree written here from the text of the standard.
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    private const int V2Leaf = 16384;

    /// <summary>The root over a row of hashes. Shares nothing with <see cref="MerkleHasher"/>.</summary>
    /// <param name="hashes">The hashes there are.</param>
    /// <param name="level">Their height above the leaves.</param>
    /// <param name="missingLeaf">What stands for a leaf beyond the end of the file; 32 zero bytes by the standard.</param>
    private static byte[] V2ReferenceRoot(IEnumerable<byte[]> hashes, int level, byte[]? missingLeaf = null)
    {
        var missing = missingLeaf ?? new byte[32];
        for (int i = 0; i < level; i++) missing = SHA256.HashData(missing.Concat(missing).ToArray());
        var row = hashes.ToList();
        while (!BitOperations.IsPow2(row.Count)) row.Add(missing);
        while (row.Count > 1) row = row.Chunk(2).Select(pair => SHA256.HashData(pair[0].Concat(pair[1]).ToArray())).ToList();
        return row[0];
    }

    private static byte[] V2Body(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(i * 31 + (i >> 8));
        return data;
    }

    private static TorrentCreatorOptions V2Options(bool hybrid, int pieceLength) => new() { MetaVersion = 2, Hybrid = hybrid, PieceLength = pieceLength };

    /// <summary>
    /// For pieces of 32 KiB: a file shorter than a piece, one that ends with a piece, ends inside a leaf and one byte after a piece, an empty one,
    /// a folder beside a similar name, and two names that UTF-8 and UTF-16 sort differently.
    /// </summary>
    private static (string path, byte[] data)[] V2Files() => new[]
    {
        ("\U0001F600 face.bin", MakeDeterministicData(70_001, 201)),
        ("\uFF21.bin", MakeDeterministicData(65_536, 202)),
        ("data-1.bin", MakeDeterministicData(5_000, 203)),
        ("data/x.bin", MakeDeterministicData(90_002, 204)),
        ("data/empty.txt", Array.Empty<byte>()),
        ("a.bin", MakeDeterministicData(98_305, 205)),
    };

    /// <summary>Two peers connected directly: TCP on the desktop, WebRTC inside the page in a browser.</summary>
    private static async Task ConnectTwo(Torrent leech, Torrent seed)
    {
        if (OperatingSystem.IsBrowser()) { await ConnectInPage(leech, seed); return; }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = listener.AcceptTcpClientAsync();
        var outgoing = new TcpPeer(initiator: true);
        await outgoing.ConnectAsync($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        var incoming = new TcpPeer(initiator: false);
        await incoming.AttachAsync(await accept.WaitAsync(TimeSpan.FromSeconds(10)));
        leech.AddPeer(outgoing);
        seed.AddPeer(incoming);
        incoming.StartReadLoop();
    }

    private static async Task V2WaitFor(Func<bool> condition, int seconds, Func<string> failure)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new Exception(failure());
            await Task.Delay(20);
        }
    }

    private static async Task V2CheckDownload(Torrent leech, Torrent seed, (string path, byte[] data)[] files, string what)
    {
        var warnings = new List<string>();
        leech.OnWarning += w => { lock (warnings) warnings.Add(w); };
        await ConnectTwo(leech, seed);
        await V2WaitFor(() => leech.Done, 45, () => { lock (warnings) return $"{what}: {leech.CompletedPieces}/{leech.PieceCount} pieces in 45 s, metadata: {leech.HasMetadata}. {string.Join("; ", warnings.Take(5))}"; });
        lock (warnings) if (warnings.Count > 0) throw new Exception($"{what}: {warnings[0]}");
        await V2CheckContent(leech, files, what);
    }

    private static async Task V2CheckContent(Torrent torrent, (string path, byte[] data)[] files, string what)
    {
        if (torrent.Files!.Length != files.Length) throw new Exception($"{what}: {torrent.Files.Length} files instead of {files.Length}");
        foreach (var (path, data) in files)
        {
            int i = Array.FindIndex(torrent.Files, f => f.Path == path);
            if (i < 0) throw new Exception($"{what}: no file '{path}' among {string.Join(", ", torrent.Files.Select(f => f.Path))}");
            if (!(await torrent.ReadFileAsync(i)).AsSpan().SequenceEqual(data)) throw new Exception($"{what}: '{path}' has other content");
            if (torrent.Files[i].Downloaded != data.Length) throw new Exception($"{what}: '{path}' counts {torrent.Files[i].Downloaded} of {data.Length} bytes");
        }
        if (torrent.Progress != 1) throw new Exception($"{what}: complete, and the progress is {torrent.Progress}");
    }

    private static int V2IndexOf(byte[] bytes, byte[] part, int from = 0)
    {
        int at = bytes.AsSpan(from).IndexOf(part);
        return at < 0 ? -1 : from + at;
    }

    /// <summary>The same torrent with one bit of the first file's piece hashes changed. The info hash stays.</summary>
    private static byte[] V2ChangePieceLayer(byte[] torrent)
    {
        var changed = (byte[])torrent.Clone();
        var layer = TorrentParser.Parse(torrent).PieceLayers.Values.First();
        changed[V2IndexOf(torrent, layer)] ^= 1;
        return changed;
    }

    /// <summary>The same torrent as 4.2.27 and older made it: the end of each file hashed as if it went on with zeros.</summary>
    private static byte[] V2AsBefore4228(byte[] torrent, (string path, byte[] data)[] files)
    {
        var old = (byte[])torrent.Clone();
        void Replace(byte[] what, byte[] with)
        {
            for (int at = 0; (at = V2IndexOf(torrent, what, at)) >= 0; at += what.Length) with.CopyTo(old, at);
        }
        var meta = TorrentParser.Parse(torrent);
        var missing = SHA256.HashData(new byte[V2Leaf]);
        for (int i = 0; i < meta.Files.Length; i++)
        {
            var data = files.Single(f => f.path == meta.Files[i].Path).data;
            if (data.Length == 0) continue;
            byte[] PieceHash(byte[] piece, bool alone)
            {
                var leaves = piece.Chunk(V2Leaf).Select(leaf => { Array.Resize(ref leaf, V2Leaf); return SHA256.HashData(leaf); }).ToList();
                while (!alone && leaves.Count < meta.PieceLength / V2Leaf) leaves.Add(missing);
                return V2ReferenceRoot(leaves, 0, missing);
            }
            var root = meta.FileRoots[i];
            if (data.Length <= meta.PieceLength) { Replace(root, PieceHash(data, alone: true)); continue; }
            var layer = data.Chunk(meta.PieceLength).Select(piece => PieceHash(piece, alone: false)).ToList();
            Replace(meta.PieceLayers[root], layer.SelectMany(h => h).ToArray());
            Replace(root, V2ReferenceRoot(layer, BitOperations.Log2((uint)(meta.PieceLength / V2Leaf)), missing));
        }
        return old;
    }

    private static byte[][] V2InOrder(TorrentMetadata metadata, (string path, byte[] data)[] files)
        => metadata.Files.Select(f => files.Single(x => x.path == f.Path).data).ToArray();

    // ── Hashes ──

    [TestMethod]
    public async Task V2Rules_LibtorrentsPieceHashes_LeadToItsRoots()
    {
        await Task.CompletedTask;
        int layers = 0;
        foreach (var fixture in new[] { "v2.torrent", "v2_multipiece_file.torrent", "v2_only.torrent", "v2_hybrid.torrent" })
        {
            var t = TorrentParser.Parse(LoadFixture(fixture));
            int level = BitOperations.Log2((uint)(t.PieceLength / V2Leaf)), next = 0;
            for (int i = 0; i < t.Files.Length; i++)
            {
                int count = (int)((t.Files[i].Length + t.PieceLength - 1) / t.PieceLength);
                var own = t.PieceHashes.Skip(next).Take(count).ToList();
                next += count;
                if (count > 1) layers++;
                if (!V2ReferenceRoot(own, level).AsSpan().SequenceEqual(t.FileRoots[i])) throw new Exception($"{fixture}: the piece hashes of '{t.Files[i].Path}' do not lead to its root");
                if (!MerkleHasher.ComputeRoot(own, level).AsSpan().SequenceEqual(t.FileRoots[i])) throw new Exception($"{fixture}: MerkleHasher computes another root for '{t.Files[i].Path}' than libtorrent");
            }
            if (next != t.PieceCount) throw new Exception($"{fixture}: {t.PieceCount} pieces, the files have {next}");
        }
        if (layers != 10) throw new Exception($"fixture: {layers} files with piece hashes instead of 10");
    }

    [TestMethod]
    public async Task V2Rules_SameContentAsLibtorrentsTorrents_SameInfoDict()
    {
        await Task.CompletedTask;
        // libtorrent made these from files of zeros.
        foreach (var (fixture, name, length, hybrid) in new[]
        {
            ("v2.torrent", "test64K", 65536, true), ("v2_multipiece_file.torrent", "test1MB", 1 << 20, true), ("v2_only.torrent", "test1MB", 1 << 20, false),
        })
        {
            var theirs = TorrentParser.Parse(LoadFixture(fixture));
            var ours = TorrentParser.Parse(TorrentCreator.CreateFromBytes(name, new byte[length], V2Options(hybrid, 65536)).torrentBytes);
            if (!ours.InfoDictBytes.AsSpan().SequenceEqual(theirs.InfoDictBytes)) throw new Exception($"{fixture}: made here, the info dict differs from libtorrent's");
            if (ours.V2InfoHash != theirs.V2InfoHash || ours.InfoHash != theirs.InfoHash) throw new Exception($"{fixture}: another info hash");
            foreach (var (root, layer) in theirs.PieceLayers)
                if (!ours.PieceLayers.TryGetValue(root, out var mine) || !mine.AsSpan().SequenceEqual(layer)) throw new Exception($"{fixture}: other piece hashes");
        }
    }

    /// <summary>Length, root, and SHA-256 over the piece hashes of <see cref="V2Body"/> with pieces of 64 KiB, from an implementation in Python.</summary>
    private static readonly (int length, string root, string layer)[] V2Known =
    {
        (1, "6e340b9cffb37a989ca544e6bb780a2c78901d3fb33738768511a30617afa01d", ""),
        (16383, "8f840ef852c1e3ad3096fe9b0ea35bb9577b685033e14b72fabeeb385508cabf", ""),
        (16384, "83a5ee9c1db0b82ae94961fee75a195f6104c65235c07590569657709c1316e8", ""),
        (16385, "86133d0e4897ec6696772fc802c34ef508d516763aad75b6556d199f77909455", ""),
        (40000, "d26259fd60c140146ba3a31b732dfeb286f6d56ff63003c78cc6e81b0cde037e", ""),
        (65536, "4de1aa2b0cdc4e6ca60ca3a85789166b0bcac4c0785baabf2d0159db0040b642", ""),
        (65537, "17c5d1ed870735fe8cf721ad5e436fc76e485dd2efae891e94a86e5769d82b16", "17c5d1ed870735fe8cf721ad5e436fc76e485dd2efae891e94a86e5769d82b16"),
        (100000, "9bee8f51415c6993dc9b8b604fa12ffe6230d085127f907d6ceb9cd626b6313d", "9bee8f51415c6993dc9b8b604fa12ffe6230d085127f907d6ceb9cd626b6313d"),
        (200000, "6ff6d5c56623b923e31ec4647f2d4392f67f83be86ebf4c87457ac75e012a5f9", "53a4324c42f3f060df6cf5b60a1ca420b5a060cca895190fc822505ffc564d33"),
        (330001, "b1baab01a84b7b2bed6d47b0f8bd5578ed910a46231ff3aa120cef3b72927c9c", "6ef911abfc9c3ba4b171c077f0a017b7cc0d50326b85ef214b782a1eafadcd0c"),
    };

    [TestMethod(Timeout = 120000)]
    public async Task V2Rules_KnownContent_KnownHashes_WhateverHashesIt()
    {
        foreach (var (length, root, layer) in V2Known)
        {
            var data = V2Body(length);
            void Check(string by, byte[] gotRoot, IEnumerable<byte[]>? gotLayer)
            {
                if (Convert.ToHexString(gotRoot).ToLowerInvariant() != root) throw new Exception($"{by}, {length} bytes: another root");
                if (layer == "" && gotLayer != null && by.StartsWith("Create")) throw new Exception($"{by}, {length} bytes: piece hashes for a file of one piece");
                if (layer != "" && gotLayer != null && Convert.ToHexString(SHA256.HashData(gotLayer.SelectMany(h => h).ToArray())).ToLowerInvariant() != layer)
                    throw new Exception($"{by}, {length} bytes: other piece hashes");
            }
            Check("MerkleHasher", MerkleHasher.ComputeFileRoot(data, 65536), MerkleHasher.ComputePieceLayer(data, 65536));

            var incremental = MerkleHasher.CreateIncremental(65536);
            foreach (var part in data.Chunk(10_007)) incremental.Update(part);
            var (streamedRoot, streamedLayer) = incremental.Finish();
            Check("the incremental hasher", streamedRoot, streamedLayer);

            foreach (var hybrid in new[] { false, true })
            {
                var (_, single) = TorrentCreator.CreateFromBytes("f.bin", data, V2Options(hybrid, 65536));
                Check($"CreateFromBytes, hybrid {hybrid}", single.FileRoots[0], single.PieceLayers.Values.FirstOrDefault()?.Chunk(32));
                var (_, multi) = TorrentCreator.CreateFromMultipleFiles("set", new[] { ("f.bin", data), ("g.bin", new byte[] { 1 }) }, V2Options(hybrid, 65536));
                Check($"CreateFromMultipleFiles, hybrid {hybrid}", multi.FileRoots[0], multi.PieceLayers.Values.FirstOrDefault()?.Chunk(32));
                if (!OperatingSystem.IsBrowser()) continue;
                using var blob = new Blob(new[] { data });
                var (_, fromBlob) = await TorrentCreator.CreateFromBlobAsync("f.bin", blob, V2Options(hybrid, 65536));
                Check($"CreateFromBlobAsync, hybrid {hybrid}", fromBlob.FileRoots[0], fromBlob.PieceLayers.Values.FirstOrDefault()?.Chunk(32));
            }
            var (_, streamed) = await TorrentCreator.CreateFromMultipleStreamsAsync("set", new[] { ("f.bin", (Stream)new MemoryStream(data), (long)length) }, V2Options(false, 65536));
            Check("CreateFromMultipleStreamsAsync", streamed.FileRoots[0], streamed.PieceLayers.Values.FirstOrDefault()?.Chunk(32));
        }
    }

    // ── The file tree ──

    [TestMethod]
    public async Task V2Rules_FileTree_InByteOrder_AndNoRootForAnEmptyFile()
    {
        await Task.CompletedTask;
        var expected = new[] { "a.bin", "data/empty.txt", "data/x.bin", "data-1.bin", "\uFF21.bin", "\U0001F600 face.bin" };
        foreach (var hybrid in new[] { false, true })
        {
            var (bytes, made) = TorrentCreator.CreateFromMultipleFiles("Set", V2Files(), V2Options(hybrid, 32768));
            var parsed = TorrentParser.Parse(bytes);
            if (!made.Files.Select(f => f.Path).SequenceEqual(expected)) throw new Exception($"created in the order {string.Join(" | ", made.Files.Select(f => f.Path))}");
            if (!parsed.Files.Select(f => f.Path).SequenceEqual(expected)) throw new Exception($"parsed in the order {string.Join(" | ", parsed.Files.Select(f => f.Path))}");

            // As it stands in the file: other clients refuse a dict whose keys are not in order.
            var info = parsed.InfoDictBytes!;
            var tree = BencodeDecoder.DecodeDictionaryRawKeys(info, 0).value.Single(kv => Encoding.UTF8.GetString(kv.Key) == "file tree");
            int treeAt = V2IndexOf(info, "9:file tree"u8.ToArray()) + "9:file tree".Length;
            var names = BencodeDecoder.DecodeDictionaryRawKeys(info, treeAt).value.Select(kv => kv.Key).ToList();
            for (int i = 1; i < names.Count; i++)
                if (names[i - 1].AsSpan().SequenceCompareTo(names[i]) >= 0) throw new Exception($"'{Encoding.UTF8.GetString(names[i])}' stands behind a name that is greater");

            var data = (Dictionary<string, object>)((Dictionary<string, object>)tree.Value)["data"];
            var empty = (Dictionary<string, object>)((Dictionary<string, object>)data["empty.txt"])[""];
            if (empty.ContainsKey("pieces root")) throw new Exception("an empty file has no root");
            if ((long)empty["length"] != 0) throw new Exception("the empty file is not empty");
        }
    }

    /// <summary>Files with the same content have the same root, and a dict can hold a key only once.</summary>
    [TestMethod]
    public async Task V2Rules_FilesWithTheSameContent_ShareTheirPieceHashes()
    {
        var same = MakeDeterministicData(100_000, 208);
        var files = new[] { ("a/copy.bin", same), ("b.bin", MakeDeterministicData(70_000, 209)), ("c/copy.bin", same) };
        foreach (var hybrid in new[] { false, true })
        {
            var (bytes, _) = TorrentCreator.CreateFromMultipleFiles("Set", files, V2Options(hybrid, 32768));
            int at = V2IndexOf(bytes, "12:piece layers"u8.ToArray()) + "12:piece layers".Length;
            var roots = BencodeDecoder.DecodeDictionaryRawKeys(bytes, at).value.Select(kv => kv.Key).ToList();
            if (roots.Count != 2) throw new Exception($"hybrid {hybrid}: {roots.Count} entries for two different contents");
            if (roots[0].AsSpan().SequenceCompareTo(roots[1]) >= 0) throw new Exception($"hybrid {hybrid}: the entries are not in order");
            await using var seedClient = NewTcpOnlyClient();
            await using var leechClient = NewTcpOnlyClient();
            var seed = await seedClient.SeedAsync("Set", files, V2Options(hybrid, 32768));
            await V2CheckDownload(leechClient.Add(hybrid ? bytes : seed.TorrentFileBytes!), seed, files, $"the same content twice, hybrid {hybrid}");
            if (hybrid) continue;
            await using var magnetClient = NewTcpOnlyClient();
            await V2CheckDownload(magnetClient.Add($"magnet:?xt=urn:btmh:1220{seed.V2InfoHash}"), seed, files, "the same content twice, from a magnet link");
        }
    }

    [TestMethod]
    public async Task V2Rules_LibtorrentsHybrid_PiecesOfV1AndV2Agree()
    {
        await Task.CompletedTask;
        var meta = TorrentParser.Parse(LoadFixture("v2_hybrid.torrent"));
        var info = BencodeDecoder.DecodeDictionary(meta.InfoDictBytes!, 0).value;
        long v1Length = ((List<object>)info["files"]).Sum(f => (long)((Dictionary<string, object>)f)["length"]);
        int v1Pieces = ((byte[])info["pieces"]).Length / 20;
        if (meta.PieceCount != v1Pieces) throw new Exception($"{meta.PieceCount} pieces, {v1Pieces} for v1 clients");
        var torrent = new Torrent();
        torrent.SetMetadata(meta);
        long content = 0, withPadding = 0;
        for (int i = 0; i < meta.PieceCount; i++) { content += torrent.PieceLengthAt(i); withPadding += torrent.V1PieceLengthAt(i); }
        if (content != meta.Files.Sum(f => f.Length)) throw new Exception($"the pieces hold {content} bytes, the files {meta.Files.Sum(f => f.Length)}");
        if (withPadding != v1Length) throw new Exception($"for v1 clients the pieces hold {withPadding} bytes, the files {v1Length}");
    }

    /// <summary>A hybrid torrent as a v1 client reads it: its file list one after the other, pad files as zeros, hashed in pieces.</summary>
    [TestMethod]
    public async Task V2Hybrid_V1FileList_GivesTheV1Hashes()
    {
        var plain = V2Files();
        (string path, byte[] data)[] emptyLast = [.. plain, ("\U0001F601 empty.txt", Array.Empty<byte>())];
        foreach (var files in new[] { plain, emptyLast })
        {
            var what = files == plain ? "a file with content last" : "an empty file last";
            var (bytes, _) = TorrentCreator.CreateFromMultipleFiles("Set", files, V2Options(true, 32768));
            var (streamed, _) = await TorrentCreator.CreateFromMultipleStreamsAsync("Set", files.Select(f => (f.path, (Stream)new MemoryStream(f.data), (long)f.data.Length)).ToArray(), V2Options(true, 32768));
            var meta = TorrentParser.Parse(bytes);
            var fromStreams = TorrentParser.Parse(streamed);
            if (fromStreams.InfoHash != meta.InfoHash || !fromStreams.PieceHashes.SelectMany(h => h).SequenceEqual(meta.PieceHashes.SelectMany(h => h))) throw new Exception($"{what}: from streams it is another torrent than from memory");
            var info = BencodeDecoder.DecodeDictionary(meta.InfoDictBytes!, 0).value;
            var all = new List<byte>();
            foreach (Dictionary<string, object> file in (List<object>)info["files"])
            {
                bool padding = file.TryGetValue("attr", out var attr) && Encoding.ASCII.GetString((byte[])attr).Contains('p');
                var path = string.Join('/', ((List<object>)file["path"]).Select(p => Encoding.UTF8.GetString((byte[])p)));
                var data = padding ? new byte[(long)file["length"]] : files.Single(f => f.path == path).data;
                if (data.Length != (long)file["length"]) throw new Exception($"{what}: '{path}' has another length for v1 clients");
                if (!padding && data.Length > 0 && all.Count % 32768 != 0) throw new Exception($"{what}: '{path}' does not begin with a piece");
                all.AddRange(data);
            }
            var hashes = all.Chunk(32768).SelectMany(piece => SHA1.HashData(piece)).ToArray();
            if (!hashes.AsSpan().SequenceEqual((byte[])info["pieces"])) throw new Exception($"{what}: the v1 hashes are not those of the v1 file list");
            if (meta.PieceCount != hashes.Length / 20) throw new Exception($"{what}: {meta.PieceCount} pieces, {hashes.Length / 20} for v1 clients");
        }
    }

    // ── Piece hashes outside the info hash ──

    [TestMethod(Timeout = 120000)]
    public async Task V2Rules_ChangedPieceHashes_RefusedOrNotUsed()
    {
        var files = V2Files();
        var (v2, _) = TorrentCreator.CreateFromMultipleFiles("Set", files, V2Options(false, 32768));
        bool threw = false;
        try { TorrentParser.Parse(V2ChangePieceLayer(v2)); } catch (InvalidOperationException) { threw = true; }
        if (!threw) throw new Exception("a v2 torrent whose piece hashes do not lead to the root was accepted");

        // A hybrid torrent has the v1 hashes too, and those are covered by the info hash.
        await using var seedClient = NewTcpOnlyClient();
        await using var leechClient = NewTcpOnlyClient();
        var seed = await seedClient.SeedAsync("Set", files, V2Options(true, 32768));
        var changed = V2ChangePieceLayer(seed.TorrentFileBytes!);
        if (TorrentParser.Parse(changed).PieceHashAlgorithm != "SHA-1") throw new Exception("a hybrid torrent with wrong piece hashes is not checked by its v1 hashes");
        var leech = leechClient.Add(changed);
        await V2CheckDownload(leech, seed, files, "hybrid, checked by the v1 hashes");
        await V2CheckPieces(leech, V2InOrder(TorrentParser.Parse(changed), files), "hybrid, checked by the v1 hashes");
    }

    /// <summary>Both ways of checking a piece (.NET, and the browser's own SHA) take each piece and refuse it with one bit changed.</summary>
    private static async Task V2CheckPieces(Torrent torrent, byte[][] contents, string what)
    {
        for (int f = 0, piece = 0; f < contents.Length; f++)
            foreach (var part in contents[f].Chunk(torrent.PieceLength))
            {
                var bad = (byte[])part.Clone();
                bad[^1] ^= 1;
                if (!await torrent.VerifyPieceHashAsync(piece, part)) throw new Exception($"{what}: piece {piece} of {part.Length} bytes was refused");
                if (await torrent.VerifyPieceHashAsync(piece, bad)) throw new Exception($"{what}: piece {piece} was accepted with a wrong bit");
                if (OperatingSystem.IsBrowser())
                {
                    using var js = new Uint8Array(part);
                    using var jsBad = new Uint8Array(bad);
                    if (!await torrent.VerifyPieceZeroCopyAsync(piece, js, part.Length)) throw new Exception($"{what}: piece {piece} of {part.Length} bytes was refused in JavaScript");
                    if (await torrent.VerifyPieceZeroCopyAsync(piece, jsBad, bad.Length)) throw new Exception($"{what}: piece {piece} was accepted with a wrong bit in JavaScript");
                }
                piece++;
            }
    }

    [TestMethod(Timeout = 120000)]
    public async Task V2Rules_TorrentMadeBefore4228_StillWorks()
    {
        var files = V2Files();
        foreach (var hybrid in new[] { false, true })
        {
            var what = $"made before 4.2.28, hybrid {hybrid}";
            var (bytes, _) = TorrentCreator.CreateFromMultipleFiles("Set", files, V2Options(hybrid, 32768));
            var old = V2AsBefore4228(bytes, files);
            var meta = TorrentParser.Parse(old);
            if (meta.V2InfoHash == TorrentParser.Parse(bytes).V2InfoHash) throw new Exception("fixture: the old torrent is the new one");
            if (meta.PieceHashAlgorithm != "SHA-256") throw new Exception($"{what}: its piece hashes were not taken");

            await using var seedClient = NewTcpOnlyClient();
            await using var leechClient = NewTcpOnlyClient();
            var seed = await seedClient.SeedFromMetadataAsync(meta, V2InOrder(meta, files), new AddTorrentOptions());
            await V2CheckPieces(seed, V2InOrder(meta, files), what);
            await V2CheckDownload(leechClient.Add(old), seed, files, what);

            // Its hashes for a peer: a leaf row, the last leaf short.
            int x = Array.FindIndex(meta.Files, f => f.Path == "a.bin"); // 7 leaves
            var answer = await seed.TryBuildV2HashesPayloadAsync(new Bep52WireMessages.HashRequest(meta.FileRoots[x], 0, 4, 4, 2))
                ?? throw new Exception($"{what}: no answer to a request for leaf hashes");
            if (!MerkleProofVerifier.Verify(meta.FileRoots[x], 4, answer.baseLayer, answer.proof)) throw new Exception($"{what}: the leaf hashes do not lead to the root");
            if (hybrid) continue;
            await using var magnetClient = NewTcpOnlyClient();
            await V2CheckDownload(magnetClient.Add($"magnet:?xt=urn:btmh:1220{seed.V2InfoHash}"), seed, files, what + ", from a magnet link");
        }
    }

    // ── Between two clients ──

    [TestMethod(Timeout = 120000)]
    public async Task V2SeveralFiles_SeededAndDownloaded()
    {
        var files = V2Files();
        foreach (var hybrid in new[] { false, true })
        {
            await using var seedClient = NewTcpOnlyClient();
            await using var leechClient = NewTcpOnlyClient();
            var seed = await seedClient.SeedAsync("Set", files, V2Options(hybrid, 32768));
            await V2CheckContent(seed, files, $"seeded, hybrid {hybrid}");
            var dir = OperatingSystem.IsBrowser() ? null : TempDir("wt_v2");
            try { await V2CheckDownload(leechClient.Add(seed.TorrentFileBytes!, new AddTorrentOptions { Path = dir }), seed, files, $"downloaded, hybrid {hybrid}"); }
            finally { if (dir != null) try { Directory.Delete(dir, true); } catch { } }
        }
    }

    /// <summary>In both storage layouts, seeded, brought back after a reload, and downloaded into the same layout.</summary>
    [TestMethod(Timeout = 180000)]
    public async Task V2SeveralFiles_InBrowserStorage_RestoredAndServed()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("OPFS is a browser store");
        var files = V2Files();
        foreach (var layout in new[] { TorrentStorageLayout.PieceFiles, TorrentStorageLayout.ContentFiles })
            foreach (var hybrid in new[] { false, true })
            {
                var what = $"{layout}, hybrid {hybrid}";
                string root = $"wt-v2-seed-{Guid.NewGuid():N}", leechRoot = $"wt-v2-leech-{Guid.NewGuid():N}";
                try
                {
                    string hash;
                    await using (var first = MakeRootedClient(root, layout))
                    {
                        var t = await first.SeedAsync("Set", files, V2Options(hybrid, 32768));
                        await t.UnpackTask;
                        await V2CheckContent(t, files, $"{what}, seeded");
                        await t.WhenPersistedAsync();
                        hash = t.WireInfoHashHex;
                    }
                    await using var second = MakeRootedClient(root, layout);
                    second.ResumeRestoredTorrents = true;
                    await second.InitStorageAsync();
                    var back = second.Get(hash) ?? throw new Exception($"{what}: the torrent was not restored");
                    if (!back.Done) throw new Exception($"{what}: the restored torrent has {back.CompletedPieces}/{back.PieceCount} pieces");
                    await V2CheckContent(back, files, $"{what}, restored");
                    await using var leechClient = MakeRootedClient(leechRoot, layout);
                    var leech = leechClient.Add(back.TorrentFileBytes!);
                    await V2CheckDownload(leech, back, files, $"{what}, downloaded");
                    await leech.UnpackTask;
                    await V2CheckContent(leech, files, $"{what}, downloaded and unpacked");
                }
                finally
                {
                    foreach (var r in new[] { root, leechRoot }) { await DropStoreDir(r); await DropStoreDir(r + "-files"); }
                }
            }
    }

    /// <summary>The store of the finished files, asked directly: a piece is as long as what its file has left, also in the middle of the torrent.</summary>
    [TestMethod]
    public async Task V2SeveralFiles_ContentFileStore_PiecesAtTheirLength()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("OPFS is a browser store");
        if (Client.AsyncFileSystem == null) throw new UnsupportedTestException("no AsyncFileSystem on the shared client");
        const int pieceLength = 32768;
        var files = V2Files();
        var (_, metadata) = TorrentCreator.CreateFromMultipleFiles("Set", files, V2Options(false, pieceLength));
        var pieces = metadata.Files!.Where(f => f.Length > 0).OrderBy(f => f.Offset).SelectMany(f => files.First(x => x.path == f.Path).data.Chunk(pieceLength)).ToArray();
        if (pieces.SkipLast(1).All(p => p.Length == pieceLength)) throw new Exception("no file ends in the middle of the torrent: this shows nothing");
        foreach (var inJavaScript in new[] { false, true })
        {
            var what = inJavaScript ? "from JavaScript" : "from .NET";
            var basePath = $"webtorrent-files/_test-v2-{Guid.NewGuid():N}";
            var store = new AsyncFSFileStore(Client.AsyncFileSystem!, basePath, pieceLength, metadata.Files!, files.Sum(f => (long)f.data.Length));
            try
            {
                for (int i = 0; i < pieces.Length; i++)
                {
                    using var view = inJavaScript ? new Uint8Array(pieces[i]) : null;
                    if (view != null) await store.PutUint8ArrayAsync(i, view); else await store.PutAsync(i, pieces[i]);
                }
                for (int i = 0; i < pieces.Length; i++)
                {
                    var whole = await store.GetAsync(i) ?? throw new Exception($"{what}: piece {i} of {pieces[i].Length} bytes cannot be read");
                    if (!whole.AsSpan().SequenceEqual(pieces[i])) throw new Exception($"{what}: piece {i} has {whole.Length} bytes, expected {pieces[i].Length}, or other content");
                    var end = await store.GetAsync(i, pieces[i].Length - 1, pieceLength) ?? throw new Exception($"{what}: the end of piece {i} cannot be read");
                    if (end.Length != 1 || end[0] != pieces[i][^1]) throw new Exception($"{what}: the end of piece {i} has {end.Length} bytes, expected 1, or another value");
                }
            }
            finally { await store.DisposeAsync(); await DropStoreDir(basePath); }
        }
    }

    /// <summary>A piece that ends a file in the middle of the torrent arrives with a wrong byte: it is asked for again at its own length.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task V2SeveralFiles_BrokenLastPieceOfAFile_IsFetchedAgain()
    {
        var files = V2Files();
        await using var seedClient = NewTcpOnlyClient();
        await using var leechClient = NewTcpOnlyClient();
        var seed = await seedClient.SeedAsync("Set", files, V2Options(false, 32768));
        int piece = seed.Files!.First(f => f.Path == "data/x.bin").EndPiece;
        if (seed.PieceLengthAt(piece) is not (90_002 - 2 * 32768)) throw new Exception($"fixture: piece {piece} has {seed.PieceLengthAt(piece)} bytes");
        seed._store = new WrongOnceStore(seed._store!, piece);
        var leech = leechClient.Add(seed.TorrentFileBytes!);
        int refused = 0;
        leech.OnWarning += w => { if (w.Contains("failed verification")) refused++; };
        await ConnectTwo(leech, seed);
        await V2WaitFor(() => leech.Done, 45, () => $"{leech.CompletedPieces}/{leech.PieceCount} pieces in 45 s, {refused} refused");
        if (refused != 1) throw new Exception($"fixture: {refused} pieces were refused instead of 1");
        await V2CheckContent(leech, files, "after a broken piece");
    }

    private sealed class WrongOnceStore(IChunkStore inner, int piece) : IChunkStore
    {
        private int _done;
        public int ChunkLength => inner.ChunkLength;
        public Task PutAsync(int index, ReadOnlyMemory<byte> data, CancellationToken ct = default) => inner.PutAsync(index, data, ct);
        public Task<byte[]?> GetAsync(int index, CancellationToken ct = default) => inner.GetAsync(index, ct);
        public async Task<byte[]?> GetAsync(int index, int offset, int length, CancellationToken ct = default)
        {
            var data = await inner.GetAsync(index, offset, length, ct);
            if (data == null || index != piece || Interlocked.Exchange(ref _done, 1) != 0) return data;
            data = (byte[])data.Clone();
            data[0] ^= 1;
            return data;
        }
        public Task RemoveAsync(int index, CancellationToken ct = default) => inner.RemoveAsync(index, ct);
        public Task ClearAsync(CancellationToken ct = default) => inner.ClearAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>A v1 client in the swarm of a hybrid torrent asks for whole pieces, the zeros between two files included, and checks them by SHA-1.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task V2Hybrid_V1Peer_GetsThePaddingToo()
    {
        await using var client = NewTcpOnlyClient();
        var seed = await client.SeedAsync("Set", V2Files(), V2Options(true, 32768));
        var info = BencodeDecoder.DecodeDictionary(seed.InfoDictBytes!, 0).value;
        long length = ((List<object>)info["files"]).Sum(f => (long)((Dictionary<string, object>)f)["length"]);
        var hashes = ((byte[])info["pieces"]).Chunk(20).ToArray();

        Wire atSeed = new(), v1 = new();
        atSeed.SendRaw = data => { v1.DataReceived(data); return Task.CompletedTask; };
        v1.SendRaw = data => { atSeed.DataReceived(data); return Task.CompletedTask; };
        await UtMetadataV2Tests_PerformHandshakes(atSeed, v1);
        seed.Wires.Add(atSeed);
        seed.OnWireWithMetadata(atSeed);
        await v1.Interested();
        await V2WaitFor(() => !v1.PeerChoking, 10, () => "the seeder did not unchoke the v1 peer");

        for (int i = 0; i < hashes.Length; i++)
        {
            var piece = new byte[(int)Math.Min(32768, length - i * 32768L)];
            for (int offset = 0; offset < piece.Length; offset += V2Leaf)
            {
                var answer = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                int want = Math.Min(V2Leaf, piece.Length - offset);
                await v1.Request(i, offset, want, (error, data) => { if (data != null) answer.TrySetResult(data); else answer.TrySetException(error ?? new Exception("no data")); });
                var block = await answer.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (block.Length != want) throw new Exception($"piece {i}: {block.Length} bytes instead of {want} at {offset}");
                block.CopyTo(piece, offset);
            }
            if (!SHA1.HashData(piece).AsSpan().SequenceEqual(hashes[i])) throw new Exception($"piece {i} of {hashes.Length}: a v1 client refuses it");
        }
    }

    // ── Magnet links ──

    /// <summary>The metadata of a hybrid torrent from a peer has no v2 piece hashes. It has the v1 ones, and those are enough.</summary>
    [TestMethod(Timeout = 120000)]
    public async Task V2Hybrid_Magnet_CheckedByItsV1Hashes()
    {
        var files = V2Files();
        await using var seedClient = NewTcpOnlyClient();
        var seed = await seedClient.SeedAsync("Set", files, V2Options(true, 32768));
        foreach (var magnet in new[] { $"magnet:?xt=urn:btih:{seed.InfoHash}", $"magnet:?xt=urn:btih:{seed.InfoHash}&xt=urn:btmh:1220{seed.V2InfoHash}" })
        {
            await using var leechClient = NewTcpOnlyClient();
            var leech = leechClient.Add(magnet);
            await V2CheckDownload(leech, seed, files, magnet);
            if (leech.PieceCount != seed.PieceCount) throw new Exception($"{magnet}: {leech.PieceCount} pieces instead of {seed.PieceCount}");
            var saved = TorrentParser.Parse(leech.TorrentFileBytes!);
            if (saved.PieceHashAlgorithm != "SHA-1" || saved.InfoHash != seed.InfoHash) throw new Exception($"{magnet}: saved, it is another torrent");
        }
    }

    // ── A magnet link with nothing but a v2 hash ──

    [TestMethod(Timeout = 120000)]
    public async Task V2OnlyMagnet_PieceHashesComeFromThePeer()
    {
        var files = V2Files();
        await using var seedClient = NewTcpOnlyClient();
        await using var leechClient = NewTcpOnlyClient();
        var seed = await seedClient.SeedAsync("Set", files, V2Options(false, 32768));
        var leech = leechClient.Add($"magnet:?xt=urn:btmh:1220{seed.V2InfoHash}&tr={Uri.EscapeDataString("wss://tracker-one.invalid/announce")}");
        await V2CheckDownload(leech, seed, files, "v2 magnet link");

        // What is stored for after a restart has everything: parsing it needs no peer.
        var saved = TorrentParser.Parse(leech.TorrentFileBytes!);
        if (!saved.PieceHashes.SelectMany(h => h).SequenceEqual(TorrentParser.Parse(seed.TorrentFileBytes!).PieceHashes.SelectMany(h => h))) throw new Exception("the saved torrent has other piece hashes");
        if (saved.AnnounceUrls?.Contains("wss://tracker-one.invalid/announce") != true) throw new Exception("the saved torrent has lost its tracker");
    }

    /// <summary>More piece hashes than another client answers in one message (512): libtorrent's torrent, asked for as if it came from a magnet link.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task V2PieceHashes_MoreThan512_AskedForInParts()
    {
        var whole = TorrentParser.Parse(LoadFixture("v2_hybrid.torrent"));
        var seed = new Torrent();
        seed.SetMetadata(whole);
        var bare = TorrentParser.ParseInfoDictV2(whole.InfoDictBytes!, Convert.FromHexString(whole.V2InfoHash)) ?? throw new Exception("fixture: the info dict was not parsed");
        if (bare.PieceLayers.Count != 0) throw new Exception("fixture: the info dict has piece hashes");
        var asked = new List<Bep52WireMessages.HashRequest>();
        await TorrentParser.FetchPieceLayersAsync(bare, request =>
        {
            asked.Add(request);
            var (hashes, proof) = seed.TryBuildV2HashesPayload(request) ?? throw new Exception($"refused: {request.Length} from {request.Index}");
            var answer = new Bep52WireMessages.Hashes(request.PiecesRoot, request.BaseLayer, request.Index, request.Length, request.ProofLayers, hashes.Concat(proof).ToArray());
            if (!MerkleProofVerifier.Verify(answer)) throw new Exception($"{request.Length} from {request.Index} do not lead to the root");
            return Task.FromResult(answer.HashList);
        });
        if (asked.Any(r => r.Length > 512)) throw new Exception($"{asked.Max(r => r.Length)} hashes asked for at once");
        if (asked.Count(r => r.Index > 0) == 0) throw new Exception("fixture: no file needed a second request");
        foreach (var (root, layer) in whole.PieceLayers)
            if (!bare.PieceLayers.TryGetValue(root, out var got) || !got.AsSpan().SequenceEqual(layer)) throw new Exception("other piece hashes than the torrent has");
        if (bare.PieceHashAlgorithm != "SHA-256") throw new Exception("the piece hashes that came are not used");
    }

    [TestMethod(Timeout = 60000)]
    public async Task V2OnlyMagnet_PeerWithoutThePieceHashesYet_IsAskedAgain()
    {
        var before = Torrent.PieceLayerRetryDelay;
        Torrent.PieceLayerRetryDelay = TimeSpan.FromMilliseconds(500);
        try
        {
            await using var seedClient = NewTcpOnlyClient();
            await using var leechClient = NewTcpOnlyClient();
            var data = MakeDeterministicData(100_000, 206);
            var seed = await seedClient.SeedAsync("later.bin", data, V2Options(false, V2Leaf));
            var (root, layer) = seed.PieceLayers.Single();
            seed.PieceLayers.Remove(root);
            var leech = leechClient.Add($"magnet:?xt=urn:btmh:1220{seed.V2InfoHash}");
            string? warning = null;
            leech.OnWarning += w => warning ??= w;
            await ConnectTwo(leech, seed);
            await V2WaitFor(() => warning != null, 20, () => "the refusal was not reported");
            if (leech.HasMetadata) throw new Exception("the torrent has metadata without its piece hashes");
            seed.PieceLayers[root] = layer;
            await V2WaitFor(() => leech.Done, 30, () => $"not complete 30 s after the peer had the piece hashes; metadata: {leech.HasMetadata}, first warning: {warning}");
            if (!(await leech.ReadFileAsync(0)).AsSpan().SequenceEqual(data)) throw new Exception("other content");
        }
        finally { Torrent.PieceLayerRetryDelay = before; }
    }

    // ── What libtorrent asks for ──

    /// <summary>libtorrent asks in blocks of 512, for a single hash at the end, and leaves out the part of the way to the root that it knows.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task V2HashRequests_AsLibtorrentAsks_AreAnswered()
    {
        await Task.CompletedTask;
        var torrent = new Torrent();
        torrent.SetMetadata(TorrentParser.Parse(LoadFixture("v2_hybrid.torrent")));
        int file = Array.FindIndex(torrent.Files!, f => f.Length == 342_230_630);
        var root = torrent.FileRoots[file];
        var row = torrent.PieceLayers[root].Chunk(32).ToList();
        if (row.Count != 653) throw new Exception($"fixture: {row.Count} pieces instead of 653");
        var missing = new byte[32];
        for (int i = 0; i < 5; i++) missing = SHA256.HashData(missing.Concat(missing).ToArray()); // pieces of 512 KiB: 5 levels up
        while (row.Count < 1024) row.Add(missing);

        foreach (var (index, count, proofLayers, proofHashes) in new (uint, uint, uint, int)[]
        {
            (0, 512, 9, 1), (512, 512, 9, 1), (512, 512, 0, 0), (512, 128, 9, 3), (640, 16, 5, 2), (652, 1, 9, 10), (652, 1, 0, 1), (0, 1024, 9, 0),
        })
        {
            var request = new Bep52WireMessages.HashRequest(root, 5, index, count, proofLayers);
            var what = $"{count} hashes from {index} with {proofLayers} proof layers";
            var (hashes, proof) = torrent.TryBuildV2HashesPayload(request) ?? throw new Exception($"{what}: refused");
            if (!hashes.SelectMany(h => h).SequenceEqual(row.Skip((int)index).Take((int)count).SelectMany(h => h))) throw new Exception($"{what}: other hashes");
            if (proof.Length != proofHashes) throw new Exception($"{what}: {proof.Length} proof hashes instead of {proofHashes}");
            // Follow the way up with the tree of this test.
            var level = row;
            uint at = index;
            for (uint width = count; width > 1; width /= 2) { level = V2NextRow(level); at /= 2; }
            foreach (var hash in proof)
            {
                if (!hash.AsSpan().SequenceEqual(level[(int)(at ^ 1)])) throw new Exception($"{what}: a wrong proof hash");
                level = V2NextRow(level);
                at /= 2;
            }
            // And as a message: both sides count the hashes the same way.
            var wire = Bep52WireMessages.Encode(new Bep52WireMessages.Hashes(root, 5, index, count, proofLayers, hashes.Concat(proof).ToArray()));
            if (wire.Length == 0) throw new Exception($"{what}: empty message");
        }
    }

    private static List<byte[]> V2NextRow(List<byte[]> row) => row.Chunk(2).Select(pair => SHA256.HashData(pair[0].Concat(pair[1]).ToArray())).ToList();

    // ── Web seed ──

    /// <summary>The files on a web server under the torrent's name, one of them in a folder of the same name.</summary>
    [TestMethod(Timeout = 60000)]
    public async Task V2SeveralFiles_FromAWebServer()
    {
        if (OperatingSystem.IsBrowser()) throw new UnsupportedTestException("HttpListener not available in browser");
        (string path, byte[] data)[] files = [.. V2Files(), ("Set/inner.bin", MakeDeterministicData(40_000, 207))];
        using var server = new HttpListener();
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
        server.Prefixes.Add($"http://localhost:{port}/");
        server.Start();
        var asked = new System.Collections.Concurrent.ConcurrentBag<string>();
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch { return; }
                var path = Uri.UnescapeDataString(context.Request.Url!.AbsolutePath);
                asked.Add(path);
                var data = files.FirstOrDefault(f => "/Set/" + f.path == path).data;
                var range = context.Request.Headers["Range"]?.Replace("bytes=", "").Split('-').Select(int.Parse).ToArray();
                if (data == null || range == null) context.Response.StatusCode = 404;
                else
                {
                    context.Response.StatusCode = 206;
                    context.Response.Headers["Content-Range"] = $"bytes {range[0]}-{range[1]}/{data.Length}";
                    context.Response.OutputStream.Write(data, range[0], range[1] - range[0] + 1);
                }
                context.Response.Close();
            }
        });
        try
        {
            foreach (var hybrid in new[] { false, true })
            {
                var options = V2Options(hybrid, 32768);
                options.WebSeeds = new[] { $"http://localhost:{port}/" };
                var (bytes, _) = TorrentCreator.CreateFromMultipleFiles("Set", files, options);
                await using var client = NewTcpOnlyClient();
                var torrent = client.Add(bytes);
                await V2WaitFor(() => torrent.Done, 20, () => $"hybrid {hybrid}: {torrent.CompletedPieces}/{torrent.PieceCount} pieces in 20 s; asked for {string.Join(", ", asked.Distinct())}");
                await V2CheckContent(torrent, files, $"from a web server, hybrid {hybrid}");
            }
        }
        finally { server.Stop(); await serving; }
    }

    /// <summary>
    /// The same in a browser, where the pieces go from the web server to the store without passing through .NET, several per request.
    /// A request is a range of one file, so it has to end where the file does. The web server is the one this page comes from.
    /// </summary>
    [TestMethod(Timeout = 60000)]
    public async Task V2SeveralFiles_FromAWebServer_IntoBrowserStorage()
    {
        if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("OPFS is a browser store");
        var dist = new Uri(new Uri(SpawnJSRuntime.Instance.Get<string>("document.baseURI")!), "lib/bootstrap/dist/").AbsoluteUri;
        var files = new List<(string path, byte[] data)>();
        foreach (var name in new[] { "bootstrap-grid.css", "bootstrap-reboot.css", "bootstrap.css" })
        {
            using var response = await SpawnJSRuntime.Instance.Fetch($"{dist}css/{name}");
            if (response.Status != 200) throw new Exception($"{name}: HTTP {response.Status}");
            using var buffer = await response.ArrayBuffer();
            using var bytes = new Uint8Array(buffer);
            files.Add((name, bytes.ReadBytes()));
        }
        if (files.Any(f => f.data.Length % 32768 == 0) || files.Sum(f => f.data.Length) > Torrent.ZeroCopySpanBytes) throw new Exception("these files cannot show a request that runs past the end of one");
        foreach (var layout in new[] { TorrentStorageLayout.PieceFiles, TorrentStorageLayout.ContentFiles })
            foreach (var hybrid in new[] { false, true })
            {
                var what = $"{layout}, hybrid {hybrid}";
                var root = $"wt-v2-web-{Guid.NewGuid():N}";
                var options = V2Options(hybrid, 32768);
                options.WebSeeds = new[] { dist };
                var (torrentBytes, _) = TorrentCreator.CreateFromMultipleFiles("css", files.ToArray(), options);
                try
                {
                    await using var client = MakeRootedClient(root, layout, webSeeds: true);
                    var torrent = client.Add(torrentBytes);
                    var errors = new List<string>();
                    torrent.OnError += errors.Add;
                    torrent.OnWarning += errors.Add;   // a request past the end of a file brings nothing for the pieces behind it: "failed verification"
                    await V2WaitFor(() => torrent.Done, 12, () => $"{what}: {torrent.CompletedPieces}/{torrent.PieceCount} pieces in 12 s. {errors.FirstOrDefault()}");
                    if (errors.Count > 0) throw new Exception($"{what}: {errors[0]}");
                    if (torrent.ZeroCopyPiecesVerified < torrent.PieceCount) throw new Exception($"{what}: only {torrent.ZeroCopyPiecesVerified} of {torrent.PieceCount} pieces took the browser's way");
                    await torrent.UnpackTask;
                    await V2CheckContent(torrent, files.ToArray(), what);
                }
                finally { await DropStoreDir(root); await DropStoreDir(root + "-files"); }
            }
    }
}
