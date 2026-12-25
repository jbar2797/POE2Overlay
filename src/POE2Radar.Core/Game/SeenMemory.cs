using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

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
    public const string RitualPath = "Leagues/Ritual/RitualRuneObject", RitualShopPath = "Leagues/Ritual/RitualRuneInteractable";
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

    /// <summary>The invisible carrier of a shrine's effect (Monsters/Daemon/Shrines/ShrineLightningDaemonPlayer): it follows whoever took
    /// the shrine, so a "Shrine" rule put the icon on top of the player (✓ live 2026-12-24).</summary>
    public static bool IsShrineEffect(string metadata) => Has(metadata, "/Daemon/") && Has(metadata, "Shrine");

    /// <summary>Worth reading off the sleeping list, by path alone (chests are filtered by rarity later).</summary>
    public static bool IsFindPath(string metadata) => IsShrine(metadata) || Fixed(metadata) != FixedMechanic.None;

    public static bool IsMonster(in Poe2Live.EntityDot e) =>
        e.Category == Poe2Live.EntityCategory.Monster && e.Rarity is (Poe2Live.Rarity.Rare or Poe2Live.Rarity.Unique);

    public static bool IsFind(in Poe2Live.EntityDot e) => e.Category == Poe2Live.EntityCategory.Chest
        ? e.Rarity is Poe2Live.Rarity.Rare or Poe2Live.Rarity.Unique || Has(e.Metadata, "/StrongBoxes/") || Has(e.Metadata, SupplyPath)
        : e.Category != Poe2Live.EntityCategory.Monster && IsFindPath(e.Metadata);

    public void Clear() => _seen.Clear();
    public bool TryGet(uint id, out Poe2Live.EntityDot dot) => _seen.TryGetValue(id, out dot);

    /// <summary>Stores what is in view or asleep (<see cref="Poe2Live.SleepingFinds"/>) and returns what is NOT in view (last-known dots).</summary>
    public IReadOnlyList<Poe2Live.EntityDot> Update(IReadOnlyList<Poe2Live.EntityDot> entities, IReadOnlyList<Poe2Live.EntityDot> asleep, NumVec2 player, bool monsters, bool finds)
    {
        _present.Clear(); _asleep.Clear();
        foreach (var e in entities) { _present.Add(e.Id); Store(e); }
        foreach (var e in asleep) if (!_present.Contains(e.Id)) { _asleep.Add(e.Id); Store(e); }
        void Store(in Poe2Live.EntityDot e)
        {
            var monster = IsMonster(e);
            if (!monster && !IsFind(e)) return;
            if (monster ? !monsters || !e.IsAlive || e.IsFriendly : !finds || e.Opened || e.IconComplete) { _seen.Remove(e.Id); return; }
            if (_seen.Count < Cap || _seen.ContainsKey(e.Id)) _seen[e.Id] = e;
        }
        if (_seen.Count == 0) return Array.Empty<Poe2Live.EntityDot>();

        var absent = new List<Poe2Live.EntityDot>();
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
