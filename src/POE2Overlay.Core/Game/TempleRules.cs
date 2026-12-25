namespace POE2Overlay.Core.Game;

/// <summary>Atziri's Temple rooms. The value is the row in the game's Incursion2Rooms table, which is also the byte each board
/// cell and room card holds in memory (✓ live 2026-12-23, 23 rooms checked against the screen).</summary>
public enum TempleRoom : byte
{
    None = 0, Path = 1, PoweredPath = 2, Garrison = 3, Commander = 4, Armoury = 5, Smithy = 6, Generator = 7, Spymaster = 8,
    LegionBarracks = 9, SynthfleshLab = 10, FleshSurgeon = 11, TranscendentBarracks = 12, AlchemyLab = 13, Thaumaturge = 14,
    GolemWorks = 15, CorruptionChamber = 16, TreasureVault = 17, SacrificialChamber = 18, SacrificeRoom = 19, Architect = 20,
    Entrance = 21, CurrencyVault = 22, LineageGemsVault = 23, AugmentsVault = 24, TabletsVault = 25, UniquesVault = 26,
    RoyalAccessChamber = 27, Atziri = 28, ExtractionChamber = 29, DeadSpymaster = 30, TerraformingWater = 31,
    TerraformingMountain = 32, TerraformingGrass = 33, TerraformingForest = 34, TerraformingSwamp = 35, TerraformingDesert = 36,
    Unknown = 255,
}

/// <summary>Sides of a cell, with the game's own bits. West is up-left on screen, North up-right, East down-right, South down-left.</summary>
[Flags]
public enum TempleSide : byte { None = 0, West = 1, North = 2, East = 4, South = 8, All = 15 }

/// <summary>One board cell. <see cref="Exits"/> only matters for a Path; <see cref="Tier"/> is the tier the game shows;
/// <see cref="Boosted"/> = part of that tier came from a medallion or a sacrifice, not from its neighbours.</summary>
public readonly record struct TempleCell(TempleRoom Room, TempleSide Exits = TempleSide.None, int Tier = 1, bool Boosted = false)
{
    public bool Empty => Room == TempleRoom.None;
}

/// <summary>
/// The rules of Atziri's Temple: where a card fits, what connects to what, how far power goes and which tier comes out. Pure logic.
/// The board is 81 cells, index = row * 9 + column; row 0 is Atziri's side, row 8 the entrance's. Ported from the Cavaleiros do
/// Redondo overlay, whose rules were checked against real screenshots.
/// </summary>
public static class TempleRules
{
    public const int N = 9, Cells = N * N;
    public const int EntranceCell = 8 * N + 4;

    /// <summary>Neighbours of each cell, always in the order North, South, East, West (ties in the planner depend on it).</summary>
    public static readonly (TempleSide Side, int Cell)[][] Neighbours = Enumerable.Range(0, Cells).Select(i =>
        new (TempleSide Side, int C, int R)[] { (TempleSide.North, 0, -1), (TempleSide.South, 0, 1), (TempleSide.East, 1, 0), (TempleSide.West, -1, 0) }
            .Select(d => (d.Side, C: i % N + d.C, R: i / N + d.R)).Where(d => d.C is >= 0 and < N && d.R is >= 0 and < N)
            .Select(d => (d.Side, d.R * N + d.C)).ToArray()).ToArray();

    public static TempleSide Opposite(TempleSide s) => s switch
    { TempleSide.North => TempleSide.South, TempleSide.South => TempleSide.North, TempleSide.East => TempleSide.West, TempleSide.West => TempleSide.East, _ => TempleSide.None };

