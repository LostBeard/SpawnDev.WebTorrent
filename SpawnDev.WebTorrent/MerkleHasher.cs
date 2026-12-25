using System.Security.Cryptography;

namespace SpawnDev.WebTorrent;

/// <summary>
/// BEP 52 (BitTorrent v2) Merkle tree hasher. Computes piece-layer and file-root hashes
/// for v2 torrents using SHA-256 over 16 KiB leaves. All operations are pure and thread-safe.
///
/// Spec: https://www.bittorrent.org/beps/bep_0052.html
///
/// Key invariants:
/// - Leaf size is always 16 KiB (<see cref="LeafSize"/>), regardless of piece size.
/// - Piece size must be a power-of-two multiple of the leaf size (16 KiB, 32 KiB, 64 KiB, 128 KiB, ...).
/// - The last leaf of a file covers only the bytes that are there; it is not filled up to 16 KiB.
/// - Leaves beyond the end of the file count as 32 zero bytes, NOT as the hash of a block of zeros
///   (see <see cref="PadHashAtLevel"/>).
/// <para>
/// ⚠️ Until 4.2.27 both of these were done the other way, so almost every v2 or hybrid torrent made here has file roots that no other client
/// accepts. <see cref="Torrent"/> still accepts such a torrent; nothing makes one any more.
/// </para>
/// </summary>
public static class MerkleHasher
{
    /// <summary>BEP 52 leaf size: 16 KiB.</summary>
    public const int LeafSize = 16384;

    /// <summary>SHA-256 digest length in bytes.</summary>
    public const int HashSize = 32;

    private static readonly byte[][] _padHashCache = new byte[64][]; // supports trees up to 2^64 leaves, way beyond practical

    /// <summary>
    /// What stands in a file's hash tree for the parts beyond the end of the file. At level 0, the leaves, 32 zero bytes (BEP 52: "the
    /// remaining leaf hashes beyond the end of the file ... are set to zero"). Each higher level is SHA-256 of two copies of
    /// the level below. Values are memoized.
    /// </summary>
    public static byte[] PadHashAtLevel(int level)
    {
        if (level < 0) throw new ArgumentOutOfRangeException(nameof(level));
        if (level >= _padHashCache.Length) throw new ArgumentOutOfRangeException(nameof(level), "Tree level beyond practical range.");

        var cached = Volatile.Read(ref _padHashCache[level]);
        if (cached != null) return cached;

        byte[] computed;
        if (level == 0)
        {
            computed = new byte[HashSize];
        }
        else
        {
            var below = PadHashAtLevel(level - 1);
            var concat = new byte[HashSize * 2];
            Buffer.BlockCopy(below, 0, concat, 0, HashSize);
            Buffer.BlockCopy(below, 0, concat, HashSize, HashSize);
            computed = SHA256.HashData(concat);
        }

        Volatile.Write(ref _padHashCache[level], computed);
        return computed;
    }

    /// <summary>
    /// Hashes a single leaf: 16 KiB, or what is left of the file for its last one.
    /// </summary>
    public static byte[] HashLeaf(ReadOnlySpan<byte> leafContent)
    {
        if (leafContent.Length > LeafSize)
            throw new ArgumentException($"Leaf content exceeds {LeafSize} bytes.", nameof(leafContent));
        return SHA256.HashData(leafContent);
    }

    /// <summary>What a leaf beyond the end of a file was until 4.2.27: the hash of 16 KiB of zeros. For checking torrents made then.</summary>
    internal static readonly byte[] EmptyLeafBefore4228 = SHA256.HashData(new byte[LeafSize]);

    /// <summary><see cref="PadHashAtLevel"/> as it was until 4.2.27. For torrents made then.</summary>
    internal static byte[] PadHashBefore4228(int level)
    {
        var pad = EmptyLeafBefore4228;
        for (int i = 0; i < level; i++) pad = SHA256.HashData([.. pad, .. pad]);
        return pad;
    }

    /// <summary>The last leaf of a file as it was hashed until 4.2.27: filled up with zeros. For checking torrents made then.</summary>
    internal static byte[] HashLeafBefore4228(ReadOnlySpan<byte> leafContent)
    {
        Span<byte> filled = stackalloc byte[LeafSize]; // zeros
        leafContent.CopyTo(filled);
        return SHA256.HashData(filled);
    }

