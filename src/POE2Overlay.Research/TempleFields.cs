using System.Text;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--temple-fields</c> — READ-ONLY discovery on the open Temple Console: finds the 9x9 board (81 siblings named
/// "(a, b)"), then lists every field that DIFFERS between cells, following pointers two levels down to strings.</summary>
internal static class TempleFields
{
    public static int Run(ProcessHandle process, MemoryReader r, int span)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        string Std(nint a)
        {
            if (!r.TryReadStruct<long>(a + 0x10, out var n) || n is <= 0 or > 400) return "";
            var at = n < 8 ? a : P(a); return at == 0 ? "" : r.ReadStringUtf16(at, (int)n);
        }
        static bool Ok(string s) => s.Length >= 3 && s.All(c => c >= ' ' && c < 0x7F);
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
        {
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, r, pat).Distinct())
                if (new Poe2Live(r, s).TryResolve(out _, out _, out _)) { slot = s; break; }
            if (slot != 0) break;
        }
        if (slot == 0) { Console.WriteLine("Chain not resolved."); return 1; }
        new Poe2Live(r, slot).TryResolve(out var igs, out _, out _);
        var root = P(igs + Poe2.InGameState.UiRoot);
        List<nint> Kids(nint el)
        {
            var b = P(el + Poe2.UiElement.Children); var e = P(el + Poe2.UiElement.ChildrenEnd); var l = new List<nint>();
            if (b != 0 && e > b && (e - b) / 8 < 4000) for (var a = b; a < e; a += 8) l.Add(P(a));
            return l;
        }
        nint panel = 0, board = 0;
        foreach (var top in Kids(root))
            foreach (var k in Kids(top)) { var kk = Kids(k); if (kk.Count == 81 && Std(kk[0] + Poe2.UiElement.Name) == "(0, 0)") { panel = top; board = k; } }
        if (board == 0) { Console.WriteLine("Temple board not found (open the Temple Console)."); return 1; }
        Console.WriteLine($"panel 0x{panel:X} board 0x{board:X}");

        string Follow(nint v)
        {
            if (v < 0x10000 || v >= 0x7FFFFFFFFFFF) return "";
            var s = r.ReadStringUtf16(v, 80); if (Ok(s)) return $"\"{s}\"";
            var o = new List<string>();
            for (var i = 0; i < 0x80; i++)
            {
                if (i % 8 != 0 && i > 0x40) continue;                    // .dat rows hold unaligned pointers
                var q = P(v + i); if (q == 0) continue;
                var t = r.ReadStringUtf16(q, 80); if (Ok(t)) { o.Add($"+{i:X}\"{t}\""); if (o.Count == 5) break; continue; }
                var q2 = P(q); if (i % 8 != 0 || q2 == 0) continue;
                t = r.ReadStringUtf16(q2, 80); if (Ok(t)) { o.Add($"+{i:X}>\"{t}\""); if (o.Count == 5) break; }
            }
            return string.Join(" ", o);
        }
        void Differ(string title, List<nint> els, int bytes)
        {
            Console.WriteLine($"== {title} ({els.Count})");
            var bufs = els.Select(e => { var b = new byte[bytes]; for (var o = 0; o < bytes; o += 0x40) { var c = new byte[0x40]; if (r.TryReadBytes(e + o, c) == 0x40) c.CopyTo(b, o); } return b; }).ToList();
            for (var o = 0; o + 8 <= bytes; o += 8)
            {
                if (o < 0x20 || o is >= 0x98 and < 0xB8) continue;
                var vals = bufs.Select(b => BitConverter.ToInt64(b, o)).ToList();
                var groups = vals.GroupBy(v => v).OrderByDescending(g => g.Count()).ToList();
                if (groups.Count < 2) continue;
                Console.WriteLine($"+{o:X3}: {groups.Count} values");
                foreach (var g in groups.Take(groups.Count > 40 ? 3 : 14))
                    Console.WriteLine($"     x{g.Count(),-3} 0x{g.Key:X} {Follow((nint)g.Key)}  @ {string.Join(" ", vals.Select((v, i) => (v, i)).Where(t => t.v == g.Key).Take(6).Select(t => Std(els[t.i] + Poe2.UiElement.Name)))}");
            }
        }
        string Hex(nint at, int n) { var b = new byte[n]; r.TryReadBytes(at, b); return string.Join(" ", b.Select(x => x.ToString("X2"))); }
        Console.WriteLine("cell      504 .. 50F");
        foreach (var c in Kids(board).Concat(Kids(Kids(panel)[7])))
            Console.WriteLine($"{Std(c + Poe2.UiElement.Name),-7} | {Hex(c + 0x504, 12)}");
        var view = new Poe2Live(r, slot).ReadTemple(igs, 2560, 1080);
        if (view == null)
        {
            Console.WriteLine("ReadTemple: null (closed, or the layout changed). Where the medallions were:");
            var live = new Poe2Live(r, slot);
            if (Kids(Kids(panel)[Poe2.Temple.MedallionsChild]) is { Count: > 2 } box)
                foreach (var m in Kids(box[2]))
                    Console.WriteLine($"  {(live.TryUiElementRect(m, 2560, 1080, out var mx, out var my, out var mw, out var mh) ? $"{mx:0} {my:0} {mw:0}x{mh:0}" : "hidden")}");
        }
        else
        {
            for (var row = 0; row < 9; row++)
                Console.WriteLine($"row {row}: " + string.Join(", ", Enumerable.Range(0, 9).Select(c => view.Board[row * 9 + c]).Select(c => c.Empty ? "." : c.Room == TempleRoom.Path ? $"Path[{c.Exits}]" : $"{c.Room} {c.Tier}{(c.Boosted ? "+" : "")}")));
            Console.WriteLine("cards: " + string.Join(", ", view.Cards.Select(c => $"{c.Room} {c.Exits}{(c.InHand ? " (in hand)" : "")}")) + "   at " + string.Join(" ", view.CardRects));
            Console.WriteLine("medallions: " + string.Join(", ", view.Medallions) + "   at " + string.Join(" ", view.MedallionRects) + $"   panels {view.CardsPanel} {view.MedallionsPanel}  entrance at {view.Entry[TempleRules.EntranceCell]}");
            var solved = TempleRules.Solve(view.Board, TempleRules.Boosts(view.Board, 4), 4);
            var wrong = 0;
            foreach (var c in Kids(board))
            {
                r.TryReadStruct<int>(c + Poe2.Temple.CellA, out var a); r.TryReadStruct<int>(c + Poe2.Temple.CellB, out var b);
                r.TryReadStruct<byte>(c + Poe2.Temple.CellRoom + 1, out var links); r.TryReadStruct<byte>(c + Poe2.Temple.CellRoom + 2, out var tier); r.TryReadStruct<byte>(c + Poe2.Temple.CellPower, out var power);
                var i = (8 - a) * 9 + b; var cell = solved.T[i]; if (cell.Empty) continue;
                var mine = TempleRules.Neighbours[i].Where(v => TempleRules.Linked(solved.T, i, v.Side, v.Cell)).Aggregate(TempleSide.None, (m, v) => m | v.Side);
                var linksOk = cell.Room == TempleRoom.Path ? (mine & ~(TempleSide)links) == 0 : ((TempleSide)links & TempleSide.All) == mine;
                if (linksOk && (cell.Room == TempleRoom.Path || solved.Tiers[i] == tier)
                    && (solved.Power[i] == power || cell.Room is not (TempleRoom.Path or TempleRoom.GolemWorks or TempleRoom.Smithy or TempleRoom.SynthfleshLab))) continue;   // the game counts power its own way on rooms that don't use it
                wrong++; Console.WriteLine($"  rule differs at ({a}, {b}) {cell.Room}: links {mine} vs {(TempleSide)(links & 15)}, tier {solved.Tiers[i]} vs {tier}, power {solved.Power[i]} vs {power}");
            }
            Console.WriteLine($"rules against the game: {solved.T.Count(c => !c.Empty)} rooms, {wrong} different");
            foreach (var goal in Enum.GetValues<TempleGoal>())
            {
                var plan = TemplePlanner.Decide(view.Board, view.Cards, view.Medallions, goal, true);
                Console.WriteLine($"plan ({goal}, full tree): " + string.Join("; ", plan.Steps.Select(s => $"{s.Room} -> row {s.Cell / 9} col {s.Cell % 9}")) + " | left " + string.Join(" ", plan.Left) + " | " + string.Join(" ", plan.Uses.Select(u => $"{view.Medallions[u.Medallion].Kind}:{(u.Now ? "now " + u.Cell : u.Hold)}")));
            }
        }
        if (span <= 0) { return 0; }
        Differ("cells", Kids(board), span);
        return 0;
    }
}
