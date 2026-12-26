namespace POE2Overlay.Core.Game;

/// <summary>How the player's life has been moving for the last seconds (pure logic). Only life: what the energy shield absorbs is no loss, and poison or bleeding,
/// which go through the shield, are.</summary>
public sealed class LifeTrend
{
    private const int KeepMs = 2500, StepMs = 15, DrainMs = 800, HitMs = 120, GapMs = 500;
    private readonly Queue<(long At, int Life)> _seen = new();
    private readonly Queue<(long At, int Lost)> _hits = new();
    private long _last = long.MinValue;
    private int _max, _lastLife;

    /// <summary>Life lost each second, healing already taken off: from the last 0.8 s, so that one hit is not mistaken for a drain. 0 or less = not falling.</summary>
    public float Drain { get; private set; }

    /// <summary>The most life lost at once (within 0.12 s) in the last 2.5 s: the next one may be the same.</summary>
    public int Hit { get; private set; }

    /// <summary>Seconds until life runs out if nothing changes.</summary>
    public float SecondsLeft(int life) => Drain > 0 ? life / Drain : float.PositiveInfinity;

    public void Add(long now, int life, int max)
    {
        // Another area, a loading screen, other equipment: what was seen before says nothing now.
        if (now < _last || _last != long.MinValue && now - _last > GapMs || max != _max) { _seen.Clear(); _hits.Clear(); _max = max; _last = long.MinValue; }
        if (_last != long.MinValue && now - _last < StepMs && life >= _lastLife) return;       // a loss is never left for the next frame
        (_last, _lastLife) = (now, life);
        _seen.Enqueue((now, life));
        while (now - _seen.Peek().At > DrainMs) _seen.Dequeue();
        var (at, before) = _seen.Peek();
        // The first moments count as if they were a longer time: a single hit there would look like certain death.
        Drain = now == at ? 0 : (before - life) * 1000f / Math.Max(now - at, DrainMs / 2);

        var top = life;
        foreach (var s in _seen) if (now - s.At <= HitMs && s.Life > top) top = s.Life;
        if (top > life) _hits.Enqueue((now, top - life));
        while (_hits.Count > 0 && now - _hits.Peek().At > KeepMs) _hits.Dequeue();
        Hit = 0;
        foreach (var h in _hits) Hit = Math.Max(Hit, h.Lost);
    }
}
