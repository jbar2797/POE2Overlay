using System.Text.RegularExpressions;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// --atlas-hideout-hunt: find public PLAYER hideouts on the Atlas WITHOUT relying on the "Player Hideout" tag.
/// Read-only; Atlas must be open. Three independent signals:
///  (1) census of every content tag (a renamed tag shows up here);
///  (2) every node whose map code / EndgameMaps row id / name mentions "Hideout", grouped;
///  (3) every node holding an owner-like string "Name#1234" (or "PlayerAtlasHideout") anywhere in the element
///      body 0..0x600 — as an inline MSVC std::wstring, a direct UTF-16 pointer, or one more pointer hop.
/// </summary>
internal static class AtlasHideoutHunt
{
    static readonly Regex Owner = new(@"^[^\s#]{2,32}#\d{3,5}$", RegexOptions.Compiled);

    public static int Run(MemoryReader r, nint igs)
    {
        var atlas = new Poe2Atlas(r);
        var nodes = atlas.ReadNodes(igs);
        for (var w = 0; nodes.Count == 0 && w < 30; w++) { Thread.Sleep(100); nodes = atlas.ReadNodes(igs); }
        for (var w = 0; !atlas.AllTagsResolved && w < 200; w++) { Thread.Sleep(50); nodes = atlas.ReadNodes(igs); }
        if (nodes.Count == 0) { Console.Error.WriteLine("no atlas nodes (is the Atlas open?)"); return 1; }
        Console.WriteLine($"nodes={nodes.Count} allTags={atlas.AllTagsResolved}");
        // Coverage: is the game handing us the whole atlas, or only a window around the explored frontier?
        Console.WriteLine($"  grid X {nodes.Min(n => n.GridX)}..{nodes.Max(n => n.GridX)}  Y {nodes.Min(n => n.GridY)}..{nodes.Max(n => n.GridY)}"
            + $"  fogged={nodes.Count(n => n.Fogged)} visible={nodes.Count(n => !n.Fogged)} accessible={nodes.Count(n => n.Accessible)} completed={nodes.Count(n => n.Completed)}"
            + $"  noName={nodes.Count(n => n.MapName == "")} islands={nodes.Count(n => n.IsExpeditionIsland)}");
        var acc = nodes.Where(n => n.Accessible || n.Completed).ToList();
        if (acc.Count > 0)
        {
            var hist = nodes.GroupBy(n => (int)Math.Min(acc.Min(a => Math.Max(Math.Abs(a.GridX - n.GridX), Math.Abs(a.GridY - n.GridY))) / 5 * 5, 60))
                            .OrderBy(g => g.Key).Select(g => $"{g.Key}+:{g.Count()}");
            Console.WriteLine($"  distance (Chebyshev, grid) from explored frontier → count: {string.Join("  ", hist)}");
        }
        // Landmark check: citadels / Patriarch / uniques / towers in the loaded window (by Kind, name or code).
        string[] keys = { "citadel", "patriarch", "uber", "unique" };
        Console.WriteLine("  landmarks in loaded window:");
        foreach (var n in nodes.Where(n => n.Kind is not ("Normal" or "") || keys.Any(k => (n.MapName + " " + n.MapCode + " " + n.EndgameRowId).Contains(k, StringComparison.OrdinalIgnoreCase)))
                               .OrderBy(n => n.Kind).ThenBy(n => n.MapName))
            Console.WriteLine($"    {n.Kind,-10} {n.MapName,-28} [{n.EndgameRowId}/{n.MapCode}] grid=({n.GridX},{n.GridY}) fog={n.Fogged} state={n.State} tags=[{string.Join(",", n.Tags)}]");
        if (Environment.GetCommandLineArgs().Contains("--coverage-only")) return 0;

        // (1) tag census
        Console.WriteLine("\n== (1) tag census");
        foreach (var g in nodes.SelectMany(n => n.Tags).GroupBy(t => t).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Count(),5}  {g.Key}");

        // (2) hideout-ish codes / names
        Console.WriteLine("\n== (2) nodes whose code/row/name mentions Hideout");
        bool Hid(string s) => s.Contains("Hideout", StringComparison.OrdinalIgnoreCase);
        foreach (var g in nodes.Where(n => Hid(n.MapCode) || Hid(n.EndgameRowId) || Hid(n.MapName))
                               .GroupBy(n => $"{n.EndgameRowId} | {n.MapCode} | {n.MapName} | [{string.Join(",", n.Tags)}]")
                               .OrderBy(g => g.Key))
            Console.WriteLine($"  {g.Count(),4}x  {g.Key}   e.g. grid=({g.First().GridX},{g.First().GridY}) el=0x{g.First().Element:X}");

        // (3) owner-like strings anywhere in the node
        Console.WriteLine("\n== (3) owner-like strings (Name#1234 / PlayerAtlasHideout) in node 0..0x600");
        var offHist = new Dictionary<string, int>();
        var hits = 0;
        foreach (var n in nodes)
        {
            var found = Scan(r, n.Element);
            if (found.Count == 0) continue;
            hits++;
            foreach (var (path, _) in found) offHist[path] = offHist.GetValueOrDefault(path) + 1;
            if (hits <= 60)
                Console.WriteLine($"  {n.MapName} [{n.EndgameRowId}/{n.MapCode}] grid=({n.GridX},{n.GridY}) tags=[{string.Join(",", n.Tags)}] el=0x{n.Element:X}\n      "
                    + string.Join("   ", found.Select(f => $"{f.path} = \"{f.s}\"")));
        }
        Console.WriteLine($"\n  nodes with hits: {hits}");
        foreach (var kv in offHist.OrderByDescending(kv => kv.Value)) Console.WriteLine($"    {kv.Value,4}x  {kv.Key}");

        // (4) UI-tree route: every element whose Text is owner-like, with its ancestor chain up to an atlas node.
        Console.WriteLine("\n== (4) UI elements with owner-like Text (GameUi subtree) → owning atlas node");
        var byEl = nodes.ToDictionary(n => n.Element, n => n);
        var gameUi = P(r, igs + Poe2.InGameState.UiRoot);
        var seen = new HashSet<nint>();
        void Walk(nint el, string path, int depth)
        {
            if (el == 0 || depth > 18 || !seen.Add(el)) return;
            var t = StdW(r, el + Poe2.UiElement.Text);
            if (Interesting(t))
            {
                var chain = new List<string>(); string owner = "";
                for (nint a = el, i = 0; a != 0 && i < 12; a = P(r, a + Poe2.UiElement.Parent), i++)
                {
                    if (byEl.TryGetValue(a, out var nd)) { owner = $"NODE {nd.MapName} [{nd.EndgameRowId}] grid=({nd.GridX},{nd.GridY}) tags=[{string.Join(",", nd.Tags)}] up={i}"; break; }
                    chain.Add($"0x{a:X}");
                }
                r.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var fl);
                Console.WriteLine($"  \"{t}\" el=0x{el:X} path={path} vis={(fl >> Poe2.UiElement.FlagVisibleBit) & 1}\n      {(owner == "" ? "no atlas-node ancestor; chain " + string.Join(" < ", chain) : owner)}");
                // Sibling texts (reward/mechanic lines usually sit next to the owner label).
                var parent = P(r, el + Poe2.UiElement.Parent);
                var sb = P(r, parent + Poe2.UiElement.Children); var se = P(r, parent + Poe2.UiElement.ChildrenEnd);
                if (sb != 0 && se > sb && (se - sb) / 8 < 64)
                    for (var i = 0; i < (se - sb) / 8; i++)
                    {
                        var s = P(r, sb + i * 8); if (s == 0 || s == el) continue;
                        var st = StdW(r, s + Poe2.UiElement.Text); if (st.Length > 0) Console.WriteLine($"        sibling[{i}] \"{st}\"");
                    }
            }
            var b = P(r, el + Poe2.UiElement.Children); var e = P(r, el + Poe2.UiElement.ChildrenEnd);
            if (b == 0 || e <= b || (e - b) / 8 > 4096) return;
            for (var i = 0; i < (e - b) / 8; i++) Walk(P(r, b + i * 8), $"{path}.{i}", depth + 1);
        }
        Walk(gameUi, "G", 0);
        return 0;
    }

    /// <summary>--atlas-sweep [--secs N]: poll the atlas ~2×/s while the user pans through the fog; accumulate every
    /// notable node ever loaded (dedup by code+grid) and print only NEW finds + the growing coverage box.
    /// Writes the running summary to %TEMP%\atlas-sweep.txt on every new find.</summary>
    public static int Sweep(MemoryReader r, nint igs, int secs)
    {
        var atlas = new Poe2Atlas(r);
        var seen = new Dictionary<(string, int, int), string>();
        var allGrid = new HashSet<(int, int)>();
        int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
        var outPath = Path.Combine(Path.GetTempPath(), "atlas-sweep.txt");
        string[] hotTags = { "Hideout", "Deadly Map Boss", "Great Beast", "Corrupted Nexus", "Ancient Trove", "Essence Trove", "Exceptional Find", "Fragment of Immortality", "Grand Mirror", "Headhunters" };
        string[] keys = { "citadel", "patriarch", "hideout", "uber" };
        bool Notable(Poe2Atlas.AtlasNodeLive n)
        {
            if (n.Completed || n.MapCode.EndsWith("_Quest", StringComparison.Ordinal)) return false;
            if (n.IsPlayerHideout || n.Kind is "Citadel" or "Boss" or "Unique" or "Merchant") return true;
            var s = n.MapName + " " + n.MapCode + " " + n.EndgameRowId;
            return keys.Any(k => s.Contains(k, StringComparison.OrdinalIgnoreCase)) || n.Tags.Any(t => hotTags.Any(h => t.Contains(h, StringComparison.OrdinalIgnoreCase)));
        }
        Console.WriteLine($"atlas-sweep: polling for {secs}s — pan the Atlas through the fog. Log: {outPath}");
        var end = DateTime.UtcNow.AddSeconds(secs); var lastBox = "";
        while (DateTime.UtcNow < end)
        {
            var nodes = atlas.ReadNodes(igs);
            if (nodes.Count > 0)
            {
                foreach (var n in nodes)
                {
                    allGrid.Add((n.GridX, n.GridY));
                    minX = Math.Min(minX, n.GridX); maxX = Math.Max(maxX, n.GridX); minY = Math.Min(minY, n.GridY); maxY = Math.Max(maxY, n.GridY);
                    if (n.MapName == "" || !Notable(n)) continue;
                    if (!atlas.AllTagsResolved && n.Tags.Count == 0 && n.Kind == "Normal") continue; // wait for tags
                    var key = (n.MapCode, n.GridX, n.GridY);
                    var line = $"{n.Kind,-9} {n.MapName,-28} grid=({n.GridX},{n.GridY}) tags=[{string.Join(",", n.Tags)}]"
                             + (n.IsPlayerHideout ? $" OWNER={n.HideoutOwner} REWARD={n.HideoutReward}" : "") + $"  [{n.MapCode}]";
                    // fog flag deliberately left out: it's the UI visibility bit and toggles on pan/close.
                    var had = seen.TryGetValue(key, out var old);
                    if (had && old == line) continue;
                    seen[key] = line;
                    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {(had ? "UPD" : "NEW")} {line}");
                    File.WriteAllLines(outPath, new[] { $"nodes ever loaded={allGrid.Count} box X {minX}..{maxX} Y {minY}..{maxY}" }
                        .Concat(seen.Values.OrderBy(v => v)));
                }
                var box = $"X {minX}..{maxX} Y {minY}..{maxY}";
                if (box != lastBox) { Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] coverage {box}  nodes ever loaded={allGrid.Count}"); lastBox = box; }
            }
            Thread.Sleep(500);
        }
        Console.WriteLine($"done. notable={seen.Count} nodes ever loaded={allGrid.Count}");
        return 0;
    }

    static nint P(MemoryReader r, nint a) => r.TryReadStruct<nint>(a, out var v) && (ulong)v >= 0x10000 && (ulong)v <= 0x7FFFFFFFFFFF ? v : 0;

    /// <summary>MSVC std::wstring at addr: size +0x10, cap +0x18; cap ≥ 8 ⇒ heap pointer at +0, else inline.</summary>
    static string StdW(MemoryReader r, nint addr)
    {
        if (!r.TryReadStruct<long>(addr + 0x10, out var len) || !r.TryReadStruct<long>(addr + 0x18, out var cap)) return "";
        if (len <= 0 || len > 64 || cap < len || cap > 4096) return "";
        if (cap < 8) return r.ReadStringUtf16(addr, (int)len);
        var p = P(r, addr); return p == 0 ? "" : r.ReadStringUtf16(p, (int)len);
    }

    static bool Interesting(string s) => s.Length >= 4 && (Owner.IsMatch(s) || s.Contains("PlayerAtlasHideout", StringComparison.Ordinal));

    static List<(string path, string s)> Scan(MemoryReader r, nint el)
    {
        var res = new List<(string, string)>();
        void Try(string path, string s) { if (Interesting(s) && !res.Any(x => x.Item2 == s && x.Item1 == path)) res.Add((path, s)); }
        for (var o = 0x18; o + 0x20 <= 0x600; o += 8)
        {
            if (o == 0xB8) continue; // parent
            Try($"+0x{o:X}(wstr)", StdW(r, el + o));
            var p = P(r, el + o); if (p == 0) continue;
            Try($"+0x{o:X}>", r.ReadStringUtf16(p, 48));
            for (var o2 = 0; o2 <= 0x100; o2 += 8)
            {
                Try($"+0x{o:X}>+0x{o2:X}(wstr)", StdW(r, p + o2));
                var p2 = P(r, p + o2); if (p2 != 0) Try($"+0x{o:X}>+0x{o2:X}>", r.ReadStringUtf16(p2, 48));
            }
        }
        return res;
    }
}
