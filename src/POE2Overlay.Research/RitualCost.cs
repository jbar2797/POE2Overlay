using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--ritual-cost N</c> — READ-ONLY. With the Favours window open and one item's tribute cost known (read it on its tooltip),
/// scans private memory for that number and for pointers to the offered items, and prints: numbers near a pointer to an item, and
/// tables of 7-ish plausible costs. One of them is where the game keeps the cost of every offer.</summary>
internal static class RitualCost
{
    public static int Run(ProcessHandle process, MemoryReader r, int cost)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
        {
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, r, pat).Distinct())
                if (new Poe2Live(r, s).TryResolve(out _, out _, out _)) { slot = s; break; }
            if (slot != 0) break;
        }
        var live = new Poe2Live(r, slot);
        if (slot == 0 || !live.TryResolve(out var igs, out _, out _)) { Console.WriteLine("Chain not resolved."); return 1; }
        var offers = live.ReadRitualRewards(igs, 2560, 1080);
        if (offers.Count == 0) { Console.WriteLine("Favours window closed."); return 1; }
        // The window's tiles, found again by rect, to get their item entities.
        var items = new Dictionary<long, string>();
        var queue = new Queue<nint>(); queue.Enqueue(P(igs + Poe2.InGameState.UiRoot)); var seen = new HashSet<nint>();
        while (queue.TryDequeue(out var el) && seen.Count < 40000)
        {
            if (el == 0 || !seen.Add(el)) continue;
            r.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var fl);
            if ((fl >> Poe2.UiElement.FlagVisibleBit & 1) == 0 && seen.Count > 1) continue;
            var cb = P(el + Poe2.UiElement.Children); var ce = P(el + Poe2.UiElement.ChildrenEnd);
            if (cb != 0 && ce > cb && (ce - cb) / 8 < 4000) for (var a = cb; a < ce; a += 8) queue.Enqueue(P(a));
            if (!live.TryUiElementRect(el, 2560, 1080, out var x, out var y, out var w, out _)) continue;
            foreach (var o in offers)
                if (MathF.Abs(o.X - x) < 0.5f && MathF.Abs(o.Y - y) < 0.5f && MathF.Abs(o.W - w) < 0.5f && live.IsItemTile(el))
                { items[P(el + Poe2.Ritual.TileSlotItem)] = o.Name ?? "?"; items.TryAdd(el, "tile " + o.Name); }
        }
        foreach (var (a, n) in items) Console.WriteLine($"0x{a:X} {n}");

        var refs = new List<(long At, long To)>(); var hits = new List<long>(); long read = 0; var clock = System.Diagnostics.Stopwatch.StartNew();
        const int Chunk = 4 << 20;
        // Neighbouring regions first merged into jobs of a few MB: three readers at a time, each with its own buffer.
        var jobs = process.EnumerateReadableRegions().SelectMany(g => Enumerable.Range(0, (int)((g.Size + Chunk - 1) / Chunk)).Select(k => (At: g.Address + (nint)((long)k * Chunk), Size: (int)Math.Min(Chunk, g.Size - (long)k * Chunk)))).ToList();
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 3 }, () => (Reader: new MemoryReader(process), Buf: new byte[Chunk]), (job, _, me) =>
        {
            var got = me.Reader.TryReadBytes(job.At, me.Buf.AsSpan(0, job.Size)); if (got < 8) return me;
            Interlocked.Add(ref read, got);
            var q = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(me.Buf.AsSpan(0, got & ~7)); long low = items.Keys.Min(), high = items.Keys.Max();
            for (var i = 0; i < q.Length; i++) if (q[i] >= low && q[i] <= high && items.ContainsKey(q[i])) lock (refs) refs.Add((job.At + i * 8L, q[i]));
            var d = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(me.Buf.AsSpan(0, got & ~3));
            for (var i = 0; i < d.Length; i++) if (d[i] == cost) lock (hits) hits.Add(job.At + i * 4L);
            return me;
        }, _ => { });
        Console.WriteLine($"{read >> 20} MB in {clock.Elapsed.TotalSeconds:0.0} s: {refs.Count} pointers to the offers, {hits.Count} times {cost}");
        hits.Sort();
        foreach (var (at, to) in refs)
        {
            var i = hits.BinarySearch(at - 0x200); if (i < 0) i = ~i;
            for (; i < hits.Count && hits[i] <= at + 0x200; i++) Console.WriteLine($"NEAR pointer 0x{at:X} -> {items[to]}: {cost} at {hits[i] - at:+0;-0}");
        }
        // Follow pointers from each offer (the item, its tile, and whatever points to them) and report where the cost shows up.
        foreach (var g in refs.GroupBy(x => items[x.To].Replace("tile ", "")))
        {
            var from = new Dictionary<long, string>(); var line = new Queue<(long At, int Depth, string Path)>();
            void Add(long a, int depth, string path) { if (a >= 0x10000 && a < 0x7FFFFFFFFFFF && from.Count < 60000 && from.TryAdd(a, path)) line.Enqueue((a, depth, path)); }
            foreach (var x in g) Add((x.At & ~15) - 0x80, 0, $"ref 0x{x.At:X}");
            foreach (var (a, n) in items) if (n.Replace("tile ", "") == g.Key) Add(a, 0, n);
            var found = 0; var b = new byte[0x280];
            while (line.TryDequeue(out var c) && found < 25)
            {
                var got = r.TryReadBytes((nint)c.At, b); if (got < 8) continue;
                for (var o = 0; o + 4 <= got; o += 4) if (BitConverter.ToInt32(b, o) == cost && found++ < 25) Console.WriteLine($"FOUND from {g.Key}: {c.Path} +0x{o:X} (0x{c.At + o:X})");
                if (c.Depth < 2) for (var o = 0; o + 8 <= got; o += 8) Add(BitConverter.ToInt64(b, o), c.Depth + 1, $"{c.Path} +0x{o:X} ->");
            }
            Console.WriteLine($"{g.Key}: {from.Count} blocks followed, {found} found");
        }
        foreach (var g in refs.GroupBy(x => x.To)) Console.WriteLine($"{items[g.Key]}: {string.Join(" ", g.Take(14).Select(x => $"0x{x.At:X}"))}");
        return 0;
    }
}
