namespace POE2Overlay.Core.Game;

/// <summary>What an item is good for. <see cref="Valuable"/> = others pay for it, so check the price before using it.</summary>
public enum MapItemGrade { Poor, Filler, Good, Valuable }

/// <summary>The mark of an item: finish it with orbs, use it, check its price, or beware of it.</summary>
public enum MapItemMark { None, Craft, Use, Sell, Danger }

/// <summary>What the player wants: the farm (null = tell what each item is good for), the dangers their build can't run (null = the usual ones)
/// and how many affixes their Atlas passives allow on a tablet.</summary>
public sealed record MapItemWants(MapFarm? Farm = null, IReadOnlyCollection<string>? Avoid = null, int TabletAffixes = MapItemRater.FullTablet);

/// <summary>One affix: its lines as the game writes them, how much it is wanted, and a short note (the bonus it pays, or the farm it is for).
/// <paramref name="Bad"/> = the player can't or shouldn't run it.</summary>
public sealed record AffixRow(AffixTier Tier, IReadOnlyList<string> Lines, string Note, bool Bad = false)
{
    public string Text => string.Join(", ", Lines);
}

/// <summary>One summed bonus of a waystone. <paramref name="Need"/> = what the farm asks of it alone (0 = nothing).</summary>
public sealed record BonusRow(string Name, int Value, int Need, bool Wanted, bool Met);

/// <summary>The verdict on a tablet or a waystone. <paramref name="Next"/> = the orb to use on it, empty when there is none.</summary>
public sealed record MapItemRating(bool Tablet, string Title, MapItemGrade Grade, MapItemMark Mark, string Verdict, string Detail, string Next, IReadOnlyList<BonusRow> Bonuses, IReadOnlyList<AffixRow> Affixes);

/// <summary>Judges tablets and waystones by the <see cref="MapItemGuide"/>. Pure logic; <see cref="MapItemCrafting"/> tells which orb is next.
/// A tablet is worth what the recipes of the farms say (<see cref="TabletFit"/>). A waystone's affixes all make the map harder and pay a fixed bonus for it, the same at every tier: it is worth the sum of
/// them, as long as none is one the player can't run. Nothing is recommended before it is finished: with six affixes a waystone opens all three tablet slots.</summary>
public static class MapItemRater
{
    /// <summary>The affixes a rare tablet or waystone holds before corruption.</summary>
    public const int FullTablet = 4, FullWaystone = 6;
    private const int TopTier = 15;
    private const string DropChance = "Waystone Drop Chance";
    private const string TabletPath = "Metadata/Items/TowerAugment/", WaystonePath = "Metadata/Items/Maps/MapKeyTier";

    public static bool IsMapItem(string metadata) => metadata.StartsWith(TabletPath, StringComparison.Ordinal) || metadata.StartsWith(WaystonePath, StringComparison.Ordinal);

