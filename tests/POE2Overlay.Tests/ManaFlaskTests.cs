using POE2Overlay.App.Config;
using POE2Overlay.Core.Game;
using Xunit;

namespace POE2Overlay.Tests;

/// <summary>The automatic mana flask presses a key too: every reason not to has a case here.</summary>
public sealed class ManaFlaskTests
{
    private static readonly ManaFlask.Rule On = new(true, 35f, false), Pad = On with { WithController = true };
    private static Poe2Live.FlaskState Flask(int charges = 75, bool working = false, bool atOnce = false) => new(charges, 10, working, atOnce);
    private static ManaFlask.Moment At(int mana, long now = 0) => new(true, true, false, false, false, false, new(1000, 1000, mana, 1000, 0, 0), now, Flask());

    [Fact]
    public void Presses_only_below_the_chosen_mana()
    {
        var f = new ManaFlask();
        Assert.False(f.Press(On, At(1000))); Assert.False(f.Press(On, At(350))); Assert.Equal("Ready", f.Status);
        Assert.False(f.NeedsFlask(On, At(350).Vitals)); Assert.True(f.NeedsFlask(On, At(349).Vitals));
        Assert.True(f.Press(On, At(349)));
    }

    public static TheoryData<string> Reasons => ["off", "area", "front", "screen", "wrong", "unread", "dead", "no mana", "controller", "key", "no flask", "empty", "working", "life first"];

    [Theory, MemberData(nameof(Reasons))]
    public void Never_presses_when(string reason)
    {
        var low = At(100);
        var (rule, m) = reason switch
        {
            "off" => (On with { Enabled = false }, low),
            "area" => (On, low with { InGame = false }),
            "front" => (On, low with { GameInFront = false }),
            "screen" => (On, low with { ScreenOpen = true }),
            "wrong" => (On, low with { ManaWrong = true }),
            "unread" => (On, low with { Vitals = null }),
            "dead" => (On, low with { Vitals = new(0, 1000, 100, 1000, 0, 0) }),
            "no mana" => (On, low with { Vitals = new(1000, 1000, 0, 0, 0, 0) }),       // all of it reserved, or none at all
            "controller" => (On, low with { Controller = true }),
            "key" => (On, low with { KeyProblem = "x" }),
            "no flask" => (On, low with { Flask = null }),
            "empty" => (On, low with { Flask = Flask(9) }),
            "working" => (On, low with { Flask = Flask(working: true) }),
            _ => (On, low with { LifeFirst = true }),
        };
        var f = new ManaFlask();
        Assert.False(f.Press(rule, m)); Assert.NotEqual("Ready", f.Status);
        Assert.True(f.Press(On, At(100, 5000)));                // and it starts again by itself
    }

    /// <summary>Mana stays low for 10 s, the flask works for 3 s, and a press takes 0.1 s to arrive.</summary>
    private static int Drinks(bool effectSeen, bool atOnce = false)
    {
        var (f, charges, drinks, arrives, until) = (new ManaFlask(), 75, 0, long.MaxValue, 0L);
        for (long t = 0; t < 10_000; t += 10)
        {
            if (t >= arrives) { charges -= 10; drinks++; until = t + 3000; arrives = long.MaxValue; }
            if (f.Press(On, At(100, t) with { Flask = Flask(charges, effectSeen && t < until, atOnce) })) arrives = t + 100;
        }
        return drinks;
    }

    [Fact]
    public void One_drink_at_a_time()
    {
        Assert.Equal(4, Drinks(effectSeen: true));
        Assert.Equal(4, Drinks(effectSeen: false));                         // the name of the effect may be wrong: the charges must not go one after the other
        Assert.Equal(7, Drinks(effectSeen: false, atOnce: true));           // nothing to wait for
    }

