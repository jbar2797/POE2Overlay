using System.Text;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--ui-visible --out file</c> — READ-ONLY walk of the UI tree that PRUNES hidden subtrees, so the output is
/// only what is on screen: path, address, vtable RVA, child count, name, text and image of each element. Use it with a game
/// window open to find that window's root (compare with a dump taken with it closed).</summary>
internal static class VisibleUiDump
{
    public static int Run(ProcessHandle process, MemoryReader r, string outPath)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        string Std(nint a)
        {
            if (!r.TryReadStruct<long>(a + 0x10, out var n) || n is <= 0 or > 400) return "";
            var at = n < 8 ? a : P(a); return at == 0 ? "" : r.ReadStringUtf16(at, (int)n);
        }
        string Image(nint el, int off) { var q = P(el + off); if (q == 0) return ""; var s = P(q + 8); if (s == 0) return ""; var t = r.ReadStringUtf16(s, 160); return t.StartsWith("Art/", StringComparison.Ordinal) ? t : ""; }

        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
        {
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, r, pat).Distinct())
                if (new Poe2Live(r, s).TryResolve(out _, out _, out _)) { slot = s; break; }
            if (slot != 0) break;
        }
        if (slot == 0) { Console.WriteLine("Chain not resolved."); return 1; }
        new Poe2Live(r, slot).TryResolve(out var igs, out _, out _);
        var root = new GameUi(r).Resolve(igs).Root;
        // UiRoot is itself a child: full-screen windows can live in a SIBLING tree, so start from the topmost ancestor.
        for (var up = 0; up < 6 && P(root + Poe2.UiElement.Parent) is var parent && parent != 0; up++) root = parent;
        var mod = (long)process.MainModuleBase;
        var sb = new StringBuilder(); var seen = new HashSet<nint>(); var perTop = new SortedDictionary<int, int>();
        void Walk(nint el, string path, int depth, int top)
        {
            if (el == 0 || depth > 40 || seen.Count > 60_000 || !seen.Add(el)) return;
            var vis = r.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var fl) && ((fl >> Poe2.UiElement.FlagVisibleBit) & 1) != 0;
            if (!vis && el != root) return;
            if (top >= 0) perTop[top] = perTop.GetValueOrDefault(top) + 1;
            var cb = P(el + Poe2.UiElement.Children); var ce = P(el + Poe2.UiElement.ChildrenEnd);
            var n = cb != 0 && ce > cb ? (int)Math.Min((ce - cb) / 8, 4000) : 0;
            r.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out var w); r.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var h);
            r.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var x); r.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var y);
            var name = Std(el + Poe2.UiElement.Name); var text = Std(el + Poe2.UiElement.Text);
            sb.AppendLine($"{path} | 0x{el:X} | vt 0x{(long)P(el) - mod:X} | n{n} | {x:0},{y:0} {w:0}x{h:0} | {name} | {text.Replace('\n', '/')} | {Image(el, 0x238)}{Image(el, 0x240)}");
            for (var i = 0; i < n; i++) Walk(P(cb + i * 8), path.Length == 0 ? $"{i}" : $"{path}.{i}", depth + 1, top < 0 ? i : top);
        }
        Walk(root, "", 0, -1);
        File.WriteAllText(outPath, sb.ToString());
        Console.WriteLine($"visible elements {seen.Count}; per top child: " + string.Join(" ", perTop.Select(k => $"{k.Key}:{k.Value}")));
        return 0;
    }
}
