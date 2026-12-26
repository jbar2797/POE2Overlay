using POE2Overlay.Core.Game;
using Xunit;
using Xunit.Abstractions;

namespace POE2Overlay.Tests;

/// <summary>The automatic life flask in made-up fights: life, damage and the flask move every 5 ms, and a press takes 0.1 s to arrive, as measured in the game on 2026-12-25.
/// Nobody knows for certain what the game does with a second drink while the first one heals, so every fight is fought both ways: it waits for the first, or it is lost.</summary>
public sealed class LifeFlaskFightTests(ITestOutputHelper output)
{
    private const int Max = 1399, StepMs = 5, ArrivesMs = 100;

    /// <summary>The flask: 920 life in 3 s, a part of it at once, 7 of 75 charges for each drink.</summary>
    private sealed record Kind(float AtOnce, bool Waits, int Charges = 75, int Cost = 7, float Amount = 920, float Seconds = 3);

    private delegate bool Player(in LifeFlask.Moment m);
    private sealed record End(bool Alive, int Drinks, float Lowest, double At);

    /// <param name="damage">Life lost in the step that starts at this many seconds.</param>
    private static End Fight(Player player, Kind kind, Func<double, double> damage, double seconds, bool pad = false, float start = Max)
    {
        double life = start, healLeft = 0, waiting = 0, lowest = life; var (charges, drinks) = (kind.Charges, 0);
        var arrivals = new Queue<long>(); var (perStep, keyboardFrom, keyboardTo) = (kind.Amount * (1 - kind.AtOnce) / kind.Seconds * StepMs / 1000, long.MaxValue, long.MinValue);
        for (long now = 0; now < seconds * 1000; now += StepMs)
        {
            life -= damage(now / 1000.0);
            if (life <= 0) return new(false, drinks, 0, now / 1000.0);
            while (arrivals.Count > 0 && arrivals.Peek() <= now)
            {
                arrivals.Dequeue();
                if (charges < kind.Cost) continue;
                charges -= kind.Cost; drinks++; life += kind.Amount * kind.AtOnce;
                if (kind.AtOnce >= 1) continue;
                if (healLeft > 0 && kind.Waits) waiting += kind.Seconds; else if (healLeft <= 0 || !kind.Waits) healLeft = kind.Seconds;
            }
            if (healLeft > 0) { life += perStep; healLeft -= StepMs / 1000.0; if (healLeft <= 0 && waiting > 0) (healLeft, waiting) = (kind.Seconds, waiting - kind.Seconds); }
            if (life >= Max) (life, healLeft, waiting) = (Max, 0, 0);
            lowest = Math.Min(lowest, life);

            var onPad = pad && !(now >= keyboardFrom && now < keyboardTo);
            var m = new LifeFlask.Moment(true, true, false, onPad, false, new((int)life, Max, 0, 0, 0, 0), now, new(charges, kind.Cost, healLeft > 0, kind.AtOnce > 0));
            if (!player(m)) continue;
            if (onPad) (keyboardFrom, keyboardTo) = (now + 50, now + 950);      // this press is lost, as it was in the game
            else arrivals.Enqueue(now + ArrivesMs);
        }
        return new(true, drinks, (float)(lowest / Max * 100), seconds);
    }

    private static Player New(bool pad = false) { var f = new LifeFlask(); var rule = new LifeFlask.Rule(true, 65, pad); return (in LifeFlask.Moment m) => f.Press(rule, m); }
    /// <summary>What most tools do, and this one did at first: one line, and nothing more while the flask heals.</summary>
    private static Player OneLine() { long next = 0; return (in LifeFlask.Moment m) => { if (m.Life!.Value.HpPct >= 65 || m.Flask!.Value.Healing || m.Now < next) return false; next = m.Now + 2500; return true; }; }

    private static double Pct(double perSecond) => perSecond / 100 * Max * StepMs / 1000;
    private static Func<double, double> Drain(double pct, double from = 0.5, double to = double.MaxValue) => t => t >= from && t < to ? Pct(pct) : 0;
    private static Func<double, double> Hits(double pct, double every, double from = 0.5) => t => t >= from && (long)((t - from) / every + 1e-9) != (long)((t - from - StepMs / 1000.0) / every + 1e-9) || Math.Abs(t - from) < 1e-9 ? pct / 100 * Max : 0;
    private static Func<double, double> Both(params Func<double, double>[] all) => t => all.Sum(d => d(t));

