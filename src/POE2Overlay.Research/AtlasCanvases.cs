using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// --atlas-canvases: enumerate EVERY parent holding atlas-node-class children (heap scan for the node vtable with
/// Self==addr, then group by Parent), and report per canvas: child count, grid box, fogged count, reachability from
/// UiRoot, visibility chain, parent chain and a sample node's relPos/zoom. Run twice to see which one changes.
/// </summary>
internal static class AtlasCanvases
{
    static nint P(MemoryReader r, nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;
    static bool Vis(MemoryReader r, nint el) => r.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var f) && ((f >> Poe2.UiElement.FlagVisibleBit) & 1) != 0;

    public static int Run(MemoryReader r, nint igs)
    {
        var atlas = new Poe2Atlas(r);
        var nodes = atlas.ReadNodes(igs);
        for (var w = 0; nodes.Count == 0 && w < 30; w++) { Thread.Sleep(100); nodes = atlas.ReadNodes(igs); }
        if (nodes.Count == 0) { Console.Error.WriteLine("no atlas nodes via Poe2Atlas"); return 1; }
        var vt = P(r, nodes[0].Element);
        var picked = P(r, nodes[0].Element + Poe2.UiElement.Parent);
        Console.WriteLine($"node vtable=0x{vt:X}  Poe2Atlas nodes={nodes.Count}  Poe2Atlas canvas(parent of node0)=0x{picked:X}");

        var uiRoot = P(r, igs + Poe2.InGameState.UiRoot);
        Console.WriteLine($"UiRoot=0x{uiRoot:X}");
        // Reachable set: BFS from UiRoot over Children.
        var reach = new HashSet<nint>();
        var q = new Queue<nint>(); q.Enqueue(uiRoot);
        while (q.Count > 0 && reach.Count < 400000)
        {
            var el = q.Dequeue();
            if (el == 0 || !reach.Add(el)) continue;
            var b = P(r, el + Poe2.UiElement.Children); var e = P(r, el + Poe2.UiElement.ChildrenEnd);
            if (b == 0 || e <= b || (e - b) / 8 > 20000) continue;
            for (var i = 0; i < (e - b) / 8; i++) q.Enqueue(P(r, b + i * 8));
        }
        Console.WriteLine($"reachable UI elements from UiRoot={reach.Count}");

        // Heap scan for the vtable with Self==addr.
        var inst = new List<nint>();
        var buf = new byte[1 << 20];
        foreach (var (rb, rs) in r.Process.EnumerateReadableRegions(privateOnly: false))
        {
            long off = 0;
            while (off < rs)
            {
                var want = (int)Math.Min(buf.Length, rs - off);
                var got = r.TryReadBytes(rb + (nint)off, buf.AsSpan(0, want));
                if (got <= 0) break;
                for (var i = 0; i + 16 <= got; i += 8)
                {
                    if ((nint)BitConverter.ToInt64(buf, i) != vt) continue;
                    var addr = rb + (nint)(off + i);
                    if ((nint)BitConverter.ToInt64(buf, i + 8) == addr) inst.Add(addr);
                }
                if (got != want || want < buf.Length) break;
                off += buf.Length - 16;
            }
        }
        Console.WriteLine($"node-class instances (Self==addr)={inst.Count}");

        var groups = inst.GroupBy(el => P(r, el + Poe2.UiElement.Parent)).OrderByDescending(g => g.Count()).ToList();
        foreach (var g in groups.Where(g => g.Count() >= 3).Take(12))
        {
            var cv = g.Key;
            var xs = new List<int>(); var ys = new List<int>(); var fog = 0; var distinct = new HashSet<(int, int)>();
            foreach (var el in g)
            {
                if (!r.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos, out var gx) || !r.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos + 4, out var gy)) continue;
                xs.Add(gx); ys.Add(gy); distinct.Add((gx, gy));
                if (!Vis(r, el)) fog++;
            }
            var chain = new List<string>(); var allVis = true; var hier = new List<string>();
            nint cur = cv; var reachable = reach.Contains(cv);
            for (var i = 0; cur != 0 && i < 16; i++)
            {
                var v = Vis(r, cur); allVis &= v;
                var cb = P(r, cur + Poe2.UiElement.Children); var ce = P(r, cur + Poe2.UiElement.ChildrenEnd);
                var nc = cb != 0 && ce > cb ? (ce - cb) / 8 : 0;
                chain.Add($"0x{cur:X}(v={(v ? 1 : 0)},kids={nc}{(reach.Contains(cur) ? ",R" : "")})");
                var par = P(r, cur + Poe2.UiElement.Parent);
                if (par == cur || cur == uiRoot) break;
                cur = par;
            }
            var kidSet = new HashSet<nint>(); var vtHist = new Dictionary<nint, int>();
            {
                var kb = P(r, cv + Poe2.UiElement.Children); var ke = P(r, cv + Poe2.UiElement.ChildrenEnd);
                for (var i = 0; kb != 0 && ke > kb && i < (ke - kb) / 8; i++) { var k = P(r, kb + i * 8); if (k == 0) continue; kidSet.Add(k); var kv = P(r, k); vtHist[kv] = vtHist.GetValueOrDefault(kv) + 1; }
            }
            var live = g.Where(kidSet.Contains).ToList();
            var liveXs = new List<int>(); var liveYs = new List<int>();
            foreach (var el in live) if (r.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos, out var lx) && r.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos + 4, out var ly)) { liveXs.Add(lx); liveYs.Add(ly); }
            Console.WriteLine($"\n  IN Children vector: {live.Count} of {g.Count()} node-class (rest = stale/freed heap ghosts); live box X {(liveXs.Count > 0 ? liveXs.Min() : 0)}..{(liveXs.Count > 0 ? liveXs.Max() : 0)} Y {(liveYs.Count > 0 ? liveYs.Min() : 0)}..{(liveYs.Count > 0 ? liveYs.Max() : 0)}  childVtables: {string.Join(" ", vtHist.OrderByDescending(k => k.Value).Take(5).Select(k => $"0x{k.Key:X}x{k.Value}"))}");
            var s = live.Count > 0 ? live[0] : g.First();
            r.TryReadStruct<float>(s + Poe2.UiElement.RelativePos, out var rx); r.TryReadStruct<float>(s + Poe2.UiElement.RelativePos + 4, out var ry);
            r.TryReadStruct<float>(s + Poe2.UiElement.LocalScaleMul, out var z118);
            r.TryReadStruct<float>(s + 0x130, out var z130);
            r.TryReadStruct<float>(cv + Poe2.UiElement.LocalScaleMul, out var cz);
            Console.WriteLine($"\nCANVAS 0x{cv:X} {(cv == picked ? "<== PICKED BY Poe2Atlas" : "")}\n  nodeChildren={g.Count()} distinctGrid={distinct.Count} box X {(xs.Count > 0 ? xs.Min() : 0)}..{(xs.Count > 0 ? xs.Max() : 0)} Y {(ys.Count > 0 ? ys.Min() : 0)}..{(ys.Count > 0 ? ys.Max() : 0)} fogged={fog}"
                + $"\n  reachableFromUiRoot={reachable} hierarchicallyVisible={allVis}"
                + $"\n  chain: {string.Join(" < ", chain)}"
                + $"\n  sample node 0x{s:X} relPos=({rx:F1},{ry:F1}) scale@118={z118:F3} @130={z130:F3} canvasScale@118={cz:F3}");
        }
        return 0;
    }
}
