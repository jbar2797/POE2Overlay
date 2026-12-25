using NumVec2 = System.Numerics.Vector2;

namespace POE2Overlay.Core.Game;

/// <summary>
/// What is worth finding in this area while it is out of the entity list: hostile rare / unique monsters already seen, the fixed
/// mechanics (<see cref="FixedMechanic"/>), strongboxes, shrines and rare / unique chests. The game only switches those on while the
/// player is near (seen live 2026-12-23: Abyss pit ~270 grid cells, breach ~210, chests ~160), so a marker would vanish on the way out;
/// the sleeping list shows them a bit before that. Rituals are the exception: always in the list. A finished fixed mechanic is kept
/// (<see cref="Poe2Live.EntityDot.Done"/>), drawn in gray; the rest is dropped once used. Pure logic, one instance per reader thread.
/// </summary>
public sealed class SeenMemory
{
    /// <summary>The breach before it opens. It carries the league's internal name, not "Breach" (✓ live 2026-12-23).</summary>
    public const string BreachPath = "Brequel/BrequelInitiator";
    /// <summary>The breach you defend (a hive that must survive a timer). It has its own object and its own "finished" signal (✓ live 2026-12-24).</summary>
    public const string DefencePath = "Brequel/BrequelStabiliser";
    /// <summary>One per Abyss pit (the cracks between them are AbyssCrack). ✓ live 2026-12-23.</summary>
    public const string AbyssPath = "Abyss/AbyssFinalNode";
    /// <summary>The ladder down to the Abyssal Depths. It waits next to the pit, hidden, and can be aimed at once the Depths are open
    /// (AbyssSubAreaTransition.ot). The pit it belongs to keeps its unfinished icon: only closing turns that one gray.</summary>
    public const string DepthsPath = "Abyss/AbyssSubAreaTransition";
    public const string RitualPath = "Leagues/Ritual/RitualRuneObject", RitualShopPath = "Leagues/Ritual/RitualRuneInteractable";
    /// <summary>What an Abyss pit leaves on its spot: Normal/Magic/Rare chests (AbyssChestCurrency, AbyssChestRareCurrency…). ✓ live 2026-12-24.</summary>
    public const string CofferPath = "Chests/Abyss/";
    public const string SupplyPath = "Chests/Conquerors/Supplies";

    // Absent from the list with the player this close to the last-known spot = gone (died, opened, moved). Both are well inside the
    // distance at which the game sends each kind again.
    private const float MonsterGoneRadius = 60f, FindGoneRadius = 120f;
    private const int Cap = 400;

    private readonly Dictionary<uint, Poe2Live.EntityDot> _seen = new();
    private readonly HashSet<uint> _present = new(), _asleep = new();

    private static bool Has(string metadata, string term) => metadata.Contains(term, StringComparison.OrdinalIgnoreCase);

    public static FixedMechanic Fixed(string metadata) =>
        Has(metadata, BreachPath) ? FixedMechanic.Breach : Has(metadata, DefencePath) ? FixedMechanic.BreachDefence : Has(metadata, AbyssPath) ? FixedMechanic.Abyss
        : Has(metadata, RitualPath) ? FixedMechanic.Ritual : Has(metadata, SupplyPath) ? FixedMechanic.Supply : FixedMechanic.None;

    /// <summary>What else the ritual puts on the map (light, blood pools, the altar's clickable half): the altar stands for all of it.</summary>
    public static bool IsRitualExtra(string metadata) => Has(metadata, "Leagues/Ritual/") && !Has(metadata, RitualPath);

    public static bool IsShrine(string metadata) => Has(metadata, "Metadata/Shrines/");

    /// <summary>A shrine that can't be aimed at has been used: its icon stays active in the game's data, only the flag changes. New ones have the flag on
    /// from the moment the game knows them, asleep too (3 of 3 shrines, recorded live 2026-12-24).</summary>
    public static bool IsSpentShrine(in Poe2Live.EntityDot e) => IsShrine(e.Metadata) && (e.IconComplete || !e.Targetable);

    public static bool IsDepths(string metadata) => Has(metadata, DepthsPath);

    /// <summary>The invisible carrier of a shrine's effect (Monsters/Daemon/Shrines/ShrineLightningDaemonPlayer): it follows whoever took
    /// the shrine, so a "Shrine" rule put the icon on top of the player (✓ live 2026-12-24).</summary>
    public static bool IsShrineEffect(string metadata) => Has(metadata, "/Daemon/") && Has(metadata, "Shrine");