    /// <summary>Rooms that upgrade or convert one another: the ones that connect without a Path.</summary>
    private static readonly (TempleRoom, TempleRoom)[] Pairs =
    {
        (TempleRoom.Garrison, TempleRoom.Commander), (TempleRoom.Garrison, TempleRoom.Armoury), (TempleRoom.Garrison, TempleRoom.Spymaster), (TempleRoom.Garrison, TempleRoom.SynthfleshLab),
        (TempleRoom.LegionBarracks, TempleRoom.Armoury), (TempleRoom.LegionBarracks, TempleRoom.Spymaster),
        (TempleRoom.TranscendentBarracks, TempleRoom.Commander), (TempleRoom.TranscendentBarracks, TempleRoom.Armoury), (TempleRoom.TranscendentBarracks, TempleRoom.SynthfleshLab),
        (TempleRoom.Armoury, TempleRoom.Smithy), (TempleRoom.Armoury, TempleRoom.AlchemyLab), (TempleRoom.Smithy, TempleRoom.GolemWorks),
        (TempleRoom.Generator, TempleRoom.Thaumaturge), (TempleRoom.Generator, TempleRoom.SacrificialChamber), (TempleRoom.SynthfleshLab, TempleRoom.FleshSurgeon),
        (TempleRoom.AlchemyLab, TempleRoom.Thaumaturge), (TempleRoom.CorruptionChamber, TempleRoom.Thaumaturge), (TempleRoom.CorruptionChamber, TempleRoom.SacrificialChamber),
        (TempleRoom.Thaumaturge, TempleRoom.SacrificialChamber),
    };
    private static readonly bool[] Pair = BuildPairs();
    private static bool[] BuildPairs()
    {
        var p = new bool[256 * 256];
        foreach (var (a, b) in Pairs) p[(int)a * 256 + (int)b] = p[(int)b * 256 + (int)a] = true;
        return p;
    }
    public static bool Interact(TempleRoom a, TempleRoom b) => Pair[(int)a * 256 + (int)b];

    /// <summary>Restricted Rooms (the Architect's console). They connect to any room.</summary>
    public static bool IsRestricted(TempleRoom r) => r is TempleRoom.RoyalAccessChamber or TempleRoom.CurrencyVault or TempleRoom.LineageGemsVault or TempleRoom.AugmentsVault
        or TempleRoom.TabletsVault or TempleRoom.UniquesVault or TempleRoom.ExtractionChamber or (>= TempleRoom.TerraformingWater and <= TempleRoom.TerraformingDesert);

    private static bool LinksToAll(TempleRoom r) => r is TempleRoom.Path or TempleRoom.Architect || IsRestricted(r);

    /// <summary>What the guide knows how to place. Restricted Rooms and the Sacrifice Room follow other rules.</summary>
    public static bool Placeable(TempleRoom r) => r is TempleRoom.Path or TempleRoom.TreasureVault or TempleRoom.Garrison or TempleRoom.Commander or TempleRoom.Armoury or TempleRoom.Smithy
        or TempleRoom.Generator or TempleRoom.Spymaster or TempleRoom.SynthfleshLab or TempleRoom.FleshSurgeon or TempleRoom.AlchemyLab or TempleRoom.Thaumaturge
        or TempleRoom.GolemWorks or TempleRoom.CorruptionChamber or TempleRoom.SacrificialChamber;

    private static int PowerReach(int tier) => tier switch { 2 => 4, 3 or 4 => 5, _ => 3 };

    /// <summary>A Garrison next to a Spymaster or a Synthflesh Lab becomes another room.</summary>
    public static TempleCell[] Convert(TempleCell[] t)
    {
        var o = t;
        for (var i = 0; i < Cells; i++)
        {
            if (t[i].Room != TempleRoom.Garrison) continue;
            bool spy = false, flesh = false;
            foreach (var (_, v) in Neighbours[i]) { spy |= t[v].Room == TempleRoom.Spymaster; flesh |= t[v].Room == TempleRoom.SynthfleshLab; }
            if (!spy && !flesh) continue;
            if (ReferenceEquals(o, t)) o = (TempleCell[])t.Clone();
            o[i] = t[i] with { Room = spy ? TempleRoom.LegionBarracks : TempleRoom.TranscendentBarracks };
        }
        return o;
    }

    /// <summary>Is there a door between <paramref name="a"/> and its neighbour <paramref name="b"/> on <paramref name="side"/>?</summary>
    public static bool Linked(TempleCell[] t, int a, TempleSide side, int b)
    {
        TempleRoom x = t[a].Room, y = t[b].Room;
        if (x == TempleRoom.None || y == TempleRoom.None) return false;
        // A Generator only touches a Path through the end that points at it.
        if (x == TempleRoom.Path && y == TempleRoom.Generator) return (t[a].Exits & side) != 0;
        if (y == TempleRoom.Path && x == TempleRoom.Generator) return (t[b].Exits & Opposite(side)) != 0;
        if (LinksToAll(x) || LinksToAll(y)) return x != TempleRoom.Unknown && y != TempleRoom.Unknown;
        return Interact(x, y);
    }

