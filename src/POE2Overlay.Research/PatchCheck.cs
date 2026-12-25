using System.Diagnostics;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// The overlay's own patch protection, on the live game. <c>--patch-check</c>: every check, twice a second for a few seconds, and what moved.
/// <c>--patch-check --simulate</c>: pretends that a patch moved each thing that can be found again, one at a time and all at once, and tells
/// whether it was found where it really is. Stand in an area with something around. Run the first after every patch, before anything else.
/// </summary>
internal static class PatchCheck
{
    public static int Run(ProcessHandle process, MemoryReader reader, bool simulate)
    {
        Console.WriteLine($"Game version: {process.Build} ({(Poe2.CheckedBuilds.Contains(process.Build) ? "checked" : "NOT in Poe2.CheckedBuilds")})");
        var layout = new GameLayout(); var clock = Stopwatch.StartNew();
        var finder = new GameFinder(process, reader, layout);
        var stage = finder.Look();
        Console.WriteLine($"Start: {stage}, {clock.ElapsedMilliseconds} ms, slot module+0x{finder.Slot - process.MainModuleBase:X}");
        if (stage != GameStage.InArea) return 1;
        var states = Read(reader, finder.Slot);
        var active = Read(reader, states + Poe2.GameState.CurrentStatePtr); var count = (int)Math.Clamp((Read(reader, states + Poe2.GameState.CurrentStatePtr + 8) - active) / 16, 0, 13);
        Console.WriteLine("Active states: " + string.Join(", ", Enumerable.Range(0, count).Select(i => Read(reader, active + i * 16))
            .Select(p => Enumerable.Range(0, Poe2.GameState.StateSlotCount).Where(k => p != 0 && Read(reader, states + Poe2.GameState.States + k * 16) == p).DefaultIfEmpty(-1).First())));

        var wrong = Checks(reader, finder.Slot, layout, print: true);
        foreach (var m in layout.Moved) Console.WriteLine($"  MOVED {m.Field}: 0x{m.From:X} -> 0x{m.To:X}");
        if (!simulate) return wrong == 0 ? 0 : 1;

        Console.WriteLine("\nPretending that a patch moved things:");
        var bad = 0;
        foreach (var f in Enum.GetValues<Field>()) bad += Pretend(process, reader, finder.Slot, layout, f.ToString(), [f]);
        bad += Pretend(process, reader, finder.Slot, layout, "everything", Enum.GetValues<Field>());

        // Without the code that leads to the start.
        clock.Restart();
        var blind = new GameFinder(process, reader, new GameLayout()); var found = blind.SearchData();
        var right = found.Contains(finder.Slot);
        Console.WriteLine($"  {(right ? "FOUND" : "MISSED"),-7} the start without its code pattern: {found.Length} place(s), {clock.ElapsedMilliseconds} ms");
        return bad + (right ? 0 : 1);
    }

    private static nint Read(MemoryReader r, nint at) => at != 0 && r.TryReadStruct<nint>(at, out var p) ? p : 0;

    private static int Checks(MemoryReader reader, nint slot, GameLayout layout, bool print)
    {
        var live = new Poe2Live(reader, slot, layout); var last = new Dictionary<Reading, Poe2Live.Sample>(); double worst = 0;
        for (var i = 0; i < 22 && (i < 3 || print && i < 6 || last.Values.Any(s => s.Good == false)); i++)      // a search every 2 s, the map's own after the third miss
        {
            if (live.TryResolve(out var state, out var area, out var player))
            {
                var entities = live.Entities(area, player);
                var t = Stopwatch.GetTimestamp();
                foreach (var s in live.Check(state, area, player, entities)) last[s.Reading] = s;
                worst = Math.Max(worst, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                live.ReadMap(state, area); last[Reading.Map] = new(Reading.Map, live.MapFound, "");
            }
            Thread.Sleep(print ? 500 : 420);
        }
        if (print) foreach (var s in last.Values) Console.WriteLine($"  {(s.Good switch { true => "OK", false => "WRONG", _ => "-" }),-6} {s.Reading,-10} {s.Detail}");
        if (print) Console.WriteLine($"  slowest check {worst:0.0} ms");
        return last.Values.Count(s => s.Good == false);
    }

    private static int Pretend(ProcessHandle process, MemoryReader reader, nint slot, GameLayout truth, string name, Field[] fields)
    {
        var layout = new GameLayout(); var screen = Console.Out;
        Console.SetOut(TextWriter.Null);
        foreach (var f in Enum.GetValues<Field>()) layout.Set(f, truth[f]);
        foreach (var f in fields) layout.Set(f, truth[f] + 0x18);      // the table is wrong by this much, as if the game had moved by -0x18
        
        var clock = Stopwatch.StartNew(); GameStage stage; int wrong;
        try { stage = new GameFinder(process, reader, layout).Look(); clock.Stop(); wrong = stage == GameStage.InArea ? Checks(reader, slot, layout, print: false) : 99; }
        finally { Console.SetOut(screen); }
        var off = fields.Where(f => layout[f] != truth[f]).ToArray();
        Console.WriteLine($"  {(off.Length == 0 && wrong == 0 ? "FOUND" : "MISSED"),-7} {name,-13} {stage}, start {clock.ElapsedMilliseconds} ms{(off.Length > 0 ? ", not back: " + string.Join(", ", off.Select(f => $"{f} 0x{layout[f]:X} instead of 0x{truth[f]:X}")) : "")}{(wrong > 0 ? $", {wrong} wrong" : "")}");
        return off.Length == 0 && wrong == 0 ? 0 : 1;
    }
}
