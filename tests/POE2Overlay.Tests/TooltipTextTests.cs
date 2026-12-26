using POE2Overlay.Core.Game;
using Xunit;

namespace POE2Overlay.Tests;

/// <summary>Finding an affix on the game's tooltip. The texts are from the game, 2026-12-25.</summary>
public sealed class TooltipTextTests
{
    private static List<TooltipLine> Lines(params string[] texts) => texts.Select((t, i) => new TooltipLine(TooltipText.Plain(t), 0, i * 30, 700, 30)).ToList();

    [Theory]
    [InlineData("Monsters have 14% increased [MonsterEffectiveness|Effectiveness]", "Monsters have 14% increased Effectiveness")]
    [InlineData("Monsters have 14(10-15)% increased [MonsterEffectiveness|Effectiveness]", "Monsters have 14% increased Effectiveness")]
    [InlineData("46(50-40)% less [BuffEffect|effect] of [Curse|Curses] on Monsters", "46% less effect of Curses on Monsters")]
    [InlineData("[ItemRarity|Item Rarity]: <augmented>{+39%}", "Item Rarity: +39%")]
    [InlineData("12% increased [Rarity] of Items found in Map", "12% increased Rarity of Items found in Map")]
    [InlineData("twice as likely to have Rewards<italic>{<rgb(170,170,170)>{ - Unscalable Value}}", "twice as likely to have Rewards - Unscalable Value")]
    public void Markup_and_ranges_are_removed(string raw, string plain) => Assert.Equal(plain, TooltipText.Plain(raw));

    [Fact]
    public void Each_affix_of_a_real_tablet_is_found_on_its_line()
    {
        var tip = Lines("Ancient Judgment\nAbyss Tablet", "Adds [ContainsAbyss|Abysses] to a Map \n10 uses remaining", "12% increased [Rarity] of Items found in Map",
            "27% increased chance for [ContainsAbyss|Abyssal] monsters in Map to have [AbyssalModifiers|Abyssal Modifiers]", "[ContainsAbyss|Abyss] Pits in Map are twice as likely to have Rewards",
            "Monsters have 14% increased [MonsterEffectiveness|Effectiveness]");
        (string Id, int Roll, int Line)[] mods = [("TowerMonsterEffectiveness1", 14, 5), ("TowerDroppedItemRarityIncrease1", 12, 2), ("TowerAbyssExtraModifiers", 27, 3), ("TowerAbyssIncreasedRewards", -50, 4)];
        foreach (var (id, roll, line) in mods)
        {
            var known = ItemTables.Shared.Mods[id]; var values = known.Ranges.Select((r, i) => i == 0 ? roll : r.Max).ToArray();
            Assert.Equal(line, TooltipText.Find(ItemText.Describe(new ItemModFact('x', id, values)).Lines[0], tip));
        }
    }

    [Fact]
    public void A_little_different_wording_is_still_the_same_affix_but_another_number_is_not()
    {
        var tip = Lines("Map has 70% increased chance to contain [Shrine|Shrines]", "Map has 80% increased chance to contain [Strongbox|Strongboxes]");
        Assert.Equal(0, TooltipText.Find("Area has 70% increased chance to contain Shrines", tip));
        Assert.Equal(-1, TooltipText.Find("Area has 75% increased chance to contain Shrines", tip));
        Assert.Equal(-1, TooltipText.Find("Players have 70% less Cooldown Recovery Rate", tip));
    }

    [Fact]
    public void Affixes_that_read_alike_are_never_taken_for_each_other()
    {
        // "17% of Damage as Extra Fire" and "17% of Damage as Extra Cold": a red mark on the wrong one would be worse than none.
        var t = ItemTables.Shared; var top = t.Bases["Metadata/Items/Maps/MapKeyTier15"];
        var texts = t.Mods.Where(m => m.Value.Gen is 'p' or 's' && m.Key.StartsWith("Map", StringComparison.Ordinal) && t.CanRoll(m.Value, top)).GroupBy(m => MapItemGuide.Family(m.Key))
            .Select(g => ItemText.Describe(new ItemModFact('x', g.First().Key, g.First().Value.Ranges.Select(_ => 17).ToArray())).Lines).Where(l => l.Count > 0).Select(l => l[0]).Distinct().ToArray();
        Assert.True(texts.Length > 30);
        var tip = Lines(texts);
        for (var i = 0; i < texts.Length; i++) Assert.Equal(i, TooltipText.Find(texts[i], tip));
    }

    [Fact]
    public void One_element_can_hold_two_lines()
        => Assert.Equal(1, TooltipText.Find("Monsters have +24% Critical Damage Bonus", Lines("Pack Size: +9%", "Monsters have 209% increased Critical Hit Chance\nMonsters have +24% Critical Damage Bonus")));
}
