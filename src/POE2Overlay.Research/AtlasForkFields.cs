using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// --atlas-fork-fields: validate / re-locate the FORK-ONLY atlas offsets that upstream's probes don't cover —
/// AtlasNode.EndgameMapRow (+ AtlasMapRow.Rumour), AtlasNode.RevealId, PlayerHideoutOwner/Reward and the
/// AtlasRegionButton (Expedition boat) fields. Works on the Endgame canvas even while it is HIDDEN (the node
/// elements persist once the atlas has been built this session), so it does not depend on the visible gate.
/// Prints committed-offset PASS/FAIL plus the best candidate offsets found by structural scans. Read-only.
/// </summary>
internal static class AtlasForkFields
{
    public static int Run(MemoryReader r, nint igs)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;
        string S(nint p, int max = 64) => p == 0 ? "" : r.ReadStringUtf16(p, max);
        static bool Printable(string s) => s.Length >= 2 && s.All(c => c >= ' ' && c < 0x7F || c >= 0xA0 && !char.IsSurrogate(c) && c != '￿');
        List<nint> Kids(nint e)
        {
            var res = new List<nint>();
            var b = P(e + Poe2.UiElement.Children);
            if (b == 0 || !r.TryReadStruct<nint>(e + Poe2.UiElement.ChildrenEnd, out var en)) return res;
            var n = ((long)en - (long)b) / 8;
            if (n is <= 0 or > 20000) return res;
            for (long i = 0; i < n; i++) { var c = P(b + (nint)(i * 8)); if (c != 0) res.Add(c); }
            return res;
        }
        nint At(nint e, int i) { var k = Kids(e); return i < k.Count && P(k[i] + Poe2.UiElement.Self) == k[i] ? k[i] : 0; }

        var uiRoot = P(igs + Poe2.InGameState.UiRoot);
        var world = At(uiRoot, Poe2.AtlasPanel.UiRootChildIndex);
        var canvasRoot = At(At(world, Poe2.AtlasPanel.MapViewChildIndex), Poe2.AtlasPanel.EndgameCanvasChildIndex);
        r.TryReadStruct<uint>(world + Poe2.UiElement.Flags, out var wf);
        Console.WriteLine($"uiRoot 0x{uiRoot:X} world[{Poe2.AtlasPanel.UiRootChildIndex}] 0x{world:X} (visible={(wf >> Poe2.UiElement.FlagVisibleBit) & 1}, children={Kids(world).Count}) endgameCanvas 0x{canvasRoot:X}");
        void Tree(nint e, string path, int depth)
        {
            if (e == 0 || depth > 3) return;
            var ks = Kids(e);
            r.TryReadStruct<uint>(e + Poe2.UiElement.Flags, out var fl);
            // count node-class-like descendants: children with plausible GridPos at AtlasNode.GridPos
            Console.WriteLine($"  {path,-12} 0x{e:X} vis={(fl >> Poe2.UiElement.FlagVisibleBit) & 1} children={ks.Count}");
            if (ks.Count > 64) return;
            for (var i = 0; i < ks.Count; i++) Tree(ks[i], path + "." + i, depth + 1);
        }
        if (canvasRoot == 0 || Environment.GetCommandLineArgs().Contains("--tree")) { Console.WriteLine("World panel tree:"); Tree(world, "w", 0); }
        if (canvasRoot == 0) { Console.WriteLine("Endgame canvas not at the committed path — falling back to a full UI-tree BFS."); canvasRoot = P(uiRoot + Poe2.UiElement.Parent) is var tr && tr != 0 ? tr : uiRoot; }

