using POE2Overlay.Core.Game;
using Xunit;

namespace POE2Overlay.Tests;

/// <summary>The waystone and tablet guide: the list itself (every id must exist and be able to roll there) and the verdicts it leads to.</summary>
public sealed class MapItemGuideTests
{
    private static readonly MapItemGuide Guide = MapItemGuide.BuiltIn;
    private static readonly ItemTables Tables = ItemTables.Shared;
    private const string Tower = "Metadata/Items/TowerAugment/";

    private static ItemModFact Mod(string id, params int[] values)
        => new('x', id, values.Length > 0 ? values : Tables.Mods[id].Ranges.Select(r => r.Max).ToArray());
    private static ItemFacts Item(string metadata, IReadOnlyList<ItemModFact> mods, Poe2Live.Rarity rarity = Poe2Live.Rarity.Rare, bool identified = true, bool corrupted = false)
        => new(metadata, "", rarity, null, identified, 80, 0, 0, corrupted, 0, [], mods);
    private static ItemFacts Tablet(string kind, params ItemModFact[] mods) => Item(Tables.Bases.Single(b => b.Key.StartsWith(Tower, StringComparison.Ordinal) && b.Value.Name == kind + " Tablet").Key, mods, mods.Length > 2 ? Poe2Live.Rarity.Rare : Poe2Live.Rarity.Magic);
    private static ItemFacts Waystone(int tier, params string[] mods) => Item($"Metadata/Items/Maps/MapKeyTier{tier}", mods.Select(m => Mod(m)).ToList());
    private static ItemFacts Magic(params string[] mods) => Waystone(15, mods) with { Rarity = Poe2Live.Rarity.Magic };
    private static MapItemRating Rate(ItemFacts item, string? farm = null, string[]? avoid = null, int tabletAffixes = 4) => MapItemRater.Rate(item, Guide, new MapItemWants(Guide.Farm(farm), avoid, tabletAffixes))!;

    // Real affixes. Fire 16, bleeding 13, stun 13, burning ground 15, threshold 13 pay Monster Effectiveness; life 23, armour break 19 and armoured 18 Monster Rarity.
    private const string Fire = "MapMonsterDamageAsFire3", Bleeding = "MapMonsterBleeding3", Stun = "MapMonsterStunBuildup3", Life = "MapMonsterLifeIncrease3", Break = "MapMonsterArmourBreak3";
    private const string Burning = "MapSpreadBurningGround3", Threshold = "MapMonsterStunAilmentThreshold3", Armoured = "MapMonsterArmoured1", Enfeeble = "MapPlayerEnfeeble1", Evasive = "MapMonsterEvasive1";
    private const string Recovery = "MapPlayerRecoveryRate3", MaxRes = "MapPlayerMaximumResists3";
    /// <summary>Full and safe: 31 effectiveness, 60 monster rarity, 6 pack size, 80 drop chance.</summary>
    private static readonly string[] Full = [Fire, Life, Break, Burning, Armoured, Evasive];

    private static ItemTables.Base TabletBase(string kind) => Tables.Bases.Single(b => b.Key.StartsWith(Tower, StringComparison.Ordinal) && b.Value.Name == kind + " Tablet").Value;

    private static readonly string[] OwnLists = Guide.Tablets.Keys.Where(k => k != MapItemGuide.AnyTablet).ToArray();
    public static TheoryData<string> Kinds => new(OwnLists);

    [Fact]
    public void The_control_panel_offers_every_farm()
    {
        var asm = typeof(POE2Overlay.App.PanelLayout).Assembly;
        using var r = new StreamReader(asm.GetManifestResourceStream("panel/settings.js")!); var js = r.ReadToEnd();
        var row = js[js.IndexOf("'mapItems.farm'", StringComparison.Ordinal)..]; row = row[..row.IndexOf("]] }", StringComparison.Ordinal)];
        Assert.Equal(Guide.Farms.Select(f => (f.Id, f.Name)), System.Text.RegularExpressions.Regex.Matches(row, @"\['([a-z-]+)', '([^']+)'").Select(m => (m.Groups[1].Value, m.Groups[2].Value)));
    }

    [Fact]
    public void Every_kind_of_tablet_has_its_list_or_a_recipe()
        => Assert.Equal(Tables.Bases.Where(b => b.Key.StartsWith(Tower, StringComparison.Ordinal)).Select(b => b.Value.Name.Replace(" Tablet", "")).Distinct().Order(),
            OwnLists.Append("Abyss").Order());

