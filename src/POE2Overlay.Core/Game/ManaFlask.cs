namespace POE2Overlay.Core.Game;

/// <summary>When the automatic mana flask presses its key (pure logic, like <see cref="LifeFlask"/>). Simpler: running out of mana kills nobody, so there is one line and no danger, one drink
/// at a time, and never a press without having read the flask. The life flask goes first.
/// <para><b>With a controller</b> it does what the life flask does: the first press brings the keyboard screens up, the second one counts (not confirmed live for either).</para></summary>
public sealed class ManaFlask
{
    /// <summary>One frame. <paramref name="Vitals"/>, <paramref name="Flask"/>: null = could not be read. <paramref name="LifeFirst"/>: the life flask was pressed and nothing is known of it yet.
    /// <paramref name="KeyProblem"/>: why the key can't be pressed. <paramref name="Now"/> in milliseconds.</summary>
    public readonly record struct Moment(bool GameInFront, bool InGame, bool ScreenOpen, bool Controller, bool ManaWrong, bool LifeFirst, Poe2Live.Vitals? Vitals, long Now,
        Poe2Live.FlaskState? Flask = null, string? KeyProblem = null);

    /// <summary>The player's choice: the line in percent of the mana that is not reserved.</summary>
    public readonly record struct Rule(bool Enabled, float BelowPct, bool WithController);

    /// <summary>How long a press has to show, with the keyboard and with a controller, and when the second press follows. The life flask's numbers.</summary>
    private const int Shows = 400, ShowsController = 1500, SecondPress = 100;
    /// <summary>A press that did nothing is tried again after this, then after twice as long, up to the last one.</summary>
    private const int FirstRetry = 100, LastRetry = 3000;
    /// <summary>The wait after a drink: with its effect in sight, with a flask that gives a part at once, and when the effect was never seen. "flask_effect_mana" is not confirmed live: if the
    /// game calls it something else, only this wait keeps the charges from going one after the other.</summary>
    private const int Settle = 300, SettleAtOnce = 1000, SettleUnseen = 3000;
    /// <summary>A press with a controller shows the keyboard screens for 0.9 s: within this the player still has the controller in the hands.</summary>
    private const int StillController = 1500;

    private long? _pressedAt, _keyboardSince, _controllerAt;
    private long _notBefore;
    private (int Charges, long Until, bool Controller)? _watching;
    private int _failures, _failedAt;
    private int? _cost;
    private int _costOf;
    private bool _effectSeen;

    /// <summary>What it is doing, in the player's words.</summary>
    public string Status { get; private set; } = "Off";

    /// <summary>Why it pressed, for the log.</summary>
    public string Reason { get; private set; } = "";

    /// <summary>What came of the last press, only in the frame in which it is known.</summary>
    public (bool Drunk, long Ms)? Outcome { get; private set; }

    /// <summary>Whether the flask has to be read in this frame: it may be needed, or a press is waiting to be seen.</summary>
    public bool NeedsFlask(in Rule rule, Poe2Live.Vitals? vitals) => rule.Enabled && (_watching != null || vitals is { ManaUnreserved: > 0 } v && v.ManaPct < rule.BelowPct);

    /// <summary>Whether to press the key in this frame. Has to be asked in every frame.</summary>
    public bool Press(in Rule rule, in Moment m)
    {
        Outcome = null;
        if (!rule.Enabled) { (_watching, Status) = (null, "Off"); return false; }
        if (m.Controller) _controllerAt = m.Now;
        if (m.Flask is { Healing: true }) _effectSeen = true;
        Watch(m);
        if (WhyNot(rule, m) is { } why) { Status = why; return false; }
        Status = "Ready";
        if (m.Vitals!.Value.ManaPct >= rule.BelowPct) return false;

        if (m.Flask is not { } f) { Status = "Paused: your mana flask can't be read"; return false; }
        var cost = _costOf == f.PerUse && _cost is { } c ? Math.Min(c, f.PerUse) : f.PerUse;
        if (f.Healing) { Status = "Your mana flask is working"; return false; }
        if (f.Charges < cost) { Status = "Your mana flask is empty"; return false; }
        if (m.LifeFirst) { Status = "Waiting for your life flask"; return false; }
        if (_failures > 0 && f.Charges > _failedAt) (_failures, _notBefore) = (0, 0);

        Status = "Mana is low";
        if (_watching is { } w)
        {
            // Asked for with a controller, and the keyboard screens are up: now the key counts.
            if (!w.Controller || m.Controller || _keyboardSince is not { } up || m.Now - up < SecondPress) return false;
            _watching = w with { Until = m.Now + Shows, Controller = false };
            Reason = "again, on the keyboard screens";
            return true;
        }
        if (m.Now < _notBefore) return false;
        (_pressedAt, _keyboardSince, Reason) = (m.Now, null, "under your line");
        _watching = (f.Charges, m.Now + (m.Controller ? ShowsController : Shows), m.Controller);
        return true;
    }

    /// <summary>Drunk = charges are gone or its effect began: in a hideout it costs none, and some flasks give everything at once.</summary>
    private void Watch(in Moment m)
    {
        if (_watching is not { } w) return;
        if (w.Controller && !m.Controller) _keyboardSince ??= m.Now;
        if (m.Flask is { } f && (f.Charges < w.Charges || f.Healing))
        {
            if (f.Charges < w.Charges) (_cost, _costOf) = (w.Charges - f.Charges, f.PerUse);
            var wait = f.HealsAtOnce ? SettleAtOnce : _effectSeen ? Settle : SettleUnseen;
            (_watching, _failures, _notBefore, Outcome) = (null, 0, m.Now + wait, (true, m.Now - _pressedAt!.Value));
        }
        else if (m.Now >= w.Until)
        {
            _notBefore = m.Now + Math.Min(FirstRetry << Math.Min(_failures++, 10), LastRetry);
            (_watching, _failedAt, Outcome) = (null, w.Charges, (false, m.Now - _pressedAt!.Value));
        }
    }

    private string? WhyNot(in Rule rule, in Moment m)
        => !m.InGame ? "Waiting: you are not in an area"
            : m.ManaWrong || m.Vitals is not { } v ? "Paused: your mana can't be read"
            : v.HpCur <= 0 ? "Paused: your character is dead"
            : v.ManaUnreserved <= 0 ? "Paused: you have no mana that is not reserved"
            : !m.GameInFront ? "Paused: the game is not in front"
            // Also right after: the life flask may have brought the keyboard screens up.
            : !rule.WithController && _controllerAt is { } at && m.Now - at < StillController ? "Paused: you are playing with a controller"
            : m.KeyProblem is { } key ? "Paused: " + key
            : m.ScreenOpen ? "Paused: a game screen is open"
            : null;
}
