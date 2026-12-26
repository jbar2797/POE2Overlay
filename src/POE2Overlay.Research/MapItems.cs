using System.Diagnostics;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--map-items [--farm id] [--guide file] [--carried] [--raw]</c> — READ-ONLY check of the waystone and tablet guide with the stash or the inventory open: every item slot
/// on screen, where it is, and what <see cref="MapItemRater"/> says of the tablets and waystones in them. After a patch, an affix shown by its
/// id has no text yet, and one that is in no list of the guide may need a place in it.
/// <c>--raw</c> adds the ids and values of every affix. With <c>--carried</c> it judges what the character carries, no window needed (the positions are then slots of the inventory).</summary>
internal static class MapItems
{
    public static int Run(ProcessHandle process, MemoryReader r, string? farmId, string? guideFile, bool carried, bool raw)
    {
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
        {
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, r, pat).Distinct())
                if (new Poe2Live(r, s).TryResolve(out _, out _, out _)) { slot = s; break; }
            if (slot != 0) break;
        }
        var live = new Poe2Live(r, slot);
        if (slot == 0 || !live.TryResolve(out var igs, out var area, out _)) { Console.WriteLine("Chain not resolved (in game?)."); return 1; }
        float w = 2560, h = 1600; var hwnd = Win.FindMainWindowForPid((uint)process.ProcessId);
        if (hwnd != 0 && Win.GetClientRect(hwnd, out var rc) && rc.right > 0) { w = rc.right; h = rc.bottom; }

        var guide = guideFile is null ? MapItemGuide.BuiltIn : MapItemGuide.Parse(File.ReadAllText(guideFile));
        var clock = Stopwatch.StartNew(); var slots = live.ReadItemSlots(igs, w, h); var walk = clock.Elapsed.TotalMilliseconds;
        if (carried) slots = Carried(r, area);
        var ours = slots.Where(s => live.IsMapItem(s.Item)).ToList();
        clock.Restart(); var read = ours.Select(s => (Slot: s, Facts: live.ReadItemFacts(s.Item))).ToList(); var reading = clock.Elapsed.TotalMilliseconds;
        clock.Restart(); var rated = read.Select(x => (x.Slot, x.Facts, Rating: x.Facts is null ? null : MapItemRater.Rate(x.Facts, guide, new MapItemWants(guide.Farm(farmId))))).ToList();
        Console.WriteLine($"Window {w}x{h}, controller {live.ControllerMode(igs)}, focus {(live.TryControllerFocus(igs, w, h, out var fx, out var fy) ? $"({fx:0},{fy:0})" : "none")}");
        Console.WriteLine($"{slots.Count} item slots in {walk:0.0} ms; {ours.Count} tablets and waystones read in {reading:0.0} ms, judged in {clock.Elapsed.TotalMilliseconds:0.0} ms\n");
        foreach (var (s, f, rating) in rated)
        {
            Console.WriteLine($"({s.X:0},{s.Y:0}) {s.W:0}x{s.H:0}  {f?.BaseName} {f?.Rarity}{(f?.Corrupted == true ? " corrupted" : "")}: {(rating is null ? "nothing to judge" : $"[{rating.Grade}, {rating.Mark}] {rating.Verdict}. {rating.Detail}{(rating.Next.Length > 0 ? $" | Next: {rating.Next}" : "")}")}");
            // A tablet's implicit is where its uses are; a unique has only its art to tell it by.
            if (f is not null && f.Mods.Any(m => m.Kind == 'i') && (raw || rating is null)) Console.WriteLine("      " + string.Join("  ", f.Mods.Where(m => raw || m.Kind == 'i').Select(m => $"{m.Kind}:{m.Id}[{string.Join(",", m.Values)}]")) + $"  stack {f.Stack}  {f.Art}");
            if (rating is null) continue;
            if (rating.Bonuses.Count > 0) Console.WriteLine("      " + string.Join("  ", rating.Bonuses.Select(b => $"{(b.Met ? "+" : b.Wanted ? "-" : " ")}{b.Name} {b.Value}{(b.Need > 0 ? $"/{b.Need}" : "")}")));
            foreach (var a in rating.Affixes) Console.WriteLine($"      {(a.Bad ? "!" : a.Tier == AffixTier.None ? " " : a.Tier.ToString())} {a.Text}   {a.Note}");
        }
        return 0;
    }

    private static List<Poe2Live.ItemSlot> Carried(MemoryReader r, nint area)
    {
        nint P(nint a) => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        List<nint> Vector(nint at, int stride)
        {
            var o = new List<nint>();
            if (r.TryReadStruct<StdVector>(at, out var v) && v.First != 0 && (long)v.Last - (long)v.First is > 0 and < 0x10000 and var bytes) for (long i = 0; i < bytes; i += stride) o.Add(v.First + (nint)i);
            return o;
        }
        var found = new Dictionary<nint, Poe2Live.ItemSlot>();
        var player = P(P(P(area + Poe2.AreaInstance.ServerDataPtr) + Poe2.ServerData.PlayerServerDataVec));
        foreach (var inventory in Vector(player + Poe2.ServerData.PlayerInventoriesVec, Poe2.ServerData.InvArrayStride))
            foreach (var cell in Vector(P(inventory + Poe2.ServerData.InvArrayPtr) + Poe2.Inventory.ItemListVec, 8))
                if (P(cell) is var held && held != 0 && P(held + Poe2.InventoryItem.Item) is var item && item != 0
                    && r.TryReadStruct<int>(held + Poe2.InventoryItem.SlotStartX, out var x) && r.TryReadStruct<int>(held + Poe2.InventoryItem.SlotStartX + 4, out var y)) found[item] = new(0, item, x, y, 1, 1);
        return found.Values.ToList();
    }
}