    /// <summary>Worth reading off the sleeping list, by path alone (chests are filtered by rarity later).</summary>
    public static bool IsFindPath(string metadata) => IsShrine(metadata) || Fixed(metadata) != FixedMechanic.None;

    public static bool IsMonster(in Poe2Live.EntityDot e) =>
        e.Category == Poe2Live.EntityCategory.Monster && e.Rarity is (Poe2Live.Rarity.Rare or Poe2Live.Rarity.Unique);

    public static bool IsFind(in Poe2Live.EntityDot e) => e.Category == Poe2Live.EntityCategory.Chest
        ? e.Rarity is Poe2Live.Rarity.Rare or Poe2Live.Rarity.Unique || Has(e.Metadata, "/StrongBoxes/") || Has(e.Metadata, SupplyPath) || Has(e.Metadata, CofferPath)
        : e.Category != Poe2Live.EntityCategory.Monster && IsFindPath(e.Metadata);

    /// <summary>The finished Abyss pits that still have a closed coffer on them: the coffer is what to go for, so the pit is not drawn over it.</summary>
    public static HashSet<uint> PitsUnderCoffers(IReadOnlyList<Poe2Live.EntityDot> inView, IReadOnlyList<Poe2Live.EntityDot> far)
    {
        var pits = new HashSet<uint>(); List<NumVec2>? coffers = null;
        foreach (var list in new[] { inView, far })
            foreach (var e in list) if (e.Category == Poe2Live.EntityCategory.Chest && !e.Opened && Has(e.Metadata, CofferPath)) (coffers ??= new()).Add(e.Grid);
        if (coffers != null)
            foreach (var list in new[] { inView, far })
                foreach (var e in list) if (e.Done && Fixed(e.Metadata) == FixedMechanic.Abyss && coffers.Any(c => NumVec2.Distance(c, e.Grid) < 8f)) pits.Add(e.Id);
        return pits;
    }

    // Shrines in view that could still be taken, and those already used. A used one never comes back in this area: asleep it reads as new.
    private sealed class Shrine { public NumVec2 Grid; public int Missed; }
    private readonly Dictionary<uint, Shrine> _shrines = new();
    private readonly HashSet<uint> _used = new(), _effects = new();
    private const float TakeRadius = 60f;      // taking a shrine means standing next to it; the game shows it from much further away
    private const int GoneAfter = 15;          // passes (half a second): one failed read is not a used shrine

    // Pits whose Depths are open. Kept for the area: the ladder leaves the list before the pit does.
    private readonly HashSet<uint> _descended = new();
    private const float LadderReach = 45f;     // from the ladder to its pit; the closest two pits recorded were 62 cells apart

    /// <summary>A pit whose Depths are open is finished, whatever its icon says.</summary>
    private void WatchDepths(List<Poe2Live.EntityDot> entities, IReadOnlyList<Poe2Live.EntityDot> asleep)
    {
        foreach (var ladder in entities.Concat(asleep).Where(e => e.Targetable && IsDepths(e.Metadata)))
        {
            var pit = entities.Concat(asleep).Where(e => Fixed(e.Metadata) == FixedMechanic.Abyss && NumVec2.Distance(e.Grid, ladder.Grid) < LadderReach)
                .OrderBy(e => NumVec2.DistanceSquared(e.Grid, ladder.Grid)).Select(e => e.Id).FirstOrDefault();
            if (pit != 0) _descended.Add(pit);
        }
        if (_descended.Count == 0) return;
        for (var i = 0; i < entities.Count; i++)
            if (!entities[i].Done && _descended.Contains(entities[i].Id)) entities[i] = entities[i] with { Done = true };
    }

    public void Clear() { _descended.Clear(); _seen.Clear(); _shrines.Clear(); _used.Clear(); _effects.Clear(); }