    /// <summary>
    /// Computes the Merkle root of a list of hashes, treating them as leaves at the given tree
    /// level. Pads the list to the next power of two using the level's zero-pad hash, then
    /// combines pairwise with SHA-256 until a single root remains.
    /// </summary>
    /// <param name="hashes">Input hashes, each exactly <see cref="HashSize"/> bytes.</param>
    /// <param name="level">The Merkle-tree level at which these hashes live. Level 0 means
    /// the inputs are leaf hashes (SHA-256 of 16 KiB blocks). A higher level is appropriate
    /// when the inputs are already piece-layer roots (level = log2(piece_size / leaf_size)).</param>
    public static byte[] ComputeRoot(IReadOnlyList<byte[]> hashes, int level) => ComputeRoot(hashes, PadHashAtLevel(level));

    /// <param name="hashes">See <see cref="ComputeRoot(IReadOnlyList{byte[]}, int)"/>.</param>
    /// <param name="padHash">What stands for the hashes that are missing up to the next power of two.</param>
    private static byte[] ComputeRoot(IReadOnlyList<byte[]> hashes, byte[] padHash)
    {
        if (hashes == null) throw new ArgumentNullException(nameof(hashes));
        if (hashes.Count == 0) throw new ArgumentException("At least one hash is required.", nameof(hashes));
        foreach (var h in hashes)
        {
            if (h == null || h.Length != HashSize)
                throw new ArgumentException($"All hashes must be exactly {HashSize} bytes.", nameof(hashes));
        }

        // Copy into a mutable working buffer padded to the next power of two at this level.
        int n = 1;
        while (n < hashes.Count) n <<= 1;

        var current = new byte[n][];
        for (int i = 0; i < hashes.Count; i++) current[i] = hashes[i];
        if (hashes.Count < n)
        {
            for (int i = hashes.Count; i < n; i++) current[i] = padHash;
        }

        while (current.Length > 1)
        {
            int half = current.Length / 2;
            var next = new byte[half][];
            var pair = new byte[HashSize * 2];
            for (int i = 0; i < half; i++)
            {
                Buffer.BlockCopy(current[2 * i], 0, pair, 0, HashSize);
                Buffer.BlockCopy(current[2 * i + 1], 0, pair, HashSize, HashSize);
                next[i] = SHA256.HashData(pair);
            }
            current = next;
        }

        return current[0];
    }

    /// <summary>
    /// Computes ONE piece's Merkle root from its already-computed level-0 LEAF hashes, matching
    /// <see cref="ComputePieceLayer"/>'s per-piece logic exactly (line-for-line: fill the empty trailing
    /// leaf slots with <see cref="PadHashAtLevel"/>(0), then <see cref="ComputeRoot"/> at level 0; a
    /// single-leaf piece returns the leaf hash directly).
    /// <para>
    /// This is the .NET half of the ZERO-COPY browser download: the 16 KiB leaves are hashed in JS
    /// (SubtleCrypto over views of the fetched <c>Uint8Array</c>) so the piece bytes never enter the .NET heap — only the small 32-byte leaf
    /// hashes cross the boundary to build the tree here. Verified byte-identical to
    /// <c>ComputePieceLayer(piece)[0]</c> by the MerkleLeafHashSplit guard test.
    /// </para>
    /// </summary>
    /// <param name="actualLeafHashes">Leaf hashes for the leaves holding actual content (count may be
    /// less than <paramref name="leavesPerPiece"/> for the file's final piece).</param>
    /// <param name="leavesPerPiece"><c>pieceSize / 16 KiB</c> — a power of two ≥ 1. For a file that fits in one piece: the leaves it has,
    /// rounded up to a power of two, because its root is the piece's hash.</param>
    public static byte[] ComputePieceRootFromLeafHashes(IReadOnlyList<byte[]> actualLeafHashes, int leavesPerPiece)
        => ComputePieceRootFromLeafHashes(actualLeafHashes, leavesPerPiece, PadHashAtLevel(0));