    /// <summary>Does the card fit there? False too when it can't be told for sure.</summary>
    public static bool Fits(TempleCell[] t, int i, TempleRoom room, TempleSide exits)
    {
        if (!t[i].Empty || !Placeable(room)) return false;
        if (room == TempleRoom.SacrificialChamber && Array.Exists(t, x => x.Room == room)) return false;
        var nb = Neighbours[i];
        if (room == TempleRoom.Path)
        {
            // The card's end must meet an open end of the corridor (2026-12-22: the game refused a card against a Path's closed side).
            if (i == EntranceCell && (exits & TempleSide.South) != 0) return true;
            foreach (var (side, v) in nb) if (t[v].Room == TempleRoom.Path && (exits & side) != 0 && (t[v].Exits & Opposite(side)) != 0) return true;
            return false;
        }
        if (room == TempleRoom.Generator)
        {
            foreach (var (side, v) in nb) if (t[v].Room == TempleRoom.Path && (t[v].Exits & Opposite(side)) != 0) return true;
            return false;
        }
        if (room == TempleRoom.Spymaster)
            foreach (var (_, v) in nb)
                if (t[v].Room == TempleRoom.Garrison && Array.Exists(Neighbours[v], w => t[w.Cell].Room == TempleRoom.Commander)) return false;
        if (i == EntranceCell) return true;
        foreach (var (_, v) in nb)
        {
            if (t[v].Room == TempleRoom.Path) return true;
            // A Legion Barracks already has its Spymaster and does not hold a second one.
            if (Interact(room, t[v].Room) && !(room == TempleRoom.Spymaster && t[v].Room == TempleRoom.LegionBarracks)) return true;
        }
        return false;
    }

    /// <summary>How many Generators feed each cell. Power travels only along Paths; a room takes it and does not pass it on.
    /// <paramref name="left"/> receives the steps still left on each Path (1 or more: a room next to it is powered too).</summary>
    public static int[] Power(TempleCell[] t, int[] tiers, int[]? left = null)
    {
        var n = new int[Cells];
        Span<int> dist = stackalloc int[Cells];
        var line = new List<int>(16); var next = new List<int>(16);
        for (var g = 0; g < Cells; g++)
        {
            if (t[g].Room != TempleRoom.Generator) continue;
            var reach = PowerReach(tiers[g]);
            dist.Fill(-1); dist[g] = 0;
            line.Clear(); line.Add(g);
            for (var d = 1; d <= reach && line.Count > 0; d++)
            {
                next.Clear();
                foreach (var a in line)
                    foreach (var (side, b) in Neighbours[a])
                    {
                        if (dist[b] >= 0 || !Linked(t, a, side, b)) continue;
                        dist[b] = d; n[b]++;
                        if (t[b].Room != TempleRoom.Path) continue;
                        if (left != null) left[b] = Math.Max(left[b], reach - d);
                        next.Add(b);
                    }
                (line, next) = (next, line);
            }
        }
        return n;
    }