    public static readonly Dictionary<string, (Func<double, double> Damage, double Seconds)> Fights = new()
    {
        ["poison 20 %/s for 12 s"] = (Drain(20, 0.5, 12.5), 14),
        ["poison 30 %/s for 10 s"] = (Drain(30, 0.5, 10.5), 12),
        ["poison 45 %/s for 6 s"] = (Drain(45, 0.5, 6.5), 9),
        ["burning ground 60 %/s for 4 s"] = (Drain(60, 0.5, 4.5), 7),
        ["poison that builds up to 60 %/s"] = (t => t is >= 0.5 and < 6.5 ? Pct((t - 0.5) * 10) : 0, 9),
        ["a pack: 12 % every 0.4 s for 6 s"] = (t => t < 6.5 ? Hits(12, 0.4)(t) : 0, 9),
        ["a boss: 45 % every 1.6 s, five times"] = (t => t < 7.5 ? Hits(45, 1.6)(t) : 0, 10),
        ["one hit of 60 %, then bleeding 25 %/s for 5 s"] = (Both(t => Math.Abs(t - 0.5) < 1e-9 ? 0.6 * Max : 0, Drain(25, 0.5, 5.5)), 8),
        ["hits of 20 % each second and poison 20 %/s, 8 s"] = (t => t < 8.5 ? Hits(20, 1)(t) + Drain(20)(t) : 0, 11),
    };
    public static TheoryData<string, bool, bool> Every { get { var d = new TheoryData<string, bool, bool>(); foreach (var n in Fights.Keys) foreach (var waits in new[] { true, false }) foreach (var pad in new[] { true, false }) d.Add(n, waits, pad); return d; } }

    [Theory, MemberData(nameof(Every))]
    public void Lives_with_a_flask_that_heals_a_part_at_once(string fight, bool secondDrinkWaits, bool controller)
    {
        var (damage, seconds) = Fights[fight];
        var end = Fight(New(controller), new Kind(0.3f, secondDrinkWaits), damage, seconds, controller);
        Assert.True(end.Alive, $"dead at {end.At:0.0} s after {end.Drinks} drinks");
    }

    [Theory, InlineData("poison 30 %/s for 10 s"), InlineData("poison 45 %/s for 6 s"), InlineData("burning ground 60 %/s for 4 s")]
    public void One_fixed_line_does_not(string fight) => Assert.False(Fight(OneLine(), new Kind(0.3f, true), Fights[fight].Damage, Fights[fight].Seconds).Alive);

    [Fact]
    public void No_flask_saves_from_a_hit_larger_than_life() => Assert.False(Fight(New(), new Kind(1, true), t => Math.Abs(t - 1) < 1e-9 ? Max : 0, 3).Alive);

    [Fact]
    public void A_scratch_costs_nothing() => Assert.Equal(0, Fight(New(), new Kind(0.3f, true), t => t < 3 ? Hits(4, 1)(t) : 0, 5).Drinks);

    /// <summary>A fight of 10 s made of up to three things: a drain, a rhythm of hits and one hard hit.</summary>
    private static Func<double, double> Any(int seed)
    {
        var r = new Random(seed); var parts = new List<Func<double, double>>();
        double from = r.NextDouble() * 2, lasts = 1 + r.NextDouble() * 6, drain = 10 + r.NextDouble() * 45, every = 0.3 + r.NextDouble() * 1.7, hit = 5 + r.NextDouble() * 45, big = r.NextDouble() * 9, size = 30 + r.NextDouble() * 60;
        if (r.Next(3) > 0) parts.Add(Drain(drain, from, from + lasts));
        if (r.Next(3) > 0) { var rhythm = Hits(Math.Min(hit, 45 * every), every); parts.Add(t => t < 8 ? rhythm(t) : 0); }
        if (r.Next(3) == 0 || parts.Count == 0) parts.Add(t => t >= big && t - StepMs / 1000.0 < big ? size / 100 * Max : 0);
        return Both([.. parts]);
    }

    /// <summary>Drinks whenever it could help, and runs out of charges.</summary>
    private static Player Spender() { long next = 0; return (in LifeFlask.Moment m) => { if (m.Life!.Value.HpPct >= 92 || m.Now < next || m.Flask!.Value is { Healing: true, HealsAtOnce: false }) return false; next = m.Now + 150; return true; }; }

    /// <summary>The numbers of the rule were chosen on the first 1,500; the second 1,500 are there to see that they hold for others.</summary>
    [Theory, InlineData(0), InlineData(50_000)]
    public void Lives_far_more_often_than_one_fixed_line(int firstSeed)
    {
        int Alive(Func<Player> who, float atOnce) => Enumerable.Range(firstSeed, 1500).AsParallel().Count(s => Fight(who(), new Kind(atOnce, true), Any(s), 10).Alive);
        var (now, line, spender, slow, slowLine) = (Alive(() => New(), 0.3f), Alive(OneLine, 0.3f), Alive(Spender, 0.3f), Alive(() => New(), 0), Alive(OneLine, 0));
        output.WriteLine($"of 1500 fights from {firstSeed}: {now}, one line {line}, always drinking {spender}; nothing at once: {slow}, one line {slowLine}");
        Assert.True(now > line * 1.4 && now > spender, $"{now}, {line}, {spender}");
        Assert.True(slow > slowLine, $"{slow}, {slowLine}");
    }
}
