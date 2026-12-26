using System.Text.Json;

namespace POE2Overlay.Core.Game;

/// <summary>How much an affix is wanted. <see cref="S"/> sells or carries a farm on its own, <see cref="A"/> is what you look for, <see cref="B"/> is fine next to one of those.</summary>
public enum AffixTier { None, B, A, S }

/// <summary>How bad a waystone affix is: a problem for some builds only, dangerous next to others like it, or one that most players skip.</summary>
public enum DangerLevel { Nuisance, Risky, Deadly }

/// <summary>A waystone affix to beware of. <paramref name="Mods"/> are the game's ids without the number at the end.</summary>
public sealed record MapDanger(string Id, string Name, DangerLevel Level, IReadOnlyList<string> Mods);

/// <summary>A summed waystone bonus to reach. Several names in <paramref name="Of"/> are added together.</summary>
public sealed record BonusGoal(IReadOnlyList<string> Of, int Min)
{
    public int Sum(IReadOnlyDictionary<string, int> bonuses) => Of.Sum(b => bonuses.GetValueOrDefault(b));
    public bool Met(IReadOnlyDictionary<string, int> bonuses) => Sum(bonuses) >= Min;
}

/// <summary>The tablet a farm wants: what it must have (affix and lowest roll, the first is the one to craft around) and how many of the extras make it good or great.
/// It is for <paramref name="Kinds"/> of tablets, or for all but <paramref name="Not"/>.</summary>
public sealed record TabletRecipe(IReadOnlyList<string> Kinds, IReadOnlyList<string> Not, IReadOnlyList<KeyValuePair<string, int>> Must, IReadOnlyList<KeyValuePair<string, int>> Extras, int Good, int Great, string Note)
{
    public bool For(string kind) => Kinds.Count > 0 ? Kinds.Contains(kind) : !Not.Contains(kind);
}

/// <summary>One way of farming: what its waystone needs, how it is played, and the tablets for it. Without <paramref name="Recipes"/> the tier lists judge them,
/// with the affixes it sees differently in <paramref name="Tablets"/>.</summary>
public sealed record MapFarm(string Id, string Name, IReadOnlyList<BonusGoal> Need, int Affixes, IReadOnlyDictionary<string, AffixTier> Tablets, IReadOnlyList<BonusGoal> Great,
    IReadOnlyList<TabletRecipe> Recipes, IReadOnlyList<string> Uniques, IReadOnlyList<string> Kinds, string How)
{
    /// <summary>How close a waystone is: 1 = just what it needs.</summary>
    public float Fit(IReadOnlyDictionary<string, int> bonuses, int affixes)
    {
        var fit = Affixes > 0 ? affixes / (float)Affixes : float.MaxValue;
        foreach (var g in Need) fit = MathF.Min(fit, g.Sum(bonuses) / (float)g.Min);
        return fit;
    }
}

/// <summary>The wanted affixes of tablets and waystones (<c>map_item_guide.json</c>, which explains its own format). Data only: <see cref="MapItemRater"/> applies it.</summary>
public sealed class MapItemGuide
{
    /// <summary>The bonuses a waystone sums on top of its text, in the order the guide shows them.</summary>
    public static readonly string[] Bonuses = ["Monster Effectiveness", "Monster Rarity", "Item Rarity", "Pack Size", "Waystone Drop Chance"];
    /// <summary>The list that holds for every kind of tablet.</summary>
    public const string AnyTablet = "Any";