    [Theory, MemberData(nameof(Kinds))]
    public void Every_listed_affix_can_be_on_that_tablet(string kind)
    {
        foreach (var id in Guide.Tablets[kind].Keys.Concat(Guide.Tablets[MapItemGuide.AnyTablet].Keys))
            Assert.True(Tables.Mods.TryGetValue(id, out var m) && Tables.CanRoll(m, TabletBase(kind)), $"{id} can't be on a {kind} Tablet");
    }

    [Fact]
    public void Every_affix_of_a_farm_and_every_minimum_roll_exist()
    {
        foreach (var id in Guide.Farms.SelectMany(f => f.Tablets.Keys))
            Assert.True(Tables.Mods.TryGetValue(id, out var m) && OwnLists.Any(k => Tables.CanRoll(m, TabletBase(k))), $"{id} is on no tablet");
        foreach (var (id, min) in Guide.MinRoll)
        {
            var (a, b) = Tables.Mods[id].Ranges[0];
            Assert.InRange(min, Math.Min(Math.Abs(a), Math.Abs(b)) + 1, Math.Max(Math.Abs(a), Math.Abs(b)));      // else it does nothing, or nothing reaches it
        }
    }

    [Fact]
    public void Every_affix_of_the_guide_has_a_text()
    {
        foreach (var id in Guide.Tablets.Values.SelectMany(t => t.Keys).Concat(Guide.Farms.SelectMany(f => f.Tablets.Keys)).Distinct())
            Assert.True(ItemText.Describe(Mod(id)).Lines.Count > 0, $"{id} has no text");
    }

    /// <summary>Three prefixes and three suffixes, each the best for it: a goal nothing can reach would never show a check.</summary>
    [Fact]
    public void Every_farm_can_be_reached_by_a_waystone_of_six_affixes()
    {
        var pool = Tables.Mods.Where(m => m.Key.StartsWith("Map", StringComparison.Ordinal) && m.Value.Gen is 'p' or 's' && Tables.CanRoll(m.Value, Tables.Bases["Metadata/Items/Maps/MapKeyTier15"]))
            .Select(m => (m.Value.Gen, Pays: ItemText.Describe(Mod(m.Key)).Bonuses)).Where(m => m.Pays.Count > 0).ToList();
        Assert.True(pool.Count > 20);
        foreach (var goal in Guide.Farms.SelectMany(f => f.Need))
            Assert.True(pool.GroupBy(m => m.Gen).Sum(g => g.Select(m => goal.Sum(m.Pays)).OrderDescending().Take(3).Sum()) >= goal.Min, $"{string.Join("+", goal.Of)} {goal.Min}");
    }

    [Fact]
    public void A_tablet_with_the_extra_map_modifier_is_worth_finishing_on_its_own()
    {
        var r = Rate(Tablet("Breach", Mod("TowerMapAdditionalModifier"), Mod("TowerDroppedGoldIncrease1")));
        Assert.Equal(MapItemMark.Craft, r.Mark);          // worth finishing first
        Assert.Equal([AffixTier.S, AffixTier.None], r.Affixes.Select(a => a.Tier));
        Assert.Equal("for Gold", r.Affixes[1].Note);      // not wanted in general, but somebody lives off it
    }

    [Fact]
    public void A_low_roll_counts_one_tier_less()
    {
        Assert.Equal(AffixTier.S, Guide.Tier("Breach", "TowerBreachAdditionalRares", 2, null));
        Assert.Equal(AffixTier.A, Guide.Tier("Breach", "TowerBreachAdditionalRares", 1, null));
        Assert.Equal(AffixTier.A, Guide.Tier("Ritual", "TowerRitualRerollCostIncrease", -25, null));      // "reduced" is negative in the game's data
    }

    [Fact]
    public void The_kind_of_tablet_and_the_farm_change_what_is_wanted()
    {
        Assert.Equal(AffixTier.B, Guide.Tier("Delirium", "TowerAdditionalExile1", 1, null));
        Assert.Equal(AffixTier.None, Guide.Tier("Ritual", "TowerMonsterRarityIncrease1", 20, null));
        Assert.Equal("Not for Ritual", Rate(DepthsTablet(18), "ritual").Verdict);
        Assert.Equal("Not for Abyss Depths", Rate(Tablet("Ritual", Mod("TowerRitualAdditionalReroll")), "abyss").Verdict);
    }

