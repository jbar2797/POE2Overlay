using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// --temple: feasibility probe for the Vaal Temple (Incursion 2) "Temple Console" panel.
/// Read-only. Locates the panel by the "Room Cards" text (no hard-coded child index), then dumps
/// the crystal/token text, the room-card list, and the grid cells with the body qwords that differ
/// between cells (to find the per-cell room reference).
/// </summary>
internal static class TempleProbe
{
    private static nint Ptr(MemoryReader r, nint a)
        => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;

    private static string WStr(MemoryReader r, nint addr)
    {
        if (!r.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 1024) return "";
        if (len < 8) return r.ReadStringUtf16(addr, len);
        var p = Ptr(r, addr);
        return p == 0 ? "" : r.ReadStringUtf16(p, len);
    }

    private static List<nint> Kids(MemoryReader r, nint el)
    {
        var res = new List<nint>();
        var b = Ptr(r, el + Poe2.UiElement.Children); var e = Ptr(r, el + Poe2.UiElement.ChildrenEnd);
        if (b == 0 || e <= b || (e - b) / 8 > 4096) return res;
        for (var i = 0; i < (e - b) / 8; i++) res.Add(Ptr(r, b + i * 8));
        return res;
    }

    private static nint FindText(MemoryReader r, nint el, Func<string, bool> pred, int depth, HashSet<nint> seen)
    {
        if (el == 0 || depth > 14 || !seen.Add(el)) return 0;
        if (pred(WStr(r, el + Poe2.UiElement.Text))) return el;
        foreach (var k in Kids(r, el)) { var f = FindText(r, k, pred, depth + 1, seen); if (f != 0) return f; }
        return 0;
    }

    private static bool Printable(string s) => s.Length >= 3 && s.All(c => c >= ' ' && c < 0x7F);

    /// <summary>Best-effort decode of a qword: direct UTF-16, or *q → UTF-16 (dat row whose first field is an id string).</summary>
    private static string Decode(MemoryReader r, nint q)
    {
        if ((ulong)q is < 0x10000 or > 0x7FFFFFFFFFFF) return "";
        var s = r.ReadStringUtf16(q, 80); if (Printable(s)) return $"str\"{s}\"";
        var p = Ptr(r, q);
        if (p != 0) { var s2 = r.ReadStringUtf16(p, 80); if (Printable(s2)) return $"*→\"{s2}\""; }
        return "";
    }