    /// <summary>Notices the shrines that were used, by whatever the game shows first: the icon turns inactive, it can't be aimed at any more, it
    /// leaves the list with the player next to it, or its effect appears on whoever took it. Their dots become <see cref="Poe2Live.EntityDot.IconComplete"/>.</summary>
    private void WatchShrines(List<Poe2Live.EntityDot> entities, NumVec2 player)
    {
        foreach (var e in entities)
        {
            if (!IsShrine(e.Metadata) || _used.Contains(e.Id)) continue;
            var near = NumVec2.Distance(e.Grid, player) < TakeRadius;
            if (e.IconComplete || (!e.Targetable && near && _shrines.ContainsKey(e.Id))) { _used.Add(e.Id); _shrines.Remove(e.Id); }
            else if (e.Targetable) { if (!_shrines.TryGetValue(e.Id, out var s)) _shrines[e.Id] = s = new Shrine(); s.Grid = e.Grid; s.Missed = 0; }
        }
        foreach (var e in entities)
        {
            if (!IsShrineEffect(e.Metadata) || !_effects.Add(e.Id)) continue;
            var taken = _shrines.Where(s => NumVec2.Distance(s.Value.Grid, e.Grid) < TakeRadius).OrderBy(s => NumVec2.DistanceSquared(s.Value.Grid, e.Grid)).Select(s => s.Key).FirstOrDefault();
            if (taken != 0) { _used.Add(taken); _shrines.Remove(taken); }
        }
        if (entities.Count > 0)      // an empty list is a failed read
            foreach (var (id, s) in _shrines)
            {
                if (_present.Contains(id)) continue;
                if (NumVec2.Distance(s.Grid, player) >= TakeRadius) s.Missed = 0;
                else if (++s.Missed >= GoneAfter) { _used.Add(id); _shrines.Remove(id); }
            }
        for (var i = 0; i < entities.Count; i++)
            if (!entities[i].IconComplete && _used.Contains(entities[i].Id)) entities[i] = entities[i] with { IconComplete = true };
    }

    public bool TryGet(uint id, out Poe2Live.EntityDot dot) => _seen.TryGetValue(id, out dot);

    /// <summary>Stores what is in view or asleep (<see cref="Poe2Live.SleepingFinds"/>) and returns what is NOT in view (last-known dots), with
    /// the enemies that are still asleep.</summary>
    public IReadOnlyList<Poe2Live.EntityDot> Update(List<Poe2Live.EntityDot> entities, IReadOnlyList<Poe2Live.EntityDot> asleep, NumVec2 player, bool monsters, bool finds)
    {
        _present.Clear(); _asleep.Clear();
        foreach (var e in entities) _present.Add(e.Id);
        WatchShrines(entities, player);
        WatchDepths(entities, asleep);
        foreach (var e in entities) Store(e);
        foreach (var e in asleep) if (!_present.Contains(e.Id)) { _asleep.Add(e.Id); Store(e); }
        List<Poe2Live.EntityDot>? far = null;
        foreach (var e in asleep)
            if (e.Category == Poe2Live.EntityCategory.Monster && !IsMonster(e) && e.IsAlive && !e.IsFriendly && !e.IsUnkillable && !_present.Contains(e.Id)) (far ??= new()).Add(e);
        void Store(in Poe2Live.EntityDot e)
        {
            var monster = IsMonster(e);
            if (!monster && !IsFind(e)) return;
            if (monster ? !monsters || !e.IsAlive || e.IsFriendly : !finds || e.Opened || e.IconComplete || IsSpentShrine(e) || _used.Contains(e.Id)) { _seen.Remove(e.Id); return; }
            if (_seen.Count < Cap || _seen.ContainsKey(e.Id)) _seen[e.Id] = _descended.Contains(e.Id) ? e with { Done = true } : e;
        }
        if (_seen.Count == 0) return far ?? (IReadOnlyList<Poe2Live.EntityDot>)Array.Empty<Poe2Live.EntityDot>();

        var absent = far ?? new List<Poe2Live.EntityDot>();
        foreach (var (id, dot) in _seen)      // removing while enumerating is allowed on Dictionary
        {
            var monster = IsMonster(dot);
            if (monster ? !monsters : !finds) { _seen.Remove(id); continue; }
            if (_present.Contains(id)) continue;
            if (!dot.Done && !_asleep.Contains(id) && NumVec2.Distance(dot.Grid, player) < (monster ? MonsterGoneRadius : FindGoneRadius)) _seen.Remove(id);
            else absent.Add(dot);
        }
        return absent;
    }
}

/// <summary>The map mechanics with a fixed spot: marked until the end of the map, in gray once finished.</summary>
public enum FixedMechanic { None, Breach, Abyss, Ritual, Supply, BreachDefence }