    /// <summary>Null when there is nothing to judge: another item, or a unique no farm is built on.</summary>
    public static MapItemRating? Rate(ItemFacts item, MapItemGuide guide, MapItemWants? wants = null)
    {
        if (!IsMapItem(item.Metadata) || item.Rarity is not (Poe2Live.Rarity.Normal or Poe2Live.Rarity.Magic or Poe2Live.Rarity.Rare or Poe2Live.Rarity.Unique)) return null;
        wants ??= new MapItemWants();
        var tablet = item.Metadata.StartsWith(TabletPath, StringComparison.Ordinal);
        var tier = !tablet && int.TryParse(item.Metadata.AsSpan(WaystonePath.Length), out var t) ? t : 0;
        var title = !tablet ? tier > 0 ? $"Waystone (Tier {tier})" : "Waystone" : ItemTables.Shared.Bases.TryGetValue(item.Metadata, out var b) ? b.Name : item.BaseName;
        if (item.Rarity == Poe2Live.Rarity.Unique) return tablet && item.Identified ? RateUnique(item, title, guide, wants.Farm) : null;
        MapItemRating Plain(string verdict, CraftStep? step) => new(tablet, title, MapItemGrade.Poor, MapItemMark.None, verdict, step?.Why ?? "", step?.Next ?? "", [], []);
        if (!item.Identified) return Plain("Not identified", MapItemCrafting.Identify);

        var mods = item.Mods.Where(m => m.Kind == 'x').ToList();
        var full = tablet ? Math.Clamp(wants.TabletAffixes, 2, FullTablet) : Math.Max(wants.Farm?.Affixes ?? 0, tier >= guide.FullFromTier ? FullWaystone : MapItemCrafting.Alchemy);
        if (mods.Count > 0) return tablet ? RateTablet(item, title, mods, full, guide, wants.Farm) : RateWaystone(item, title, tier, mods, full, guide, wants);
        // Rare or magic and still no affix: they could not be read. Say nothing rather than something wrong.
        if (item.Rarity != Poe2Live.Rarity.Normal) return null;
        if (item.Corrupted) return Plain("Corrupted without affixes", null);
        return Plain("No affixes yet", tablet ? MapItemCrafting.Tablet(item.Rarity, 0, full, false, false) : MapItemCrafting.Waystone(item.Rarity, 0, full, 0, []));
    }

    /// <summary>A tablet is good when it completes a farm's recipe. Kinds that no recipe covers yet go by their tier list.</summary>
    private static MapItemRating RateTablet(ItemFacts item, string title, List<ItemModFact> mods, int full, MapItemGuide guide, MapFarm? farm)
    {
        var kind = title.Replace(" Tablet", "", StringComparison.Ordinal); var open = mods.Count < full && !item.Corrupted;
        var farms = farm is null ? guide.Farms : [farm];
        var fits = farms.SelectMany(f => f.Recipes.Where(r => r.For(kind)).Select(r => new TabletFit(f, r, mods, full, open))).ToList();
        var best = fits.OrderByDescending(f => f.Good).ThenByDescending(f => f.Great).ThenByDescending(f => f.Promising).ThenBy(f => f.Short).FirstOrDefault();

        if (farm != null && best is null && (farm.Recipes.Count > 0 || (farm.Kinds.Count > 0 && !farm.Kinds.Contains(kind))))
            return new MapItemRating(true, title, MapItemGrade.Poor, MapItemMark.None, $"Not for {farm.Name}", "Another kind of tablet", "", [], Rows(mods, _ => AffixTier.None, guide, null));
        var ready = best is { Good: true } or { Promising: true };
        return best != null && (ready || farm?.Recipes.Count > 0 || guide.HasRecipe(kind)) ? ByRecipe(item, title, mods, full, guide, farm, fits, best) : ByTiers(item, title, kind, mods, full, guide, farm);
    }

