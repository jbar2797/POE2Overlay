using POE2Overlay.App.Config;
using POE2Overlay.App.Input;
using POE2Overlay.Core.Game;
using Xunit;

namespace POE2Overlay.Tests;

/// <summary>The only part of the program that presses a key: every reason not to has a case here.</summary>
public sealed class LifeFlaskTests
{
    private static readonly LifeFlask.Rule On = new(true, 65f, false);
    private static LifeFlask.Moment At(int life, long now = 0) => new(true, true, false, false, false, new(life, 1000, 0, 0, 0, 0), now);

    [Fact]
    public void Presses_only_below_the_chosen_life()
    {
        var f = new LifeFlask();
        Assert.False(f.Press(On, At(1000))); Assert.False(f.Press(On, At(650)));
        Assert.Equal("Ready", f.Status);
        Assert.True(f.Press(On, At(649)));
    }

    [Fact]
    public void When_the_flask_can_not_be_read_there_is_only_the_clock()
    {
        var f = new LifeFlask();
        Assert.True(f.Press(On, At(600)));                      // even when the computer has just started
        Assert.False(f.Press(On, At(600, 2499)));
        Assert.True(f.Press(On, At(600, 2500)));
        Assert.False(f.Press(On, At(600, 2600) with { GameInFront = false }));      // a pause does not shorten the wait
        Assert.False(f.Press(On, At(600, 2700)));
    }