    public required string Game { get; init; }
    public required string Checked { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, AffixTier>> Tablets { get; init; }
    public required IReadOnlyDictionary<string, int> MinRoll { get; init; }
    public required IReadOnlyList<MapFarm> Farms { get; init; }
    public required IReadOnlyList<BonusGoal> Sell { get; init; }
    /// <summary>How far above a farm's needs a waystone must be to be called good when no farm is picked.</summary>
    public required float StandOut { get; init; }
    public required IReadOnlyList<MapDanger> Dangers { get; init; }
    public required IReadOnlyDictionary<string, string> Names { get; init; }
    /// <summary>A tablet with fewer uses left has no buyers.</summary>
    public required int Uses { get; init; }
    /// <summary>Waystones below this tier are for climbing, not for farming.</summary>
    public required int FarmTier { get; init; }

    /// <summary>Does a recipe say what this kind of tablet should be? Then its tier list has no say.</summary>
    public bool HasRecipe(string kind) => Farms.Any(f => f.Recipes.Any(r => r.Kinds.Contains(kind)));
    public string Name(string mod) => Names.GetValueOrDefault(mod, mod);
    /// <summary>This many risky affixes on one waystone are as bad as a deadly one.</summary>
    public required int TooMany { get; init; }
    /// <summary>From this tier on a waystone is worth filling up to its last affix.</summary>
    public required int FullFromTier { get; init; }

    /// <summary>The dangers a player avoids until they say otherwise.</summary>
    public IEnumerable<string> UsualDangers => Dangers.Where(d => d.Level == DangerLevel.Deadly).Select(d => d.Id);

    /// <summary>The danger of a waystone affix; null for a harmless one.</summary>
    public MapDanger? Danger(string mod) { var family = Family(mod); return Dangers.FirstOrDefault(d => d.Mods.Contains(family)); }

    /// <summary>The id of an affix without its tier: "MapPlayerRecoveryRate3" is "MapPlayerRecoveryRate".</summary>
    public static string Family(string mod) => mod.TrimEnd('_').TrimEnd("0123456789".ToCharArray());

    public static MapItemGuide BuiltIn => Lazy.Value;
    private static readonly Lazy<MapItemGuide> Lazy = new(() =>
    {
        var asm = typeof(MapItemGuide).Assembly;
        using var s = new StreamReader(asm.GetManifestResourceStream(asm.GetManifestResourceNames().First(n => n.EndsWith("map_item_guide.json", StringComparison.Ordinal)))!);
        return Parse(s.ReadToEnd());
    });

    /// <summary>The farm with this id; null for none, which means "judge for all of them".</summary>
    public MapFarm? Farm(string? id) => Farms.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The tier of an affix on a kind of tablet ("Abyss"). The farm's opinion wins, then the kind's, then the one for all.</summary>
    public AffixTier Tier(string kind, string mod, int roll, MapFarm? farm)
    {
        if (!(farm?.Tablets.TryGetValue(mod, out var tier) ?? false) && !(Tablets.TryGetValue(kind, out var own) && own.TryGetValue(mod, out tier))) tier = Tablets[AnyTablet].GetValueOrDefault(mod);
        return tier > AffixTier.None && MinRoll.TryGetValue(mod, out var min) && Math.Abs(roll) < min ? tier - 1 : tier;
    }

    // ── reading the file ──
    private sealed record GoalJson(string[]? Of, int Min);
    private sealed record RecipeJson(string[]? Kinds, string[]? Not, Dictionary<string, int>? Must, Dictionary<string, int>? Extras, int Good, int? Great, string? Note);
    private sealed record FarmJson(string? Id, string? Name, GoalJson[]? Need, int Affixes, Dictionary<string, string[]?>? Tablets, GoalJson[]? Great, RecipeJson[]? Recipes, string[]? Uniques, string[]? Kinds, string? How);
    private sealed record GuideJson(string? Game, string? Checked, Dictionary<string, Dictionary<string, string[]?>?>? Tablets, Dictionary<string, int>? MinRoll, FarmJson[]? Farms, float? StandOut, GoalJson[]? Sell,
        DangerJson[]? Danger, int? TooMany, CraftJson? Craft, Dictionary<string, string>? Names, int? Uses, int? FarmTier);
    private sealed record DangerJson(string? Id, string? Name, string? Level, string[]? Mods);
    private sealed record CraftJson(int? FullFromTier);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Reads a guide. Throws <see cref="FormatException"/> with what is wrong in it: the file can be the player's own.</summary>
    public static MapItemGuide Parse(string json)
    {
        GuideJson j;
        try { j = JsonSerializer.Deserialize<GuideJson>(json, Options) ?? throw new FormatException("The file is empty."); }
        catch (JsonException ex) { throw new FormatException($"Line {ex.LineNumber + 1}: {ex.Message}", ex); }

        var tablets = (j.Tablets ?? []).ToDictionary(t => t.Key, t => Tiers(t.Value, t.Key), StringComparer.OrdinalIgnoreCase);
        if (!tablets.ContainsKey(AnyTablet)) throw new FormatException($"\"tablets\" needs a list named \"{AnyTablet}\".");
        var farms = (j.Farms ?? []).Select(f => f is { Id.Length: > 0, Name.Length: > 0 }
            ? new MapFarm(f.Id, f.Name, Goals(f.Need, f.Id), f.Affixes, Tiers(f.Tablets, f.Id), Goals(f.Great, f.Id), Recipes(f.Recipes, f.Id), f.Uniques ?? [], f.Kinds ?? [], f.How ?? "")
            : throw new FormatException("Every farm needs an \"id\" and a \"name\".")).ToList();
        foreach (var f in farms) if (f.Need.Count == 0 && f.Affixes <= 0) throw new FormatException($"The farm \"{f.Id}\" needs \"need\" or \"affixes\".");
        if (farms.GroupBy(f => f.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice) throw new FormatException($"Two farms are called \"{twice.Key}\".");
        return new MapItemGuide { Game = j.Game ?? "", Checked = j.Checked ?? "", Tablets = tablets, MinRoll = j.MinRoll ?? [], Farms = farms, StandOut = MathF.Max(1f, j.StandOut ?? 1f), Sell = Goals(j.Sell, "sell"),
            Dangers = Dangerous(j.Danger), TooMany = j.TooMany is > 0 and var many ? many : int.MaxValue, FullFromTier = j.Craft?.FullFromTier ?? 0,
            Names = j.Names ?? [], Uses = j.Uses ?? 0, FarmTier = j.FarmTier ?? 0 };
    }

    private static IReadOnlyList<TabletRecipe> Recipes(RecipeJson[]? list, string where) => (list ?? []).Select(r =>
    {
        if (r.Must is not { Count: > 0 }) throw new FormatException($"A recipe of \"{where}\" needs a \"must\".");
        if ((r.Kinds is { Length: > 0 }) == (r.Not is { Length: > 0 })) throw new FormatException($"A recipe of \"{where}\" needs \"kinds\" or \"not\", one of the two.");
        if (r.Good < 0 || r.Good > (r.Extras?.Count ?? 0)) throw new FormatException($"A recipe of \"{where}\" asks for more extras than it lists.");
        return new TabletRecipe(r.Kinds ?? [], r.Not ?? [], r.Must.ToList(), r.Extras?.ToList() ?? [], r.Good, r.Great ?? int.MaxValue, r.Note ?? "");
    }).ToList();

    private static IReadOnlyList<MapDanger> Dangerous(DangerJson[]? list)
    {
        var o = new List<MapDanger>();
        foreach (var d in list ?? [])
        {
            if (d is not { Id.Length: > 0, Name.Length: > 0, Mods.Length: > 0 }) throw new FormatException("Every danger needs an \"id\", a \"name\" and \"mods\".");
            if (d.Level is not { Length: > 0 } || char.IsDigit(d.Level[0]) || !Enum.TryParse<DangerLevel>(d.Level, true, out var level)) throw new FormatException($"\"{d.Level}\" in \"{d.Id}\" is not a level: use deadly, risky or nuisance.");
            if (o.Exists(x => x.Id == d.Id)) throw new FormatException($"Two dangers are called \"{d.Id}\".");
            o.Add(new MapDanger(d.Id, d.Name, level, d.Mods.Select(Family).ToList()));
        }
        return o;
    }

    private static IReadOnlyDictionary<string, AffixTier> Tiers(Dictionary<string, string[]?>? lists, string where)
    {
        var o = new Dictionary<string, AffixTier>(StringComparer.Ordinal);
        foreach (var (name, mods) in lists ?? [])
        {
            if (name.Length == 0 || char.IsDigit(name[0]) || !Enum.TryParse<AffixTier>(name, true, out var tier)) throw new FormatException($"\"{name}\" in \"{where}\" is not a tier: use S, A, B or none.");
            foreach (var m in mods ?? []) if (!o.TryAdd(m, tier)) throw new FormatException($"\"{m}\" is twice in \"{where}\".");
        }
        return o;
    }

    private static IReadOnlyList<BonusGoal> Goals(GoalJson[]? goals, string where) => (goals ?? []).Select(g =>
    {
        if (g.Of is not { Length: > 0 } || g.Min <= 0) throw new FormatException($"A goal of \"{where}\" needs \"of\" and a \"min\" above 0.");
        if (g.Of.FirstOrDefault(b => !Bonuses.Contains(b)) is { } odd) throw new FormatException($"\"{odd}\" in \"{where}\" is not a waystone bonus: {string.Join(", ", Bonuses)}.");
        return new BonusGoal(g.Of, g.Min);
    }).ToList();
}