    private static MapItemRating ByRecipe(ItemFacts item, string title, List<ItemModFact> mods, int full, MapItemGuide guide, MapFarm? farm, List<TabletFit> fits, TabletFit best)
    {
        var rows = Rows(mods, best.Tier, guide, farm); var useful = rows.Any(r => r.Tier > AffixTier.None); var detail = new List<string>();
        if (mods.Count < full && !item.Corrupted)
        {
            var keep = best.Promising;
            var why = best.Good ? $"Already good for {best.Farm.Name}" : $"On its way to {best.Farm.Name}: it needs {(best.Missing.Count > 0 ? guide.Name(best.Missing[0].Key) : $"{(best.Short > 1 ? $"{best.Short} of " : "")}{best.Wants(guide)}")}";
            var step = MapItemCrafting.Tablet(item.Rarity, mods.Count, full, keep, useful, why);
            return new MapItemRating(true, title, useful ? MapItemGrade.Filler : MapItemGrade.Poor, step.Keep ? MapItemMark.Craft : MapItemMark.None, Unfinished(mods.Count, full), step.Why, step.Next, [], rows);
        }
        if (!best.Good)
        {
            var lacks = $"{best.Farm.Name}: {best.Lacks(guide)}";
            if (best.Missing.Count == 0) detail.Add($"It could use {best.Wants(guide)}");
            if (farm is null) detail.Insert(0, $"Closest to {lacks}");
            return new MapItemRating(true, title, best.Missing.Count == 0 ? MapItemGrade.Filler : MapItemGrade.Poor, MapItemMark.None, farm is null ? "Not good enough for any farm" : $"Not for {lacks}", Sentences(detail), "", [], rows);
        }
        var grade = best.Great ? MapItemGrade.Valuable : MapItemGrade.Good;
        if (mods.Count < full) { grade = Below(grade, grade); detail.Add(Stuck(mods.Count, full)); }
        detail.Add(best.Recipe.Note.Length > 0 ? best.Recipe.Note : best.Farm.How);
        if (fits.Where(f => f.Good && f.Farm != best.Farm).Select(f => f.Farm.Name).Distinct().ToList() is { Count: > 0 } also) detail.Add($"Also good for {string.Join(", ", also)}");
        return Finished(item, title, grade, $"{(best.Great ? "Great" : "Good")} for {best.Farm.Name}", detail, rows, guide);
    }

    /// <summary>An S counts 3, an A 2 and a B 1. A full tablet needs one more than it has affixes to be good, and two more to be great: most of it has to be useful.</summary>
    private static MapItemRating ByTiers(ItemFacts item, string title, string kind, List<ItemModFact> mods, int full, MapItemGuide guide, MapFarm? farm)
    {
        // Which of the farms for this kind it suits best. Some see its affixes differently.
        List<AffixRow> Look(MapFarm? f) => Rows(mods, m => guide.Tier(kind, m.Id, m.Values.Count > 0 ? m.Values[0] : 0, f), guide, f);
        var (aim, rows) = (farm is null ? guide.Farms.Where(f => f.Recipes.Count == 0 && f.Kinds.Contains(kind)).Select(f => ((MapFarm?)f, Look(f))).DefaultIfEmpty((null, Look(null))) : [(farm, Look(farm))])
            .OrderByDescending(x => Points(x.Item2)).First();
        var points = Points(rows); var use = aim?.Name ?? "any farm"; var detail = new List<string>();
        if (mods.Count < full && !item.Corrupted)
        {
            var keep = rows.Any(r => r.Tier == AffixTier.S) || (item.Rarity == Poe2Live.Rarity.Magic ? mods.Count > 1 && points > 2 && rows.All(r => r.Tier > AffixTier.None) : points >= full);
            var step = MapItemCrafting.Tablet(item.Rarity, mods.Count, full, keep, points > 0, $"Good start for {use}");
            return new MapItemRating(true, title, points > 0 ? MapItemGrade.Filler : MapItemGrade.Poor, step.Keep ? MapItemMark.Craft : MapItemMark.None, Unfinished(mods.Count, full), step.Why, step.Next, [], rows);
        }
        var grade = points > full + 1 ? MapItemGrade.Valuable : points > full ? MapItemGrade.Good : points > 1 ? MapItemGrade.Filler : MapItemGrade.Poor;
        var wasted = rows.Count(r => r.Tier == AffixTier.None);
        var verdict = grade switch { MapItemGrade.Valuable => $"Great for {use}", MapItemGrade.Good => $"Good for {use}", MapItemGrade.Filler => $"Not good enough for {use}", _ => $"Nothing you want for {use}" };
        if (mods.Count < full) { grade = Below(grade, grade); detail.Add(Stuck(mods.Count, full)); }
        if (wasted > 0 && grade > MapItemGrade.Poor) detail.Add($"{wasted} of {rows.Count} affixes add{(wasted == 1 ? "s" : "")} little");
        return Finished(item, title, grade, verdict, detail, rows, guide);
    }
    private static int Points(IEnumerable<AffixRow> rows) => rows.Sum(r => (int)r.Tier);