    // ── recipes ──

    private static ItemModFact Uses(string kind, int left) => new('i', $"TowerAdd{kind}ToMapsImplicit", [left]);
    private static ItemFacts DepthsTablet(int roll, params string[] extras) => Tablet("Abyss",
        [Uses("Abyss", 10), Mod("TowerAbyssDepthsChance", roll, 0), .. (extras.Length > 0 ? extras : ["TowerAbyssRareMonsterIncrease", "TowerMonsterRarityIncrease1", "TowerExperienceGainIncrease1"]).Select(e => Mod(e))]);

    [Fact]
    public void The_abyss_tablet_of_the_video_is_good_and_says_what_it_is_for()
    {
        var r = Rate(DepthsTablet(18));
        Assert.Equal((MapItemGrade.Good, MapItemMark.Use, "Good for Abyss Depths"), (r.Grade, r.Mark, r.Verdict));
        Assert.Contains("3 Abyss tablets", r.Detail);
        Assert.Equal([AffixTier.S, AffixTier.A, AffixTier.A, AffixTier.None], r.Affixes.Select(a => a.Tier));

        var three = Rate(DepthsTablet(16, "TowerAbyssRareMonsterIncrease", "TowerMonsterEffectiveness1", "TowerMonsterRarityIncrease1"));
        Assert.Equal((MapItemGrade.Valuable, MapItemMark.Sell, "Great for Abyss Depths"), (three.Grade, three.Mark, three.Verdict));
    }

    [Fact]
    public void Without_its_must_have_or_its_extras_a_tablet_gets_no_mark()
    {
        var low = Rate(DepthsTablet(15), "abyss");
        Assert.Equal((MapItemMark.None, "Not for Abyss Depths: only 15 on Abyssal Depths, needs 16"), (low.Mark, low.Verdict));
        var one = Rate(DepthsTablet(20, "TowerAbyssRareMonsterIncrease", "TowerExperienceGainIncrease1", "TowerDroppedGoldIncrease1"), "abyss");
        Assert.Equal((MapItemMark.None, "Not for Abyss Depths: 1 of 2 extras"), (one.Mark, one.Verdict));
        // Seen live on 2026-12-25: got a check from the old tier list.
        var none = Rate(Tablet("Abyss", Mod("TowerMonsterRarityIncrease1"), Mod("TowerAbyssIncreasedRewards"), Mod("TowerAdditionalEssenceChance"), Mod("TowerExperienceGainIncrease1")));
        Assert.Equal((MapItemMark.None, "Not good enough for any farm"), (none.Mark, none.Verdict));
    }

    [Fact]
    public void A_used_tablet_is_for_using_not_for_selling()
    {
        var great = DepthsTablet(20, "TowerAbyssRareMonsterIncrease", "TowerMonsterEffectiveness1", "TowerRarePackIncrease1");
        var used = Rate(great with { Mods = [Uses("Abyss", 4), .. great.Mods.Skip(1)] });
        Assert.Equal((MapItemMark.Use, true), (used.Mark, used.Detail.StartsWith("4 uses left", StringComparison.Ordinal)));
    }

    [Fact]
    public void Delirium_cities_want_the_unique_tablet_and_three_that_are_not_abyss()
    {
        var unique = Item(Tower + "AbyssAugment", [Uses("Abyss", 1), Mod("UniqueMapAbyssOverrun", 15)], Poe2Live.Rarity.Unique);
        Assert.Equal("The heart of Abyss in Delirium cities", Rate(unique, "abyss-delirium").Verdict);
        Assert.Equal(MapItemMark.Use, Rate(unique).Mark);
        Assert.Equal(MapItemMark.None, Rate(unique, "ritual").Mark);
        ItemModFact[] pair = [Mod("TowerMapAdditionalModifier"), Mod("TowerRarePackIncrease1"), Mod("TowerDroppedGoldIncrease1"), Mod("TowerExperienceGainIncrease1")];
        Assert.Equal("Good for Abyss in Delirium cities", Rate(Tablet("Breach", pair), "abyss-delirium").Verdict);
        Assert.Equal("Not for Abyss in Delirium cities", Rate(Tablet("Abyss", pair), "abyss-delirium").Verdict);
    }

