using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--tooltip-hunt [--seconds N]</c> — READ-ONLY. With an item selected (controller) or under the mouse, looks in the slot's element and its
/// ancestors for the pointer to the tooltip the game draws for it, and prints that tooltip's lines with their places on screen.</summary>
internal static class TooltipHunt
{
    public static int Run(ProcessHandle process, MemoryReader r, int seconds)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        bool IsElement(nint a) => a != 0 && (a & 7) == 0 && P(a + Poe2.UiElement.Self) == a;
        string Std(nint a) { if (!r.TryReadStruct<long>(a + 0x10, out var n) || n is <= 0 or > 600) return ""; var at = n < 8 ? a : P(a); try { return at == 0 ? "" : r.ReadStringUtf16(at, (int)n); } catch { return ""; } }
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
        {
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, r, pat).Distinct()) if (new Poe2Live(r, s).TryResolve(out _, out _, out _)) { slot = s; break; }
            if (slot != 0) break;
        }
        var live = new Poe2Live(r, slot); var hwnd = Win.FindMainWindowForPid((uint)process.ProcessId); float w = 0, h = 0;
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(250);
            if (!live.TryResolve(out var igs, out _, out _) || !Win.GetClientRect(hwnd, out var rc) || rc.right <= 0) continue;
            (w, h) = (rc.right, rc.bottom); var controller = live.ControllerMode(igs);
            if (!live.TryControllerFocus(igs, w, h, out var x, out var y))
            {
                if (controller || !Win.GetCursorPos(out var p) || !Win.ScreenToClient(hwnd, ref p)) continue;
                (x, y) = (p.X, p.Y);
            }
            if (Poe2Live.SlotAt(live.ReadItemSlots(igs, w, h), x, y) is not { } on || !live.IsMapItem(on.Item)) continue;
            Console.WriteLine($"window {w}x{h}, slot 0x{on.El:X} at ({on.X:0},{on.Y:0}) {on.W:0}x{on.H:0}, item 0x{on.Item:X}");
            var el = on.El; var found = false;
            for (var up = 0; up < 4 && el != 0; up++, el = P(el + Poe2.UiElement.Parent))
            {
                var parent = P(el + Poe2.UiElement.Parent);
                for (var o = 0x18; o < 0xA00; o += 8)
                {
                    var c = P(el + o); if (c == parent || c == el || !IsElement(c)) continue;
                    var texts = new List<(string Path, nint El, string Text)>(); var seen = new HashSet<nint>();
                    void Walk(nint e, string path, int depth)
                    {
                        if (depth > 14 || seen.Count > 1500 || !seen.Add(e)) return;
                        if (Std(e + Poe2.UiElement.Text) is { Length: > 2 } t) texts.Add((path, e, t));
                        var first = P(e + Poe2.UiElement.Children); var last = P(e + Poe2.UiElement.ChildrenEnd); var n = first == 0 ? 0 : (last - first) / 8;
                        if (n is > 0 and < 400) for (var i = 0; i < n; i++) if (P(first + i * 8) is var k && IsElement(k)) Walk(k, $"{path}.{i}", depth + 1);
                    }
                    Walk(c, "", 0);
                    var ours = texts.Exists(t => t.Text.Contains("Monster", StringComparison.OrdinalIgnoreCase) || t.Text.Contains(" Map", StringComparison.Ordinal) || t.Text.Contains("Tier"));
                    Console.WriteLine($"  up {up} +0x{o:X} -> 0x{c:X}: {seen.Count} elements, {texts.Count} texts{(ours ? "  <== the tooltip" : "")}");
                    if (!ours || found) continue;
                    found = true;
                    for (var (a, d) = (c, 0); a != 0 && d < 12; a = P(a + Poe2.UiElement.Parent), d++)
                    {
                        r.TryReadStruct<System.Numerics.Vector2>(a + Poe2.UiElement.RelativePos, out var rel); r.TryReadStruct<System.Numerics.Vector2>(a + Poe2.UiElement.SizeW, out var size);
                        r.TryReadStruct<byte>(a + Poe2.UiElement.ScaleIndex, out var idx); r.TryReadStruct<float>(a + Poe2.UiElement.LocalScaleMul, out var mul);
                        Console.WriteLine($"      ancestor {d} 0x{a:X} visible {live.IsVisible(a)} rel {rel.X:0.#},{rel.Y:0.#} size {size.X:0.#}x{size.Y:0.#} scale {idx}/{mul:0.###} name '{Std(a + Poe2.UiElement.Name)}'");
                    }
                    foreach (var (path, e, t) in texts.Take(60))
                    {
                        var shown = true; for (var q = e; q != 0 && q != c; q = P(q + Poe2.UiElement.Parent)) shown &= live.IsVisible(q);
                        var ok = live.TryUiElementRect(e, w, h, out var ex, out var ey, out var ew, out var eh, rescale: controller);
                        Console.WriteLine($"      {path} 0x{e:X} {(ok ? $"({ex:0},{ey:0}) {ew:0}x{eh:0}" : "no rect")}{(shown ? "" : " HIDDEN")} | {t.Replace("\n", " / ")}");
                    }
                }
            }
            foreach (var other in live.ReadItemSlots(igs, w, h).Where(x => x.El != on.El).Take(400).Select(x => P(x.El + 0x598)).Where(t => t != 0).GroupBy(t => (Element: IsElement(t), Visible: live.IsVisible(t))))
                Console.WriteLine($"  other slots with +0x598: {other.Count()} (element {other.Key.Element}, visible {other.Key.Visible})");
            return 0;
        }
        Console.WriteLine("No waystone or tablet was selected."); return 1;
    }
}
