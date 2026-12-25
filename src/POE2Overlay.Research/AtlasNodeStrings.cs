using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// --atlas-node-strings [--find &lt;map name/code&gt;] [--ref &lt;tag&gt;]: for every live atlas node whose map name/code
/// contains --find (and the first node carrying tag --ref, for comparison), print every UTF-16/ASCII string
/// reachable from (a) the node element struct 0x0..0x600 following pointers up to 2 levels, (b) its UiElement
/// children subtree (depth 4, each child 0x0..0x400, 1 level), (c) the EndgameMaps row (+EndgameMapRow) and
/// WorldAreas row (+WorldArea), scanned byte-by-byte (rows are packed). Read-only. Atlas must be open.
/// </summary>
internal static class AtlasNodeStrings
{
    static readonly string[] Keys = { "great beast", "greatbeast", "hilda", "beast" };

    public static int Run(MemoryReader r, nint igs, string find, string? refTag)
    {
        var atlas = new Poe2Atlas(r);
        var nodes = atlas.ReadNodes(igs);
        for (var w = 0; nodes.Count == 0 && w < 30; w++) { Thread.Sleep(100); nodes = atlas.ReadNodes(igs); }
        for (var w = 0; !atlas.AllTagsResolved && w < 200; w++) { Thread.Sleep(50); nodes = atlas.ReadNodes(igs); }
        if (nodes.Count == 0) { Console.Error.WriteLine("no atlas nodes (is the Atlas open?)"); return 1; }

        nint P(nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;
        static bool Printable(string s) => s.Length >= 3 && s.All(c => c >= ' ' && c < 0x7F);
        string U(nint p) { var s = r.ReadStringUtf16(p, 96); return Printable(s) ? s : ""; }
        string A(nint p)
        {
            Span<byte> b = stackalloc byte[96]; var n = r.TryReadBytes(p, b);
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < n; i++) { if (b[i] is >= 0x20 and < 0x7F) sb.Append((char)b[i]); else break; }
            return sb.Length >= 4 ? sb.ToString() : "";
        }
        string Str(nint p) { var u = U(p); if (u.Length > 0) return "u\"" + u + "\""; var a = A(p); return a.Length > 0 ? "a\"" + a + "\"" : ""; }
        string Mark(string s) => Keys.Any(k => s.Contains(k, StringComparison.OrdinalIgnoreCase)) ? "   <<<<<<<<<<" : "";

        List<nint> Kids(nint e)
        {
            var res = new List<nint>();
            var b = P(e + Poe2.UiElement.Children);
            if (b == 0 || !r.TryReadStruct<nint>(e + Poe2.UiElement.ChildrenEnd, out var en)) return res;
            var n = ((long)en - (long)b) / 8;
            if (n is <= 0 or > 256) return res;
            for (long i = 0; i < n; i++) { var c = P(b + (nint)(i * 8)); if (c != 0) res.Add(c); }
            return res;
        }

        // Walk a struct: aligned qwords; string at ptr, else recurse into ptr up to `levels`.
        void Walk(nint baseAddr, int len, string path, int levels, HashSet<nint> seen, bool unaligned = false)
        {
            var buf = new byte[len];
            var got = r.TryReadBytes(baseAddr, buf.AsSpan());
            var step = unaligned ? 1 : 8;
            for (var o = 0; o + 8 <= got; o += step)
            {
                var p = (nint)BitConverter.ToInt64(buf, o);
                if ((ulong)p < 0x10000 || (ulong)p > 0x7FFFFFFFFFFF) continue;
                var s = Str(p);
                if (s.Length > 0) { Console.WriteLine($"    {path}+0x{o:X}{(unaligned ? "" : "")} -> {s}{Mark(s)}"); continue; }
                if (levels > 0 && seen.Add(p)) Walk(p, 0x100, $"{path}+0x{o:X}>", levels - 1, seen);
            }
        }

        void DumpNode(Poe2Atlas.AtlasNodeLive n, string label)
        {
            var el = n.Element;
            Console.WriteLine($"=== {label}: {n.MapName} code={n.MapCode} grid=({n.GridX},{n.GridY}) el=0x{el:X} status=0x{n.Status:X2} content={n.Content} tags=[{string.Join(", ", n.Tags)}]");
            Console.WriteLine("  -- element struct 0..0x600 (2 levels; skipping +0x10 children/+0xB8 parent)");
            var seen = new HashSet<nint> { el };
            var buf = new byte[0x600]; var got = r.TryReadBytes(el, buf.AsSpan());
            for (var o = 0; o + 8 <= got; o += 8)
            {
                if (o is 0x08 or 0x10 or 0x18 or 0xB8) continue;
                var p = (nint)BitConverter.ToInt64(buf, o);
                if ((ulong)p < 0x10000 || (ulong)p > 0x7FFFFFFFFFFF) continue;
                var s = Str(p);
                if (s.Length > 0) { Console.WriteLine($"    el+0x{o:X} -> {s}{Mark(s)}"); continue; }
                if (seen.Add(p)) Walk(p, 0x100, $"el+0x{o:X}>", 1, seen);
            }
            Console.WriteLine("  -- children subtree (depth 4, 0..0x400, 1 level)");
            void Tree(nint e, string path, int depth)
            {
                if (depth > 4) return;
                var ks = Kids(e);
                for (var i = 0; i < ks.Count; i++)
                {
                    var c = ks[i]; var cp = $"{path}.{i}";
                    Console.WriteLine($"   [{cp}] 0x{c:X} kids={Kids(c).Count}");
                    var cb = new byte[0x400]; var cg = r.TryReadBytes(c, cb.AsSpan());
                    for (var o = 0; o + 8 <= cg; o += 8)
                    {
                        if (o is 0x08 or 0x10 or 0x18 or 0xB8) continue;
                        var p = (nint)BitConverter.ToInt64(cb, o);
                        if ((ulong)p < 0x10000 || (ulong)p > 0x7FFFFFFFFFFF || p == el) continue;
                        var s = Str(p);
                        if (s.Length > 0) Console.WriteLine($"    {cp}+0x{o:X} -> {s}{Mark(s)}");
                        else if (seen.Add(p)) Walk(p, 0x100, $"{cp}+0x{o:X}>", 0, seen);
                    }
                    Tree(c, cp, depth + 1);
                }
            }
            Tree(el, "n", 1);
            var row = P(el + Poe2.AtlasNode.EndgameMapRow);
            Console.WriteLine($"  -- EndgameMaps row 0x{row:X} (0x100, unaligned, 1 level)");
            if (row != 0) Walk(row, 0x100, "egRow", 1, new HashSet<nint>(), unaligned: true);
            var wa = P(el + Poe2.AtlasNode.WorldArea);
            Console.WriteLine($"  -- WorldAreas row 0x{wa:X} (0x200, unaligned, 0 levels)");
            if (wa != 0) Walk(wa, 0x200, "waRow", 0, new HashSet<nint>(), unaligned: true);
            Console.WriteLine();
        }

        if (Environment.GetCommandLineArgs().Contains("--badges"))
        {
            // Every badge child of node[k][0] on every node: k, content id, display, description.
            var rows = new List<string>();
            foreach (var n in nodes)
                for (var k = 0; k < Math.Min(Kids(n.Element).Count, 8); k++)
                {
                    var nk = Kids(n.Element)[k]; var st = Kids(nk); if (st.Count == 0) continue;
                    foreach (var c in Kids(st[0]))
                    {
                        var id = U(P(P(c + Poe2.AtlasBadge.ContentRow)));
                        if (id.Length == 0) continue;
                        rows.Add($"k={k} id={id,-28} disp=\"{U(P(c + Poe2.AtlasBadge.DisplayStr))}\" desc=\"{U(P(c + Poe2.AtlasBadge.DescStr))}\"");
                    }
                }
            foreach (var g in rows.GroupBy(x => x).OrderByDescending(g => g.Count())) Console.WriteLine($"  {g.Count(),4}  {g.Key}");
            return 0;
        }
        foreach (var n in nodes.Where(n => n.MapName.Contains(find, StringComparison.OrdinalIgnoreCase) || n.MapCode.Contains(find, StringComparison.OrdinalIgnoreCase)).Take(4))
            DumpNode(n, "TARGET");
        if (!string.IsNullOrEmpty(refTag))
        {
            var rn = nodes.FirstOrDefault(n => n.Tags.Any(t => t.Contains(refTag, StringComparison.OrdinalIgnoreCase)));
            if (rn.Element != 0) DumpNode(rn, "REF");
            else Console.WriteLine($"(no node tagged \"{refTag}\")");
        }
        return 0;
    }
}
