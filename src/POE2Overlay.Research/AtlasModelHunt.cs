using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// --atlas-model [--secs N] [--maxgb G]: hunt for a BACKING data model of the atlas (beyond the streamed UiElement
/// window around the camera). Read-only; Atlas must be open. Phases:
///  (A) loaded node box vs the canvas edge vector (+0x5E8) endpoint box;
///  (B) one bounded pass over committed private readable memory:
///      - every 4-aligned qword equal to a loaded node's WorldArea / EndgameMaps / Content row pointer
///        (outside the node elements themselves) — keeps a ±0x100 window per hit;
///      - UTF-16 owner-like strings "Name#1234" and "PlayerAtlasHideout";
///      - raw (X,Y) int pairs of known FAR nodes (–35,95) (4,89) (71,32) (–37,49);
///  (C) offline: for each hit, which window offset holds an (X,Y) equal to a loaded node with that row → record
///      layout (pointer→grid delta), stride histogram, and the grid extent of every record matching the layout.
/// Writes everything to %TEMP%\atlas-model.txt.
/// </summary>
internal static class AtlasModelHunt
{
    static readonly Regex Owner = new(@"^[^\s#]{2,32}#\d{3,5}$", RegexOptions.Compiled);
    const int Win = 0x100;

    sealed record Hit(nint Addr, nint Row, int Kind, byte[] Window);