    [Fact]
    public void Only_a_start_with_the_must_have_is_worth_more_orbs()
    {
        var start = Rate(Tablet("Abyss", Mod("TowerAbyssDepthsChance", 18, 0), Mod("TowerMonsterRarityIncrease1")), "abyss");
        Assert.Equal((MapItemMark.Craft, true), (start.Mark, start.Next.StartsWith("Regal Orb", StringComparison.Ordinal)));
        Assert.Equal("Orb of Alchemy", Rate(Tablet("Abyss", Mod("TowerAbyssDepthsChance", 12, 0), Mod("TowerMonsterRarityIncrease1")), "abyss").Next);
        Assert.Equal("Orb of Alchemy", Rate(Tablet("Abyss", Mod("TowerExperienceGainIncrease1"), Mod("TowerMonsterRarityIncrease1")), "abyss").Next);
    }

    /// <summary>Two prefixes and two suffixes at most: a recipe that asks for three of a side could never be completed.</summary>
    [Fact]
    public void Every_recipe_can_be_made()
    {
        foreach (var f in Guide.Farms)
            foreach (var r in f.Recipes)
            {
                Assert.All(r.Kinds.Concat(r.Not), k => TabletBase(k));
                foreach (var kind in Tables.Bases.Where(b => b.Key.StartsWith(Tower, StringComparison.Ordinal)).Select(b => b.Value.Name.Replace(" Tablet", "")).Distinct().Where(r.For))
                    foreach (var (id, min) in r.Must.Concat(r.Extras))
                    {
                        Assert.True(Tables.Mods.TryGetValue(id, out var m) && Tables.CanRoll(m, TabletBase(kind)), $"{f.Id}: {id} can't be on a {kind} Tablet");
                        Assert.True(min <= Math.Max(Math.Abs(m!.Ranges[0].Min), Math.Abs(m.Ranges[0].Max)), $"{f.Id}: {id} never reaches {min}");
                        Assert.True(Guide.Names.ContainsKey(id), $"{id} has no name");
                    }
                int Must(char gen) => r.Must.Count(x => Tables.Mods[x.Key].Gen == gen);
                int Extra(char gen) => r.Extras.Count(x => Tables.Mods[x.Key].Gen == gen);
                Assert.True(Must('p') <= 2 && Must('s') <= 2, f.Id);
                var room = Math.Min(2 - Must('p'), Extra('p')) + Math.Min(2 - Must('s'), Extra('s'));
                Assert.True(r.Good <= room && (r.Great == int.MaxValue || r.Great <= room), $"{f.Id}: only {room} extras fit");
            }
        Assert.All(Guide.Farms.SelectMany(f => f.Uniques), id => Assert.True(Tables.Mods.ContainsKey(id), id));
        Assert.All(Guide.Farms.Where(f => f.Recipes.Count > 0), f => Assert.NotEqual("", f.How));
    }

    [Fact]
    public void Frozen_boss_with_the_unique_modifier_is_the_valuable_expedition_pair()
        => Assert.Equal(MapItemGrade.Valuable, Rate(Tablet("Expedition", Mod("TowerExpeditionFrozenBosses"), Mod("TowerMapAdditionalUniqueMonsterModifier")), tabletAffixes: 2).Grade);

    [Fact]
    public void Fillers_do_not_add_up_to_a_check()
        => Assert.Equal(MapItemMark.None, Rate(Tablet("Irradiated", Mod("TowerMonsterEffectiveness1"), Mod("TowerDroppedItemRarityIncrease1"), Mod("TowerMonsterRarityIncrease1"), Mod("TowerDroppedGoldIncrease1"))).Mark);

    [Fact]
    public void One_good_affix_among_useless_ones_is_no_recommendation()
    {
        // Seen live on 2026-12-25: a check next to "3 of 4 affixes add little".
        var r = Rate(Tablet("Irradiated", Mod("TowerMonsterEffectiveness1"), Mod("TowerAdditionalShrine1"), Mod("TowerDroppedGoldIncrease1"), Mod("TowerAdditionalEssence1")));
        Assert.Equal((MapItemGrade.Filler, MapItemMark.None), (r.Grade, r.Mark));
        var full = Rate(Tablet("Irradiated", Mod("TowerMonsterEffectiveness1"), Mod("TowerMonsterRarityIncrease1"), Mod("TowerMapDroppedMapsIncrease"), Mod("TowerAdditionalEssence1")));
        Assert.Equal((MapItemMark.Use, "Good for Citadels and bosses"), (full.Mark, full.Verdict));
    }