    internal static byte[] ComputePieceRootFromLeafHashes(IReadOnlyList<byte[]> actualLeafHashes, int leavesPerPiece, byte[] emptyLeaf)
    {
        if (actualLeafHashes == null || actualLeafHashes.Count == 0)
            throw new ArgumentException("At least one leaf hash is required.", nameof(actualLeafHashes));
        if (leavesPerPiece < 1 || (leavesPerPiece & (leavesPerPiece - 1)) != 0)
            throw new ArgumentException("leavesPerPiece must be a power of two >= 1.", nameof(leavesPerPiece));
        if (actualLeafHashes.Count > leavesPerPiece)
            throw new ArgumentException("More leaf hashes than leavesPerPiece.", nameof(actualLeafHashes));
        foreach (var h in actualLeafHashes)
            if (h == null || h.Length != HashSize)
                throw new ArgumentException($"All leaf hashes must be exactly {HashSize} bytes.", nameof(actualLeafHashes));

        var pieceLeafHashes = new byte[leavesPerPiece][];
        int actualLeaves = actualLeafHashes.Count;
        for (int li = 0; li < actualLeaves; li++) pieceLeafHashes[li] = actualLeafHashes[li];
        if (actualLeaves < leavesPerPiece)
        {
            for (int li = actualLeaves; li < leavesPerPiece; li++) pieceLeafHashes[li] = emptyLeaf;
        }
        return leavesPerPiece == 1 ? pieceLeafHashes[0] : ComputeRoot(pieceLeafHashes, level: 0);
    }

    /// <summary>
    /// Computes the per-piece Merkle-root hashes (the "piece layer") for a file of the given
    /// content and piece size. Each piece contains exactly <c>pieceSize / 16 KiB</c> leaves;
    /// the final piece may cover less than <paramref name="pieceSize"/> bytes of actual file
    /// content (the leaf slots it leaves empty are filled with <see cref="PadHashAtLevel"/>(0) before the piece root is computed).
    /// </summary>
    /// <param name="fileContent">The raw file bytes.</param>
    /// <param name="pieceSize">Piece size in bytes. Must be a power-of-two multiple of
    /// <see cref="LeafSize"/>.</param>
    /// <returns>One hash per piece, in order.</returns>
    public static byte[][] ComputePieceLayer(ReadOnlySpan<byte> fileContent, int pieceSize)
    {
        ValidatePieceSize(pieceSize);
        int leavesPerPiece = pieceSize / LeafSize;
        int leafLevelLog2 = Log2(leavesPerPiece);

        if (fileContent.Length == 0) return Array.Empty<byte[]>();

        long totalPieces = (fileContent.Length + pieceSize - 1L) / pieceSize;
        var result = new byte[totalPieces][];

        for (long pieceIdx = 0; pieceIdx < totalPieces; pieceIdx++)
        {
            long pieceOffset = pieceIdx * pieceSize;
            long pieceEnd = Math.Min(pieceOffset + pieceSize, fileContent.Length);
            int pieceLen = (int)(pieceEnd - pieceOffset);

            // Leaves that have actual file content in this piece.
            int actualLeaves = (pieceLen + LeafSize - 1) / LeafSize;

            var pieceLeafHashes = new byte[leavesPerPiece][];
            for (int li = 0; li < actualLeaves; li++)
            {
                int leafOffset = li * LeafSize;
                int leafLen = Math.Min(LeafSize, pieceLen - leafOffset);
                pieceLeafHashes[li] = HashLeaf(fileContent.Slice((int)pieceOffset + leafOffset, leafLen));
            }
            if (actualLeaves < leavesPerPiece)
            {
                var zeroLeaf = PadHashAtLevel(0);
                for (int li = actualLeaves; li < leavesPerPiece; li++) pieceLeafHashes[li] = zeroLeaf;
            }

            result[pieceIdx] = leavesPerPiece == 1
                ? pieceLeafHashes[0]
                : ComputeRoot(pieceLeafHashes, level: 0);
        }

        return result;
    }

