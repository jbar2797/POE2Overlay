namespace POE2Overlay.Core.Game;

/// <summary>When the automatic life flask presses its key (pure logic: the clock and everything it looks at come from outside). Tried against made-up fights in LifeFlaskFightTests.
/// <para><b>Two reasons to drink.</b> Life is under the player's line and no flask is healing. Or there is danger, whatever the line says: life would run out in moments, the next hit
/// like the last one would kill, or life is very low and still falling. In danger it drinks again although a flask is already healing, as often as that helps, down to the last charge.</para>
/// <para><b>It presses only when all of it is certain:</b> a reading that may be wrong, a window in front of the game or a dead character mean no.</para>
/// <para><b>With a controller</b> the game drops the flask key; what it does is change to its keyboard screens for about a second (✓ live 2026-12-25: after 50 ms, for 0.9 s). The drink that
/// press asked for got lost there, so the key is pressed once more as soon as those screens are up.</para></summary>
public sealed class LifeFlask
{
    /// <summary>One frame. <paramref name="Life"/>, <paramref name="Flask"/>: null = could not be read. <paramref name="KeyProblem"/>: why the key can't be pressed.
    /// <paramref name="Now"/> in milliseconds.</summary>
    public readonly record struct Moment(bool GameInFront, bool InGame, bool ScreenOpen, bool Controller, bool LifeWrong, Poe2Live.Vitals? Life, long Now,
        Poe2Live.FlaskState? Flask = null, string? KeyProblem = null);

    /// <summary>The player's choice: the line in percent of life. Danger doesn't wait for it.</summary>
    public readonly record struct Rule(bool Enabled, float BelowPct, bool WithController);

    // The numbers below were chosen by trying them in 1,500 random fights (2026-12-25): this rule lived through 1,151, one fixed line at 65 % through 702, and drinking all
    // the time through 865, because the charges run out.
    /// <summary>Seconds of life left that count as danger: sooner with a flask that heals nothing at once, later while one is healing, whose help is already in the number.</summary>
    private const float DangerSeconds = 3f, DangerSecondsSlow = 5f, DangerSecondsHealing = 2f;
    /// <summary>The next hit may be harder than the last one, and life goes on falling until it comes: that many seconds of the drain are added.</summary>
    private const float HitMargin = 1.5f, HitDrain = 0.5f;
    /// <summary>Very low life, as a part of the player's line.</summary>
    private const float VeryLow = 0.75f;
    /// <summary>With nearly all of the life there is nothing to heal, and the game ends the flask at full life.</summary>
    private const float NothingToHeal = 90f;
    /// <summary>After a drink, until the life it gave at once has been read. After a press: how long it has to show, with the keyboard and with a controller.</summary>
    private const int Settle = 150, Shows = 400, ShowsController = 1500, SecondPress = 100;
    /// <summary>A press that did nothing is tried again after this, then after twice as long, up to the last one.</summary>
    private const int FirstRetry = 100, LastRetry = 3000;
    /// <summary>When the flask can't be read there is only the clock.</summary>
    private const int Blind = 2500, BlindDanger = 1000;

    private readonly LifeTrend _trend = new();
    private long? _pressedAt, _keyboardSince;
    private long _notBefore;
    private (int Charges, int Life, long Until, bool Controller)? _watching;
    private int _failures, _failedAt;
    private int? _cost;
    private int _costOf;
    private bool _queued, _healsAtOnce;

    /// <summary>What it is doing, in the player's words.</summary>
    public string Status { get; private set; } = "Off";

    /// <summary>Why it pressed, for the log.</summary>
    public string Reason { get; private set; } = "";

    /// <summary>A press is waiting to be seen: the mana flask leaves the keyboard alone meanwhile.</summary>
    public bool Waiting => _watching != null;

    /// <summary>What came of the last press, only in the frame in which it is known: whether the flask was drunk, and after how long.</summary>
    public (bool Drunk, long Ms)? Outcome { get; private set; }

    /// <summary>Whether the flask has to be read in this frame: it may be needed, or a press is waiting to be seen.</summary>
    public bool NeedsFlask(in Rule rule, Poe2Live.Vitals? life) => rule.Enabled && (_watching != null || life is { } v && v.HpPct < Math.Max(rule.BelowPct, NothingToHeal));