    /// <summary>A finished tablet. Buyers want all its uses, so one that was used is never worth a star.</summary>
    private static MapItemRating Finished(ItemFacts item, string title, MapItemGrade grade, string verdict, List<string> detail, List<AffixRow> rows, MapItemGuide guide)
    {
        var uses = item.Mods.FirstOrDefault(m => m.Kind == 'i' && m.Id.StartsWith("TowerAdd", StringComparison.Ordinal)) is { Values.Count: > 0 } i ? i.Values[0] : guide.Uses;
        if (uses < guide.Uses) { detail.Insert(0, $"{uses} use{(uses == 1 ? "" : "s")} left"); if (grade == MapItemGrade.Valuable) grade = MapItemGrade.Good; }
        else if (grade == MapItemGrade.Valuable) detail.Insert(0, "Check its price before you use it");
        return new MapItemRating(true, title, grade, Marked(grade), verdict, Sentences(detail), "", [], rows);
    }

    private static List<AffixRow> Rows(List<ItemModFact> mods, Func<ItemModFact, AffixTier> tierOf, MapItemGuide guide, MapFarm? farm) => mods.Select(m =>
    {
        var tier = tierOf(m);
        // Not wanted here, but some farm lives off it: say which.
        var note = tier == AffixTier.None && farm is null ? string.Join(", ", guide.Farms.Where(f => f.Tablets.GetValueOrDefault(m.Id) >= AffixTier.A).Select(f => f.Name)) : "";
        return new AffixRow(tier, Text(ItemText.Describe(m).Lines, m.Id), note.Length > 0 ? "for " + note : "");
    }).ToList();

    /// <summary>A unique tablet that a farm is built on. The others are not judged.</summary>
    private static MapItemRating? RateUnique(ItemFacts item, string title, MapItemGuide guide, MapFarm? farm)
    {
        var farms = guide.Farms.Where(f => item.Mods.Any(m => f.Uniques.Contains(m.Id))).ToList();
        if (farms.Count == 0) return null;
        if (farm != null && !farms.Contains(farm)) return new MapItemRating(true, title, MapItemGrade.Poor, MapItemMark.None, $"Not for {farm.Name}", $"It is for {string.Join(", ", farms.Select(f => f.Name))}", "", [], []);
        return new MapItemRating(true, title, MapItemGrade.Good, MapItemMark.Use, $"The heart of {(farm ?? farms[0]).Name}", $"Its rolls don't matter. {(farm ?? farms[0]).How}", "", [], []);
    }