        // BFS the canvas subtree; node class = vtable with the most DISTINCT GridPos coords (≥ 80% distinct).
        // Polls up to ~120 s for the Atlas to be opened (the node elements only exist while it is built).
        var byVt = new Dictionary<nint, List<nint>>();
        nint nodeVt = 0; var best = 0;
        var maxAttempts = int.TryParse(Environment.GetEnvironmentVariable("FORK_FIELDS_WAIT"), out var mw) ? mw : 60;
        for (var attempt = 0; attempt < maxAttempts && nodeVt == 0; attempt++)
        {
            if (attempt > 0) Thread.Sleep(2000);
            byVt.Clear();
            var q = new Queue<nint>(); q.Enqueue(canvasRoot); var seen = new HashSet<nint>();
            while (q.Count > 0 && seen.Count < 200000)
            {
                var el = q.Dequeue();
                if (el == 0 || !seen.Add(el) || P(el + Poe2.UiElement.Self) != el) continue;
                var vt = P(el); if (vt != 0) (byVt.TryGetValue(vt, out var l) ? l : byVt[vt] = new()).Add(el);
                foreach (var c in Kids(el)) q.Enqueue(c);
            }
            foreach (var (vt, list) in byVt)
            {
                if (list.Count < 100) continue;
                var set = new HashSet<(int, int)>();
                foreach (var el in list)
                    if (r.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos, out var gx) && r.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos + 4, out var gy) && gx is > -512 and < 512 && gy is > -512 and < 512)
                        set.Add((gx, gy));
                if (set.Count >= list.Count * 0.8 && set.Count > best) { best = set.Count; nodeVt = vt; }
            }
            if (nodeVt == 0 && attempt % 15 == 0) Console.WriteLine($"  [{attempt}] no node class yet ({seen.Count} elements) — waiting for the Atlas…");
        }
        if (nodeVt == 0) { Console.WriteLine("Node class not found under the Endgame canvas."); return 1; }
        var nodes = byVt[nodeVt];
        var canvas = nodes.GroupBy(e => P(e + Poe2.UiElement.Parent)).OrderByDescending(g => g.Count()).First().Key;
        {
            // ancestor path (child indices) from UiRoot down to the node canvas
            var chain = new List<string>(); var cur = canvas;
            for (var i = 0; i < 16 && cur != 0 && cur != uiRoot; i++)
            {
                var par = P(cur + Poe2.UiElement.Parent); if (par == 0 || par == cur) break;
                var idx = Kids(par).IndexOf(cur);
                r.TryReadStruct<uint>(cur + Poe2.UiElement.Flags, out var cf);
                chain.Insert(0, $"{idx}(vis{(cf >> Poe2.UiElement.FlagVisibleBit) & 1},ch{Kids(cur).Count})");
                cur = par;
            }
            Console.WriteLine($"canvas path from {(cur == uiRoot ? "UiRoot" : $"0x{cur:X}")}: {string.Join(" > ", chain)}  nodeVt mod-rel unknown, vt 0x{nodeVt:X}");
        }
        Console.WriteLine($"node class: {nodes.Count} elements, {best} distinct grids; node canvas 0x{canvas:X}");

        string AreaId(nint el) => S(P(P(el + Poe2.AtlasNode.WorldArea)));

        // ── EndgameMapRow: ptr → row whose +0 → WorldAreas row whose +0 → the node's area id ──
        Console.WriteLine("\n[EndgameMapRow] offsets where *(*(*(el+off))) == node's WorldArea id:");
        var sample = nodes.Take(400).ToList();
        var rowHits = new Dictionary<int, int>();
        foreach (var el in sample)
        {
            var id = AreaId(el); if (id.Length < 3) continue;
            for (var off = 0x200; off <= 0x480; off += 8)
            {
                var row = P(el + off); if (row == 0) continue;
                if (S(P(P(row))) == id) rowHits[off] = rowHits.GetValueOrDefault(off) + 1;
            }
        }
        foreach (var (off, n) in rowHits.OrderByDescending(k => k.Value).Take(5))
            Console.WriteLine($"  +0x{off:X3}  {n}/{sample.Count}{(off == Poe2.AtlasNode.EndgameMapRow ? "   <= committed" : "")}");
        var rowOff = rowHits.Count > 0 ? rowHits.OrderByDescending(k => k.Value).First().Key : Poe2.AtlasNode.EndgameMapRow;

        // ── Rumour: on rows whose WorldAreas id starts with "Expedition", a UTF-16 sentence pointer ──
        Console.WriteLine($"\n[Rumour] scanning EndgameMaps rows (via +0x{rowOff:X}) of Expedition nodes, byte-granular 0x00..0x140:");
        var expRows = nodes.Select(el => P(el + rowOff)).Where(rw => rw != 0).Distinct()
            .Where(rw => S(P(P(rw))).StartsWith("Expedition", StringComparison.Ordinal)).Take(60).ToList();
        var allRows = nodes.Select(el => P(el + rowOff)).Where(rw => rw != 0).Distinct().ToList();
        Console.WriteLine($"  distinct rows {allRows.Count}, Expedition rows {expRows.Count}");
        var rumHits = new Dictionary<int, (int n, string ex)>();
        foreach (var rw in expRows)
            for (var off = 0; off <= 0x140; off++)
            {
                var sp = P(rw + off); if (sp == 0) continue;
                var s = S(sp, 121);
                if (s.Length is >= 8 and <= 120 && s.Contains(' ') && Printable(s) && !s.Contains('/'))
                    rumHits[off] = (rumHits.GetValueOrDefault(off).n + 1, s);
            }
        foreach (var (off, h) in rumHits.OrderByDescending(k => k.Value.n).Take(6))
            Console.WriteLine($"  row+0x{off:X3}  {h.n}/{expRows.Count}  e.g. \"{h.ex}\"{(off == Poe2.AtlasMapRow.Rumour ? "   <= committed" : "")}");
        var committedRumour = allRows.Count(rw => { var s = S(P(rw + Poe2.AtlasMapRow.Rumour), 121); return s.Length >= 8 && Printable(s); });
        Console.WriteLine($"  committed path (+0x{Poe2.AtlasNode.EndgameMapRow:X} → +0x{Poe2.AtlasMapRow.Rumour:X}): rows with a rumour = " +
            nodes.Select(el => P(el + Poe2.AtlasNode.EndgameMapRow)).Where(rw => rw != 0).Distinct().Count(rw => { var s = S(P(rw + Poe2.AtlasMapRow.Rumour), 121); return s.Length >= 8 && Printable(s); }));

        // ── RevealId: u16 = 0xFFFF on never-revealed nodes, small distinct ids otherwise ──
        Console.WriteLine("\n[RevealId] u16 fields (0x300..0x400) mixing 0xFFFF with many distinct small values:");
        var revCands = new List<(int off, int ffff, int distinct, int small)>();
        for (var off = 0x300; off <= 0x400; off += 2)
        {
            int ff = 0, sm = 0; var d = new HashSet<ushort>();
            foreach (var el in nodes)
            {
                if (!r.TryReadStruct<ushort>(el + off, out var v)) continue;
                if (v == 0xFFFF) ff++; else if (v < 0x4000) { sm++; d.Add(v); }
            }
            if (ff > 0 && sm > 0 && d.Count > sm / 2 && ff + sm >= nodes.Count * 0.95) revCands.Add((off, ff, d.Count, sm));
        }
        foreach (var c in revCands.OrderByDescending(c => c.distinct).Take(6))
            Console.WriteLine($"  +0x{c.off:X3}  ffff={c.ffff} revealed={c.small} distinct={c.distinct}{(c.off == Poe2.AtlasNode.RevealId ? "   <= committed" : "")}");

        // ── Player hideouts: inline std::wstring "Name#1234" + unaligned reward-row ptr ──
        Console.WriteLine("\n[PlayerHideout] nodes with an inline std::wstring containing '#' (0x300..0x500):");
        var ownerHits = new Dictionary<int, int>(); var hoNodes = new List<(nint el, int off, string owner)>();
        foreach (var el in nodes)
            for (var off = 0x300; off <= 0x500; off += 8)
            {
                var s = ReadStdWString(r, el + off, 48);
                if (s.Length is >= 4 and <= 40 && s.Contains('#') && Printable(s) && char.IsDigit(s[^1]))
                { ownerHits[off] = ownerHits.GetValueOrDefault(off) + 1; hoNodes.Add((el, off, s)); }
            }
        foreach (var (off, n) in ownerHits.OrderByDescending(k => k.Value).Take(4))
            Console.WriteLine($"  +0x{off:X3}  {n} nodes{(off == Poe2.AtlasNode.PlayerHideoutOwner ? "   <= committed" : "")}");
        if (hoNodes.Count == 0) Console.WriteLine("  (none — no public player hideouts streamed in, or layout changed)");
        var rewHits = new Dictionary<int, (int n, string ex)>();
        foreach (var (el, _, owner) in hoNodes.GroupBy(h => h.el).Select(g => g.First()))
            for (var off = 0x300; off <= 0x500; off++)
            {
                var row = P(el + off); if (row == 0) continue;
                var id = S(P(row), 64);
                if (id.Length >= 4 && Printable(id) && !id.Contains(' ') && !id.Contains('/') && char.IsUpper(id[0]))
                {
                    var txt = S(P(row + Poe2.AtlasNode.HideoutRewardRowText), 96);
                    rewHits[off] = (rewHits.GetValueOrDefault(off).n + 1, $"{owner}: id={id} +0x{Poe2.AtlasNode.HideoutRewardRowText:X}='{txt}'");
                }
            }
        foreach (var (off, h) in rewHits.OrderByDescending(k => k.Value.n).Take(8))
            Console.WriteLine($"  reward? +0x{off:X3}  {h.n}  e.g. {h.ex}{(off == Poe2.AtlasNode.PlayerHideoutReward ? "   <= committed" : "")}");

        // ── Region action buttons (boats): canvas children of another class whose +KindRow → row → "Ocean"/... ──
        Console.WriteLine("\n[AtlasRegionButton] non-node canvas children with a ptr → row → {Breach,Forest,Ocean,Tower}:");
        string[] kinds = { "Breach", "Forest", "Ocean", "Tower" };
        var btnHits = new Dictionary<int, int>(); var btnEls = new List<(nint el, int off, string kind)>();
        foreach (var el in Kids(canvas).Where(e => P(e) != nodeVt))
            for (var off = 0x200; off <= 0x480; off += 8)
            {
                var row = P(el + off); if (row == 0) continue;
                var k = S(P(row), 16);
                if (Array.IndexOf(kinds, k) >= 0) { btnHits[off] = btnHits.GetValueOrDefault(off) + 1; btnEls.Add((el, off, k)); }
            }
        foreach (var (off, n) in btnHits.OrderByDescending(k => k.Value).Take(3))
            Console.WriteLine($"  KindRow +0x{off:X3}  {n} buttons{(off == Poe2.AtlasRegionButton.KindRow ? "   <= committed" : "")}");
        if (btnHits.Count > 0)
        {
            var kOff = btnHits.OrderByDescending(k => k.Value).First().Key;
            var btns = btnEls.Where(b => b.off == kOff).ToList();
            var nodeGrids = new HashSet<(int, int)>();
            foreach (var el in nodes) if (r.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos, out var gx) && r.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos + 4, out var gy)) nodeGrids.Add((gx, gy));
            for (var off = kOff; off <= kOff + 0x40; off += 4)
            {
                int enumOk = 0, gridOk = 0;
                foreach (var (el, _, kind) in btns)
                {
                    if (r.TryReadStruct<int>(el + off, out var e) && e >= 0 && e < 4 && kinds[e] == kind) enumOk++;
                    if (r.TryReadStruct<int>(el + off, out var gx) && r.TryReadStruct<int>(el + off + 4, out var gy) && nodeGrids.Contains((gx, gy))) gridOk++;
                }
                if (enumOk == btns.Count) Console.WriteLine($"  Kind enum +0x{off:X3}  {enumOk}/{btns.Count}{(off == Poe2.AtlasRegionButton.Kind ? "   <= committed" : "")}");
                if (gridOk >= btns.Count * 0.9) Console.WriteLine($"  GridPos  +0x{off:X3}  {gridOk}/{btns.Count} on a node grid{(off == Poe2.AtlasRegionButton.GridPos ? "   <= committed" : "")}");
            }
            Console.WriteLine($"  kinds: {string.Join(" ", btns.GroupBy(b => b.kind).Select(g => $"{g.Key}={g.Count()}"))}");
        }
        else Console.WriteLine("  (no region buttons found)");
        return 0;
    }

    private static string ReadStdWString(MemoryReader r, nint addr, int maxChars)
    {
        Span<byte> b = stackalloc byte[0x20];
        if (r.TryReadBytes(addr, b) < 0x20) return "";
        var size = BitConverter.ToInt64(b[0x10..]);
        var cap = BitConverter.ToInt64(b[0x18..]);
        if (size <= 0 || size > maxChars || cap < size - 1 || cap > 0x10000) return "";
        string s;
        if (cap >= 8)
        {
            var p = (nint)BitConverter.ToInt64(b);
            if ((ulong)p < 0x10000 || (ulong)p > 0x7FFFFFFFFFFF) return "";
            s = r.ReadStringUtf16(p, (int)size);
        }
        else
        {
            s = System.Text.Encoding.Unicode.GetString(b[..((int)Math.Min(size, 8) * 2)]);
            var z = s.IndexOf('\0'); if (z >= 0) s = s[..z];
        }
        return s.Trim();
    }
}