    /// <summary>Whether to press the key in this frame. Has to be asked in every frame: it watches how life moves.</summary>
    public bool Press(in Rule rule, in Moment m)
    {
        if (rule.Enabled && m.InGame && !m.LifeWrong && m.Life is { HpUnreserved: > 0 } seen) _trend.Add(m.Now, seen.HpCur, seen.HpUnreserved);
        Watch(m);
        if (WhyNot(rule, m) is { } why) { Status = why; return false; }
        Status = "Ready";
        var life = m.Life!.Value;
        var healing = m.Flask is { Healing: true };
        if (!healing) _queued = false;
        var danger = Danger(rule, life, healing, _healsAtOnce || m.Flask is { HealsAtOnce: true });
        if (danger == null && life.HpPct >= rule.BelowPct) return false;

        if (m.Flask is { } f)
        {
            var cost = _costOf == f.PerUse && _cost is { } c ? Math.Min(c, f.PerUse) : f.PerUse;
            if (f.Charges < cost) { Status = "Your life flask is empty"; return false; }
            if (danger == null && healing) { Status = "Your life flask is healing you"; return false; }
            // The last drink is kept for danger.
            if (danger == null && f.Charges < 2 * cost) { Status = "Keeping the last drink for danger"; return false; }
            // A flask that heals nothing at once: another drink only follows the one that is healing, so one is enough.
            if (healing && _queued && !(f.HealsAtOnce || _healsAtOnce)) { Status = "Two drinks are healing you: this flask can't do more"; return false; }
            if (_failures > 0 && f.Charges > _failedAt) (_failures, _notBefore) = (0, 0);
        }
        else if (m.Controller) { Status = "Paused: your life flask can't be read"; return false; }
        else if (_pressedAt is { } at && m.Now - at < (danger != null ? BlindDanger : Blind)) { Status = "Life is low"; return false; }

        Status = "Life is low";
        if (_watching is { } w)
        {
            // Asked for with a controller, and the keyboard screens are up: now the key counts.
            if (!w.Controller || m.Controller || _keyboardSince is not { } up || m.Now - up < SecondPress) return false;
            _watching = w with { Until = m.Now + Shows, Controller = false };
            Reason = "again, on the keyboard screens";
            return true;
        }
        if (m.Now < _notBefore) return false;
        _pressedAt = m.Now; _keyboardSince = null; _queued |= healing;
        Reason = danger ?? "under your line";
        if (m.Flask is { } now) _watching = (now.Charges, life.HpCur, m.Now + (m.Controller ? ShowsController : Shows), m.Controller);
        return true;
    }

    /// <summary>Why waiting any longer could be death; null = no danger.</summary>
    private string? Danger(in Rule rule, in Poe2Live.Vitals life, bool healing, bool atOnce)
    {
        if (life.HpPct >= NothingToHeal) return null;
        if (_trend.SecondsLeft(life.HpCur) < (healing ? DangerSecondsHealing : atOnce ? DangerSeconds : DangerSecondsSlow)) return "life is running out";
        if (life.HpCur + Math.Max(0, life.EsCur) <= _trend.Hit * HitMargin + Math.Max(0, _trend.Drain) * HitDrain) return "the next hit could kill";
        var low = Math.Min(rule.BelowPct * VeryLow, 50f);
        return life.HpPct < low && (!healing || _trend.Drain > 0) ? "life is very low" : null;
    }

    /// <summary>Drunk = its effect began or charges are gone. Both count: in a hideout it costs none, and some flasks heal at once.</summary>
    private void Watch(in Moment m)
    {
        Outcome = null;
        if (_watching is not { } w) return;
        if (w.Controller && !m.Controller) _keyboardSince ??= m.Now;
        if (m.Flask is { } f && (f.Charges < w.Charges || f.Healing && !_queued))
        {
            if (f.Charges < w.Charges) (_cost, _costOf) = (w.Charges - f.Charges, f.PerUse);
            // Other equipment can make any flask heal at once: seen in how life jumps.
            if (m.Life is { } l && l.HpCur - w.Life > l.HpUnreserved / 10) _healsAtOnce = true;
            (_watching, _failures, _notBefore, Outcome) = (null, 0, m.Now + Settle, (true, m.Now - _pressedAt!.Value));
        }
        else if (m.Now >= w.Until)
        {
            _notBefore = m.Now + Math.Min(FirstRetry << Math.Min(_failures++, 10), LastRetry);
            // It did nothing, so nothing waits behind the drink that is healing either.
            (_watching, _failedAt, _queued, Outcome) = (null, w.Charges, false, (false, m.Now - _pressedAt!.Value));
        }
    }

    private static string? WhyNot(in Rule rule, in Moment m)
        => !rule.Enabled ? "Off"
            : !m.InGame ? "Waiting: you are not in an area"
            : m.LifeWrong || m.Life is not { HpUnreserved: > 0 } life ? "Paused: your life can't be read"
            : life.HpCur <= 0 ? "Paused: your character is dead"
            : !m.GameInFront ? "Paused: the game is not in front"
            : m.Controller && !rule.WithController ? "Paused: you are playing with a controller"
            : m.KeyProblem is { } key ? "Paused: " + key
            : m.ScreenOpen ? "Paused: a game screen is open"
            : null;
}
