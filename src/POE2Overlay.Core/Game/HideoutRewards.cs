namespace POE2Overlay.Core.Game;

/// <summary>One line of the player-hideout reward table: a reward name without its amount ("Divine Orb").</summary>
public sealed class HideoutRewardRule
{
    public string Name { get; set; } = "";
    public bool Show { get; set; } = true;
    /// <summary>Smallest amount worth marking (the game only has a few fixed amounts per reward).</summary>
    public int Min { get; set; } = 1;
    /// <summary>Highlighted: gold, larger, with an arrow and a route.</summary>
    public bool Star { get; set; }
}

public enum HideoutPick { Hidden, Shown, Star }

/// <summary>Which player hideouts get marked on the Atlas, by reward. Pure logic.</summary>
public static class HideoutRewards
{
    /// <summary>"10x Exalted Orb" → ("Exalted Orb", 10); "10,000x Hiveblood" → ("Hiveblood", 10000); no amount → 1.</summary>
    public static (string Name, int Count) Parse(string? reward)
    {
        var s = (reward ?? "").Trim();
        var x = s.IndexOf("x ", StringComparison.Ordinal);
        if (x > 0 && int.TryParse(s[..x].Replace(",", ""), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            return (s[(x + 2)..].Trim(), n);
        return (s, 1);
    }

    /// <summary><paramref name="others"/> = what to do with a reward that has no line. A reward that could not be read is shown:
    /// hiding it would look the same as "nothing there".</summary>
    public static HideoutPick Pick(IReadOnlyList<HideoutRewardRule>? rules, bool others, string? reward)
    {
        var (name, count) = Parse(reward);
        if (name.Length == 0) return HideoutPick.Shown;
        if (rules != null)
            foreach (var r in rules)
                if (string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
                    return !r.Show || count < r.Min ? HideoutPick.Hidden : r.Star ? HideoutPick.Star : HideoutPick.Shown;
        return others ? HideoutPick.Shown : HideoutPick.Hidden;
    }

    /// <summary>Changes whenever the table changes (the frozen atlas marks are rebuilt on it).</summary>
    public static long Signature(IReadOnlyList<HideoutRewardRule>? rules, bool others)
    {
        long s = others ? 3 : 1;
        foreach (var r in rules ?? [])
            s = s * 1000003L ^ StringComparer.OrdinalIgnoreCase.GetHashCode(r.Name) ^ ((long)r.Min << 32) ^ (r.Show ? 1L << 60 : 0) ^ (r.Star ? 1L << 61 : 0);
        return s;
    }

    /// <summary>The table of a new install: every currency reward of the game, all shown, and the four that are always worth the trip.</summary>
    public static List<HideoutRewardRule> Defaults()
    {
        string[] star = ["Mirror of Kalandra", "Mageblood", "Headhunter", "Hinekora's Lock"];
        string[] rest = ["Divine Orb", "Fracturing Orb", "Perfect Exalted Orb", "Perfect Chaos Orb", "Orb of Annulment", "Perfect Jeweller's Orb", "Greater Exalted Orb",
            "Greater Chaos Orb", "Chaos Orb", "Exalted Orb", "Orb of Chance", "Vaal Orb", "Perfect Regal Orb", "Greater Regal Orb", "Perfect Orb of Transmutation",
            "Perfect Orb of Augmentation", "Greater Orb of Transmutation", "Greater Orb of Augmentation", "Gemcutter's Prism", "Orb of Alchemy", "Artificer's Orb", "Glassblower's Bauble"];
        return [.. star.Select(n => new HideoutRewardRule { Name = n, Star = true }), .. rest.Select(n => new HideoutRewardRule { Name = n })];
    }
}