    [Fact]
    public void A_tablet_without_a_wanted_affix_says_so()
        => Assert.Equal(MapItemGrade.Poor, Rate(Tablet("Delirium", Mod("TowerDeliriumFogDissipationDelayNew"), Mod("TowerMagicPackIncrease1"))).Grade);

    [Fact]
    public void A_waystone_is_judged_by_the_sum_of_its_bonuses()
    {
        var r = Rate(Waystone(15, Full), "expedition");
        Assert.Equal((MapItemGrade.Good, MapItemMark.Use, "Good for Expedition", ""), (r.Grade, r.Mark, r.Verdict, r.Next));
        Assert.Equal((31, 30, true), r.Bonuses.Where(b => b.Name == "Monster Effectiveness").Select(b => (b.Value, b.Need, b.Met)).Single());
        Assert.Equal("+16 Monster Effectiveness", r.Affixes[0].Note);
    }

    [Fact]
    public void No_affix_of_a_waystone_is_called_good()
    {
        // "Monsters deal extra fire damage" was once marked green for the bonus it pays, which reads as "good to have".
        foreach (var farm in Guide.Farms.Select(f => f.Id).Append(""))
            Assert.All(Rate(Waystone(15, Full), farm).Affixes, a => Assert.Equal((AffixTier.None, false), (a.Tier, a.Bad)));
    }

    [Fact]
    public void What_is_missing_is_told_and_so_is_what_it_is_good_for()
    {
        var r = Rate(Waystone(15, Full), "ritual");
        Assert.Equal((MapItemGrade.Poor, MapItemMark.None, "Not for Ritual: 6 of 30 Pack Size"), (r.Grade, r.Mark, r.Verdict));
        Assert.StartsWith("Good for ", r.Detail);
    }

    [Fact]
    public void Without_a_farm_only_a_waystone_that_stands_out_gets_a_check()
    {
        // 20 effectiveness is needed for Abyss and there is just 26, 40 monster rarity and there is 41.
        var r = Rate(Waystone(15, Bleeding, Life, "MapMonsterAccuracy3", Threshold, Armoured, "MapSpreadShockedGround3"));
        Assert.Equal((MapItemGrade.Filler, MapItemMark.None), (r.Grade, r.Mark));
        Assert.StartsWith("Fine for ", r.Verdict);
    }

    [Fact]
    public void Bonuses_that_count_together_show_their_sum()
        => Assert.Equal((31, 40, false), Rate(Waystone(15, Full), "breach").Bonuses.Where(b => b.Name == "Together").Select(b => (b.Value, b.Need, b.Met)).Single());

    [Fact]
    public void A_waystone_that_sells_says_so_only_at_the_top_tier()
    {
        string[] mods = [Fire, Bleeding, Stun, Burning, Threshold, Enfeeble];
        Assert.Equal((MapItemGrade.Valuable, MapItemMark.Sell), (Rate(Waystone(15, mods)).Grade, Rate(Waystone(15, mods)).Mark));
        var lower = Rate(Waystone(14, mods));
        Assert.Equal((MapItemMark.None, true), (lower.Mark, lower.Verdict.StartsWith("For climbing", StringComparison.Ordinal)));
    }

    // ── dangers ──

    [Fact]
    public void The_control_panel_offers_every_danger()
    {
        var asm = typeof(POE2Overlay.App.PanelLayout).Assembly;
        using var r = new StreamReader(asm.GetManifestResourceStream("panel/settings.js")!); var js = r.ReadToEnd();
        var row = js[js.IndexOf("'mapItems.avoid'", StringComparison.Ordinal)..]; row = row[..(row.IndexOf("]] }", StringComparison.Ordinal) + 1)];
        Assert.Equal(Guide.Dangers.Select(d => (d.Id, d.Name)), System.Text.RegularExpressions.Regex.Matches(row, @"\['([a-z-]+)', '([^']+)'\]").Select(m => (m.Groups[1].Value, m.Groups[2].Value)));
    }

