using SpawnDev.UnitTesting;

namespace SpawnDev.WebTorrent.Demo.Shared;

// RtcPeer with trickle: true, where every address travels in a message of its own.
public abstract partial class WebTorrentTestBase
{
    /// <summary>
    /// The addresses of both sides arrive before the offer and the answer they belong to. The descriptions carry none themselves, so the two can only
    /// connect when the early ones were kept.
    /// </summary>
    [TestMethod(Timeout = 60000)]
    public Task Trickle_AddressesBeforeTheirDescription_AreKept() => TrickleConnects(early: true);

    /// <summary>The usual order: first the description, then the addresses.</summary>
    [TestMethod(Timeout = 60000)]
    public Task Trickle_AddressesAfterTheirDescription_Connect() => TrickleConnects(early: false);

    private static async Task TrickleConnects(bool early)
    {
        await using var a = new RtcPeer(initiator: true, iceServers: System.Array.Empty<string>(), trickle: true);
        await using var b = new RtcPeer(initiator: false, iceServers: System.Array.Empty<string>(), trickle: true);
        var log = new List<string>();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int open = 0;
        a.OnConnect += () => { if (Interlocked.Increment(ref open) == 2) connected.TrySetResult(); };
        b.OnConnect += () => { if (Interlocked.Increment(ref open) == 2) connected.TrySetResult(); };

        // Collects what one side sends until it has its description and at least one address, then hands it over in the order under test.
        async Task Hand(string name, List<SignalData> sent, RtcPeer to)
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (true)
            {
                lock (sent) if (sent.Any(d => d.Type != "candidate") && sent.Any(d => d.Type == "candidate")) break;
                if (DateTime.UtcNow > until) throw new Exception($"fixture: {name} sent {string.Join(", ", sent.Select(d => d.Type))} in 20 s, not a description and an address");
                await Task.Delay(20);
            }
            await Task.Delay(300); // the rest of its addresses
            List<SignalData> all; lock (sent) all = sent.ToList();
            var description = all.Single(d => d.Type != "candidate");
            var bare = new SignalData { Type = description.Type, Sdp = string.Join("\n", description.Sdp!.Split('\n').Where(l => !l.StartsWith("a=candidate:") && !l.StartsWith("a=end-of-candidates"))) };
            var addresses = all.Where(d => d.Type == "candidate").ToList();
            foreach (var d in early ? addresses.Append(bare) : addresses.Prepend(bare))
            {
                try { await to.Signal(d); log.Add($"{name}'s {d.Type} taken"); }
                catch (Exception ex) { log.Add($"{name}'s {d.Type} refused: {ex.Message}"); }
            }
        }

        List<SignalData> fromA = new(), fromB = new();
        a.OnSignal += d => { lock (fromA) fromA.Add(d); };
        b.OnSignal += d => { lock (fromB) fromB.Add(d); };
        await b.InitAsync();
        await a.InitAsync();
        await Hand("initiator", fromA, b);
        await Hand("responder", fromB, a);
        if (await Task.WhenAny(connected.Task, Task.Delay(20000)) != connected.Task)
            throw new Exception($"not connected after 20 s: {string.Join(", ", log)}; {a.PeerConnection?.IceConnectionState} / {b.PeerConnection?.IceConnectionState}");
        if (log.Any(l => l.Contains("refused"))) throw new Exception($"connected, but not everything was taken: {string.Join(", ", log)}");
    }
}
