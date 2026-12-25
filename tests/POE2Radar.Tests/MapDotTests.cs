using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Web;
using Xunit;
using Category = POE2Radar.Core.Game.Poe2Live.EntityCategory;
using Rarity = POE2Radar.Core.Game.Poe2Live.Rarity;

namespace POE2Radar.Tests;

/// <summary>What gets a marker on the map, with the stock rules. Every path here was seen live.</summary>
public sealed class MapDotTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"poe2radar-{Guid.NewGuid():N}.json");
    private readonly DisplayRules _rules;

    public MapDotTests()
    {
        _rules = new DisplayRules(_file);
        var stock = DisplayRules.BuildDefault(new RadarStyles(), showMonsters: true, []);
        foreach (var r in stock) if (r.Name.StartsWith("Monster", StringComparison.Ordinal)) r.Enabled = true;
        _rules.Replace(stock);
    }

    public void Dispose() => File.Delete(_file);

    private static Poe2Live.EntityDot Dot(string path, int hp = 0, int hpMax = 0, Rarity rarity = Rarity.Normal, bool targetable = true, byte reaction = 0)
        => new(1, 1, new(500, 0), default, Poe2Live.CategoryOf(path), path, hp, hpMax, false, reaction, rarity, false, Targetable: targetable);

    private bool Shown(Poe2Live.EntityDot e) => _rules.Resolve(e) is { Hide: false };

    [Theory]
    [InlineData(Rarity.Normal)]
    [InlineData(Rarity.Magic)]
    [InlineData(Rarity.Rare)]
    [InlineData(Rarity.Unique)]
    public void Enemy_shows_while_alive_and_goes_when_dead(Rarity rarity)
    {
        Assert.True(Shown(Dot("Metadata/Monsters/GutViper/GutViper@80", 5, 9, rarity)));
        Assert.False(Shown(Dot("Metadata/Monsters/GutViper/GutViper@80", 0, 9, rarity)));
    }

    [Theory]
    [InlineData("Metadata/Monsters/BeyondDemons/BeyondPortal2", 0, true)]                       // no health
    [InlineData("Metadata/Monsters/LeagueRitual/DemonFaction/BloodBurstObject", 0, true)]
    [InlineData("Metadata/Monsters/SandGolemancer/SandGolemancerTornado@80", 115957, true)]     // health, but a tornado
    [InlineData("Metadata/Monsters/CurseZones/CurseZoneBase", 1, false)]                        // health, not targetable
    [InlineData("Metadata/Monsters/TormentedSpirits/TormentedSpiritoftheBearWild@80", 900, false)]
    public void Effects_never_show(string path, int hp, bool targetable) => Assert.False(Shown(Dot(path, hp, hp, targetable: targetable)));

    [Theory]
    [InlineData(Rarity.Rare)]
    [InlineData(Rarity.Unique)]
    public void Rares_and_bosses_stay_while_they_cannot_be_hit(Rarity rarity) => Assert.True(Shown(Dot("Metadata/Monsters/Boss@80", 5, 9, rarity, targetable: false)));

    [Fact]
    public void Shrine_shows_but_its_effect_on_the_player_does_not()
    {
        Assert.True(Shown(Dot("Metadata/Shrines/Shrine")));
        Assert.False(Shown(Dot("Metadata/Monsters/Daemon/Shrines/ShrineLightningDaemonPlayer@79")));
    }

    [Fact]
    public void Old_shrine_rule_does_not_bring_the_effect_back()
    {
        _rules.Replace([new DisplayRule { Name = "Shrine", Match = ["Shrine"] }]);
        Assert.False(Shown(Dot("Metadata/Monsters/Daemon/Shrines/ShrineLightningDaemonPlayer@79")));
    }

    [Theory]
    [InlineData("Metadata/MiscellaneousObjects/Monolith", "Essence")]
    [InlineData("Metadata/Leagues/Ritual/RitualRuneObject", "Ritual")]
    [InlineData("Metadata/Brequel/BrequelInitiator", "Breach")]
    public void Stock_mechanic_rules_find_the_mechanic(string path, string rule) => Assert.Equal(rule, _rules.Resolve(Dot(path))?.Name);

    [Fact]
    public void Saved_stock_rules_are_tightened_and_custom_ones_left_alone()
    {
        List<DisplayRule> rules =
        [
            new() { Name = "Shrine", Match = ["Shrine"] },
            new() { Name = "My shrines", Match = ["Shrine", "Altar"] },
            new() { Name = "Ritual", Match = ["Ritual"] },
            new() { Name = "Breach", Match = ["Breach", SeenMemory.BreachPath] },
            new() { Name = "Shrine", Match = ["Metadata/Shrines/"] },
        ];
        Assert.True(DisplayRules.TightenMechanics(rules));
        Assert.Equal(["My shrines", "Ritual", "Breach", "Shrine"], rules.Select(r => r.Name));
        Assert.Equal(["Shrine", "Altar"], rules[0].Match);
        Assert.Equal(["Leagues/Ritual/"], rules[1].Match);
        Assert.Equal([SeenMemory.BreachPath], rules[2].Match);
        Assert.False(DisplayRules.TightenMechanics(rules));
    }

    [Fact]
    public void Custom_rules_with_the_stock_words_are_left_alone()
    {
        List<DisplayRule> rules =
        [
            new() { Name = "Ritual mobs", Match = ["Ritual"] },
            new() { Name = "Ritual", Match = ["Ritual"], Categories = ["Monster"] },
            new() { Name = "Shrine", Match = ["Shrine"], Hide = true },
        ];
        Assert.False(DisplayRules.TightenMechanics(rules));
        Assert.Equal(["Ritual", "Ritual", "Shrine"], rules.Select(r => Assert.Single(r.Match)));
        List<DisplayRule> stock = [new() { Name = "Ritual", Match = ["Ritual"], Categories = ["Object", "Other"] }];
        Assert.True(DisplayRules.TightenMechanics(stock));
        Assert.Equal(["Leagues/Ritual/"], stock[0].Match);
    }

    [Fact]
    public void Remembered_rare_is_forgotten_once_seen_dead()
    {
        var seen = new SeenMemory();
        var rare = Dot("Metadata/Monsters/Rare@80", 5, 9, Rarity.Rare);
        seen.Update([rare], [], default, true, true);
        Assert.Single(seen.Update([], [], default, true, true));
        seen.Update([rare with { HpCur = 0 }], [], default, true, true);
        Assert.Empty(seen.Update([], [], default, true, true));
    }
}