    public static int Run(MemoryReader r, ProcessHandle proc, nint igs, int secs, double maxGb)
    {
        var outPath = Path.Combine(Path.GetTempPath(), "atlas-model.txt");
        var log = new StringBuilder();
        void W(string s) { Console.WriteLine(s); log.AppendLine(s); }
        nint P(nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;

        var atlas = new Poe2Atlas(r);
        var nodes = atlas.ReadNodes(igs);
        for (var w = 0; nodes.Count == 0 && w < 30; w++) { Thread.Sleep(100); nodes = atlas.ReadNodes(igs); }
        for (var w = 0; !atlas.AllTagsResolved && w < 200; w++) { Thread.Sleep(50); nodes = atlas.ReadNodes(igs); }
        if (nodes.Count == 0) { Console.Error.WriteLine("no atlas nodes (is the Atlas open?)"); return 1; }
        var gridSet = nodes.Select(n => (n.GridX, n.GridY)).ToHashSet();
        int lx0 = nodes.Min(n => n.GridX), lx1 = nodes.Max(n => n.GridX), ly0 = nodes.Min(n => n.GridY), ly1 = nodes.Max(n => n.GridY);
        W($"loaded nodes={nodes.Count} distinct grids={gridSet.Count} box X {lx0}..{lx1} Y {ly0}..{ly1}");
        var loadedOwners = nodes.Where(n => n.HideoutOwner != null).Select(n => $"{n.HideoutOwner} @({n.GridX},{n.GridY}) {n.HideoutReward}").ToList();
        W($"loaded Player Hideout nodes: {loadedOwners.Count}  {string.Join(" | ", loadedOwners)}");

        foreach (var n in nodes.Where(n => n.Tags.Count > 0).Take(6))
        {
            var c = P(n.Element + Poe2.AtlasNode.Content); var cr = P(c + 0x38);
            W($"  content chain ({n.GridX},{n.GridY}) [{string.Join(",", n.Tags)}]: el+0x338=0x{c:X} → +0x38=0x{cr:X} → +0x30 \"{r.ReadStringUtf16(P(cr + 0x30), 40)}\" / +0 \"{r.ReadStringUtf16(P(cr), 40)}\"");
        }
        var canvas = nodes.GroupBy(n => P(n.Element + Poe2.UiElement.Parent)).OrderByDescending(g => g.Count()).First().Key;
        // ── (A0) every StdVector-looking triple on the canvas 0x400..0x800: best (stride, grid offset) fit ──
        W("\n== (A0) canvas vectors (begin,end,cap) and grid-pair fit");
        for (var vo = 0x400; vo <= 0x800; vo += 8)
        {
            var vb = P(canvas + vo); var ve = P(canvas + vo + 8); var vc = P(canvas + vo + 16);
            if (vb == 0 || ve <= vb || vc < ve || (long)ve - (long)vb > (8 << 20) || ((long)vb & 0xF) != 0) continue;
            var bytes = (int)((long)ve - (long)vb); var vbuf = new byte[bytes]; if (r.TryReadBytes(vb, vbuf) < bytes) continue;
            var bestS = 0; var bestO = 0; var bestM = 0;
            for (var st = 8; st <= 128; st += 4)
            {
                if (bytes % st != 0) continue;
                for (var go = 0; go + 8 <= st; go += 4)
                {
                    var m = 0; for (var k = 0; k < bytes / st; k++) if (gridSet.Contains((BitConverter.ToInt32(vbuf, k * st + go), BitConverter.ToInt32(vbuf, k * st + go + 4)))) m++;
                    if (m > bestM) { bestM = m; bestS = st; bestO = go; }
                }
            }
            var line = $"  canvas+0x{vo:X} 0x{vb:X}..0x{ve:X} bytes={bytes}";
            if (bestS > 0)
            {
                var gs = Enumerable.Range(0, bytes / bestS).Select(k => (BitConverter.ToInt32(vbuf, k * bestS + bestO), BitConverter.ToInt32(vbuf, k * bestS + bestO + 4))).ToHashSet();
                line += $"  best stride {bestS} grid@+{bestO}: records={bytes / bestS} loadedMatch={bestM} distinct={gs.Count} notLoaded={gs.Count(g => !gridSet.Contains(g))} box X {gs.Min(g => g.Item1)}..{gs.Max(g => g.Item1)} Y {gs.Min(g => g.Item2)}..{gs.Max(g => g.Item2)}";
            }
            if (bytes % 20 == 0)
            {
                int n20 = bytes / 20, ok = 0, tot = 0; var deg = new Dictionary<(int, int), HashSet<(int, int)>>();
                for (var k = 0; k < n20; k++)
                {
                    var s = (BitConverter.ToInt32(vbuf, k * 20 + 4), BitConverter.ToInt32(vbuf, k * 20 + 8));
                    var d = (BitConverter.ToInt32(vbuf, k * 20 + 12), BitConverter.ToInt32(vbuf, k * 20 + 16));
                    tot += 2; if (gridSet.Contains(s)) ok++; if (gridSet.Contains(d)) ok++;
                    if (!deg.TryGetValue(s, out var l1)) deg[s] = l1 = new(); l1.Add(d);
                    if (!deg.TryGetValue(d, out var l2)) deg[d] = l2 = new(); l2.Add(s);
                }
                line += $"\n    [20B edge test] edges={n20} endpointMatch={ok}/{tot} ({100.0 * ok / tot:F1}%) avgDeg={deg.Values.Average(x => x.Count):F2}";
            }
            W(line);
            vo += 16;
        }
        // ── (A) edge vector ──
        canvas = nodes.GroupBy(n => P(n.Element + Poe2.UiElement.Parent)).OrderByDescending(g => g.Count()).First().Key;
        var eb = P(canvas + Poe2.AtlasGraph.ConnectionsVec); var ee = P(canvas + Poe2.AtlasGraph.ConnectionsVec + 8);
        var nEdges = eb != 0 && ee > eb ? (int)Math.Min(((long)ee - (long)eb) / Poe2.AtlasGraph.EdgeStride, 200000) : 0;
        W($"\n== (A) canvas 0x{canvas:X} edge vec 0x{eb:X}..0x{ee:X} edges={nEdges}");
        if (nEdges > 0)
        {
            var buf = new byte[nEdges * Poe2.AtlasGraph.EdgeStride];
            r.TryReadBytes(eb, buf);
            var ends = new HashSet<(int, int)>();
            for (var i = 0; i < nEdges; i++)
            {
                var o = i * Poe2.AtlasGraph.EdgeStride;
                ends.Add((BitConverter.ToInt32(buf, o + 4), BitConverter.ToInt32(buf, o + 8)));
                ends.Add((BitConverter.ToInt32(buf, o + 12), BitConverter.ToInt32(buf, o + 16)));
            }
            var outside = ends.Count(e => !gridSet.Contains(e));
            W($"  endpoints distinct={ends.Count} box X {ends.Min(e => e.Item1)}..{ends.Max(e => e.Item1)} Y {ends.Min(e => e.Item2)}..{ends.Max(e => e.Item2)}  NOT a loaded node: {outside}");
            // layout-agnostic: every 4-aligned int pair that looks like a grid coord
            var pairs = new Dictionary<(int, int), int>();
            for (var o = 0; o + 8 <= buf.Length; o += 4)
            {
                int a = BitConverter.ToInt32(buf, o), b = BitConverter.ToInt32(buf, o + 4);
                if (a is > -200 and < 200 && b is > -200 and < 200 && Math.Abs(a) + Math.Abs(b) > 3) pairs[(a, b)] = pairs.GetValueOrDefault((a, b)) + 1;
            }
            var pl = pairs.Keys.Where(gridSet.Contains).ToList();
            var po = pairs.Keys.Where(g => g.Item1 < lx0 - 2 || g.Item1 > lx1 + 2 || g.Item2 < ly0 - 2 || g.Item2 > ly1 + 2).ToList();
            W($"  any-int-pair scan: plausible pairs {pairs.Count}, == loaded node {pl.Count} ({100.0 * pl.Count / gridSet.Count:F0}% of loaded), outside loaded box±2 {po.Count}"
              + (po.Count > 0 ? $" e.g. {string.Join(" ", po.OrderByDescending(g => pairs[g]).Take(12).Select(g => $"({g.Item1},{g.Item2})x{pairs[g]}"))}" : ""));
            // 1.0 layout hypothesis: 68-byte NODE records {int x,y; 5 × {int x,y; u32 id}} (empty slot = 0,0,-1)
            if (buf.Length % 68 == 0)
            {
                var recN = buf.Length / 68; var recG = new HashSet<(int, int)>(); var nb = 0; var nbOk = 0;
                var recs68 = new List<string>();
                for (var i = 0; i < recN; i++)
                {
                    int o = i * 68, x = BitConverter.ToInt32(buf, o), y = BitConverter.ToInt32(buf, o + 4);
                    recG.Add((x, y));
                    var ns = new List<string>();
                    for (var k = 0; k < 5; k++)
                    {
                        int nx = BitConverter.ToInt32(buf, o + 8 + k * 12), ny = BitConverter.ToInt32(buf, o + 12 + k * 12); var id = BitConverter.ToUInt32(buf, o + 16 + k * 12);
                        if (id == 0xFFFFFFFF) continue;
                        nb++; if (Math.Abs(nx - x) <= 6 && Math.Abs(ny - y) <= 6) nbOk++;
                        ns.Add($"({nx},{ny})#{id:X}");
                    }
                    recs68.Add($"node ({x},{y}) loaded={gridSet.Contains((x, y))} → {string.Join(" ", ns)}");
                }
                W($"  68-byte NODE-record decode: records={recN} distinct={recG.Count} loaded={recG.Count(gridSet.Contains)} notLoaded={recG.Count(g => !gridSet.Contains(g))}"
                  + $"  box X {recG.Min(g => g.Item1)}..{recG.Max(g => g.Item1)} Y {recG.Min(g => g.Item2)}..{recG.Max(g => g.Item2)}  neighbours={nb} (within ±6: {nbOk})");
                W($"  loaded nodes NOT in records: {gridSet.Count(g => !recG.Contains(g))}");
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "atlas-graph68.txt"), string.Join("\n", recs68));
            }
            W($"  first-int histogram: {string.Join(" ", Enumerable.Range(0, nEdges).Select(i => BitConverter.ToInt32(buf, i * 20)).GroupBy(x => x).OrderByDescending(g => g.Count()).Take(6).Select(g => $"{g.Key}:{g.Count()}"))}");
        }

