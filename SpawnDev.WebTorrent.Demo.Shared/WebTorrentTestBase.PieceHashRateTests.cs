using System.Diagnostics;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;
using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

/// <summary>
/// What piece verification actually costs in the browser, through the REAL
/// <see cref="IPieceHashEngine"/> the client uses.
/// </summary>
/// <remarks>
/// <para>
/// ⭐⭐ MEASURED 2026-09-14 under PMT (PUBLISHED build), 4 MiB, best of 3:
/// </para>
/// <code>
///   .NET SystemCryptoPieceHashEngine   59.2 ms     68 MB/s
///   SubtleCrypto, same bytes, same run  2.5 ms   1629 MB/s   -> 24x
/// </code>
/// <para>
/// 🔴 AND THE MEASUREMENT ONLY MEANS ANYTHING PUBLISHED. The same comparison under
/// <c>dotnet run</c> reported .NET at ~4 MB/s and a 500x ratio - wrong by 17x, because a build does not
/// relink or wasm-opt the runtime while SubtleCrypto is native browser code and does not care. Debug and
/// <c>-c Release</c> AGREED with each other, which is exactly what made the wrong number convincing.
/// Never compare a .NET rate against a browser-native one outside a published build.
/// </para>
/// <para>
/// ⚠️ <see cref="SystemCryptoPieceHashEngine"/>'s own summary still claims "adequate on browser (WASM
/// SHA-256 ~200-400 MB/s)" and says it uses "SubtleCrypto via WASM SHA fallback". Both are wrong: it is
/// 68 MB/s, 3-6x under the claim, and it never touches SubtleCrypto.
/// </para>
/// <para>
/// ⚠️ IT HAS TO RUN UNDER PMT, WHICH PUBLISHES. A <c>dotnet run -c Release</c> is a BUILD: no relink, no
/// wasm-opt, and .NET code can be several times slower than the same code published (measured 3.0x
/// elsewhere in SpawnDev). SubtleCrypto is native browser code and is unaffected by build config either
/// way, so measuring the two together in a non-published build flatters the wrong one. That is why this
/// lives here and not beside the probe that first spotted it.
/// </para>
/// <para>
/// ⚠️ The comparison is deliberately SubtleCrypto over the SAME bytes in the SAME run, not a number from
/// another session. A ratio is only meaningful when both terms were measured together.
/// </para>
/// </remarks>
public abstract partial class WebTorrentTestBase
{
    private const string JsSha256 = """
        globalThis.wtSha256 ??= (() => {
          const K = new Int32Array(64), H0 = [], W = new Int32Array(64);
          for (let n = 2, c = 0; c < 64; n++) {
            let prime = true;
            for (let d = 2; d * d <= n; d++) if (n % d === 0) { prime = false; break; }
            if (!prime) continue;
            const part = (x) => ((x - Math.floor(x)) * 4294967296) | 0;
            if (c < 8) H0.push(part(Math.sqrt(n)));
            K[c++] = part(Math.cbrt(n));
          }
          return (data) => {
            const full = new Uint8Array(Math.ceil((data.length + 9) / 64) * 64), v = new DataView(full.buffer), H = Int32Array.from(H0);
            full.set(data); full[data.length] = 128; v.setUint32(full.length - 8, Math.floor(data.length / 536870912)); v.setUint32(full.length - 4, data.length << 3);
            for (let p = 0; p < full.length; p += 64) {
              for (let i = 0; i < 16; i++) W[i] = v.getInt32(p + i * 4);
              for (let i = 16; i < 64; i++) {
                const x = W[i - 15], y = W[i - 2];
                W[i] = (W[i - 16] + W[i - 7] + ((x >>> 7 | x << 25) ^ (x >>> 18 | x << 14) ^ x >>> 3) + ((y >>> 17 | y << 15) ^ (y >>> 19 | y << 13) ^ y >>> 10)) | 0;
              }
              let a = H[0], b = H[1], c = H[2], d = H[3], e = H[4], f = H[5], g = H[6], h = H[7];
              for (let i = 0; i < 64; i++) {
                const t = (h + ((e >>> 6 | e << 26) ^ (e >>> 11 | e << 21) ^ (e >>> 25 | e << 7)) + (e & f ^ ~e & g) + K[i] + W[i]) | 0;
                const u = (((a >>> 2 | a << 30) ^ (a >>> 13 | a << 19) ^ (a >>> 22 | a << 10)) + (a & b ^ a & c ^ b & c)) | 0;
                h = g; g = f; f = e; e = (d + t) | 0; d = c; c = b; b = a; a = (t + u) | 0;
              }
              H[0] += a; H[1] += b; H[2] += c; H[3] += d; H[4] += e; H[5] += f; H[6] += g; H[7] += h;
            }
            const out = new Uint8Array(32), o = new DataView(out.buffer);
            H.forEach((x, i) => o.setInt32(i * 4, x));
            return out;
          };
        })();
        """;

