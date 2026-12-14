using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.WebTorrent;

/// <summary>
/// Reads and hashes the pieces of a JS <see cref="Blob"/> (a <c>File</c> from a picker, a drop or OPFS) without the
/// bytes ever entering the .NET heap: each piece is a <c>blob.slice().arrayBuffer()</c> in JS, hashed there by
/// SubtleCrypto, and only the 20/32-byte digests cross into .NET.
/// </summary>
/// <remarks>
/// 🔴 WHY THIS EXISTS. The only browser seed path used to be <c>SeedAsync(name, byte[])</c>, so seeding a picked
/// file meant <c>file.arrayBuffer()</c> + <c>ReadBytes()</c>: the whole file copied into the managed heap, hashed
/// there at 68 MB/s, and copied back out to OPFS piece by piece. A 2 GB file did not fit at all.
/// The v2 leaf hashing mirrors <c>Torrent.VerifyPieceZeroCopyAsync</c> (16 KiB leaves, the final short leaf
/// zero-padded, bounded concurrency, ONE marshal of all of a piece's leaf hashes).
/// </remarks>
internal static class BlobPieces
{
    /// <summary>Pieces read and hashed at once. Each is one piece of JS memory; SubtleCrypto runs them in parallel.</summary>
    internal const int PiecesInFlight = 4;

    internal static SubtleCrypto GetSubtle() => SpawnJSRuntime.Instance.Get<SubtleCrypto>("crypto.subtle");

    /// <summary>Piece <paramref name="index"/> of <paramref name="blob"/> as a JS Uint8Array. The caller owns it.</summary>
    internal static async Task<Uint8Array> ReadPieceAsync(Blob blob, long totalLength, int pieceLength, int index)
    {
        long start = (long)index * pieceLength;
        long end = Math.Min(start + pieceLength, totalLength);
        using var slice = blob.Slice(start, end);
        using var ab = await slice.ArrayBuffer();
        return new Uint8Array(ab);
    }

    /// <summary>One SubtleCrypto digest; only the digest crosses into .NET.</summary>
    internal static async Task<byte[]> DigestAsync(SubtleCrypto subtle, string algorithm, Uint8Array data)
    {
        using var hashAb = await subtle.Digest(algorithm, data);
        using var hashUa = new Uint8Array(hashAb);
        return hashUa.ReadBytes();
    }

    /// <summary>
    /// The BEP 52 leaf hashes of one piece, concatenated (32 bytes a leaf), with the final short leaf zero-padded to
    /// 16 KiB before hashing. Feed them to <see cref="IncrementalMerkleHasher.AddLeafHash"/>.
    /// </summary>
    internal static async Task<byte[]> LeafHashesAsync(SubtleCrypto subtle, Uint8Array piece, int pieceLen)
    {
        int leaves = (pieceLen + MerkleHasher.LeafSize - 1) / MerkleHasher.LeafSize;
        if (leaves == 0) return System.Array.Empty<byte>();
        using var all = new Uint8Array((long)leaves * MerkleHasher.HashSize);
        for (int batchStart = 0; batchStart < leaves; batchStart += Torrent.MaxConcurrentLeafDigests)
        {
            int n = Math.Min(Torrent.MaxConcurrentLeafDigests, leaves - batchStart);
            var inputs = new Uint8Array[n];
            var digests = new Task<ArrayBuffer>[n];
            for (int j = 0; j < n; j++)
            {
                int leafStart = (batchStart + j) * MerkleHasher.LeafSize;
                int leafLen = Math.Min(MerkleHasher.LeafSize, pieceLen - leafStart);
                if (leafLen == MerkleHasher.LeafSize)
                {
                    inputs[j] = piece.SubArray(leafStart, leafStart + leafLen);   // a view, no copy
                }
                else
                {
                    inputs[j] = new Uint8Array(MerkleHasher.LeafSize);             // zero-filled pad, as BEP 52 hashes it
                    using var tail = piece.SubArray(leafStart, leafStart + leafLen);
                    inputs[j].Set(tail, 0);
                }
                digests[j] = subtle.Digest("SHA-256", inputs[j]);
            }
            var hashes = await Task.WhenAll(digests);
            for (int j = 0; j < n; j++)
            {
                using (hashes[j])
                using (var h = new Uint8Array(hashes[j]))
                    all.Set(h, (batchStart + j) * MerkleHasher.HashSize);     // JS-side copy of 32 bytes
                inputs[j].Dispose();
            }
        }
        return all.ReadBytes();                                                  // ONE marshal of the piece's leaf hashes
    }

    /// <summary>What hashing one piece produced: a v1 digest, the v2 leaf hashes, or both (hybrid).</summary>
    internal readonly record struct PieceHashes(byte[]? V1, byte[]? Leaves, int Length);

    /// <summary>
    /// Hash every piece of <paramref name="blob"/>, <see cref="PiecesInFlight"/> at a time, and return the results in
    /// piece order.
    /// </summary>
    /// <param name="blob">The content.</param>
    /// <param name="totalLength">The Blob's size.</param>
    /// <param name="pieceLength">The piece length.</param>
    /// <param name="v1Algorithm">"SHA-1" or "SHA-256" for a v1 digest of each piece, or null for none.</param>
    /// <param name="leaves">Whether to compute the v2 leaf hashes of each piece.</param>
    /// <param name="ct">Cancels between batches of pieces.</param>
    internal static async Task<PieceHashes[]> HashAllAsync(Blob blob, long totalLength, int pieceLength,
        string? v1Algorithm, bool leaves, CancellationToken ct)
    {
        int pieceCount = totalLength == 0 ? 0 : (int)((totalLength + pieceLength - 1) / pieceLength);
        var results = new PieceHashes[pieceCount];
        using var subtle = GetSubtle();
        for (int first = 0; first < pieceCount; first += PiecesInFlight)
        {
            ct.ThrowIfCancellationRequested();
            int n = Math.Min(PiecesInFlight, pieceCount - first);
            var work = new Task<PieceHashes>[n];
            for (int j = 0; j < n; j++) work[j] = HashOneAsync(first + j);
            var done = await Task.WhenAll(work);
            System.Array.Copy(done, 0, results, first, n);
        }
        return results;

        async Task<PieceHashes> HashOneAsync(int index)
        {
            using var piece = await ReadPieceAsync(blob, totalLength, pieceLength, index);
            int len = (int)piece.Length;
            long expected = Math.Min(pieceLength, totalLength - (long)index * pieceLength);
            if (len != expected)
                throw new InvalidOperationException($"piece {index} read {len} bytes, expected {expected}: the Blob changed or could not be read");
            var v1 = v1Algorithm == null ? null : await DigestAsync(subtle, v1Algorithm, piece);
            var lh = leaves ? await LeafHashesAsync(subtle, piece, len) : null;
            return new PieceHashes(v1, lh, len);
        }
    }
}