    [Fact]
    public void Every_danger_can_be_on_a_waystone_and_has_its_text()
    {
        var top = Tables.Bases["Metadata/Items/Maps/MapKeyTier15"];
        foreach (var family in Guide.Dangers.SelectMany(d => d.Mods))
        {
            var mods = Tables.Mods.Where(m => MapItemGuide.Family(m.Key) == family && Tables.CanRoll(m.Value, top)).ToList();
            Assert.True(mods.Count > 0, $"{family} is on no waystone");
            foreach (var m in mods) Assert.True(ItemText.Describe(Mod(m.Key)).Lines.Count > 0, $"{m.Key} has no text: its line can't be marked");
        }
        Assert.Equal(Guide.Dangers.Sum(d => d.Mods.Count), Guide.Dangers.SelectMany(d => d.Mods).Distinct().Count());
    }

    [Fact]
    public void A_deadly_affix_is_named_marked_red_and_takes_the_recommendation_away()
    {
        var r = Rate(Waystone(15, Fire, Life, Break, Burning, Armoured, Recovery), "expedition");
        Assert.Equal((MapItemGrade.Filler, MapItemMark.Danger, "Dangerous: Less recovery"), (r.Grade, r.Mark, r.Verdict));
        Assert.StartsWith("Otherwise good for Expedition", r.Detail);       // what it would be good for is still told
        Assert.Equal([Recovery], r.Affixes.Select((a, i) => (a, i)).Where(x => x.a.Bad).Select(x => new[] { Fire, Life, Break, Burning, Armoured, Recovery }[x.i]));
        Assert.StartsWith("Chaos Orb", r.Next); Assert.Contains("1 in 6", r.Detail);
    }

    [Fact]
    public void Two_deadly_affixes_are_not_worth_an_orb_and_a_corrupted_waystone_takes_none()
    {
        string[] mods = [Fire, Life, Break, Burning, MaxRes, Recovery];
        Assert.Equal("Skip it", Rate(Waystone(15, mods)).Next);
        Assert.Equal("", Rate(Waystone(15, mods) with { Corrupted = true }).Next);
    }

    [Fact]
    public void A_dangerous_waystone_that_is_no_good_anyway_gets_no_mark_in_its_corner()
        => Assert.Equal(MapItemMark.None, Rate(Waystone(15, Fire, Life, Break, Burning, Armoured, Recovery), "ritual").Mark);

    [Fact]
    public void No_orb_is_spent_on_a_dangerous_waystone_that_is_no_good_anyway()
        => Assert.Equal("Skip it", Rate(Waystone(15, Fire, Life, Break, Burning, Armoured, Recovery), "ritual").Next);

    [Fact]
    public void Several_hard_hits_are_dangerous_together()
    {
        string[] three = [Fire, "MapMonsterCritIncrease3", "MapMonsterSpeedIncrease3", Burning, Armoured, Evasive], two = [Fire, "MapMonsterCritIncrease3", Life, Burning, Armoured, Evasive];
        Assert.Equal("Dangerous: 3 affixes that make monsters hit harder", Rate(Waystone(15, three)).Verdict);
        Assert.Equal(3, Rate(Waystone(15, three)).Affixes.Count(a => a.Bad));
        Assert.DoesNotContain(Rate(Waystone(15, two)).Affixes, a => a.Bad);
    }

    [Fact]
    public void The_player_decides_what_is_dangerous()
    {
        string[] mods = [Fire, "MapMonsterCritIncrease3", "MapMonsterSpeedIncrease3", Burning, Armoured, Recovery];
        Assert.DoesNotContain(Rate(Waystone(15, mods), avoid: []).Affixes, a => a.Bad);
        Assert.Equal("Dangerous: Ignited ground", Rate(Waystone(15, Full), avoid: ["burning"]).Verdict);
    }

    // ── crafting ──

    [Fact]
    public void Nothing_unfinished_is_recommended()
    {
        // Enough for a farm already, but with two affixes to go: it gets the crafting mark and never a check or a star.
        foreach (var farm in Guide.Farms.Select(f => f.Id).Append(""))
            for (var n = 1; n < 6; n++)
                foreach (var rarity in n < 3 ? new[] { Poe2Live.Rarity.Magic, Poe2Live.Rarity.Rare } : [Poe2Live.Rarity.Rare])
                {
                    var r = Rate(Waystone(15, [.. new[] { Fire, Bleeding, Burning, Enfeeble, Life }.Take(n)]) with { Rarity = rarity }, farm);
                    Assert.True(r.Mark is MapItemMark.None or MapItemMark.Craft && r.Grade < MapItemGrade.Good && r.Next.Length > 0, $"{farm} {n}: {r}");
                    Assert.Equal($"Not finished: {n} of 6 affixes", r.Verdict);
                }
    }

