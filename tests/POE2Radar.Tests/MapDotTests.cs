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

    // ── Shrines: a used one leaves the map for good, whichever sign the game shows first. ──
    private const string ShrinePath = "Metadata/Shrines/Shrine";
    private static readonly System.Numerics.Vector2 AtShrine = new(495, 0), FarAway = new(0, 0);
    private static List<Poe2Live.EntityDot> View(params Poe2Live.EntityDot[] dots) => [.. dots];

    /// <summary>What the map draws of the shrine after this pass: in view, or remembered.</summary>
    private bool ShrineOnMap(SeenMemory seen, List<Poe2Live.EntityDot> view, Poe2Live.EntityDot[] asleep, System.Numerics.Vector2 player)
        => seen.Update(view, asleep, player, true, true).Concat(view).Any(e => SeenMemory.IsShrine(e.Metadata) && Shown(e));

    private void StaysGone(SeenMemory seen)
    {
        // Walking away: the game forgets it was used and lists it asleep like new.
        Assert.False(ShrineOnMap(seen, View(), [Dot(ShrinePath)], FarAway));
        Assert.False(ShrineOnMap(seen, View(Dot(ShrinePath)), [], FarAway));
    }

    [Fact]
    public void Shrine_goes_when_its_icon_turns_inactive()
    {
        var seen = new SeenMemory();
        Assert.True(ShrineOnMap(seen, View(Dot(ShrinePath)), [], AtShrine));
        Assert.False(ShrineOnMap(seen, View(Dot(ShrinePath) with { IconComplete = true }), [], AtShrine));
        StaysGone(seen);
    }

    [Fact]
    public void Shrine_goes_when_it_can_no_longer_be_aimed_at()
    {
        var seen = new SeenMemory();
        Assert.True(ShrineOnMap(seen, View(Dot(ShrinePath)), [], AtShrine));
        Assert.False(ShrineOnMap(seen, View(Dot(ShrinePath, targetable: false)), [], AtShrine));
        StaysGone(seen);
    }

    // Back from the Abyssal Depths (or after opening the radar mid-map) nothing is remembered: the used shrine showed up again (2026-12-24).
    [Fact]
    public void Shrine_used_before_the_radar_saw_it_is_not_drawn()
    {
        var spent = Dot(ShrinePath, targetable: false) with { Poi = true, IconId = "ShrineActive" }; var seen = new SeenMemory();
        Assert.False(ShrineOnMap(seen, View(), [spent], FarAway));
        Assert.False(ShrineOnMap(seen, View(spent), [], FarAway));
        Assert.False(ShrineOnMap(seen, View(spent), [], AtShrine));
        Assert.False(ShrineOnMap(seen, View(), [], FarAway));
        Assert.True(ShrineOnMap(seen, View(), [Dot(ShrinePath) with { Id = 2 }], FarAway));       // another one, still to take
    }

    // ── Abyssal Depths: the pit they open from keeps the unfinished icon in the game's data. ──
    private static Poe2Live.EntityDot Pit(uint id, float x) => Dot("Metadata/MiscellaneousObjects/Abyss/AbyssFinalNodeBase") with { Id = id, Grid = new(x, 0), Poi = true, IconId = "AbyssPitActive" };
    private static Poe2Live.EntityDot Ladder(bool open) => Dot("Metadata/MiscellaneousObjects/Abyss/AbyssSubAreaTransition", targetable: open) with { Id = 9, Grid = new(505, 0) };

    [Fact]
    public void Pit_is_finished_once_its_depths_are_open()
    {
        static bool Done(IEnumerable<Poe2Live.EntityDot> dots, uint id) => dots.Single(e => e.Id == id).Done;
        var seen = new SeenMemory();
        var view = View(Pit(3, 500), Pit(4, 560), Ladder(false)); seen.Update(view, [], AtShrine, true, true);
        Assert.False(Done(view, 3)); Assert.False(Done(view, 4));                                 // the ladder is there from the start, hidden
        view = View(Pit(3, 500), Pit(4, 560), Ladder(true)); seen.Update(view, [], AtShrine, true, true);
        Assert.True(Done(view, 3)); Assert.False(Done(view, 4));
        Assert.True(Done(seen.Update(View(), [Pit(3, 500)], FarAway, true, true), 3));            // asleep, without the ladder
        Assert.True(Done(seen.Update(View(), [], FarAway, true, true), 3));                       // remembered
        seen.Clear();
        Assert.True(Done(seen.Update(View(), [Pit(3, 500), Ladder(true)], FarAway, true, true), 3));   // back from the Depths
        seen.Clear();
        Assert.False(Done(seen.Update(View(), [Pit(3, 500)], FarAway, true, true), 3));           // another area
    }

    [Fact]
    public void Shrine_goes_when_its_effect_appears_on_the_player()
    {
        var seen = new SeenMemory();
        var effect = Dot("Metadata/Monsters/Daemon/Shrines/ShrineLightningDaemonPlayer@79") with { Id = 7, Grid = AtShrine };
        var other = Dot(ShrinePath) with { Id = 2, Grid = new(900, 0) };
        Assert.True(ShrineOnMap(seen, View(Dot(ShrinePath)), [], AtShrine));
        Assert.False(ShrineOnMap(seen, View(Dot(ShrinePath), effect), [], AtShrine));
        Assert.True(ShrineOnMap(seen, View(other, effect with { Grid = new(895, 0) }), [], new(895, 0)));   // the same effect, walking past another shrine
    }

    [Fact]
    public void Shrine_goes_when_the_game_switches_it_off_next_to_the_player_but_not_on_the_way_out()
    {
        var seen = new SeenMemory(); var body = Dot("Metadata/Monsters/Rat@1", 5, 9) with { Id = 9 };
        ShrineOnMap(seen, View(Dot(ShrinePath)), [], AtShrine);
        for (var i = 0; i < 100; i++) Assert.True(ShrineOnMap(seen, View(body), [Dot(ShrinePath)], FarAway));
        Assert.True(ShrineOnMap(seen, View(Dot(ShrinePath)), [], AtShrine));
        Assert.True(ShrineOnMap(seen, View(body), [Dot(ShrinePath)], AtShrine));      // one missed read
        for (var i = 0; i < 20; i++) ShrineOnMap(seen, View(body), [Dot(ShrinePath)], AtShrine);
        StaysGone(seen);
        seen.Clear();
        Assert.True(ShrineOnMap(seen, View(Dot(ShrinePath)), [], AtShrine));          // another area
    }

    // ── Abyss coffers (seen live 2026-12-24: only the rare ones showed, the others left the finished pit as the marker). ──
    private static Poe2Live.EntityDot Coffer(Rarity rarity, bool opened = false) => Dot("Metadata/Chests/Abyss/AbyssChestCurrency", rarity: rarity) with { Id = 2, Opened = opened, Poi = true, IconId = "AbyssChestActive" };
    private static readonly Poe2Live.EntityDot DonePit = Dot("Metadata/MiscellaneousObjects/Abyss/AbyssFinalNodeBase") with { Id = 3, Done = true, Poi = true, IconId = "AbyssPitActive" };

    [Theory]
    [InlineData(Rarity.Normal)]
    [InlineData(Rarity.Magic)]
    [InlineData(Rarity.Rare)]
    public void Abyss_coffer_shows_as_a_chest_until_opened(Rarity rarity)
    {
        Assert.True(Shown(Coffer(rarity)));
        Assert.Equal("AbyssChestActive", POE2Radar.Overlay.GameIcons.For(Coffer(rarity), null));
        Assert.Contains(3u, SeenMemory.PitsUnderCoffers([DonePit], [Coffer(rarity)]));      // not hidden behind its pit
        Assert.False(Shown(Coffer(rarity, opened: true)));
        Assert.Empty(SeenMemory.PitsUnderCoffers([DonePit, Coffer(rarity, opened: true)], []));
        Assert.Contains(new SeenMemory().Update([], [Coffer(rarity)], FarAway, true, true), e => e.Id == 2);
    }

    // The Depths' own chests carry no map icon, so theirs comes from the path: it was the pit's (2026-12-24).
    [Theory]
    [InlineData("AbyssDepthsChest")]
    [InlineData("AbyssDepthsChestLarge")]
    [InlineData("AbyssDepthsFinalTicketChest")]
    [InlineData("AbyssDepthsFinalChanceChestRare")]
    public void Depths_chest_has_the_coffer_icon(string name)
    {
        var chest = Dot("Metadata/Chests/Abyss/" + name);
        Assert.True(Shown(chest));
        Assert.Equal("AbyssChestActive", POE2Radar.Overlay.GameIcons.For(chest, null));
        Assert.Equal("AbyssPitActive", POE2Radar.Overlay.GameIcons.ForPath("Metadata/MiscellaneousObjects/Abyss/AbyssFinalNodeBase"));
    }

    [Fact]
    public void Pit_still_to_do_is_never_hidden() => Assert.Empty(SeenMemory.PitsUnderCoffers([DonePit with { Done = false }, Coffer(Rarity.Magic)], []));

    [Fact]
    public void Enemies_still_asleep_are_on_the_map_once()
    {
        var seen = new SeenMemory(); var pack = Dot("Metadata/Monsters/GutViper/GutViper@80", 9, 9, Rarity.Magic);
        Assert.Single(seen.Update([], [pack], FarAway, true, true));
        Assert.Empty(seen.Update([pack], [pack], FarAway, true, true));                        // woken up: the live dot
        Assert.Empty(seen.Update([], [pack with { HpCur = 0 }], FarAway, true, true));
        Assert.Empty(seen.Update([], [pack with { Targetable = false }], FarAway, true, true));
        Assert.Empty(seen.Update([], [pack with { Reaction = 1 }], FarAway, true, true));
    }
}