    /// <summary>Resolves the GameState chain and locates the Temple Console panel via the "Room Cards" text.</summary>
    private static int FindPanel(ProcessHandle process, MemoryReader reader, out nint gameUi, out nint panel, out nint cardsBox)
    {
        gameUi = panel = cardsBox = 0;
        nint gs = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, reader, pat).Distinct())
                if (new Poe2Live(reader, s).TryResolve(out _, out _, out _)) { gs = s; break; }
        if (gs == 0) { Console.WriteLine("Chain not resolved."); return 1; }
        var live = new Poe2Live(reader, gs);
        live.TryResolve(out var igs, out _, out _);
        gameUi = Ptr(reader, igs + Poe2.InGameState.UiRoot);

        var rc = FindText(reader, gameUi, t => t == "Room Cards", 0, new());
        if (rc == 0) { Console.WriteLine("Temple Console panel not found (open it at the Temple Console)."); return 2; }
        cardsBox = Ptr(reader, rc + Poe2.UiElement.Parent);
        panel = Ptr(reader, cardsBox + Poe2.UiElement.Parent);
        return 0;
    }

    public static int Run(ProcessHandle process, MemoryReader reader, int span)
    {
        var fp = FindPanel(process, reader, out var gameUi, out var panel, out var cardsBox);
        if (fp != 0) return fp;
        var top = Kids(reader, gameUi);
        Console.WriteLine($"GameUi 0x{gameUi:X}  panel 0x{panel:X} (GameUi child[{top.IndexOf(panel)}])  vis={(reader.ReadStruct<uint>(panel + Poe2.UiElement.Flags) >> Poe2.UiElement.FlagVisibleBit) & 1}");
        var pk = Kids(reader, panel);
        for (var i = 0; i < pk.Count; i++)
            Console.WriteLine($"  panel[{i}] 0x{pk[i]:X} kids={Kids(reader, pk[i]).Count} text=\"{WStr(reader, pk[i] + Poe2.UiElement.Text)}\"");

        // Crystals / tokens.
        var tok = FindText(reader, panel, t => t.Contains("incursion_temple_tokens"), 0, new());
        Console.WriteLine($"\n== tokens: 0x{tok:X} \"{(tok == 0 ? "" : WStr(reader, tok + Poe2.UiElement.Text))}\"");

        // Room cards: cardsBox[2].children = card buttons; card[3] = name, card[1]/[2] hold room art/icon.
        Console.WriteLine("\n== room cards");
        var ck = Kids(reader, cardsBox);
        if (ck.Count > 2)
            foreach (var card in Kids(reader, ck[2]))
            {
                var ch = Kids(reader, card);
                var name = ch.Count > 3 ? WStr(reader, ch[3] + Poe2.UiElement.Text) : "";
                var arts = ch.Select(c => ArtOf(reader, c)).Where(a => a != "").ToList();
                Console.WriteLine($"  card 0x{card:X} kids={ch.Count} name=\"{name}\" art=[{string.Join(" | ", arts)}]");
            }

        // Grid: find the panel child with the most button children (the cells).
        var grid = pk.OrderByDescending(c => Kids(reader, c).Count).First();
        var cells = Kids(reader, grid);
        Console.WriteLine($"\n== grid 0x{grid:X} cells={cells.Count}");
        var bodies = cells.Select(c => { var b = new byte[span]; reader.TryReadBytes(c, b); return b; }).ToList();
        var varying = new List<int>();
        for (var o = 0x10; o + 8 <= span; o += 8)
        {
            if (o == Poe2.UiElement.Self || o == Poe2.UiElement.Children || o == Poe2.UiElement.ChildrenEnd) continue;
            var vals = bodies.Select(b => BitConverter.ToInt64(b, o)).Distinct().Count();
            if (vals > 1 && vals < cells.Count) varying.Add(o); // differs, but not a unique-per-cell pointer
        }
        Console.WriteLine($"   offsets varying across cells (not all-distinct): {string.Join(" ", varying.Select(v => $"+0x{v:X}"))}");
        for (var i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            reader.TryReadStruct<float>(c + Poe2.UiElement.RelativePos, out var rx);
            reader.TryReadStruct<float>(c + Poe2.UiElement.RelativePos + 4, out var ry);
            var parts = new List<string>();
            foreach (var o in varying)
            {
                var q = (nint)BitConverter.ToInt64(bodies[i], o);
                var d = Decode(reader, q);
                parts.Add($"{o:X}={(long)q:X}{(d == "" ? "" : " " + d)}");
            }
            var kids = Kids(reader, c);
            var kart = string.Join(",", kids.Select(k => ArtOf(reader, k)).Where(a => a != ""));
            Console.WriteLine($"  [{i,2}] 0x{c:X} rel=({rx:0},{ry:0}) kids={kids.Count} {kart}\n        {string.Join("  ", parts)}");
        }
        return 0;
    }

    // ---------------- --temple-snap / --temple-diff ----------------
    private sealed record Reg(string name, long addr, string bytesBase64);

    private static bool UserPtr(long q) => q >= 0x10000 && q <= 0x7FFFFFFFFFFF;

    public static int Snapshot(ProcessHandle process, MemoryReader reader, string tag, string dir, int sdsSpan)
    {
        var fp = FindPanel(process, reader, out _, out var panel, out _);
        if (fp != 0) return fp;
        Directory.CreateDirectory(dir);
        var regs = new List<Reg>(); long total = 0; const int MaxRegs = 20000;
        const long MaxBytes = 64L << 20;
        var deferred = new List<(string name, nint addr)>(); // 2nd-level vec targets: added LAST so they can't starve cells/ptrs
        var txt = new System.Text.StringBuilder();
        bool Add(string name, nint addr, int len)
        {
            if (addr == 0 || len <= 0 || regs.Count >= MaxRegs || total + len > MaxBytes) return false;
            var b = new byte[len]; var n = reader.TryReadBytes(addr, b);
            if (n <= 0) return false;
            regs.Add(new Reg(name, addr, Convert.ToBase64String(b, 0, n))); total += n; return true;
        }
        long Q(byte[] b, int o) => BitConverter.ToInt64(b, o);
        var sds = Ptr(reader, panel + 0x410);
        txt.AppendLine($"panel 0x{panel:X}  sds 0x{sds:X}");
        Add("panel", panel, 0x800);
        if (sds != 0 && Add("sds", sds, sdsSpan))
        {
            var sb = Convert.FromBase64String(regs[^1].bytesBase64);
            var used = new HashSet<int>(); var seenTargets = new HashSet<long>();
            for (var o = 0; o + 24 <= sb.Length; o += 8)
            {
                long b0 = Q(sb, o), e0 = Q(sb, o + 8), c0 = Q(sb, o + 16);
                if (!UserPtr(b0) || !UserPtr(e0) || !UserPtr(c0) || b0 >= e0 || e0 > c0 || e0 - b0 > 0x20000 || (b0 & 7) != 0 || (e0 & 7) != 0) continue;
                if (!Add($"sds.vec@0x{o:X}", (nint)b0, (int)(e0 - b0))) continue;
                used.Add(o); used.Add(o + 8); used.Add(o + 16);
                if (e0 - b0 <= 0x4000)
                {
                    var vb = Convert.FromBase64String(regs[^1].bytesBase64);
                    for (var i = 0; i + 8 <= vb.Length; i += 8)
                        if (UserPtr(Q(vb, i))) deferred.Add(($"sds.vec@0x{o:X}[{i / 8}]", (nint)Q(vb, i)));
                }
            }
            for (var o = 0; o + 8 <= sb.Length; o += 8)
                if (!used.Contains(o) && UserPtr(Q(sb, o)) && seenTargets.Add(Q(sb, o))) Add($"sds.ptr@0x{o:X}", (nint)Q(sb, o), 0x200);
        }
        var vb0 = Ptr(reader, panel + 0x458); var ve = Ptr(reader, panel + 0x460);
        txt.AppendLine($"cell vector 0x{vb0:X}..0x{ve:X}");
        if (vb0 != 0 && ve > vb0 && (ve - vb0) / 8 <= 200)
            for (var i = 0; i < (ve - vb0) / 8; i++)
            {
                var c = Ptr(reader, vb0 + i * 8); if (c == 0) continue;
                var coord = WStr(reader, c + 0x98);
                Add($"cell[{i}] {coord}", c, 0x400);
                txt.AppendLine($"cell[{i}] 0x{c:X} {coord}");
                var ks = Kids(reader, c);
                for (var j = 0; j < ks.Count; j++)
                {
                    Add($"cell[{i}].k[{j}]", ks[j], 0x300);
                    var t1 = WStr(reader, ks[j] + Poe2.UiElement.Text); var t2 = WStr(reader, ks[j] + 0x98);
                    if (t1 != "" || t2 != "") txt.AppendLine($"    k[{j}] 0x{ks[j]:X} text=\"{t1}\" wstr98=\"{t2}\"");
                }
            }
        var pk = Kids(reader, panel);
        if (pk.Count > 5) { Add("grid5", pk[5], 0x800); txt.AppendLine($"grid5 0x{pk[5]:X}"); }
        if (pk.Count > 10)
        {
            Add("mods10", pk[10], 0x800); txt.AppendLine($"mods10 0x{pk[10]:X}");
            foreach (var k in Kids(reader, pk[10]))
            {
                var t = WStr(reader, k + Poe2.UiElement.Text);
                if (t != "") txt.AppendLine($"    mods10 child 0x{k:X} \"{t}\"");
            }
        }
        var dropped = deferred.Count(d => !Add(d.name, d.addr, 0x200));
        txt.Insert(0, $"regions {regs.Count}  bytes {total}  (2nd-level vec targets {deferred.Count}, dropped {dropped})\n");
        var jp = Path.Combine(dir, tag + ".json");
        File.WriteAllText(jp, System.Text.Json.JsonSerializer.Serialize(regs));
        File.WriteAllText(Path.Combine(dir, tag + ".txt"), txt.ToString());
        Console.WriteLine($"temple-snap {tag}: {regs.Count} regions, {total / 1024} KB -> {jp} (+ .txt)");
        return 0;
    }

    private static Dictionary<string, Reg> Load(string nameOrPath, string dir)
    {
        var p = File.Exists(nameOrPath) ? nameOrPath : Path.Combine(dir, nameOrPath + ".json");
        var l = System.Text.Json.JsonSerializer.Deserialize<List<Reg>>(File.ReadAllText(p)) ?? new();
        return l.GroupBy(r => r.name).ToDictionary(g => g.Key, g => g.First());
    }

    public static int Diff(string a, string b, string dir)
    {
        var A = Load(a, dir); var B = Load(b, dir);
        var sb = new System.Text.StringBuilder();
        int Rank(string n) => n.StartsWith("sds") ? 0 : n.StartsWith("cell") ? 1 : 2;
        string Fmt(uint d)
        {
            var f = BitConverter.UInt32BitsToSingle(d); var s = $"0x{d:X8} i={(int)d}";
            return float.IsFinite(f) && Math.Abs(f) is > 1e-3f and < 1e7f ? s + $" f={f:G6}" : s;
        }
        int changedRegions = 0, moved = 0; var perRank = new int[3];
        foreach (var n in A.Keys.Union(B.Keys).OrderBy(Rank).ThenBy(n => n, StringComparer.Ordinal))
        {
            if (!A.TryGetValue(n, out var ra)) { sb.AppendLine($"[only in B] {n} @0x{B[n].addr:X}"); continue; }
            if (!B.TryGetValue(n, out var rb)) { sb.AppendLine($"[only in A] {n} @0x{ra.addr:X}"); continue; }
            var ba = Convert.FromBase64String(ra.bytesBase64); var bb = Convert.FromBase64String(rb.bytesBase64);
            if (ra.addr != rb.addr) { moved++; sb.AppendLine($"[MOVED] {n}: 0x{ra.addr:X} -> 0x{rb.addr:X}  size {ba.Length} -> {bb.Length} (0x{ba.Length:X} -> 0x{bb.Length:X})"); }
            else if (ba.Length != bb.Length) sb.AppendLine($"[SIZE] {n}: {ba.Length} -> {bb.Length}");
            var lines = new List<string>(); var cnt = 0; var m = Math.Min(ba.Length, bb.Length);
            for (var o = 0; o + 4 <= m; o += 4)
            {
                uint x = BitConverter.ToUInt32(ba, o), y = BitConverter.ToUInt32(bb, o);
                if (x == y || ++cnt > 64) continue;
                var line = $"  {n} +0x{o:X}: {Fmt(x)} → {Fmt(y)}";
                if (o % 8 == 0 && o + 8 <= m) line += $"   q: 0x{BitConverter.ToUInt64(ba, o):X} → 0x{BitConverter.ToUInt64(bb, o):X}";
                lines.Add(line);
            }
            if (cnt == 0) continue;
            changedRegions++; perRank[Rank(n)]++;
            foreach (var l in lines) sb.AppendLine(l);
            if (cnt > 64) sb.AppendLine($"  {n}: ... {cnt - 64} more changes ({cnt} total)");
        }
        sb.AppendLine($"\nSUMMARY: regions A={A.Count} B={B.Count}; changed={changedRegions} (sds {perRank[0]}, cell {perRank[1]}, other {perRank[2]}); moved={moved}");
        Console.Write(sb.ToString());
        Directory.CreateDirectory(dir);
        var outp = Path.Combine(dir, $"diff_{Path.GetFileNameWithoutExtension(a)}_{Path.GetFileNameWithoutExtension(b)}.txt");
        File.WriteAllText(outp, sb.ToString());
        Console.WriteLine($"diff written: {outp}");
        return 0;
    }

    /// <summary>--temple-cells: per grid cell, every distinct Art/… texture reachable from the cell body
    /// (0x1000 bytes, ≤2 hops) — identifies the room placed in each cell by its icon.</summary>
    public static int Cells(ProcessHandle process, MemoryReader reader)
    {
        var fp = FindPanel(process, reader, out _, out var panel, out _);
        if (fp != 0) return fp;
        var vb0 = Ptr(reader, panel + 0x458); var ve = Ptr(reader, panel + 0x460);
        if (vb0 == 0 || ve <= vb0 || (ve - vb0) / 8 > 200) { Console.WriteLine("cell vector not found"); return 3; }
        for (var i = 0; i < (ve - vb0) / 8; i++)
        {
            var c = Ptr(reader, vb0 + i * 8); if (c == 0) continue;
            var b = new byte[0x1000]; var n = reader.TryReadBytes(c, b);
            var found = new List<string>();
            for (var o = 0x10; o + 8 <= n; o += 8)
            {
                var q = (nint)BitConverter.ToInt64(b, o);
                if ((ulong)q is < 0x10000 or > 0x7FFFFFFFFFFF) continue;
                foreach (var (cand, hop) in new[] { (q, ""), (Ptr(reader, q), "*"), (Ptr(reader, q + 8), "*+8") })
                {
                    if (cand == 0) continue;
                    var s = reader.ReadStringUtf16(cand, 140);
                    if (!s.StartsWith("Art/", StringComparison.Ordinal) || s.Contains("/Common/")) continue;
                    var t = s.Split('|')[0].Replace("Art/Textures/Interface/2D/2DArt/UIImages/InGame/", "");
                    if (!found.Any(f => f.EndsWith(":" + t))) found.Add($"+0x{o:X}{hop}:{t}");
                }
            }
            reader.TryReadStruct<uint>(c + Poe2.UiElement.Flags, out var fl);
            Console.WriteLine($"[{i,2}] {WStr(reader, c + 0x98),-7} vis={(fl >> Poe2.UiElement.FlagVisibleBit) & 1} {string.Join("  ", found)}");
        }
        return 0;
    }

    /// <summary>--temple-decode HEX [--dump-len N]: every qword of an object that decodes to a string (direct,
    /// *q, or **q) — finds .dat row pointers (row's first field → UTF-16 id) inside UI elements.</summary>
    public static int DecodeObj(MemoryReader reader, nint addr, int len)
    {
        var b = new byte[len]; var n = reader.TryReadBytes(addr, b);
        for (var o = 0; o + 8 <= n; o += 8)
        {
            var q = (nint)BitConverter.ToInt64(b, o);
            var d = Decode(reader, q);
            if (d == "") { var p = Ptr(reader, q); if (p != 0) { var d2 = Decode(reader, p); if (d2 != "") d = "**" + d2; } }
            if (d != "") Console.WriteLine($"  +0x{o:X3} 0x{(long)q:X} {d}");
        }
        return 0;
    }

    /// <summary>--temple-icons: walk the whole panel subtree; print every element whose body (0x800, ≤2 hops)
    /// references an Incursion2 texture other than the per-cell tile/glow set, with its tree path and relPos.</summary>
    public static int Icons(ProcessHandle process, MemoryReader reader)
    {
        var fp = FindPanel(process, reader, out _, out var panel, out _);
        if (fp != 0) return fp;
        var seen = new HashSet<nint>();
        void Walk(nint el, string path, int depth)
        {
            if (el == 0 || depth > 10 || !seen.Add(el)) return;
            var b = new byte[0x800]; var n = reader.TryReadBytes(el, b);
            var hits = new List<string>();
            for (var o = 0x10; o + 8 <= n; o += 8)
            {
                var q = (nint)BitConverter.ToInt64(b, o);
                if ((ulong)q is < 0x10000 or > 0x7FFFFFFFFFFF) continue;
                foreach (var cand in new[] { q, Ptr(reader, q), Ptr(reader, q + 8) })
                {
                    if (cand == 0) continue;
                    var s = reader.ReadStringUtf16(cand, 140);
                    if (!s.Contains("Incursion2/") || s.Contains("Incursion2Tile")) continue;
                    var t = s.Split('|')[0]; t = t[(t.IndexOf("Incursion2/") + 11)..];
                    if (!hits.Contains(t)) hits.Add(t);
                }
            }
            if (hits.Count > 0)
            {
                reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var rx);
                reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var ry);
                reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var fl);
                var txt = WStr(reader, el + Poe2.UiElement.Text);
                Console.WriteLine($"{path,-16} 0x{el:X} rel=({rx:0},{ry:0}) vis={(fl >> Poe2.UiElement.FlagVisibleBit) & 1} {(txt == "" ? "" : $"\"{txt}\" ")}{string.Join(" | ", hits)}");
            }
            var ks = Kids(reader, el);
            for (var i = 0; i < ks.Count; i++) Walk(ks[i], $"{path}.{i}", depth + 1);
        }
        Walk(panel, "P", 0);
        return 0;
    }

    /// <summary>Texture path an element draws: any body qword (≤2 hops) pointing at an Art/… .dds string.</summary>
    private static string ArtOf(MemoryReader r, nint el)
    {
        var b = new byte[0x300];
        if (r.TryReadBytes(el, b) < b.Length) return "";
        for (var o = 0x10; o + 8 <= b.Length; o += 8)
        {
            var q = (nint)BitConverter.ToInt64(b, o);
            if ((ulong)q is < 0x10000 or > 0x7FFFFFFFFFFF) continue;
            foreach (var cand in new[] { q, Ptr(r, q), Ptr(r, q + 8) })
            {
                if (cand == 0) continue;
                var s = r.ReadStringUtf16(cand, 140);
                if (s.StartsWith("Art/", StringComparison.Ordinal) && !s.Contains("/Common/"))
                    return s.Split('|')[0].Replace("Art/Textures/Interface/2D/2DArt/UIImages/InGame/", "");
            }
        }
        return "";
    }
}
