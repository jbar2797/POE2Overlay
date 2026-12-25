namespace POE2Overlay.Core.Game;

/// <summary>How far the way from the game's program to the player's character could be followed.</summary>
public enum GameStage
{
    /// <summary>The login or character screen, or an area that is loading.</summary>
    NotInArea,
    /// <summary>The character is there.</summary>
    InArea,
    /// <summary>The game says it is in an area, and the character can't be found: a patch moved something.</summary>
    Lost,
    /// <summary>Not even the start was found: the game is still opening, or a patch changed its code.</summary>
    NoStart,
}

/// <summary>
/// Finds the way from the game's program to the player's character. First with the offsets of <see cref="Poe2"/>; when a patch moved one of them, by
/// what each thing looks like. It accepts a find only when it ends in a player character that is also in the area's own list of entities, so a wrong
/// guess would need all of that by chance. Reads only.
/// </summary>
public sealed class GameFinder
{
    private readonly MemoryReader reader;
    private readonly GameLayout layout;
    private readonly Func<IEnumerable<nint>> _byCode;                               // global pointers the known code patterns lead to
    private readonly Func<IEnumerable<(nint Address, byte[] Bytes)>> _data;         // the program's own data

    public GameFinder(ProcessHandle process, MemoryReader reader, GameLayout layout) : this(reader, layout, process.MainModuleBase, process.MainModuleBase + (nint)process.MainModuleSize,
        () => AobScanner.FindGameStateSlots(process, reader), () => AobScanner.ReadDataSections(process, reader)) { }

    /// <summary>For the tests: a made-up game.</summary>
    internal GameFinder(MemoryReader reader, GameLayout layout, nint from, nint to, Func<IEnumerable<nint>> byCode, Func<IEnumerable<(nint Address, byte[] Bytes)>> data)
        => (this.reader, this.layout, _from, _to, _byCode, _data) = (reader, layout, from, to, byCode, data);

    /// <summary>GameHelper2's GameStateTypes: 0 area loading, 3 escape menu, 4 in game, 6 login, 9 character selection. ✓ live 2026-12-24: 4.</summary>
    public const int InGameIndex = 4;
    private const int SlotSearchEveryMs = 60_000;

    private readonly nint _from, _to;             // the game's program in memory
    private IReadOnlyList<nint> _slots = [];      // the global pointers the code leads to: one of them is the start, once the game has made it
    private long _nextSearch;

    public nint Slot { get; private set; }
    public GameLayout Layout => layout;

    /// <summary>This very version of the game was checked: the table is right, so a character that isn't there is one that isn't there yet. Nothing is searched for and nothing is lost.</summary>
    public bool Known { get; init; }

    /// <summary>One look. Quick once the start is known; until then each one reads the game's whole code (0.1 s), because a game that is still opening has
    /// neither its code nor its data complete. Nothing found that early may be kept: a look-alike would hide the real one (it did, 2026-12-25).</summary>
    /// <param name="heal">Look for what moved when the game says it is in an area and the character can't be found.</param>
    public GameStage Look(bool heal = true)
    {
        var roots = Roots(_slots);
        if (roots.Length == 0) roots = Roots(_slots = [.. _byCode()]);
        foreach (var slot in roots) if (InArea(slot)) return GameStage.InArea;
        if (Known) return roots.Length == 0 ? GameStage.NoStart : GameStage.NotInArea;

        if (roots.Length > 0)
        {
            var playing = roots.FirstOrDefault(s => InGameIsActive(Ptr(s)));
            if (playing == 0) return GameStage.NotInArea;
            Slot = playing;
            return heal && FindCharacter(playing) ? GameStage.InArea : GameStage.Lost;
        }

        // The code that leads there changed. Many things in the program's data look like the start, so only one that ends in a character counts.
        if (!heal || Environment.TickCount64 < _nextSearch) return GameStage.NoStart;
        _nextSearch = Environment.TickCount64 + SlotSearchEveryMs;
        var alike = SearchData();
        foreach (var slot in alike)
            if (InArea(slot) || InGameIsActive(Ptr(slot)) && FindCharacter(slot))
            {
                Slot = slot; _slots = [slot];
                Console.WriteLine($"[patch] the code that leads to the game's state changed. Found by its shape instead: module+0x{slot - _from:X}");
                return GameStage.InArea;
            }
        return GameStage.NoStart;
    }

    private bool InArea(nint slot)
    {
        if (!new Poe2Live(reader, slot, layout).TryResolve(out _, out _, out _)) return false;
        Slot = slot;
        return true;
    }

    /// <summary>Of these global pointers, the ones that lead to the game's list of states.</summary>
    private nint[] Roots(IEnumerable<nint> slots) => slots.Where(s => IsRoot(Ptr(s))).ToArray();

    private readonly byte[] _root = new byte[Poe2.GameState.States + Poe2.GameState.StateSlotCount * Poe2.GameState.StateSlotStride];

