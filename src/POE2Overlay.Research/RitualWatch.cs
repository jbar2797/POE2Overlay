using System.Text;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--ritual-watch --out folder [--minutes 90]</c> — READ-ONLY. Waits for the Ritual Favours window and writes what is on
/// screen every time it changes (opened, item under the mouse, reroll, defer), plus the raw bytes of each reward tile, so the fields
/// for tribute, rerolls, deferred items and cost can be compared later. Ends 20 s after the window closes.</summary>
internal static class RitualWatch
{
    private const int TileBytes = 0x800;

    public static int Run(ProcessHandle process, MemoryReader r, string folder, int minutes)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        string Std(nint a)
        {
            if (!r.TryReadStruct<long>(a + 0x10, out var n) || n is <= 0 or > 400) return "";
            var at = n < 8 ? a : P(a); return at == 0 ? "" : r.ReadStringUtf16(at, (int)n);
        }
        string Image(nint el, int off) { var q = P(el + off); if (q == 0) return ""; var s = P(q + 8); if (s == 0) return ""; var t = r.ReadStringUtf16(s, 160); return t.StartsWith("Art/", StringComparison.Ordinal) ? t : ""; }

        // Tile +0x6C8 -> { int cost; u16 cost; u16 ?; byte payable? } (2026-12-23: 7 of 7 offers, one checked on its tooltip).
        string Cost(nint tile) { var at = P(tile + 0x6C8); var b = new byte[0x10]; return at != 0 && r.TryReadBytes(at, b) == 0x10 ? Convert.ToHexString(b.AsSpan(0, 9)) : "-"; }

        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
        {
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, r, pat).Distinct())
                if (new Poe2Live(r, s).TryResolve(out _, out _, out _)) { slot = s; break; }
            if (slot != 0) break;
        }
        if (slot == 0) { Console.WriteLine("Chain not resolved."); return 1; }
        var live = new Poe2Live(r, slot);
        Directory.CreateDirectory(folder);
        var mod = (long)process.MainModuleBase;
        Console.WriteLine($"waiting for the Favours window ({minutes} min) -> {folder}");

        var end = DateTime.UtcNow.AddMinutes(minutes); var gone = DateTime.MaxValue; var last = ""; var count = 0; var first = new HashSet<nint>();   // first = what was on screen when the window opened
        while (DateTime.UtcNow < end && DateTime.UtcNow < gone && count < 200)
        {
            Thread.Sleep(count == 0 ? 700 : 300);
            if (!live.TryResolve(out var igs, out _, out _)) continue;
            var rewards = live.ReadRitualRewards(igs, 2560, 1080);
            if (rewards.Count == 0) { if (count > 0 && gone == DateTime.MaxValue) gone = DateTime.UtcNow.AddSeconds(20); last = ""; continue; }
            gone = DateTime.MaxValue;

            var root = P(igs + Poe2.InGameState.UiRoot);
            for (var up = 0; up < 6 && P(root + Poe2.UiElement.Parent) is var parent && parent != 0; up++) root = parent;
            var sb = new StringBuilder(); var key = new StringBuilder(); var seen = new HashSet<nint>(); var tiles = new List<nint>();
            void Walk(nint el, string path, int depth)   // the chat (WorldTree child 1.56) is left out: other people wrote it
            {
                if (el == 0 || depth > 40 || path == "1.56" || seen.Count > 40_000 || !seen.Add(el)) return;
                r.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var fl);
                if ((fl >> Poe2.UiElement.FlagVisibleBit & 1) == 0 && el != root) return;
                var cb = P(el + Poe2.UiElement.Children); var ce = P(el + Poe2.UiElement.ChildrenEnd);
                var n = cb != 0 && ce > cb ? (int)Math.Min((ce - cb) / 8, 4000) : 0;
                var text = Std(el + Poe2.UiElement.Text).Replace('\n', '/'); var item = P(el + Poe2.Ritual.TileSlotItem);
                live.TryUiElementRect(el, 2560, 1080, out var x, out var y, out var w, out var h);
                sb.AppendLine($"{path} | 0x{el:X} | vt 0x{(long)P(el) - mod:X} | fl {fl:X8} | n{n} | {x:0},{y:0} {w:0}x{h:0} | {Std(el + Poe2.UiElement.Name)} | {text} | {Image(el, 0x238)}{Image(el, 0x240)}");
                if (text.Length > 0 && (count > 0 && !first.Contains(el) || text.Contains("ribute", StringComparison.OrdinalIgnoreCase))) key.Append(text).Append(';');
                if (rewards.Exists(t => MathF.Abs(t.X - x) < 0.5f && MathF.Abs(t.Y - y) < 0.5f && MathF.Abs(t.W - w) < 0.5f) && live.IsItemTile(el)) { tiles.Add(el); key.Append(item.ToString("X")).Append(fl.ToString("X")).Append(Cost(el)).Append(';'); }
                for (var i = 0; i < n; i++) Walk(P(cb + i * 8), path.Length == 0 ? $"{i}" : $"{path}.{i}", depth + 1);
            }
            Walk(root, "", 0);
            if (count == 0) first.UnionWith(seen);
            if (key.ToString() == last) continue;
            last = key.ToString();
            var head = new StringBuilder($"{DateTime.Now:HH:mm:ss.fff}  {rewards.Count} rewards, {seen.Count} visible elements\n");
            foreach (var t in rewards) head.AppendLine($"reward {t.Rarity} \"{t.Name}\" {t.Art} at {t.X:0},{t.Y:0} {t.W:0}x{t.H:0}");
            foreach (var t in tiles)
            {
                r.TryReadStruct<int>(P(t + 0x6C8), out var cost); var raw = Cost(t); live.TryUiElementRect(t, 2560, 1080, out var tx, out var ty, out _, out _);
                head.AppendLine($"tile 0x{t:X} at {tx:0},{ty:0}: cost {cost}, raw {raw}");
            }
            var name = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd_HHmmss}_{count++:000}");
            File.WriteAllText(name + ".txt", head + "\n" + sb);
            using var bin = File.Create(name + ".tiles");         // per tile: address (8 bytes) + TileBytes
            foreach (var t in tiles)
            {
                var b = new byte[TileBytes];
                for (var o = 0; o < TileBytes; o += 0x40) { var c = new byte[0x40]; if (r.TryReadBytes(t + o, c) == 0x40) c.CopyTo(b, o); }
                bin.Write(BitConverter.GetBytes((long)t)); bin.Write(b);
            }
            // The window and its grid, and every block they point to: where a cost read on screen can be searched for.
            using var mem = new BinaryWriter(File.Create(name + ".window")); var done = new HashSet<nint>();
            void Block(nint at, int n)
            {
                if (at == 0 || !done.Add(at)) return;
                var b = new byte[n]; var any = false;
                for (var o = 0; o < n; o += 0x40) { var c = new byte[0x40]; if (r.TryReadBytes(at + o, c) == 0x40) { c.CopyTo(b, o); any = true; } }
                if (any) { mem.Write((long)at); mem.Write(n); mem.Write(b); }
            }
            var grid = tiles.Count > 0 ? P(tiles[0] + Poe2.UiElement.Parent) : 0; var window = P(grid + Poe2.UiElement.Parent);
            foreach (var el in new[] { window, grid })
            {
                Block(el, 0x1000);
                for (var o = 0x280; o < 0x1000; o += 8) Block(P(el + o), 0x400);
            }
            foreach (var t in tiles) { var item = P(t + Poe2.Ritual.TileSlotItem); Block(item, 0x100); }
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} #{count}: {rewards.Count} rewards, {tiles.Count} tiles, {seen.Count} elements");
        }
        Console.WriteLine($"done: {count} captures");
        return 0;
    }
}