    [Theory, InlineData(65, false), InlineData(75, true)]                   // costs charges, costs none (hideout)
    public void Notices_that_it_was_drunk(int charges, bool working)
    {
        var f = new ManaFlask();
        Assert.True(f.Press(On, At(300, 1000)));
        Assert.True(f.NeedsFlask(On, At(900).Vitals));                      // waiting to see it
        Assert.False(f.Press(On, At(300, 1100) with { Flask = Flask(charges, working) }));
        Assert.Equal((true, 100L), f.Outcome);
        f.Press(On, At(300, 1200) with { Flask = Flask(charges, working) }); Assert.Null(f.Outcome);
    }

    [Fact]
    public void A_press_that_does_nothing_is_tried_again_less_and_less_often()
    {
        var f = new ManaFlask(); var at = new List<int>();
        for (var t = 0; t < 20_000; t += 10) if (f.Press(On, At(100, t))) at.Add(t);
        Assert.Equal(500, at[1] - at[0]);
        Assert.InRange(at[^1] - at[^2], 3000, 3500);
        Assert.InRange(at.Count, 6, 10);
    }

    [Fact]
    public void With_a_controller_the_key_is_pressed_again_on_the_keyboard_screens()
    {
        var f = new ManaFlask();
        Assert.True(f.Press(Pad, At(100) with { Controller = true }));
        Assert.False(f.Press(Pad, At(100, 40) with { Controller = true }));
        Assert.False(f.Press(Pad, At(100, 50)));
        Assert.True(f.Press(Pad, At(100, 150)));
        Assert.False(f.Press(Pad, At(100, 240) with { Flask = Flask(65, true) })); Assert.Equal((true, 240L), f.Outcome);
    }

    [Fact]
    public void The_keyboard_screens_of_the_life_flask_are_no_permission()
    {
        var f = new ManaFlask();
        Assert.False(f.Press(On, At(100) with { Controller = true }));
        Assert.False(f.Press(On, At(100, 900)));                // the life flask brought them up, the player still holds the controller
        Assert.True(f.Press(On, At(100, 1500)));                // really changed to mouse and keyboard
    }

    [Fact]
    public void Off_until_turned_on()
    {
        var s = new RadarSettings();
        Assert.False(s.AutoManaFlask.Enabled); Assert.False(s.AutoManaFlask.WithController);
        Assert.Empty(FeatureToggles.Unregistered());
    }

    [Fact]
    public void The_key_is_the_one_in_the_game()
    {
        const string ini = "[GENERAL]\nuser_input_mode=mouse\n[ACTION_KEYS]\nuse_flask_in_slot2=81\n[WASD_ACTION_KEYS]\nuse_flask_in_slot2=69\n";
        Assert.Equal((81, 69), (GameKeys.Parse(ini).ManaFor(false), GameKeys.Parse(ini).ManaFor(true)));
        Assert.Equal(69, GameKeys.Parse(ini.Replace("=mouse", "=wasd")).ManaFor(false));
        Assert.Equal((0x31, 0x32), (GameKeys.Parse(ini).For(false), GameKeys.Parse("").ManaFor(false)));
        Assert.Equal(0, GameKeys.Parse("[ACTION_KEYS]\nuse_flask_in_slot2=50 2").ManaFor(false));       // with Ctrl
    }

    [Fact]
    public void Its_key_can_not_be_one_of_the_overlay()
    {
        var s = new RadarSettings { ToggleHotkeys = [new() { FeatureId = "showTerrain", Vk = 0x35 }] };
        s.AutoFlask.Enabled = s.AutoManaFlask.Enabled = true;
        Assert.Null(FeatureToggles.FlaskKeyProblem(s, 0x32, "mana")); Assert.Null(FeatureToggles.FlaskKeyProblem(s, 0x31));
        Assert.Contains("mana flask", FeatureToggles.FlaskKeyProblem(s, 0x35, "mana")); Assert.Contains("mana flask", FeatureToggles.FlaskKeyProblem(s, 0, "mana"));
        Assert.NotNull(FeatureToggles.FlaskKeyProblem(s, 0x78, "mana"));    // F9 closes the overlay
        Assert.NotNull(FeatureToggles.ValidateBinding(s, 0x32));
    }
}