    /// <summary>The object with the game's states: most of its slots lead to different objects whose first field points into the game's program.</summary>
    private bool IsRoot(nint state)
    {
        if (state == 0 || reader.TryReadBytes(state, _root) != _root.Length) return false;
        var seen = new HashSet<nint>();
        for (var i = 0; i < Poe2.GameState.StateSlotCount; i++)
        {
            var one = (nint)BitConverter.ToInt64(_root, Poe2.GameState.States + i * Poe2.GameState.StateSlotStride);
            if (!Plausible(one) || !seen.Add(one)) continue;
            if (Ptr(one) is var table && table >= _from && table < _to && Ptr(table) is var method && method >= _from && method < _to) continue;
            seen.Remove(one);
            if (i == 6 && seen.Count == 0) return false;
        }
        return seen.Count >= 6;
    }

    /// <summary>Without the known code pattern: every pointer in the program's own data, by what it leads to. A second or two.</summary>
    internal nint[] SearchData()
    {
        var found = new List<nint>(); var tried = new HashSet<nint>();
        foreach (var (address, bytes) in _data())
            for (var i = 0; i + 8 <= bytes.Length; i += 8)
            {
                var p = (nint)BitConverter.ToInt64(bytes, i);
                if (!Plausible(p) || p >= _from && p < _to || (p & 7) != 0 || !tried.Add(p)) continue;
                if (IsRoot(p)) found.Add(address + i);
            }
        return found.ToArray();
    }

    private bool InGameIsActive(nint root)
    {
        if (root == 0 || Ptr(root + Poe2.GameState.CurrentStatePtr) is not (not 0 and var active)) return false;
        var now = Ptr(active);
        return now != 0 && now == Ptr(root + Poe2.GameState.States + InGameIndex * Poe2.GameState.StateSlotStride);
    }

    private readonly record struct Hit(int Area, int Players, int Entities, nint Player, nint AreaAt);

    /// <summary>The area inside the in-game state and the player inside the area, wherever a patch put them.</summary>
    private bool FindCharacter(nint slot)
    {
        var state = Ptr(Ptr(Ptr(slot) + Poe2.GameState.CurrentStatePtr));
        var fromState = Block(state, 0x800); var hits = new List<Hit>();
        for (var a = 0; a + 8 <= fromState.Length; a += 8)
        {
            var area = (nint)BitConverter.ToInt64(fromState, a);
            if (!Plausible(area) || area == state) continue;
            var inside = Block(area, 0x1000);
            for (var p = 0; p + 24 <= inside.Length; p += 8)
            {
                if (PlayerIn((nint)BitConverter.ToInt64(inside, p), (nint)BitConverter.ToInt64(inside, p + 8), (nint)BitConverter.ToInt64(inside, p + 16)) is not (not 0 and var player)) continue;
                // An area also keeps the entity in its list. Something else that points at the player does not.
                for (var e = 0x400; e <= 0x1200; e += 8)
                    if (Poe2Live.MapHas(reader, area + e, player)) { hits.Add(new Hit(a, p, e, player, area)); break; }
            }
        }
        if (hits.Count == 0 || hits.Any(h => h.AreaAt != hits[0].AreaAt || h.Player != hits[0].Player)) return false;    // none, or more than one answer: no guessing
        var best = hits.OrderBy(h => Math.Abs(h.Area - Poe2.InGameState.AreaInstanceData) + Math.Abs(h.Players - Poe2.AreaInstance.LocalPlayers)).First();
        layout.Set(Field.Area, best.Area); layout.Set(Field.Players, best.Players); layout.Set(Field.Entities, best.Entities);
        return new Poe2Live(reader, slot, layout).TryResolve(out _, out _, out _);
    }

    /// <summary>The player's character, when these three pointers are the list of the area's own players; 0 otherwise.</summary>
    private nint PlayerIn(nint first, nint last, nint end)
    {
        if (!Plausible(first) || end < last || (long)last - first is < 8 or > 32 || ((long)last - first) % 8 != 0) return 0;
        var entity = Ptr(first);
        var details = entity == 0 ? 0 : Ptr(entity + Poe2.Entity.EntityDetailsPtr);
        return details != 0 && Text(details + Poe2.EntityDetails.Name).StartsWith("Metadata/Characters/", StringComparison.Ordinal) ? entity : 0;
    }

    private byte[] Block(nint at, int size)
    {
        var block = new byte[size];
        if (at == 0) return [];
        // The object may end next to memory that isn't there: half is better than nothing.
        for (; size >= 0x200; size /= 2) if (reader.TryReadBytes(at, block.AsSpan(0, size)) == size) return block[..size];
        return [];
    }

    private string Text(nint at)
    {
        if (!reader.TryReadStruct<int>(at + 0x10, out var length) || length is <= 0 or > 1024) return "";
        var from = length < 8 ? at : Ptr(at);
        return from == 0 ? "" : reader.ReadStringUtf16(from, length);
    }

    private static bool Plausible(nint p) => p >= 0x10000 && p < 0x7FFFFFFFFFFF;
    private nint Ptr(nint at) => at != 0 && reader.TryReadStruct<nint>(at, out var p) && Plausible(p) ? p : 0;
}