    /// <summary>
    /// Computes the file Merkle root for BEP 52. If the file fits in a single piece (or less),
    /// the root is the Merkle root of its 16 KiB leaves (level-0 padding). Otherwise the root
    /// is the Merkle root of the piece-layer hashes (pieced-level padding).
    /// </summary>
    public static byte[] ComputeFileRoot(ReadOnlySpan<byte> fileContent, int pieceSize)
    {
        ValidatePieceSize(pieceSize);

        if (fileContent.Length == 0)
        {
            // An empty file has no root in BEP 52. Defining one here makes the helper total.
            return (byte[])PadHashAtLevel(0).Clone();
        }

        if (fileContent.Length <= pieceSize)
        {
            // Single piece. File root is the Merkle root over the file's leaves, padded to
            // a power of two at level 0.
            int actualLeaves = (fileContent.Length + LeafSize - 1) / LeafSize;
            var leaves = new byte[actualLeaves][];
            for (int li = 0; li < actualLeaves; li++)
            {
                int leafOffset = li * LeafSize;
                int leafLen = Math.Min(LeafSize, fileContent.Length - leafOffset);
                leaves[li] = HashLeaf(fileContent.Slice(leafOffset, leafLen));
            }
            return actualLeaves == 1 ? leaves[0] : ComputeRoot(leaves, level: 0);
        }

        // Multi-piece file. Compute the piece layer, then take the Merkle root of those hashes
        // at the piece-layer level.
        var pieceRoots = ComputePieceLayer(fileContent, pieceSize);
        int leavesPerPiece = pieceSize / LeafSize;
        int pieceLevel = Log2(leavesPerPiece);
        return pieceRoots.Length == 1 ? pieceRoots[0] : ComputeRoot(pieceRoots, level: pieceLevel);
    }

    /// <summary>
    /// Create a new incremental BEP 52 Merkle hasher for streaming input. The hasher
    /// accepts data in any-sized chunks via <see cref="IncrementalMerkleHasher.Update"/>
    /// and produces the same file root + piece layer that
    /// <see cref="ComputeFileRoot"/> / <see cref="ComputePieceLayer"/> would produce on
    /// the full concatenation of those chunks. Memory usage is bounded (one piece worth
    /// of leaf hashes + the per-piece root list), suitable for multi-GiB files.
    /// </summary>
    public static IncrementalMerkleHasher CreateIncremental(int pieceSize) => new IncrementalMerkleHasher(pieceSize);

    /// <summary>
    /// Whether these are the piece hashes of the file with this root. The hashes are not covered by the info hash, so whoever hands out a
    /// .torrent can change them: the root, which is covered, is what makes them trustworthy.
    /// </summary>
    /// <param name="layer">The file's piece hashes, concatenated.</param>
    /// <param name="fileRoot">The file's root.</param>
    /// <param name="fileLength">The file's length.</param>
    /// <param name="pieceSize">The torrent's piece length.</param>
    internal static bool IsPieceLayerOf(byte[] layer, byte[] fileRoot, long fileLength, int pieceSize)
    {
        ValidatePieceSize(pieceSize);
        long count = (fileLength + pieceSize - 1L) / pieceSize;
        if (count < 1 || layer.Length != count * HashSize) return false;
        var hashes = new byte[count][];
        for (int i = 0; i < hashes.Length; i++) hashes[i] = layer.AsSpan(i * HashSize, HashSize).ToArray();
        int level = Log2(pieceSize / LeafSize);
        if (ComputeRoot(hashes, PadHashAtLevel(level)).AsSpan().SequenceEqual(fileRoot)) return true;
        // a torrent made here before 4.2.28
        return ComputeRoot(hashes, PadHashBefore4228(level)).AsSpan().SequenceEqual(fileRoot);
    }

    private static void ValidatePieceSize(int pieceSize)
    {
        if (pieceSize < LeafSize)
            throw new ArgumentOutOfRangeException(nameof(pieceSize), $"Piece size must be at least {LeafSize} bytes (16 KiB).");
        if (pieceSize % LeafSize != 0)
            throw new ArgumentOutOfRangeException(nameof(pieceSize), $"Piece size must be a multiple of {LeafSize}.");
        int leavesPerPiece = pieceSize / LeafSize;
        if ((leavesPerPiece & (leavesPerPiece - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(pieceSize), "Piece size divided by leaf size must be a power of two.");
    }

    private static int Log2(int powerOfTwo)
    {
        int log = 0;
        while ((1 << log) < powerOfTwo) log++;
        return log;
    }
}
