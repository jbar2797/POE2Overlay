using System.Text;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--exchange-watch [--minutes N] --out file</c> — READ-ONLY. Waits for the Currency Exchange window (either input) with a pair chosen, then
/// writes its texts and every vector of 16-byte records in it that could be an order book, with the raw bytes. Ends after three different pairs.</summary>
internal static class ExchangeWatch
{
    public static int Run(ProcessHandle process, MemoryReader r, string file, int minutes)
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
        string Text(nint el)
        {
            if (!r.TryReadStruct<int>(el + Poe2.UiElement.Text + 0x10, out var n) || n is <= 0 or > 200) return "";
            var at = n < 8 ? el + Poe2.UiElement.Text : P(el + Poe2.UiElement.Text);
            try { return at == 0 ? "" : r.ReadStringUtf16(at, n).Replace('\n', '/'); } catch { return ""; }
        }
        List<nint> Kids(nint el)
        {
            var first = P(el + Poe2.UiElement.Children); var last = P(el + Poe2.UiElement.ChildrenEnd); var n = first == 0 ? 0 : (last - first) / 8;
            var l = new List<nint>(); if (n is > 0 and <= 2000) for (var i = 0; i < n; i++) l.Add(P(first + i * 8)); return l;
        }
        var until = DateTime.UtcNow.AddMinutes(minutes); var body = new byte[0x1800]; var lastSig = ""; var found = 0;
        while (DateTime.UtcNow < until && found < 3)
        {
            Thread.Sleep(700);
            if (!live.TryResolve(out var igs, out _, out _)) continue;
            // The window: the ancestor of the "Currency Exchange" title, two levels of children at least.
            nint window = 0; var queue = new Queue<(nint El, int D)>(); queue.Enqueue((P(igs + Poe2.InGameState.UiRoot), 0)); var seen = new HashSet<nint>();
            while (queue.Count > 0 && window == 0 && seen.Count < 20000)
            {
                var (el, d) = queue.Dequeue(); if (el == 0 || !seen.Add(el)) continue;
                foreach (var k in Kids(el)) if (k != 0 && live.IsVisible(k)) { if (Text(k).Equals("Currency Exchange", StringComparison.OrdinalIgnoreCase)) window = el; if (d < 9) queue.Enqueue((k, d + 1)); }
            }
            if (window == 0) continue;
            var sb = new StringBuilder(); var texts = new List<string>(); var books = 0; seen.Clear();
            void Walk(nint el, string path, int d, bool visible)
            {
                if (el == 0 || d > 12 || seen.Count > 6000 || !seen.Add(el)) return;
                var t = visible ? Text(el) : ""; if (t != "") { texts.Add(t); sb.AppendLine($"{path} 0x{el:X} \"{t}\""); }
                var got = r.TryReadBytes(el, body);
                for (var o = 0x100; o + 0x10 <= got; o += 8)
                {
                    long a = BitConverter.ToInt64(body, o), b = BitConverter.ToInt64(body, o + 8);
                    if (a < 0x10000 || a > 0x7FFFFFFFFFFF || (a & 7) != 0 || b <= a || b - a > 0x2000 || (b - a) % 0x10 != 0) continue;
                    var raw = new byte[b - a]; if (r.TryReadBytes((nint)a, raw) < raw.Length) continue;
                    var good = 0; var n = raw.Length / 0x10;
                    for (var k = 0; k < n; k++) { int g = BitConverter.ToUInt16(raw, k * 16), v = BitConverter.ToUInt16(raw, k * 16 + 2), c = BitConverter.ToInt32(raw, k * 16 + 8); if (c is > 0 and < 50_000_000 && (g > 0 && v > 0 || g == 0 && v == 0 && k == n - 1)) good++; }
                    if (good < n) continue;
                    books++; sb.AppendLine($"  VEC {path} 0x{el:X} +0x{o:X} n{n}: {Convert.ToHexString(raw, 0, Math.Min(raw.Length, 0x60))}");
                }
                var i = 0; foreach (var k in Kids(el)) { Walk(k, path + "." + i, d + 1, visible && k != 0 && live.IsVisible(k)); i++; }
            }
            Walk(window, "w", 0, true);
            var sig = string.Join("|", texts);
            if (sig == lastSig || texts.Contains("Item Not Set")) continue;
            lastSig = sig; found++;
            File.AppendAllText(file, $"==== {DateTime.Now:HH:mm:ss} controller {live.ControllerMode(igs)} window 0x{window:X} vectors {books}\n{sb}\n");
        }
        Console.WriteLine($"{found} captures");
        return 0;
    }
}
