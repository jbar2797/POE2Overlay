using System.Text;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--play-watch --out dir [--minutes N]</c> — READ-ONLY recorder to leave on while playing. It writes the visible UI tree each time a
/// screen opens or closes, looks for a Currency Exchange order book in it by shape (whatever its offsets are now), and logs what the
/// game knows of the area: how many monsters are awake and asleep and how far, every change of an Abyss, chest or shrine, and the
/// tiles that could give a mechanic away before it is near.</summary>
internal static class PlayWatch
{
    public static int Run(ProcessHandle process, MemoryReader r, string dir, int minutes)
    {
        Directory.CreateDirectory(dir);
        using var log = new StreamWriter(Path.Combine(dir, "play.log"), append: true) { AutoFlush = true };
        void Log(string s) => log.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");
        nint P(nint a) => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
        {
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, r, pat).Distinct())
                if (new Poe2Live(r, s).TryResolve(out _, out _, out _)) { slot = s; break; }
            if (slot != 0) break;
        }
        if (slot == 0) { Console.WriteLine("Chain not resolved (in game?)."); return 1; }
        var live = new Poe2Live(r, slot);
        string Name(nint el)
        {
            if (!r.TryReadStruct<int>(el + Poe2.UiElement.Name + 0x10, out var n) || n is <= 0 or > 64) return "";
            var at = n < 8 ? el + Poe2.UiElement.Name : P(el + Poe2.UiElement.Name);
            try { return at == 0 ? "" : r.ReadStringUtf16(at, n); } catch { return ""; }
        }
        // (path, element) of what is visible, the root's children included, down to a depth.
        List<(string Path, nint El)> Visible(nint root, int depth)
        {
            var found = new List<(string, nint)>(); var seen = new HashSet<nint>();
            void Walk(nint el, string path, int d)
            {
                if (found.Count > 6000 || !seen.Add(el)) return;
                found.Add((path, el));
                var first = P(el + Poe2.UiElement.Children); var last = P(el + Poe2.UiElement.ChildrenEnd);
                var n = first == 0 ? 0 : (last - first) / 8;
                if (d >= depth || n is <= 0 or > 4000) return;
                for (var i = 0; i < n; i++) if (P(first + i * 8) is var c && c != 0 && live.IsVisible(c)) Walk(c, path + "." + i, d + 1);
            }
            Walk(root, "", 0);
            return found;
        }
        var body = new byte[0xA00];
        string? Books(nint el, float w, float h)
        {
            var got = r.TryReadBytes(el, body); var hits = new List<string>();
            for (var o = 0x100; o + 0x10 <= got; o += 8)
            {
                long a = BitConverter.ToInt64(body, o), b = BitConverter.ToInt64(body, o + 8);
                if (a < 0x10000 || a > 0x7FFFFFFFFFFF || b <= a || b - a > 0x4000 || (b - a) % 0x10 != 0) continue;
                var side = new List<Poe2CurrencyExchange.StockEntry>(); var raw = new byte[b - a];
                if (r.TryReadBytes((nint)a, raw) < raw.Length) continue;
                for (var k = 0; k < raw.Length; k += 0x10) side.Add(new(BitConverter.ToUInt16(raw, k), BitConverter.ToUInt16(raw, k + 2), BitConverter.ToInt32(raw, k + 8)));
                if (Poe2CurrencyExchange.IsBook(side) && side.All(e => e.ListedCount < 100_000_000) && w >= 300 && h >= 300) hits.Add($"+0x{o:X}: {string.Join(" ", side.Take(5).Select(e => $"{e.Get}/{e.Give}x{e.ListedCount}"))} ({side.Count})");
            }
            return hits.Count == 0 ? null : string.Join(" | ", hits);
        }

        var until = DateTime.UtcNow.AddMinutes(minutes); string lastStack = "", lastScreen = "", pending = ""; var dumps = 0; nint lastArea = 0; var areaAt = DateTime.UtcNow; var nextCount = DateTime.MinValue;
        var last = new Dictionary<uint, string>();
        Log("recording");
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(400);
            if (!live.TryResolve(out var igs, out var area, out var player)) continue;
            var root = P(igs + Poe2.InGameState.UiRoot); if (root == 0) continue;
            // Which game states are active: the pause menu is one of its own.
            var states = P(slot); var active = new List<string>();
            if (r.TryReadStruct<StdVector>(states + Poe2.GameState.CurrentStatePtr, out var vec))
                for (var at = vec.First; at != 0 && at < vec.Last && active.Count < 13; at += Poe2.GameState.StateSlotStride)
                {
                    var st = P(at); var which = -1;
                    for (var i = 0; i < Poe2.GameState.StateSlotCount; i++) if (P(states + Poe2.GameState.States + i * Poe2.GameState.StateSlotStride) == st) which = i;
                    active.Add(which < 0 ? $"0x{st:X}" : which.ToString());
                }
            var stack = string.Join(",", active);
            if (stack != lastStack) { lastStack = stack; Log($"states {stack}, map {live.ReadMap(igs, area).IsVisible}"); }
            // A screen is told by the big elements and the named ones near the top.
            var parts = Visible(root, 5).Where(e => r.TryReadStruct<float>(e.El + Poe2.UiElement.SizeH, out var h) && r.TryReadStruct<float>(e.El + Poe2.UiElement.SizeW, out var w) && h >= 600 && w >= 500
                || Name(e.El) is "HUD" or "map_overlay" or "panels_parent" or "world_ui_layer_parent").Select(e => e.Path).ToList();
            var screen = string.Join(" ", parts);
            if (screen != lastScreen && screen == pending && dumps < 150)
            {
                lastScreen = screen; dumps++;
                Log($"screen {dumps}: map {live.ReadMap(igs, area).IsVisible}, controller {live.ControllerMode(igs)}: {screen}");
                var sb = new StringBuilder();
                foreach (var (path, el) in Visible(root, 14))
                {
                    r.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out var w); r.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var h);
                    r.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.RelativePos, out var at);
                    r.TryReadStruct<int>(el + Poe2.UiElement.Text + 0x10, out var n); var text = "";
                    if (n is > 0 and < 200) try { text = r.ReadStringUtf16(n < 8 ? el + Poe2.UiElement.Text : P(el + Poe2.UiElement.Text), n).Replace('\n', '/'); } catch { }
                    var books = Books(el, w, h);
                    sb.AppendLine($"{path} | 0x{el:X} | {at.X:0},{at.Y:0} {w:0}x{h:0} | {Name(el)} | {text}{(books is null ? "" : " | BOOK " + books)}");
                    if (books != null) Log($"  book in {path} 0x{el:X} {w:0}x{h:0}: {books}");
                }
                File.WriteAllText(Path.Combine(dir, $"screen{dumps:000}.txt"), sb.ToString());
            }
            pending = screen;

            if (area != lastArea) { lastArea = area; areaAt = DateTime.UtcNow; nextCount = DateTime.MinValue; last.Clear(); }
            var awake = live.Entities(area, player); var me = awake.FirstOrDefault(e => e.Category == Poe2Live.EntityCategory.Player).Grid;
            var asleep = live.SleepingAll(area);
            if (DateTime.UtcNow >= nextCount)
            {
                nextCount = DateTime.UtcNow.AddSeconds((DateTime.UtcNow - areaAt).TotalSeconds < 20 ? 2 : 20);
                string Count(List<Poe2Live.EntityDot> l)
                {
                    var m = l.Where(e => e.Category == Poe2Live.EntityCategory.Monster && !e.IsFriendly).ToList();
                    var alive = m.Where(e => e.IsAlive).ToList();
                    return $"{l.Count} entities, {m.Count} monsters ({alive.Count} alive, {alive.Count(e => e.Targetable)} targetable, {alive.Count(e => e.HpCur == e.HpMax)} at full life; {string.Join(" ", alive.GroupBy(e => $"{e.Rarity}{(e.Targetable ? "" : "-")}").Select(g => $"{g.Key}:{g.Count()}"))}), nearest {(alive.Count == 0 ? 0 : alive.Min(e => System.Numerics.Vector2.Distance(e.Grid, me))):0} farthest {(m.Count == 0 ? 0 : m.Max(e => System.Numerics.Vector2.Distance(e.Grid, me))):0}";
                }
                Log($"area 0x{area:X} {live.AreaCode(area)} +{(DateTime.UtcNow - areaAt).TotalSeconds:0}s at {me.X:0},{me.Y:0}: awake {Count(awake)}; asleep {Count(asleep)}");
                Log("  asleep: " + string.Join(" ", asleep.Where(e => e.Category == Poe2Live.EntityCategory.Monster && !e.IsFriendly && e.IsAlive).GroupBy(e => $"{e.Metadata.Split('/')[^1]}/{e.Rarity}/{(e.Targetable ? "t" : "-")}").Take(14).Select(g => $"{g.Key}x{g.Count()}")));
                if ((DateTime.UtcNow - areaAt).TotalSeconds < 3)
                    foreach (var t in live.TilePaths(area).Where(t => new[] { "Abyss", "Breach", "Brequel", "Ritual", "Leagues", "Shrine", "Strongbox", "Expedition" }.Any(k => t.Contains(k, StringComparison.OrdinalIgnoreCase)))) Log("  tile " + t);
            }
            foreach (var (list, where) in new[] { (awake, "awake"), (asleep, "asleep") })
                foreach (var e in list)
                {
                    if (!(e.Metadata.Contains("Abyss", StringComparison.OrdinalIgnoreCase) && e.Category != Poe2Live.EntityCategory.Monster) && e.Category != Poe2Live.EntityCategory.Chest && !SeenMemory.IsShrine(e.Metadata)) continue;
                    var now = $"{where} {e.Metadata} {e.Category} {e.Rarity} poi={e.Poi} icon={e.IconId}/{live.CurrentIcon(e.Address)} complete={e.IconComplete} opened={e.Opened} done={e.Done} target={e.Targetable} at {e.Grid.X:0},{e.Grid.Y:0}";
                    if (last.TryGetValue(e.Id, out var was) && was == now) continue;
                    last[e.Id] = now; Log($"  {e.Id} d={System.Numerics.Vector2.Distance(e.Grid, me):0} {now}");
                }
        }
        Log("done");
        return 0;
    }
}