    /// <summary>The tier the neighbours give, without medallions: III at most, even with the full tree.</summary>
    private static int BaseTier(TempleCell[] t, int i, int[] tiers, int[] power, int cap)
    {
        var nb = Neighbours[i];
        int Count(TempleRoom r, TempleRoom r2 = TempleRoom.None) { var k = 0; foreach (var (_, v) in nb) if (!t[v].Empty && (t[v].Room == r || t[v].Room == r2)) k++; return k; }
        int Has(TempleRoom r) => Count(r) > 0 ? 1 : 0;
        int Highest(TempleRoom r) { var m = 1; foreach (var (_, v) in nb) if (t[v].Room == r) m = Math.Max(m, tiers[v]); return m; }
        var powered = power[i] > 0 ? 1 : 0;
        return t[i].Room switch
        {
            TempleRoom.Garrison => Math.Min(3, 1 + Has(TempleRoom.Commander) + Has(TempleRoom.Armoury)),
            TempleRoom.LegionBarracks => Math.Min(3, 2 + Has(TempleRoom.Armoury)),
            TempleRoom.TranscendentBarracks => Math.Min(3, 2 + powered),
            TempleRoom.Commander => Math.Min(3, Math.Max(1, Count(TempleRoom.Garrison, TempleRoom.TranscendentBarracks))),
            TempleRoom.Armoury => Math.Min(3, 1 + Has(TempleRoom.Smithy) + Has(TempleRoom.AlchemyLab)),
            TempleRoom.Smithy => Math.Min(3, 1 + Has(TempleRoom.GolemWorks) + powered),
            TempleRoom.Generator or TempleRoom.CorruptionChamber => Math.Min(3, 1 + Has(TempleRoom.Thaumaturge) + Has(TempleRoom.SacrificialChamber)),
            TempleRoom.SynthfleshLab => Math.Min(3, 1 + Has(TempleRoom.FleshSurgeon) + powered),
            TempleRoom.GolemWorks => Math.Min(3, 1 + Math.Min(2, power[i])),
            TempleRoom.AlchemyLab => Math.Min(3, 1 + Math.Min(2, Count(TempleRoom.Thaumaturge))),
            TempleRoom.Thaumaturge => Math.Min(cap, Highest(TempleRoom.SacrificialChamber)),
            TempleRoom.FleshSurgeon => Math.Min(cap, Highest(TempleRoom.SynthfleshLab)),
            _ => 1,
        };
    }

    /// <summary>What each room has on top of what its neighbours give (medallion, sacrifice, defeated Spymasters).</summary>
    public static int[] Boosts(TempleCell[] board, int cap)
    {
        var t = Convert(board);
        var r = new int[Cells];
        var read = Array.ConvertAll(t, x => x.Empty ? 1 : x.Room == TempleRoom.Path ? 1 : x.Tier);
        var power = Power(t, read);
        for (var i = 0; i < Cells; i++)
            if (!t[i].Empty && t[i].Room != TempleRoom.Path && (t[i].Boosted || t[i].Room is TempleRoom.Spymaster or TempleRoom.SacrificialChamber))
                r[i] = Math.Max(0, t[i].Tier - BaseTier(t, i, read, power, cap));
        return r;
    }

    /// <summary>Board, tiers and power after everything settles, and which rooms have no way to the entrance.
    /// <paramref name="cap"/>: III without the Transcendent Progress notable, IV with it.</summary>
    public static (TempleCell[] T, int[] Tiers, int[] Power, bool[] Loose) Solve(TempleCell[] board, int[] boosts, int cap)
    {
        var t = Convert(board);
        var tiers = new int[Cells];
        for (var i = 0; i < Cells; i++) tiers[i] = t[i].Empty ? 0 : Math.Min(cap, 1 + boosts[i]);
        var power = Power(t, tiers);
        for (var turn = 0; turn < 8; turn++)
        {
            var next = new int[Cells]; var same = true;
            for (var i = 0; i < Cells; i++)
            {
                next[i] = t[i].Empty ? 0 : t[i].Room == TempleRoom.Path ? 1 : Math.Min(cap, BaseTier(t, i, tiers, power, cap) + boosts[i]);
                same &= next[i] == tiers[i];
            }
            tiers = next;
            power = Power(t, tiers);
            if (same) break;
        }
        var loose = Array.ConvertAll(t, x => !x.Empty);
        if (loose[EntranceCell])
        {
            var todo = new Stack<int>(); todo.Push(EntranceCell); loose[EntranceCell] = false;
            while (todo.TryPop(out var a))
                foreach (var (side, b) in Neighbours[a]) if (loose[b] && Linked(t, a, side, b)) { loose[b] = false; todo.Push(b); }
        }
        return (t, tiers, power, loose);
    }

    public static int Links(TempleCell[] t, int i)
    {
        var k = 0;
        foreach (var (side, v) in Neighbours[i]) if (Linked(t, i, side, v)) k++;
        return k;
    }
}