    private static MapItemRating RateWaystone(ItemFacts item, string title, int tier, List<ItemModFact> mods, int full, MapItemGuide guide, MapItemWants wants)
    {
        var farm = wants.Farm; var n = mods.Count;
        var sums = new Dictionary<string, int>(); var parts = new List<(IReadOnlyList<string> Lines, IReadOnlyDictionary<string, int> Pays, MapDanger? Danger)>();
        foreach (var m in mods)
        {
            var (lines, pays) = ItemText.Describe(m);
            foreach (var (k, v) in pays) sums[k] = sums.GetValueOrDefault(k) + v;
            parts.Add((Text(lines, m.Id), pays, guide.Danger(m.Id)));
        }

        // What the player can't run, and hard hits that are only bad together. Someone who avoids nothing runs those too.
        var avoid = wants.Avoid ?? guide.UsualDangers.ToList();
        var deadly = parts.Where(p => p.Danger != null && avoid.Contains(p.Danger.Id)).Select(p => p.Danger!).ToList();
        var risky = avoid.Count == 0 ? [] : parts.Where(p => p.Danger is { Level: DangerLevel.Risky } d && !deadly.Contains(d)).Select(p => p.Danger!).ToList();
        if (risky.Count < guide.TooMany) risky.Clear();
        var bad = deadly.Concat(risky).ToHashSet(); var dangers = deadly.Count + (risky.Count > 0 ? 1 : 0);

        var byFit = guide.Farms.Where(f => f.Need.Count > 0).Select(f => (Farm: f, Fit: f.Fit(sums, n))).OrderByDescending(x => x.Fit).ToList();
        var top = tier >= guide.FarmTier;
        var good = byFit.Where(x => x.Fit >= 1f).Select(x => x.Farm).ToList();
        bool Great(MapFarm f) => f.Great.Count > 0 ? f.Great.All(g => g.Met(sums)) : f.Fit(sums, n) >= guide.StandOut;
        var great = byFit.Where(x => top && x.Fit >= 1f && Great(x.Farm)).Select(x => x.Farm).ToList();
        var anyway = guide.Farms.Where(f => f.Need.Count == 0 && f.Fit(sums, n) >= 1f).ToList();     // only asks for affixes, whatever they pay
        var sells = tier >= TopTier ? guide.Sell.FirstOrDefault(g => g.Met(sums)) : null;
        var fits = farm is null ? great.Count > 0 : farm.Fit(sums, n) >= 1f && (top || farm.Need.Count == 0);
        var grade = sells != null ? MapItemGrade.Valuable : fits ? MapItemGrade.Good : farm is null && good.Count + anyway.Count > 0 ? MapItemGrade.Filler : MapItemGrade.Poor;

        // Not finished: what it is now matters less than what it can become.
        var open = !item.Corrupted && n < full; var magic = item.Rarity == Poe2Live.Rarity.Magic;
        // With no farm picked the start must lead to a waystone that stands out.
        IReadOnlyList<BonusGoal> Goals(MapFarm f) => farm is null && f.Great.Count > 0 ? f.Great : f.Need;
        float Bar(MapFarm f) => (farm is null && f.Great.Count == 0 ? guide.StandOut : 1f) * (!magic ? 1f : farm is null ? 0.8f : 0f);
        IEnumerable<MapFarm> candidates = !open ? [] : farm != null ? [farm] : guide.Farms.Where(f => f.Need.Count > 0).OrderByDescending(f => MapItemCrafting.Expected(Goals(f), sums, n, full) / Bar(f));
        var promising = candidates.Where(f => (top || f.Need.Count == 0) && MapItemCrafting.Promising(Goals(f), sums, n, full, magic, Bar(f))).ToList();
        var step = open ? MapItemCrafting.Waystone(item.Rarity, n, full, dangers, promising) : dangers > 0 && !item.Corrupted ? MapItemCrafting.Swap(n, dangers, grade >= MapItemGrade.Good) : null;
        if (item.Corrupted && n < full) grade = Below(grade, grade);

        static string Names(IEnumerable<MapFarm> farms) => string.Join(", ", farms.Take(2).Select(f => f.Name));
        var aim = farm ?? (open ? promising.FirstOrDefault() : null) ?? good.FirstOrDefault() ?? byFit.FirstOrDefault().Farm;     // whose needs the rows below are about
        var purpose = !top && farm?.Need.Count != 0 ? $"For climbing: farms want tier {guide.FarmTier}"
            : farm != null ? fits ? $"{(Great(farm) ? "Great" : "Good")} for {farm.Name}" : $"Not for {farm.Name}: {Missing(farm, sums, n)}"
            : great.Count > 0 ? $"Good for {Names(great)}" : good.Count > 0 ? $"Fine for {Names(good)}" : anyway.Count > 0 ? $"Fine for {Names(anyway)}"
            : aim is null ? "Nothing stands out" : $"Closest to {aim.Name}: {Missing(aim, sums, n)}";
        var detail = new List<string>(); string verdict; MapItemMark mark;
        if (dangers > 0)
        {
            verdict = "Dangerous: " + string.Join(", ", deadly.Select(d => d.Name).Concat(risky.Count > 0 ? [$"{risky.Count} affixes that make monsters hit harder"] : []));
            mark = grade >= MapItemGrade.Good && !(open && magic) ? MapItemMark.Danger : MapItemMark.None;      // it warns of one that looks good; a magic one starts over anyway
            if (!open && grade >= MapItemGrade.Good) detail.Add(fits ? "Otherwise " + char.ToLowerInvariant(purpose[0]) + purpose[1..] : "Otherwise good");
            grade = grade >= MapItemGrade.Good ? MapItemGrade.Filler : MapItemGrade.Poor;
        }
        else if (open) { verdict = Unfinished(n, full); mark = step!.Keep ? MapItemMark.Craft : MapItemMark.None; grade = Below(grade, MapItemGrade.Good); }
        else
        {
            verdict = purpose; mark = Marked(grade);
            if (farm != null && !fits && good.Count > 0) detail.Add($"Good for {Names(good)}");
            if (item.Corrupted && n < full) detail.Add(Stuck(n, full) + (n < FullWaystone ? $", so {(n > 2 ? "two tablets" : "one tablet")} at most" : ""));
        }
        if (step is { Why.Length: > 0 }) detail.Add(step.Why);
        if (sells != null && (mark == MapItemMark.Sell || open)) detail.Add($"{string.Join(" + ", sells.Of)} {sells.Sum(sums)} sells: check its price");

        var wanted = (aim?.Need ?? []).SelectMany(g => g.Of).ToHashSet();
        var rows = MapItemGuide.Bonuses.Where(b => sums.ContainsKey(b) || wanted.Contains(b)).Select(b =>
        {
            var goal = aim?.Need.FirstOrDefault(g => g.Of.Contains(b));
            return new BonusRow(b, sums.GetValueOrDefault(b), goal is { Of.Count: 1 } ? goal.Min : 0, goal != null, goal != null && goal.Met(sums));
        }).ToList();
        foreach (var g in aim?.Need.Where(g => g.Of.Count > 1) ?? []) rows.Add(new BonusRow("Together", g.Sum(sums), g.Min, true, g.Met(sums)));
        // No affix of a waystone is good in itself, so none gets a check: only the sums do.
        var affixes = parts.Select(p => new AffixRow(AffixTier.None, p.Lines,
            string.Join(", ", MapItemGuide.Bonuses.Where(b => b != DropChance && p.Pays.ContainsKey(b)).Select(b => $"+{p.Pays[b]} {b}")), p.Danger != null && bad.Contains(p.Danger))).ToList();
        return new MapItemRating(false, title, grade, mark, verdict, Sentences(detail), step?.Next ?? "", rows, affixes);
    }