        // ── (B) memory pass ──
        var rowKinds = new (int off, string name)[] { (Poe2.AtlasNode.WorldArea, "WorldArea"), (Poe2.AtlasNode.EndgameMapRow, "EndgameMap"), (Poe2.AtlasNode.Content, "Content") };
        var rowToKind = new Dictionary<ulong, int>();
        var gridsByRow = new Dictionary<ulong, HashSet<(int, int)>>();
        foreach (var n in nodes)
            for (var k = 0; k < rowKinds.Length; k++)
            {
                var row = (ulong)P(n.Element + rowKinds[k].off); if (row == 0) continue;
                rowToKind.TryAdd(row, k);
                (gridsByRow.TryGetValue(row, out var s) ? s : gridsByRow[row] = new()).Add((n.GridX, n.GridY));
            }
        ulong rowMin = rowToKind.Keys.Min(), rowMax = rowToKind.Keys.Max();
        W($"\n== (B) distinct row ptrs {rowToKind.Count} ({string.Join(", ", rowKinds.Select((k, i) => $"{k.name}={rowToKind.Values.Count(v => v == i)}"))}) range 0x{rowMin:X}..0x{rowMax:X}");
        var elems = nodes.Select(n => (long)n.Element).OrderBy(x => x).ToArray();
        bool InElement(long a) { var i = Array.BinarySearch(elems, a); if (i < 0) i = ~i - 1; return i >= 0 && a - elems[i] < 0x600; }

        var far = new (int x, int y)[] { (-35, 95), (4, 89), (71, 32), (-37, 49) };
        var farHits = new List<(nint addr, int x, int y)>();
        var hits = new List<Hit>(); var hitsInEl = 0; long hitsTotal = 0;
        var owners = new Dictionary<string, List<nint>>();
        var pahHits = new List<nint>();
        var sw = Stopwatch.StartNew(); long scanned = 0; var regions = 0;
        const int Chunk = 4 << 20;
        var cbuf = new byte[Chunk + 2 * Win];
        foreach (var (baseAddr, size) in proc.EnumerateReadableRegions(privateOnly: true))
        {
            if (sw.Elapsed.TotalSeconds > secs || scanned > maxGb * (1L << 30)) { W($"  scan CAP hit (t={sw.Elapsed.TotalSeconds:F0}s, {scanned >> 20} MB)"); break; }
            if (size > (2L << 30)) continue;
            regions++;
            for (long off = 0; off < size; off += Chunk)
            {
                // read [chunkStart - Win, chunkStart + Chunk + Win) clipped to the region, so windows survive chunk seams
                var start = Math.Max(0, off - Win); var end = Math.Min(size, off + Chunk + Win);
                var len = (int)(end - start);
                var span = cbuf.AsSpan(0, len);
                if (r.TryReadBytes((nint)((long)baseAddr + start), span) < len) continue;
                scanned += Math.Min(Chunk, size - off);
                var lo = (int)(off - start); var hi = (int)Math.Min(len, lo + Chunk);
                var q = MemoryMarshal.Cast<byte, ulong>(span.Slice(0, len & ~7));
                for (var i = lo & ~3; i + 8 <= hi; i += 4)
                {
                    var v = BitConverter.ToUInt64(cbuf, i);
                    if (v >= rowMin && v <= rowMax && rowToKind.TryGetValue(v, out var kind))
                    {
                        hitsTotal++;
                        var addr = (long)baseAddr + start + i;
                        if (InElement(addr)) { hitsInEl++; continue; }
                        if (hits.Count < 400000)
                        {
                            var wnd = new byte[2 * Win];
                            for (var j = 0; j < 2 * Win; j++) { var s = i - Win + j; wnd[j] = s >= 0 && s < len ? cbuf[s] : (byte)0; }
                            hits.Add(new Hit((nint)addr, (nint)v, kind, wnd));
                        }
                    }
                    var a = BitConverter.ToInt32(cbuf, i);
                    if (a is -35 or 4 or 71 or -37)
                    {
                        var b = BitConverter.ToInt32(cbuf, i + 4);
                        foreach (var f in far) if (f.x == a && f.y == b && farHits.Count < 20000) farHits.Add(((nint)((long)baseAddr + start + i), a, b));
                    }
                }
                // UTF-16 '#' + digits (owner) and "PlayerAtlasHideout"
                for (var i = lo & ~1; i + 12 <= hi; i += 2)
                {
                    if (cbuf[i] == (byte)'#' && cbuf[i + 1] == 0 && cbuf[i + 2] >= (byte)'0' && cbuf[i + 2] <= (byte)'9' && cbuf[i + 3] == 0)
                    {
                        var e2 = i + 2; while (e2 + 1 < len && e2 - i < 14 && cbuf[e2 + 1] == 0 && cbuf[e2] >= '0' && cbuf[e2] <= '9') e2 += 2;
                        var s0 = i; while (s0 - 2 >= 0 && i - s0 < 66) { var c = (char)(cbuf[s0 - 2] | cbuf[s0 - 1] << 8); if (c <= ' ' || c == '#' || char.IsControl(c) || char.IsSurrogate(c)) break; s0 -= 2; }
                        var str = Encoding.Unicode.GetString(cbuf, s0, e2 - s0);
                        if (Owner.IsMatch(str))
                        {
                            var l = owners.TryGetValue(str, out var x) ? x : owners[str] = new();
                            if (l.Count < 50) l.Add((nint)((long)baseAddr + start + s0));
                        }
                    }
                    else if (cbuf[i] == (byte)'P' && cbuf[i + 1] == 0 && cbuf[i + 2] == (byte)'l' && i + 36 <= len
                             && Encoding.Unicode.GetString(cbuf, i, 36) == "PlayerAtlasHideout" && pahHits.Count < 5000)
                        pahHits.Add((nint)((long)baseAddr + start + i));
                }
            }
        }
        W($"  scanned {scanned >> 20} MB in {regions} regions, {sw.Elapsed.TotalSeconds:F1}s; row-ptr hits total={hitsTotal} inNodeElements={hitsInEl} kept={hits.Count}");