    private const int HashProbeBytes = 4 * 1024 * 1024;   // a production torrent piece
    private const int HashProbeRounds = 3;                // best-of, so one hiccup cannot set the number

    [TestMethod(Timeout = 300000)]
    public async Task<string> PieceHashEngine_BrowserThroughput_StaysAboveItsRegressionFloor()
    {
        if (!OperatingSystem.IsBrowser())
            throw new UnsupportedTestException("this measures the browser/WASM hash path");

        var engine = Client.PieceHashEngine;
        var data = MakeDeterministicData(HashProbeBytes, seed: 77);

        // The REAL engine the client verifies pieces with, on the real API.
        double net = double.MaxValue;
        byte[]? netHash = null;
        for (var r = 0; r < HashProbeRounds; r++)
        {
            var sw = Stopwatch.StartNew();
            netHash = engine.Sha256(data);
            net = Math.Min(net, sw.Elapsed.TotalMilliseconds);
        }

        // SubtleCrypto over the SAME bytes, in the SAME run - the path the zero-copy verify already uses.
        var JS = SpawnJSRuntime.Instance!;
        using var subtle = JS.Get<SubtleCrypto>("crypto.subtle");
        using var ua = HeapView.CreateCopy(new ReadOnlyMemory<byte>(data));
        double js = double.MaxValue;
        byte[]? jsHash = null;
        for (var r = 0; r < HashProbeRounds; r++)
        {
            var sw = Stopwatch.StartNew();
            using (var ab = await subtle.Digest("SHA-256", ua))
            {
                js = Math.Min(js, sw.Elapsed.TotalMilliseconds);
                using var h = new Uint8Array(ab);
                jsHash = h.ReadBytes();
            }
        }

        // SHA-256 written in JavaScript over the same bytes: what this computer and browser do with such a loop right now.
        // Both run on this one thread, so a slow or busy computer slows both.
        JS.CallVoid("eval", JsSha256);
        double plain = double.MaxValue;
        for (var r = 0; r < HashProbeRounds; r++)
        {
            var sw = Stopwatch.StartNew();
            using var h = JS.Call<Uint8Array, Uint8Array>("wtSha256", ua);
            plain = Math.Min(plain, sw.Elapsed.TotalMilliseconds);
            if (!h.ReadBytes().SequenceEqual(jsHash!)) throw new Exception("the JavaScript SHA-256 of this test is wrong, so its time says nothing");
        }

        var mb = HashProbeBytes / 1048576.0;
        var plainRate = mb / (plain / 1000.0);
        var netRate = mb / (net / 1000.0);
        var jsRate = mb / (js / 1000.0);
        var report = $"engine={engine.GetType().Name} {mb:F0}MB best-of-{HashProbeRounds} || "
                   + $".NET {net:F1} ms ({netRate:F0} MB/s) | SubtleCrypto {js:F1} ms ({jsRate:F0} MB/s) | "
                   + $"ratio {(net > 0 && js > 0 ? net / js : 0):F0}x | JavaScript {plain:F1} ms ({plainRate:F0} MB/s), .NET has {netRate / plainRate:P0} of it";

        // Both must agree on the ANSWER, or one of them is not hashing what it claims to and the rates
        // describe two different computations.
        if (netHash == null || jsHash == null || !netHash.SequenceEqual(jsHash))
            throw new Exception($"the two engines disagree on the hash - the rates are not comparable || {report}");

        // A REGRESSION FLOOR by the computer's own speed. Measured 2027-01-01: Chrome 23 % of the JavaScript, Safari 16 to 18 41 to 68 %.
        // 11 % is half of the lowest. Until then it was 35 MB/s, half of what one fast PC does, and a slower or busy one failed without a fault.
        if (netRate < plainRate * 0.11)
            throw new Exception(
                $"browser piece hashing collapsed to {netRate:F1} MB/s, {netRate / plainRate:P0} of the same work in JavaScript (23 % or more when this was written). "
                + $"A 4 MiB piece now costs {net:F0} ms and rescanning a 2.4 GB torrent ~{2400 / netRate:F0} s, "
                + $"all of it blocking WASM. SubtleCrypto did the same work at {jsRate:F0} MB/s in the same "
                + $"run. If this fires under `dotnet run` rather than PMT, suspect the build first || {report}");
        return report;
    }
}