    [Fact]
    public void A_blank_waystone_gets_an_orb_of_alchemy()
    {
        var blank = Item("Metadata/Items/Maps/MapKeyTier15", [], Poe2Live.Rarity.Normal);
        Assert.Equal(("No affixes yet", "Orb of Alchemy, then 2 Exalted Orbs"), (Rate(blank).Verdict, Rate(blank).Next));
        Assert.Equal("Orb of Alchemy", Rate(blank with { Metadata = "Metadata/Items/Maps/MapKeyTier5" }).Next);      // four affixes are enough for a low tier
        Assert.Equal("", Rate(blank with { Corrupted = true }).Next);
    }

    [Fact]
    public void A_magic_waystone_keeps_good_affixes_and_starts_over_with_others()
    {
        var keep = Rate(Magic(Fire, Burning), "gold");
        Assert.Equal((MapItemMark.Craft, "Regal Orb, then 3 Exalted Orbs"), (keep.Mark, keep.Next));
        Assert.Equal((MapItemMark.None, "Orb of Alchemy, then 2 Exalted Orbs"), (Rate(Magic("MapMonsterAccuracy3", Armoured), "gold").Mark, Rate(Magic("MapMonsterAccuracy3", Armoured), "gold").Next));
        Assert.StartsWith("Orb of Augmentation", Rate(Magic(Fire), "gold").Next);
        // The same good pair, one of them deadly for this player: only a fresh start removes it for sure.
        var bad = Rate(Magic(Fire, Burning), "gold", ["burning"]);
        Assert.Equal((MapItemMark.None, "Orb of Alchemy, then 2 Exalted Orbs"), (bad.Mark, bad.Next));
    }

    [Fact]
    public void A_rare_waystone_is_filled_with_exalted_orbs_unless_it_is_dangerous()
    {
        Assert.Equal((MapItemMark.Craft, "2 Exalted Orbs, one at a time"), (Rate(Waystone(15, Fire, Life, Burning, Armoured), "expedition").Mark, Rate(Waystone(15, Fire, Life, Burning, Armoured), "expedition").Next));
        Assert.Equal((MapItemMark.None, "Exalted Orb"), (Rate(Waystone(15, Fire, Life, Break, Burning, Armoured), "ritual").Mark, Rate(Waystone(15, Fire, Life, Break, Burning, Armoured), "ritual").Next));
        Assert.StartsWith("Chaos Orb", Rate(Waystone(15, Fire, Life, Burning, Recovery), "expedition").Next);
    }

    [Fact]
    public void A_farm_that_asks_for_six_affixes_gets_them_at_any_tier()
    {
        var r = Rate(Waystone(5, Fire, Life, Burning, Armoured), "leveling");
        Assert.Equal((MapItemMark.Craft, "Not finished: 4 of 6 affixes", "2 Exalted Orbs, one at a time"), (r.Mark, r.Verdict, r.Next));
    }

    [Fact]
    public void A_corrupted_waystone_that_is_not_full_counts_one_step_less()
    {
        var r = Rate(Waystone(15, Fire, Life, Burning, Armoured) with { Corrupted = true }, "expedition");
        Assert.Equal((MapItemGrade.Filler, MapItemMark.None, ""), (r.Grade, r.Mark, r.Next));
        Assert.Contains("Corrupted with 4 of 6 affixes, so two tablets at most", r.Detail);
    }

    [Fact]
    public void A_tablet_is_built_on_a_good_pair_only()
    {
        Assert.StartsWith("Orb of Transmutation", Rate(Item(Tower + "AbyssAugment", [], Poe2Live.Rarity.Normal)).Next);
        var good = Rate(Tablet("Abyss", Mod("TowerAdditionalExile1"), Mod("TowerAbyss4AdditionalChance")));
        Assert.Equal((MapItemMark.Craft, "Regal Orb, then an Exalted Orb"), (good.Mark, good.Next));
        Assert.Equal((MapItemMark.None, "Orb of Alchemy"), (Rate(Tablet("Abyss", Mod("TowerAdditionalExile1"), Mod("TowerAdditionalShrine1"))).Mark, Rate(Tablet("Abyss", Mod("TowerAdditionalExile1"), Mod("TowerAdditionalShrine1"))).Next));
        Assert.Equal("Exalted Orb", Rate(Tablet("Abyss", Mod("TowerAdditionalExile1"), Mod("TowerAbyss4AdditionalChance"), Mod("TowerMonsterEffectiveness1"))).Next);
    }

