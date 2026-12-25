using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--controller-ui</c> — READ-ONLY check of <see cref="GameUi"/>: which slots of InGameState hold a UI tree, whether it is the
/// controller's, and what each window reader finds in it. Run it in controller mode and again with mouse and keyboard, with the
/// Atlas or the Ritual Favours window open. If the root is found but a window is not, <c>--ui-visible</c> dumps the tree it is in.</summary>
internal static class ControllerUi
{
    public static int Run(ProcessHandle process, MemoryReader r)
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
        if (slot == 0 || !live.TryResolve(out var igs, out var area, out _)) { Console.WriteLine("Chain not resolved (in game?)."); return 1; }

        Console.WriteLine("InGameState slots that hold a UI tree:");
        for (var o = 0x2C0; o <= 0x360; o += 8)
        {
            var el = P(igs + o);
            if (el == 0 || P(el + Poe2.UiElement.Self) != el) continue;
            var first = P(el + Poe2.UiElement.Children); var last = P(el + Poe2.UiElement.ChildrenEnd);
            var role = o == Poe2.InGameState.UiRoot ? "  <- UiRoot" : "";
            Console.WriteLine($"  +0x{o:X} 0x{el:X}  children {(first == 0 ? 0 : (last - first) / 8)}  visible {live.IsVisible(el)}{role}");
        }

        float w = 2560, h = 1600; var sized = false; var hwnd = Win.FindMainWindowForPid((uint)process.ProcessId);
        if (hwnd != 0 && Win.GetClientRect(hwnd, out var rc) && rc.right > 0) { w = rc.right; h = rc.bottom; sized = true; }
        var ui = new GameUi(r).Resolve(igs);
        Console.WriteLine($"\nIn use: {(ui.Root == 0 ? "none" : ui.Controller ? "controller" : "mouse and keyboard")} 0x{ui.Root:X}, window {w}x{h}{(sized ? "" : " (assumed: the game is minimised, positions below are wrong)")}");

        var atlas = new Poe2Atlas(r);
        var nodes = atlas.ReadNodes(igs);
        Console.WriteLine($"World open    {atlas.IsWorldOpen(igs)}, Atlas open {atlas.IsAtlasOpen(igs)}, nodes {nodes.Count}, graph {atlas.GraphNodeCount}, current {atlas.CurrentNodeGrid()}");
        if (nodes.Count > 0 && live.TryUiElementRect(P(nodes[0].Element + Poe2.UiElement.Parent), w, h, out var cx, out var cy, out var cw, out var ch, rescale: ui.Controller))
            Console.WriteLine($"              canvas at ({cx:0},{cy:0}) {cw:0}x{ch:0}: the overlay assumes ({UiLayout.Read(r, w, h).Margin:0},0)");
        var ritual = live.ReadRitual(igs, w, h);
        Console.WriteLine($"Ritual        {(ritual == null ? "closed" : $"{ritual.Rewards.Count} rewards, tribute {ritual.Tribute}, rerolls {ritual.Rerolls}")}");
        foreach (var x in ritual?.Rewards ?? []) Console.WriteLine($"              {x.Name} x{x.Stack}, cost {x.Cost}, at ({x.X:0},{x.Y:0}) {x.W:0}x{x.H:0}");
        Console.WriteLine($"Temple        {(live.ReadTemple(igs, w, h) == null ? "closed" : "read")}");
        Console.WriteLine($"Runeforge     {new Poe2Runeforge(r).ReadRewards(igs, w, h).Count} rewards");
        var book = new Poe2CurrencyExchange(r).Read(igs);
        Console.WriteLine($"Exchange      {(book.Open ? "read" : "closed")}");
        if (book.Open)
        {
            live.TryUiElementRect(book.PanelAddr, w, h, out var ex, out var ey, out var ew, out var eh, rescale: ui.Controller);
            Console.WriteLine($"              panel 0x{book.PanelAddr:X} at ({ex:0},{ey:0}) {ew:0}x{eh:0}, I Have {book.HaveQty}");
            foreach (var (side, list) in new[] { ("offered", book.Offered), ("wanted", book.Wanted) })
                Console.WriteLine($"              {side} {list.Count}: {string.Join("  ", list.Take(8).Select(x => $"{x.Get}/{x.Give} x{x.ListedCount}"))}");
        }
        foreach (var t in live.TallElements(igs, w, h)) Console.WriteLine($"Tall element  ({t.X:0},{t.Y:0}) {t.W:0}x{t.H:0}");
        Console.WriteLine($"Ground labels {live.ScanLootLabels(igs).Count}");
        Console.WriteLine($"Interface     {UiLayout.Read(r, w, h).Margin:0} px in from each side, {UiLayout.ExpectedMargin(w, h):0} expected");
        Console.WriteLine($"Map           zoom {live.ReadMap(igs, area).Zoom:0.00}, from state+0x{live.MapRootOffset:X}");
        return 0;
    }
}