    public static TheoryData<string> Reasons => ["off", "area", "front", "screen", "wrong", "unread", "dead", "nothing", "controller"];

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
            "wrong" => (On, low with { LifeWrong = true }),
            "unread" => (On, low with { Life = null }),
            "dead" => (On, At(0)),
            "nothing" => (On, low with { Life = new(100, 0, 0, 0, 0, 0) }),
            _ => (On, low with { Controller = true }),
        };
        var f = new LifeFlask();
        Assert.False(f.Press(rule, m));
        Assert.NotEqual("Ready", f.Status);
        Assert.True(f.Press(On, low));                          // and it starts again by itself
    }

    [Fact]
    public void With_a_controller_when_the_player_allows_it()
        => Assert.True(new LifeFlask().Press(Pad, WithPad(100, 75, 0)));

    [Fact]
    public void Reserved_life_does_not_count()
        => Assert.False(new LifeFlask().Press(On, At(0) with { Life = new(400, 400, 0, 0, 0, 0) }));

    [Fact]
    public void Off_for_everyone_until_turned_on()
    {
        var s = new RadarSettings();
        Assert.False(s.AutoFlask.Enabled); Assert.False(s.AutoFlask.WithController);
        Assert.Empty(FeatureToggles.Unregistered());
    }

    // ── the flask itself ──
    private static Poe2Live.LifeFlaskState Flask(int charges, bool healing = false, bool atOnce = false) => new(charges, 10, healing, atOnce);
    private static readonly LifeFlask.Rule Pad = On with { WithController = true };
    private static LifeFlask.Moment WithPad(int life, int charges, long now, bool healing = false) => At(life, now) with { Controller = true, Flask = Flask(charges, healing) };

    /// <summary>Life moves in a straight line, one frame every 10 ms; true when it pressed on the way.</summary>
    private static bool Move(LifeFlask f, int from, int to, long start, int ms, Poe2Live.LifeFlaskState flask)
    {
        var pressed = false;
        for (var t = 0; t <= ms; t += 10) pressed |= f.Press(On, At(from + (to - from) * t / ms, start + t) with { Flask = flask });
        return pressed;
    }

    [Fact]
    public void Without_danger_one_drink_is_enough()
    {
        var f = new LifeFlask();
        Assert.False(f.Press(On, At(600) with { Flask = Flask(50, healing: true) })); Assert.Equal("Your life flask is healing you", f.Status);
        Assert.False(Move(f, 600, 700, 10, 1000, Flask(50, healing: true)));
    }

    [Fact]
    public void Never_without_enough_charges()
    {
        var f = new LifeFlask();
        Assert.False(f.Press(On, At(100) with { Flask = Flask(9) })); Assert.Equal("Your life flask is empty", f.Status);
        Assert.True(f.Press(On, At(100) with { Flask = Flask(10) }));
    }

    [Fact]
    public void The_last_drink_is_kept_for_danger()
    {
        var f = new LifeFlask();
        Assert.False(f.Press(On, At(600) with { Flask = Flask(19) })); Assert.Equal("Keeping the last drink for danger", f.Status);
        Assert.True(f.Press(On, At(300) with { Flask = Flask(19) }));
    }

    [Fact]
    public void Life_that_runs_out_does_not_wait_for_the_line() => Assert.True(Move(new(), 1000, 700, 0, 600, Flask(50)));      // 50 % a second, and still over 65 %

    [Fact]
    public void After_a_hit_the_next_one_is_expected()
    {
        // Half of the life gone at once, and calm for a second: nothing is running out, but another one like it would kill.
        string? Then(int shield)
        {
            var f = new LifeFlask(); string? why = null;
            for (var t = 0; t <= 2600; t += 10)
                if (f.Press(On, At(0, t) with { Life = new(t < 1000 ? 1000 : 480, 1000, 0, 0, shield, shield), Flask = Flask(50, healing: true) }) && t > 1900) why = f.Reason;
            return why;
        }
        Assert.Equal("the next hit could kill", Then(shield: 0));
        Assert.Null(Then(shield: 900));                         // the shield takes that one
    }

    [Fact]
    public void In_danger_it_drinks_again_while_the_flask_heals_and_only_as_often_as_that_helps()
    {
        int Drinks(bool atOnce)
        {
            var (f, charges, drinks) = (new LifeFlask(), 75, 0);
            for (var t = 0; t < 2000; t += 10)
                if (f.Press(On, At(390 - t / 10, t) with { Flask = Flask(charges, true, atOnce) })) { charges -= 10; drinks++; }
            return drinks;
        }
        Assert.Equal(1, Drinks(atOnce: false));     // one more waits its turn: a third would do nothing now
        Assert.Equal(7, Drinks(atOnce: true));      // each one heals the moment it is drunk
    }

    [Theory, InlineData(65, false), InlineData(75, true), InlineData(65, true)]     // costs charges, costs none (hideout), both
    public void Notices_that_it_was_drunk(int charges, bool healing)
    {
        var f = new LifeFlask();
        Assert.True(f.Press(On, At(600, 1000) with { Flask = Flask(75) })); Assert.Null(f.Outcome);
        Assert.True(f.NeedsFlask(On, new(1000, 1000, 0, 0, 0, 0)));
        Assert.False(f.Press(On, At(900, 1100) with { Flask = Flask(charges, healing) }));
        Assert.Equal((true, 100L), f.Outcome); Assert.False(f.NeedsFlask(On, new(1000, 1000, 0, 0, 0, 0)));
        f.Press(On, At(900, 1200) with { Flask = Flask(charges, healing) });
        Assert.Null(f.Outcome);                                 // said once
    }

    [Fact]
    public void A_press_that_does_nothing_is_tried_again_less_and_less_often()
    {
        var f = new LifeFlask(); var at = new List<int>();
        for (var t = 0; t < 20_000; t += 10) if (f.Press(On, At(300, t) with { Flask = Flask(75) })) at.Add(t);
        Assert.Equal(500, at[1] - at[0]);
        Assert.InRange(at[^1] - at[^2], 3000, 3500);
        Assert.InRange(at.Count, 6, 10);
        Assert.True(f.Press(On, At(300, 20_500) with { Flask = Flask(76) }) || f.Press(On, At(300, 20_510) with { Flask = Flask(76) }));    // it gained charges
    }

    [Fact]
    public void A_lost_press_during_a_heal_is_tried_again()
    {
        var f = new LifeFlask(); var at = new List<int>();
        for (var t = 0; t < 1200; t += 10) if (f.Press(On, At(390 - t / 10, t) with { Flask = Flask(75, healing: true) })) at.Add(t);
        Assert.True(at.Count >= 2, $"{at.Count} presses");
    }

    [Fact]
    public void With_a_controller_the_key_is_pressed_again_on_the_keyboard_screens()
    {
        var f = new LifeFlask();
        Assert.True(f.Press(Pad, WithPad(300, 75, 0)));
        Assert.False(f.Press(Pad, WithPad(300, 75, 40)));
        Assert.False(f.Press(Pad, At(300, 50) with { Flask = Flask(75) }));
        Assert.True(f.Press(Pad, At(300, 150) with { Flask = Flask(75) }));
        Assert.False(f.Press(Pad, At(300, 160) with { Flask = Flask(75) }));
        Assert.False(f.Press(Pad, At(300, 240) with { Flask = Flask(65, true) }));
        Assert.Equal((true, 240L), f.Outcome);
    }

    [Fact]
    public void With_a_controller_not_again_when_the_first_press_was_enough()
    {
        var f = new LifeFlask();
        Assert.True(f.Press(Pad, WithPad(600, 75, 0)));
        Assert.False(f.Press(Pad, At(600, 60) with { Flask = Flask(65, true) }));
        Assert.False(f.Press(Pad, At(650, 400) with { Flask = Flask(65, true) }));
    }

    [Fact]
    public void With_a_controller_it_has_to_see_the_flask()
        => Assert.False(new LifeFlask().Press(Pad, At(100) with { Controller = true }));

    // ── its key ──
    [Fact]
    public void The_key_is_the_one_in_the_game()
    {
        const string ini = "\uFEFF[GENERAL]\r\nuser_input_mode=mouse\r\nauto_input_method_switching=true\r\n[ACTION_KEYS]\r\nuse_flask_in_slot1=81\r\n[WASD_ACTION_KEYS]\r\nuse_flask_in_slot1=69\r\nuse_flask_in_slot2=50\r\n";
        Assert.Equal(new GameKeys(81, 69, true), GameKeys.Parse(ini));
        Assert.Equal(new GameKeys(69, 69, false), GameKeys.Parse(ini.Replace("=mouse", "=wasd").Replace("=true", "=false")));
        Assert.Equal((81, 69), (GameKeys.Parse(ini).For(false), GameKeys.Parse(ini).For(true)));    // the game uses the WASD list with a controller
        Assert.Equal(GameKeys.Default, GameKeys.Parse(""));
    }

    [Theory, InlineData("49", 49), InlineData("49 0", 49), InlineData("49 2", 0), InlineData("0", 0), InlineData("5", 0), InlineData("", 0), InlineData("x", 0)]
    public void Only_one_key_of_the_keyboard(string value, int vk) => Assert.Equal(vk, GameKeys.Parse($"[WASD_ACTION_KEYS]\nuse_flask_in_slot1={value}").Controller);

    [Fact]
    public void Its_key_can_not_be_one_of_the_overlay()
    {
        var s = new RadarSettings { ToggleHotkeys = [new() { FeatureId = "showTerrain", Vk = 0x35 }] };
        Assert.Null(FeatureToggles.FlaskKeyProblem(s, 0x31));
        Assert.NotNull(FeatureToggles.FlaskKeyProblem(s, 0x78));    // F9 closes the overlay
        Assert.NotNull(FeatureToggles.FlaskKeyProblem(s, 0x35));    // bound by the player
        Assert.NotNull(FeatureToggles.FlaskKeyProblem(s, 0));
        Assert.Null(FeatureToggles.ValidateBinding(s, 0x31));
        s.AutoFlask.Enabled = true;
        Assert.NotNull(FeatureToggles.ValidateBinding(s, 0x31));    // and the other way round
        Assert.Null(FeatureToggles.FlaskKeyProblem(s, 0x31));
        Assert.False(new LifeFlask().Press(On, At(100) with { KeyProblem = "x" }));
    }

    [Fact]
    public void Windows_gets_the_size_it_expects() => Assert.Equal(40, KeyPress.InputSize);
}