        // ── (C) layout discovery ──
        W("\n== (C) pointer→grid delta: window offsets d where int2 at (hit+d) == grid of a LOADED node with that row");
        var dHist = new Dictionary<(int kind, int d), int>();
        foreach (var h in hits)
        {
            var gs = gridsByRow[(ulong)h.Row];
            for (var j = 0; j + 8 <= 2 * Win; j += 4)
                if (gs.Contains((BitConverter.ToInt32(h.Window, j), BitConverter.ToInt32(h.Window, j + 4))))
                    dHist[(h.Kind, j - Win)] = dHist.GetValueOrDefault((h.Kind, j - Win)) + 1;
        }
        foreach (var ((kind, d), n) in dHist.OrderByDescending(k => k.Value).Take(15))
            W($"  {rowKinds[kind].name,-10} d={(d < 0 ? "-" : "+")}0x{Math.Abs(d):X3}  matches={n}");

        W($"  kept hits by kind: {string.Join(" ", hits.GroupBy(h => h.Kind).Select(g => $"{rowKinds[g.Key].name}={g.Count()}"))}");
        // Hits with NO loaded-grid match: does a consistent offset hold a plausible grid OUTSIDE the loaded box?
        var farD = new Dictionary<(int kind, int d), int>();
        foreach (var h in hits)
        {
            var gs = gridsByRow[(ulong)h.Row];
            var matched = false;
            for (var j = 0; j + 8 <= 2 * Win && !matched; j += 4) matched = gs.Contains((BitConverter.ToInt32(h.Window, j), BitConverter.ToInt32(h.Window, j + 4)));
            if (matched) continue;
            for (var j = 0; j + 8 <= 2 * Win; j += 4)
            {
                int x = BitConverter.ToInt32(h.Window, j), y = BitConverter.ToInt32(h.Window, j + 4);
                if (x is > -150 and < 150 && y is > -150 and < 150 && Math.Abs(x) + Math.Abs(y) > 3 && (x < lx0 || x > lx1 || y < ly0 || y > ly1))
                    farD[(h.Kind, j - Win)] = farD.GetValueOrDefault((h.Kind, j - Win)) + 1;
            }
        }
        W($"  unmatched hits: offsets holding a plausible OUT-OF-BOX grid pair (top): {string.Join("  ", farD.OrderByDescending(k => k.Value).Take(10).Select(k => $"{rowKinds[k.Key.kind].name}{k.Key.d:+0x#;-0x#;0}:{k.Value}"))}");
        // Group unmatched hits by the qword 8 bytes before them / the 'vtable' at window start to see what objects hold them.
        W($"  unmatched-hit neighbour qword[-8] top: {string.Join(" ", hits.GroupBy(h => BitConverter.ToUInt64(h.Window, Win - 8) >> 32 == 0x7FF6 ? BitConverter.ToUInt64(h.Window, Win - 8) : 0).OrderByDescending(g => g.Count()).Take(6).Select(g => $"0x{g.Key:X}:{g.Count()}"))}");

        // For the top layouts, collect every record (ANY plausible grid, not just loaded ones) and its extent.
        var bestLayouts = dHist.OrderByDescending(k => k.Value).Take(4).Where(k => k.Value >= 20).Select(k => k.Key).ToList();
        var dump = new List<string>();
        foreach (var (kind, d) in bestLayouts)
        {
            var recs = new List<(nint addr, nint row, int x, int y)>();
            foreach (var h in hits.Where(h => h.Kind == kind))
            {
                int x = BitConverter.ToInt32(h.Window, Win + d), y = BitConverter.ToInt32(h.Window, Win + d + 4);
                if (x is > -400 and < 400 && y is > -400 and < 400) recs.Add((h.Addr, h.Row, x, y));
            }
            var distinct = recs.Select(t => (t.x, t.y)).ToHashSet();
            var outsideBox = distinct.Count(g => g.x < lx0 || g.x > lx1 || g.y < ly0 || g.y > ly1);
            var notLoaded = distinct.Count(g => !gridSet.Contains(g));
            W($"\n  layout {rowKinds[kind].name} d={d:+0x#;-0x#;0}: records={recs.Count} distinct grids={distinct.Count} notLoaded={notLoaded} outsideLoadedBox={outsideBox}"
              + (distinct.Count > 0 ? $"  box X {distinct.Min(g => g.x)}..{distinct.Max(g => g.x)} Y {distinct.Min(g => g.y)}..{distinct.Max(g => g.y)}" : ""));
            // stride: gaps between consecutive record addresses
            var sorted = recs.Select(t => (long)t.addr).OrderBy(a => a).ToArray();
            var gaps = new Dictionary<long, int>();
            for (var i = 1; i < sorted.Length; i++) { var g = sorted[i] - sorted[i - 1]; if (g > 0 && g < 0x2000) gaps[g] = gaps.GetValueOrDefault(g) + 1; }
            W($"    stride histogram: {string.Join(" ", gaps.OrderByDescending(k => k.Value).Take(6).Select(k => $"0x{k.Key:X}:{k.Value}"))}");
            // allocation clusters (contiguous runs) — candidate container arrays
            var runs = new List<(long s, long e, int n)>();
            foreach (var a in sorted) { if (runs.Count > 0 && a - runs[^1].e < 0x2000) runs[^1] = (runs[^1].s, a, runs[^1].n + 1); else runs.Add((a, a, 1)); }
            foreach (var run in runs.OrderByDescending(x => x.n).Take(6))
                W($"    run 0x{run.s:X}..0x{run.e:X} n={run.n}");
            var nodeVt = P(nodes[0].Element);
            var vts = recs.Take(5000).GroupBy(t => P(t.addr - (Poe2.AtlasNode.WorldArea))).OrderByDescending(g => g.Count()).Take(5);
            W($"    vtable at (rec - 0x{Poe2.AtlasNode.WorldArea:X}) [node vt 0x{nodeVt:X}]: {string.Join(" ", vts.Select(g => $"0x{g.Key:X}:{g.Count()}"))}");
            foreach (var t in recs.Where(t => !gridSet.Contains((t.x, t.y))).Take(4000))
                dump.Add($"{rowKinds[kind].name} d={d} addr=0x{t.addr:X} grid=({t.x},{t.y}) row=0x{t.row:X} id={r.ReadStringUtf16(P(t.row), 48)}");
        }

        W($"\n== far-node (X,Y) int pairs found: {farHits.Count}");
        foreach (var g in farHits.GroupBy(f => (f.x, f.y)))
        {
            W($"  ({g.Key.x},{g.Key.y}): {g.Count()} hits");
            foreach (var f in g.Take(12))
            {
                // nearby pointers that dereference to a UTF-16 id
                var ctx = new List<string>();
                for (var o = -0x60; o <= 0x60; o += 8)
                {
                    var p = P(f.addr + o); if (p == 0) continue;
                    var s = r.ReadStringUtf16(P(p), 40);
                    if (s.Length >= 4 && s.All(c => c > ' ' && c < 0x7F)) ctx.Add($"{o:+0x#;-0x#;0}→{s}");
                }
                W($"    0x{f.addr:X}{(InElement(f.addr) ? " [in node el]" : "")}  vt?=0x{P(f.addr - Poe2.AtlasNode.GridPos):X}  {string.Join(" ", ctx.Take(6))}");
            }
        }

        W($"\n== UTF-16 \"PlayerAtlasHideout\" occurrences: {pahHits.Count}  {string.Join(" ", pahHits.Take(10).Select(a => $"0x{a:X}"))}");
        W($"== owner-like strings Name#digits: {owners.Count} distinct");
        foreach (var (s, l) in owners.OrderByDescending(k => k.Value.Count).Take(80))
            W($"  {s,-36} x{l.Count}  e.g. 0x{l[0]:X}");
        File.WriteAllText(outPath, Clean(log + "\n\n== far records (layout matches, grid not loaded)\n" + string.Join("\n", dump)), new UTF8Encoding(false));
        W($"\nwrote {outPath}");
        return 0;
    }

    static string Clean(string s) => new(s.Select(c => char.IsSurrogate(c) ? '?' : c).ToArray());

    /// <summary>One pass over committed private memory: every 4-aligned qword whose value is in <paramref name="targets"/>.</summary>
    static List<(nint at, ulong val)> ScanPtrs(MemoryReader r, ProcessHandle proc, HashSet<ulong> targets, int secs, int cap = 200000)
    {
        var res = new List<(nint, ulong)>();
        if (targets.Count == 0) return res;
        ulong mn = targets.Min(), mx = targets.Max();
        var sw = Stopwatch.StartNew();
        const int Chunk = 4 << 20; var buf = new byte[Chunk + 8];
        foreach (var (b, size) in proc.EnumerateReadableRegions(privateOnly: true))
        {
            if (sw.Elapsed.TotalSeconds > secs || res.Count >= cap) break;
            if (size > (2L << 30)) continue;
            for (long off = 0; off < size; off += Chunk)
            {
                var len = (int)Math.Min(Chunk + 8, size - off);
                if (r.TryReadBytes((nint)((long)b + off), buf.AsSpan(0, len)) < len) continue;
                var lim = Math.Min(len, Chunk + 4);
                for (var i = 0; i + 8 <= lim; i += 4)
                {
                    var v = BitConverter.ToUInt64(buf, i);
                    if (v >= mn && v <= mx && targets.Contains(v)) { res.Add(((nint)((long)b + off + i), v)); if (res.Count >= cap) break; }
                }
            }
        }
        return res;
    }

    /// <summary>--atlas-model-chain: follow back-references from the UTF-16 "PlayerAtlasHideout" strings:
    /// L1 = who points at the string (content rows), L2 = who points at L1 rows (row+0..0x40) — node/content
    /// instances anywhere, including far ones; for each L2 hit print a window with any grid-like pair and any
    /// owner-like "Name#1234" string reachable from the ±0x200 window (inline wstring or one pointer hop).</summary>
    public static int Chain(MemoryReader r, ProcessHandle proc, int secs)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;
        var log = new StringBuilder(); void W(string s) { Console.WriteLine(s); log.AppendLine(s); }
        // L0: the strings themselves (pass 0 = UTF-16 search)
        var pah = new List<nint>();
        var needle = Encoding.Unicode.GetBytes("PlayerAtlasHideout");
        const int Chunk = 4 << 20; var buf = new byte[Chunk + 64];
        foreach (var (b, size) in proc.EnumerateReadableRegions(privateOnly: false))
        {
            if (size > (2L << 30)) continue;
            for (long off = 0; off < size; off += Chunk)
            {
                var len = (int)Math.Min(Chunk + 64, size - off);
                if (r.TryReadBytes((nint)((long)b + off), buf.AsSpan(0, len)) < len) continue;
                var s = buf.AsSpan(0, len); var at = 0;
                while (true) { var k = s[at..].IndexOf(needle); if (k < 0 || at + k >= Chunk) break; pah.Add((nint)((long)b + off + at + k)); at += k + 2; }
            }
        }
        W($"L0 \"PlayerAtlasHideout\" strings: {pah.Count}  {string.Join(" ", pah.Select(a => $"0x{a:X}"))}");
        var l1 = ScanPtrs(r, proc, pah.Select(a => (ulong)a).ToHashSet(), secs);
        W($"L1 pointers to them: {l1.Count}");
        foreach (var (at, v) in l1.Take(40)) W($"  0x{at:X} → 0x{v:X}");
        var t2 = new HashSet<ulong>();
        foreach (var (at, _) in l1) for (var k = 0; k <= 0x40; k += 8) t2.Add((ulong)at - (ulong)k);
        var l2 = ScanPtrs(r, proc, t2, secs);
        W($"\nL2 pointers to L1 rows (row+0..0x40): {l2.Count}");
        var owner = new Regex(@"[^\s#]{2,32}#\d{3,5}");
        foreach (var (at, v) in l2.Take(300))
        {
            var wnd = new byte[0x400]; r.TryReadBytes(at - 0x200, wnd);
            var grids = new List<string>(); var owners = new List<string>();
            for (var j = 0; j + 8 <= wnd.Length; j += 4)
            {
                int x = BitConverter.ToInt32(wnd, j), y = BitConverter.ToInt32(wnd, j + 4);
                if (x is > -150 and < 150 && y is > -150 and < 150 && Math.Abs(x) + Math.Abs(y) > 2 && (x != 0 && y != 0)) grids.Add($"{j - 0x200:+0x#;-0x#;0}:({x},{y})");
                if (j % 8 != 0) continue;
                var inl = Clean(Encoding.Unicode.GetString(wnd, j, Math.Min(32, wnd.Length - j)));
                var m = owner.Match(inl); if (m.Success) owners.Add($"{j - 0x200:+0x#;-0x#;0}:inline \"{m.Value}\"");
                var p = (nint)BitConverter.ToInt64(wnd, j);
                if ((ulong)p is > 0x10000 and < 0x7FFFFFFFFFFF)
                {
                    var s = Clean(r.ReadStringUtf16(p, 40)); m = owner.Match(s); if (m.Success) owners.Add($"{j - 0x200:+0x#;-0x#;0}:ptr \"{m.Value}\"");
                }
            }
            W($"  0x{at:X} → 0x{v:X}  vt[-?]=0x{P(at - 0x338):X}/0x{P(at - 0x2F0):X}  owners: {string.Join(" ", owners.Take(4))}\n      grids: {string.Join(" ", grids.Take(10))}");
        }
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "atlas-model-chain.txt"), Clean(log.ToString()), new UTF8Encoding(false));
        return 0;
    }

    /// <summary>--atlas-model-blob: the per-node CONTENT objects (el+0x338, byte-packed / unaligned) live in packed
    /// blobs. Byte-scan every region holding a loaded node's content object for UNALIGNED pointers into the content
    /// .dat table (record+0x38 → content row; row+0 → UTF-16 id) and count ALL content instances vs the loaded ones.</summary>
    public static int Blob(MemoryReader r, ProcessHandle proc, nint igs)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;
        var log = new StringBuilder(); void W(string s) { Console.WriteLine(s); log.AppendLine(s); }
        var atlas = new Poe2Atlas(r);
        var nodes = atlas.ReadNodes(igs);
        for (var w = 0; nodes.Count == 0 && w < 30; w++) { Thread.Sleep(100); nodes = atlas.ReadNodes(igs); }
        if (nodes.Count == 0) { Console.Error.WriteLine("no atlas nodes"); return 1; }
        var loadedC = nodes.Select(n => P(n.Element + Poe2.AtlasNode.Content)).Where(c => c != 0).ToHashSet();
        var rows = loadedC.Select(c => P(c + 0x38)).Where(x => x != 0).ToList();
        long tMin = rows.Min() - 0x20000, tMax = rows.Max() + 0x20000;
        W($"loaded nodes {nodes.Count}, content objects {loadedC.Count}, content rows {rows.Distinct().Count()} table≈0x{tMin:X}..0x{tMax:X}");
        var regs = proc.EnumerateReadableRegions(privateOnly: true).ToList();
        var blobRegs = regs.Where(g => loadedC.Any(c => (long)c >= (long)g.Address && (long)c < (long)g.Address + g.Size)).ToList();
        W($"regions holding loaded content objects: {string.Join(" ", blobRegs.Select(g => $"0x{g.Address:X}+0x{g.Size:X}"))}");
        var recs = new List<(nint rec, nint row, string id)>();
        foreach (var (b, size) in blobRegs)
        {
            if (size > (512L << 20)) continue;
            var buf = new byte[size]; if (r.TryReadBytes(b, buf) < size) { W($"  partial read 0x{b:X}"); }
            for (var i = 0x38; i + 8 <= size; i++)
            {
                var v = BitConverter.ToInt64(buf, i);
                if (v < tMin || v > tMax) continue;
                var id = r.ReadStringUtf16(P((nint)v), 48);
                if (id.Length < 3 || !id.All(ch => ch is >= '0' and <= 'z')) continue;
                recs.Add(((nint)((long)b + i - 0x38), (nint)v, id));
            }
        }
        var inLoaded = recs.Count(x => loadedC.Contains(x.rec));
        W($"content-row pointers found (unaligned, any) = {recs.Count}; of which are loaded nodes' content objects: {inLoaded}/{loadedC.Count}");
        foreach (var g in recs.GroupBy(x => x.id).OrderByDescending(g => g.Count()).Take(40))
            W($"  {g.Count(),5} total  {g.Count(x => loadedC.Contains(x.rec)),5} loaded   {g.Key}");
        foreach (var x in recs.Where(x => x.id.Contains("Hideout")).Take(20))
        {
            W($"\n  HIDEOUT-content @0x{x.rec:X} id={x.id} loaded={loadedC.Contains(x.rec)}");
            var wnd = new byte[0x200]; r.TryReadBytes(x.rec - 0x80, wnd);
            for (var o = 0; o < wnd.Length; o += 16) W($"    {o - 0x80:+0x#;-0x#;0}  {BitConverter.ToString(wnd, o, 16)}  |{Clean(Encoding.Unicode.GetString(wnd, o, 16)).Replace('\0', '.')}|");
        }
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "atlas-model-blob.txt"), Clean(log.ToString()), new UTF8Encoding(false));
        return 0;
    }

    /// <summary>Byte-granular variant of <see cref="ScanPtrs"/> (content rows/instances are byte-packed).</summary>
    static List<(nint at, ulong val)> ScanPtrsBytes(MemoryReader r, ProcessHandle proc, HashSet<ulong> targets, int secs, bool privateOnly = true, int cap = 100000)
    {
        var res = new List<(nint, ulong)>();
        if (targets.Count == 0) return res;
        ulong mn = targets.Min(), mx = targets.Max();
        var sw = Stopwatch.StartNew();
        const int Chunk = 4 << 20; var buf = new byte[Chunk + 8];
        foreach (var (b, size) in proc.EnumerateReadableRegions(privateOnly))
        {
            if (sw.Elapsed.TotalSeconds > secs || res.Count >= cap) { Console.WriteLine($"  (byte scan cap at {sw.Elapsed.TotalSeconds:F0}s)"); break; }
            if (size > (2L << 30)) continue;
            for (long off = 0; off < size; off += Chunk)
            {
                var len = (int)Math.Min(Chunk + 8, size - off);
                if (r.TryReadBytes((nint)((long)b + off), buf.AsSpan(0, len)) < len) continue;
                var lim = Math.Min(len, Chunk + 7);
                for (var i = 0; i + 8 <= lim; i++)
                {
                    var v = BitConverter.ToUInt64(buf, i);
                    if (v >= mn && v <= mx && targets.Contains(v)) res.Add(((nint)((long)b + off + i), v));
                }
            }
        }
        return res;
    }

    /// <summary>--atlas-model-bytes: byte-granular back-reference chain. L1 = every (unaligned) pointer to a UTF-16
    /// "PlayerAtlasHideout" string (= content .dat rows, row+0 = id); L2 = every unaligned pointer to those rows
    /// (= content INSTANCES of player-hideout nodes, wherever they live) with a control count for a loaded content
    /// row (PowerfulMapBoss). Loaded node content objects are el+0x338 → +0x38 → row.</summary>
    public static int Bytes(MemoryReader r, ProcessHandle proc, nint igs, int secs)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;
        var log = new StringBuilder(); void W(string s) { Console.WriteLine(s); log.AppendLine(s); }
        var atlas = new Poe2Atlas(r);
        var nodes = atlas.ReadNodes(igs);
        for (var w = 0; nodes.Count == 0 && w < 30; w++) { Thread.Sleep(100); nodes = atlas.ReadNodes(igs); }
        var loadedC = nodes.Select(n => P(n.Element + Poe2.AtlasNode.Content)).Where(c => c != 0).ToHashSet();
        var ctrlRow = loadedC.Select(c => P(c + 0x38)).Where(x => x != 0).GroupBy(x => x).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? 0;
        W($"loaded nodes {nodes.Count}, content objects {loadedC.Count}; control row 0x{ctrlRow:X} \"{r.ReadStringUtf16(P(ctrlRow), 40)}\" used by {loadedC.Count(c => P(c + 0x38) == ctrlRow)} loaded");

        var needle = Encoding.Unicode.GetBytes("PlayerAtlasHideout");
        var pah = new HashSet<ulong>();
        const int Chunk = 4 << 20; var buf = new byte[Chunk + 64];
        foreach (var (b, size) in proc.EnumerateReadableRegions(privateOnly: false))
        {
            if (size > (2L << 30)) continue;
            for (long off = 0; off < size; off += Chunk)
            {
                var len = (int)Math.Min(Chunk + 64, size - off);
                if (r.TryReadBytes((nint)((long)b + off), buf.AsSpan(0, len)) < len) continue;
                var s = buf.AsSpan(0, len); var at = 0;
                while (true) { var k = s[at..].IndexOf(needle); if (k < 0 || at + k >= Chunk) break; pah.Add((ulong)((long)b + off + at + k)); at += k + 2; }
            }
        }
        W($"L0 strings: {pah.Count}");
        var l1 = ScanPtrsBytes(r, proc, pah, secs);
        W($"L1 (byte-granular) pointers to them: {l1.Count}");
        foreach (var (at, v) in l1) W($"  row? 0x{at:X} → \"{r.ReadStringUtf16((nint)v, 40)}\"   row+0x30 → \"{r.ReadStringUtf16(P(at + 0x30), 40)}\"");
        var t2 = l1.Select(x => (ulong)x.at).ToHashSet(); t2.Add((ulong)ctrlRow);
        var l2 = ScanPtrsBytes(r, proc, t2, secs);
        var ctrl = l2.Where(x => x.val == (ulong)ctrlRow).ToList();
        W($"\nL2 control: refs to control row = {ctrl.Count}; of which (ref-0x38) is a loaded content object: {ctrl.Count(x => loadedC.Contains(x.at - 0x38))}");
        var hid = l2.Where(x => x.val != (ulong)ctrlRow).ToList();
        W($"L2 refs to PlayerAtlasHideout rows: {hid.Count}");
        var owner = new Regex(@"[^\s#\0]{2,32}#\d{3,5}");
        foreach (var (at, v) in hid.Take(100))
        {
            var wnd = new byte[0x300]; r.TryReadBytes(at - 0x180, wnd);
            var owners = new List<string>();
            for (var j = 0; j + 8 <= wnd.Length; j++)
            {
                var p = (nint)BitConverter.ToInt64(wnd, j);
                if ((ulong)p is > 0x10000 and < 0x7FFFFFFFFFFF && (j & 1) == 0 || true)
                {
                    if ((ulong)p is <= 0x10000 or >= 0x7FFFFFFFFFFF) continue;
                    var s = Clean(r.ReadStringUtf16(p, 40)); var m = owner.Match(s); if (m.Success) owners.Add($"{j - 0x180:+0x#;-0x#;0}:ptr \"{m.Value}\"");
                }
            }
            for (var j = 0; j + 32 <= wnd.Length; j += 2) { var m = owner.Match(Clean(Encoding.Unicode.GetString(wnd, j, 32))); if (m.Success && m.Index == 0) owners.Add($"{j - 0x180:+0x#;-0x#;0}:inline \"{m.Value}\""); }
            W($"  0x{at:X} → row 0x{v:X}  (ref-0x38 loaded={loadedC.Contains(at - 0x38)})  owners: {string.Join(" ", owners.Distinct().Take(6))}");
        }
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "atlas-model-bytes.txt"), Clean(log.ToString()), new UTF8Encoding(false));
        return 0;
    }

    /// <summary>--atlas-model-refs &lt;hex,hex,..&gt;: byte-granular refs to the given addresses (+ control: the most
    /// common loaded EndgameMapRow / WorldArea row), flagging refs that sit at a loaded node element's +0x310/+0x320.</summary>
    public static int Refs(MemoryReader r, ProcessHandle proc, nint igs, string list, int secs)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;
        var atlas = new Poe2Atlas(r);
        var nodes = atlas.ReadNodes(igs);
        for (var w = 0; nodes.Count == 0 && w < 30; w++) { Thread.Sleep(100); nodes = atlas.ReadNodes(igs); }
        var els = nodes.Select(n => (long)n.Element).OrderBy(x => x).ToArray();
        string Where(long a) { var i = Array.BinarySearch(els, a); if (i < 0) i = ~i - 1; return i >= 0 && a - els[i] < 0x600 ? $"node el+0x{a - els[i]:X}" : ""; }
        var t = list.Split(',').Select(s => Convert.ToUInt64(s.Trim().Replace("0x", ""), 16)).ToHashSet();
        var ctrlE = nodes.Select(n => P(n.Element + Poe2.AtlasNode.EndgameMapRow)).GroupBy(x => x).OrderByDescending(g => g.Count()).First();
        t.Add((ulong)ctrlE.Key);
        Console.WriteLine($"control EndgameMapRow 0x{ctrlE.Key:X} used by {ctrlE.Count()} loaded nodes");
        var hits = ScanPtrsBytes(r, proc, t, secs);
        foreach (var g in hits.GroupBy(h => h.val))
        {
            Console.WriteLine($"\n0x{g.Key:X}{(g.Key == (ulong)ctrlE.Key ? " (CONTROL)" : "")}: {g.Count()} refs, in node elements: {g.Count(h => Where(h.at) != "")}");
            foreach (var h in g.Where(h => Where(h.at) == "").Take(25))
                Console.WriteLine($"   0x{h.at:X}  q[-8]=0x{P(h.at - 8):X} q[+8]=0x{P(h.at + 8):X}");
        }
        return 0;
    }

    /// <summary>--atlas-model-dump &lt;hex&gt; [--len N]: hex + UTF-16 + UTF-8 view of a memory range (16 bytes/line).</summary>
    public static int Dump(MemoryReader r, nint addr, int len)
    {
        var buf = new byte[len];
        var got = r.TryReadBytes(addr, buf);
        Console.WriteLine($"dump 0x{addr:X} len={len} read={got}");
        for (var o = 0; o + 16 <= got; o += 16)
        {
            var hex = string.Join(" ", Enumerable.Range(0, 2).Select(k => BitConverter.ToUInt64(buf, o + k * 8).ToString("X16")));
            var u16 = new string(Enumerable.Range(0, 8).Select(k => { var c = (char)BitConverter.ToUInt16(buf, o + k * 2); return c >= ' ' && c < 0x7F ? c : '.'; }).ToArray());
            var u8 = new string(Enumerable.Range(0, 16).Select(k => buf[o + k] is >= 32 and < 127 ? (char)buf[o + k] : '.').ToArray());
            Console.WriteLine($"+{o:X5} {hex}  |{u16}|  |{u8}|");
        }
        return 0;
    }
}