    [Fact]
    public void The_atlas_passives_decide_when_a_tablet_is_full()
    {
        // With room for two affixes the must-have and one extra are all a tablet can be.
        var pair = Tablet("Abyss", Mod("TowerAbyssDepthsChance", 18, 0), Mod("TowerAbyssRareMonsterIncrease"));
        Assert.Equal((MapItemMark.Use, ""), (Rate(pair, tabletAffixes: 2).Mark, Rate(pair, tabletAffixes: 2).Next));
        Assert.Equal("Regal Orb", Rate(pair, tabletAffixes: 3).Next);
    }

    [Fact]
    public void An_unidentified_item_is_not_given_away()
    {
        var r = Rate(Waystone(15, Full) with { Identified = false });
        Assert.Equal(("Not identified", "Scroll of Wisdom", 0, 0), (r.Verdict, r.Next, r.Affixes.Count, r.Bonuses.Count));
    }

    [Fact]
    public void Every_affix_shows_its_numbers()
    {
        // The game writes some ranges backwards, "(30-20)% reduced": the number was missing there (seen live on 2026-12-25).
        var tables = ItemTables.Shared; var bases = tables.Bases.Where(b => MapItemRater.IsMapItem(b.Key)).Select(b => b.Value).ToList();
        var lost = new List<string>();
        foreach (var (id, m) in tables.Mods.Where(m => bases.Any(b => tables.CanRoll(m.Value, b))))
            foreach (var roll in new[] { m.Ranges.Select(r => r.Min).ToList(), m.Ranges.Select(r => r.Max).ToList() })
                foreach (var line in ItemText.Describe(new ItemModFact('x', id, roll)).Lines)
                    if (System.Text.RegularExpressions.Regex.IsMatch(line, @"(^|[^0-9])%|[{}#]")) lost.Add($"{id}: {line}");
        Assert.Empty(lost);
        Assert.Equal("Rerolling Favours at Ritual Altars in Map costs 20% reduced Tribute", ItemText.Describe(new ItemModFact('x', "TowerRitualRerollCostIncrease", [-20, 0])).Lines[0]);
    }

    [Fact]
    public void Nothing_to_judge_gives_no_verdict()
    {
        var mods = new[] { Mod("TowerMapAdditionalModifier") };
        Assert.Null(MapItemRater.Rate(Item("Metadata/Items/Rings/FourRing1", mods), Guide));
        Assert.Null(MapItemRater.Rate(Item(Tower + "AbyssAugment", mods, Poe2Live.Rarity.Unique), Guide));
        Assert.Null(MapItemRater.Rate(Item(Tower + "AbyssAugment", []), Guide));       // rare without affixes: they could not be read
    }

    [Fact]
    public void An_affix_the_guide_does_not_know_is_shown_and_not_wanted()
    {
        var r = Rate(Item(Tower + "AbyssAugment", [new('x', "TowerFromANewPatch1", [7]), Mod("TowerAbyssDepthsChance")]));
        Assert.Equal((AffixTier.None, true), (r.Affixes[0].Tier, r.Affixes[0].Text.Length > 0));
    }

    [Theory]
    [InlineData("{", "Line")]
    [InlineData("""{ "tablets": {} }""", "Any")]
    [InlineData("""{ "tablets": { "Any": { "Z": [] } } }""", "not a tier")]
    [InlineData("""{ "tablets": { "Any": { "S": ["X"], "A": ["X"] } } }""", "twice")]
    [InlineData("""{ "tablets": { "Any": {} }, "farms": [ { "id": "a", "name": "A", "need": [ { "of": ["Luck"], "min": 1 } ] } ] }""", "not a waystone bonus")]
    [InlineData("""{ "tablets": { "Any": {} }, "farms": [ { "id": "a", "name": "A" } ] }""", "needs")]
    [InlineData("""{ "tablets": { "Any": {} }, "danger": [ { "id": "a", "name": "A", "level": "bad", "mods": ["X"] } ] }""", "not a level")]
    [InlineData("""{ "tablets": { "Any": {} }, "danger": [ { "id": "a", "name": "A", "level": "deadly" } ] }""", "mods")]
    public void A_mistake_in_the_players_own_guide_is_explained(string json, string says)
        => Assert.Contains(says, Assert.Throws<FormatException>(() => MapItemGuide.Parse(json)).Message);
}
