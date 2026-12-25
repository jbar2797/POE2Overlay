namespace POE2Overlay.Core.Game;

/// <summary>
/// Notices when a game patch moved what the radar reads to tell a living, killable enemy (its health, the "targetable" flag). Without this the map would
/// just be missing enemies. When a reading can't be trusted it says so, and the radar goes back to showing too much. Pure logic, one per reader thread.
/// </summary>
public sealed class MonsterReadCheck
{
    /// <summary>Different targetable monsters without health before the health reading is given up.</summary>
    public const int Enough = 20;
    /// <summary>Monsters that died while "not targetable". A few are normal: possession spirits run out on their own.</summary>
    public const int EnoughDeaths = 10;

    private readonly HashSet<uint> _living = new(), _noHealth = new();
    private int _targetableDeaths, _otherDeaths;
    private bool _flagSeen, _healthSeen;

    public bool FlagBroken { get; private set; }
    public bool HealthBroken { get; private set; }
    /// <summary>The flag may hide a monster: it has read 1 on some monster, and nothing says it is wrong.</summary>
    public bool FlagTrusted => _flagSeen && !FlagBroken;

    /// <summary>Entity ids start again in each area.</summary>
    public void NewArea() { _living.Clear(); _noHealth.Clear(); }

    /// <summary>One hostile monster in one pass. <paramref name="targetable"/>: the flag as read; null = it has none, or it could not be read.</summary>
    public void Observe(uint id, bool? targetable, int hpCur, int hpMax)
    {
        if (targetable == true) _flagSeen = true;
        if (hpMax > 0) _healthSeen = true;

        if (!_healthSeen && targetable == true && _noHealth.Add(id) && _noHealth.Count >= Enough) HealthBroken = true;
        if (_healthSeen) HealthBroken = false;

        if (hpMax <= 0) return;
        if (hpCur > 0) { _living.Add(id); return; }
        if (!_living.Remove(id) || targetable is not { } flag) return;
        if (flag) _targetableDeaths++; else _otherDeaths++;
        if (_otherDeaths >= EnoughDeaths && _otherDeaths > _targetableDeaths) FlagBroken = true;
    }
}