    private static MapItemMark Marked(MapItemGrade grade) => grade switch { MapItemGrade.Valuable => MapItemMark.Sell, MapItemGrade.Good => MapItemMark.Use, _ => MapItemMark.None };
    /// <summary>One step under <paramref name="limit"/> at most.</summary>
    private static MapItemGrade Below(MapItemGrade grade, MapItemGrade limit) => (MapItemGrade)Math.Max(0, Math.Min((int)grade, (int)limit - 1));
    private static string Unfinished(int affixes, int full) => $"Not finished: {affixes} of {full} affixes";
    private static string Stuck(int affixes, int full) => $"Corrupted with {affixes} of {full} affixes";
    private static string Sentences(IEnumerable<string> parts) => string.Join(". ", parts.Where(p => p.Length > 0));

    private static string Missing(MapFarm f, IReadOnlyDictionary<string, int> sums, int affixes)
    {
        if (f.Affixes > affixes) return $"{affixes} of {f.Affixes} affixes";
        var worst = f.Need.OrderBy(g => g.Sum(sums) / (float)g.Min).First();
        return $"{worst.Sum(sums)} of {worst.Min} {string.Join(" + ", worst.Of)}";
    }

    private static IReadOnlyList<string> Text(IReadOnlyList<string> lines, string id) => lines.Count > 0 ? lines : [id];
}
