namespace POE2Overlay.Core.Game;

/// <summary>The next thing to do with a waystone or tablet that isn't finished. <paramref name="Keep"/> = what it has is worth building on.</summary>
public sealed record CraftStep(string Next, string Why, bool Keep);

/// <summary>Which orb comes next. Pure logic.
/// An Orb of Alchemy makes a normal or magic item rare with four new affixes, so it throws away what a magic one has. A Regal Orb keeps it and adds one.
/// An Exalted Orb adds one to a rare item. That is why a magic item only gets the Regal Orb when its affixes are better than what a fresh start gives on average.</summary>
public static class MapItemCrafting
{
    /// <summary>The affixes of an item right after an Orb of Alchemy.</summary>
    public const int Alchemy = 4;
    /// <summary>How much better than a fresh start a magic waystone has to look: keeping it costs one Exalted Orb more.</summary>
    private const float WorthKeeping = 1.15f;

    public static readonly CraftStep Identify = new("Scroll of Wisdom", "", false);

    /// <summary>What one affix of a waystone pays on average. The game rolls all of them equally often.</summary>
    private static readonly Lazy<IReadOnlyDictionary<string, float>> Average = new(() =>
    {
        var t = ItemTables.Shared; var top = t.Bases["Metadata/Items/Maps/MapKeyTier15"];
        var pool = t.Mods.Where(m => m.Value.Gen is 'p' or 's' && m.Key.StartsWith("Map", StringComparison.Ordinal) && !m.Key.StartsWith("MapAbyss", StringComparison.Ordinal) && t.CanRoll(m.Value, top))
            .GroupBy(m => MapItemGuide.Family(m.Key)).Select(g => ItemText.Describe(new ItemModFact('x', g.First().Key, g.First().Value.Ranges.Select(r => r.Max).ToArray())).Bonuses).Where(b => b.Count > 0).ToList();
        return MapItemGuide.Bonuses.ToDictionary(n => n, n => (float)pool.Sum(b => b.GetValueOrDefault(n)) / Math.Max(1, pool.Count));
    });

    /// <summary>How close to these goals a waystone ends up on average once it has <paramref name="full"/> affixes. 1 = just there.</summary>
    public static float Expected(IReadOnlyList<BonusGoal> goals, IReadOnlyDictionary<string, int> sums, int affixes, int full)
        => goals.Count == 0 ? 1f : goals.Min(g => (g.Sum(sums) + Math.Max(0, full - affixes) * g.Of.Sum(n => Average.Value[n])) / g.Min);

    /// <summary>The next orb for a waystone that isn't corrupted and has fewer than <paramref name="full"/> affixes.</summary>
    /// <param name="promising">The farms its affixes are a good start for.</param>
    public static CraftStep Waystone(Poe2Live.Rarity rarity, int affixes, int full, int dangers, IReadOnlyList<MapFarm> promising)
    {
        var names = string.Join(", ", promising.Take(2).Select(f => f.Name)); var keep = promising.Count > 0 && dangers == 0;
        if (rarity == Poe2Live.Rarity.Normal || (rarity == Poe2Live.Rarity.Magic && !keep))
            return new(Then("Orb of Alchemy", full - Alchemy), rarity == Poe2Live.Rarity.Normal ? "" : dangers > 0 ? "It replaces the dangerous affix" : "A fresh start is better", false);
        if (rarity == Poe2Live.Rarity.Magic) return affixes < 2 ? new("Orb of Augmentation", $"Good start for {names}", true) : new(Then("Regal Orb", full - affixes - 1), $"Good start for {names}: keep its affixes", true);
        if (dangers > 0) return Swap(affixes, dangers, promising.Count > 0);
        return new(Exalted(full - affixes), keep ? $"Good start for {names}" : "Only to run it: it won't stand out", keep);
    }

    /// <summary>What can be done about a rare waystone with affixes the player can't run.</summary>
    /// <param name="worth">It would be good without them.</param>
    public static CraftStep Swap(int affixes, int dangers, bool worth) => dangers == 1 && worth
        ? new("Chaos Orb, if it's worth it", $"The orb swaps one affix at random: 1 in {affixes} that it's the bad one", false)
        : new("Skip it", "Not worth more orbs", false);

    /// <summary>Is this waystone a good start for these goals: does it reach <paramref name="bar"/> on average? A magic one must also beat a fresh start.</summary>
    public static bool Promising(IReadOnlyList<BonusGoal> goals, IReadOnlyDictionary<string, int> sums, int affixes, int full, bool magic, float bar)
    {
        if (goals.Count == 0) return !magic;          // only asks for affixes: any rare one will do
        var end = Expected(goals, sums, affixes, full);
        return end >= bar && (!magic || end >= Expected(goals, new Dictionary<string, int>(), 0, full) * WorthKeeping);
    }

    /// <summary>The next orb for a tablet that isn't corrupted and has fewer than <paramref name="full"/> affixes.</summary>
    /// <param name="keep">It is worth building on.</param>
    /// <param name="useful">Some affix of it is wanted.</param>
    public static CraftStep Tablet(Poe2Live.Rarity rarity, int affixes, int full, bool keep, bool useful, string why = "") => rarity switch
    {
        Poe2Live.Rarity.Normal => new("Orb of Transmutation, then Orb of Augmentation", "Cheap: go on only with a good pair", false),
        Poe2Live.Rarity.Magic when affixes < 2 && (keep || useful || full <= 2) => new("Orb of Augmentation", keep ? why : "", keep),
        Poe2Live.Rarity.Magic => keep ? new(Then("Regal Orb", full - affixes - 1), why, true) : new("Orb of Alchemy", "A fresh start is better", false),
        _ => keep ? new(Exalted(full - affixes), why, true) : new("Skip it", "Not worth more orbs", false),
    };

    private static string Exalted(int n) => n == 1 ? "Exalted Orb" : $"{n} Exalted Orbs, one at a time";
    private static string Then(string orb, int exalted) => exalted switch { <= 0 => orb, 1 => $"{orb}, then an Exalted Orb", _ => $"{orb}, then {exalted} Exalted Orbs" };
}
