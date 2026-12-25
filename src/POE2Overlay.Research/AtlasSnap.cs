using System.Text.Json;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// <c>--atlas-snap --out file.json</c> / <c>--atlas-snapdiff before.json after.json</c> — READ-ONLY before/after
/// snapshot of every loaded atlas node (keyed by GRID, since 1.0 pools the node elements). Built to answer
/// "what does a tower / map completion reveal": which nodes ARRIVE (only in the after snapshot), and which
/// element bytes FLIP on nodes present in both (the real 1.0 fog/revealed field). Raw element bytes
/// [0..<see cref="Len"/>) are stored per node; the diff ranks offsets by how consistently they changed.
/// </summary>
internal static class AtlasSnap
{
    private const int Len = 0x600;

    private sealed record Node(int gx, int gy, string map, string code, string[] tags, string? owner, string? reward, string el, string bytes);
    private sealed record Snap(string taken, Node[] nodes);

    public static int Take(MemoryReader reader, nint igs, string outPath)
    {
        var atlas = new Poe2Atlas(reader);
        var nb = atlas.ReadNodes(igs);
        for (var w = 0; (nb.Count == 0 || !atlas.AllTagsResolved) && w < 300; w++) { Thread.Sleep(50); nb = atlas.ReadNodes(igs); }
        if (nb.Count == 0) { Console.Error.WriteLine("no atlas nodes (open the Atlas once this session)."); return 1; }
        var list = new List<Node>();
        var seen = new HashSet<(int, int)>();
        foreach (var n in nb)
        {
            if (!seen.Add((n.GridX, n.GridY))) continue;
            byte[] b;
            try { b = reader.ReadArray<byte>(n.Element, Len); }
            catch (InvalidOperationException) { continue; }   // element freed/re-pooled mid-snapshot — skip
            list.Add(new Node(n.GridX, n.GridY, n.MapName, n.MapCode, n.Tags.ToArray(), n.HideoutOwner, n.HideoutReward,
                $"0x{n.Element:X}", Convert.ToBase64String(b)));
        }
        File.WriteAllText(outPath, JsonSerializer.Serialize(new Snap(DateTime.Now.ToString("HH:mm:ss"), list.ToArray())));
        Console.WriteLine($"snapshot: {list.Count} nodes (allTags={atlas.AllTagsResolved}) playerHideouts={list.Count(x => x.owner != null)} → {outPath}");
        return 0;
    }

    public static int Diff(string beforePath, string afterPath)
    {
        var a = JsonSerializer.Deserialize<Snap>(File.ReadAllText(beforePath))!;
        var b = JsonSerializer.Deserialize<Snap>(File.ReadAllText(afterPath))!;
        var A = a.nodes.ToDictionary(n => (n.gx, n.gy));
        var B = b.nodes.ToDictionary(n => (n.gx, n.gy));
        Console.WriteLine($"before {a.taken}: {A.Count} nodes   after {b.taken}: {B.Count} nodes");

        var arrived = B.Keys.Except(A.Keys).Select(k => B[k]).ToList();
        var left = A.Keys.Except(B.Keys).Count();
        Console.WriteLine($"\n== ARRIVED ({arrived.Count})  (left: {left})");
        if (arrived.Count > 0)
            Console.WriteLine($"   bbox X {arrived.Min(n => n.gx)}..{arrived.Max(n => n.gx)}  Y {arrived.Min(n => n.gy)}..{arrived.Max(n => n.gy)}   withTags={arrived.Count(n => n.tags.Length > 0)}");
        foreach (var n in arrived.Where(n => n.tags.Length > 0 || n.owner != null).OrderBy(n => n.gx).ThenBy(n => n.gy).Take(80))
            Console.WriteLine($"   ({n.gx},{n.gy}) {n.map} [{string.Join(",", n.tags)}]{(n.owner != null ? $" OWNER={n.owner} REWARD={n.reward}" : "")}");

        // Changed bytes on nodes present in both, grouped by (offset, before→after) for u8 and u16 views.
        var common = A.Keys.Intersect(B.Keys).ToList();
        var changedNodes = new Dictionary<(int gx, int gy), List<int>>();
        var pairCount = new Dictionary<(int off, int w, long from, long to), List<(int, int)>>();
        foreach (var k in common)
        {
            var x = Convert.FromBase64String(A[k].bytes); var y = Convert.FromBase64String(B[k].bytes);
            for (var o = 0; o < Len; o++)
            {
                if (x[o] == y[o]) continue;
                (changedNodes.TryGetValue(k, out var l) ? l : changedNodes[k] = new()).Add(o);
                Add(pairCount, (o, 1, x[o], y[o]), k);
                if ((o & 1) == 0 && o + 1 < Len) Add(pairCount, (o, 2, BitConverter.ToUInt16(x, o), BitConverter.ToUInt16(y, o)), k);
            }
        }
        Console.WriteLine($"\n== COMMON {common.Count} nodes; with any byte change: {changedNodes.Count}");
        // An offset that changed on a SUBSET of nodes with ONE consistent before→after transition is a state-flag
        // candidate (pointers/positions change with diverse values). Rank by count, prefer few distinct pairs/offset.
        var byOff = pairCount.GroupBy(p => (p.Key.off, p.Key.w))
            .Select(g => (g.Key.off, g.Key.w, pairs: g.Count(), total: g.Sum(p => p.Value.Count),
                          top: g.OrderByDescending(p => p.Value.Count).First()))
            .Where(t => t.total >= 3 && t.pairs <= 4)
            .OrderBy(t => t.pairs).ThenByDescending(t => t.total).Take(40);
        Console.WriteLine("   off   w  pairs  nodes  top transition (count)  sample grids");
        foreach (var t in byOff)
            Console.WriteLine($"   +0x{t.off:X3} {t.w}  {t.pairs,5}  {t.total,5}  {t.top.Key.from:X}→{t.top.Key.to:X} ({t.top.Value.Count})  " +
                string.Join(" ", t.top.Value.Take(6).Select(g => $"({g.Item1},{g.Item2})")));

        // Hideouts across both.
        Console.WriteLine("\n== player hideouts");
        foreach (var n in B.Values.Where(n => n.owner != null))
            Console.WriteLine($"   ({n.gx},{n.gy}) {n.map} {n.owner} / {n.reward}  {(A.ContainsKey((n.gx, n.gy)) ? (A[(n.gx, n.gy)].owner != null ? "was known" : "node existed WITHOUT owner before") : "ARRIVED")}");
        return 0;

        static void Add(Dictionary<(int, int, long, long), List<(int, int)>> d, (int, int, long, long) key, (int, int) k)
        { if (!d.TryGetValue(key, out var l)) d[key] = l = new(); l.Add(k); }
    }
}
