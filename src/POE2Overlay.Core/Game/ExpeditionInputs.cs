namespace POE2Overlay.Core.Game;

/// <summary>What the expedition planner was fed, in named parts, so that a new state can say WHICH part changed. Pure logic.</summary>
public sealed class ExpeditionInputs
{
    /// <summary>A class on purpose: <see cref="HashCode"/> is a struct, and handed to a lambda only its copy gets the values. Every part then
    /// hashed the same, and no change ever re-planned the route (found 2026-12-24).</summary>
    public sealed class Mark
    {
        private HashCode _h;
        public void Add<T>(T value) => _h.Add(value);
        public int Value => _h.ToHashCode();
    }

    private readonly Dictionary<string, (int Sig, string Info)> _parts = new();
    public IReadOnlyDictionary<string, (int Sig, string Info)> Parts => _parts;

    public void Set(string name, string info, Action<Mark> feed) { var m = new Mark(); feed(m); _parts[name] = (m.Value, info); }

    public List<string> ChangedSince(ExpeditionInputs? before) =>
        _parts.Where(kv => before == null || !before._parts.TryGetValue(kv.Key, out var o) || o.Sig != kv.Value.Sig).Select(kv => kv.Key).ToList();
}

/// <summary>How many explosives there are. The game only shows the count (HUD) near the detonator; until then it is assumed by the kind of
/// expedition: a Grand Expedition (an island, area code "ExpeditionLogBook_*") has about 15, the one inside a map 5 (✓ live 2026-12-24, MapMire,
/// without the Atlas passives that add more).</summary>
public sealed class ExpeditionBudget
{
    public static bool IsGrand(string? areaCode) => areaCode?.StartsWith("Expedition", StringComparison.Ordinal) == true;

    private const int SameReads = 3;
    private int _read;            // the last total the game showed in this area; 0 = never
    private int _next, _times;    // another total, waiting to repeat
    /// <summary>True once the game has shown the count in this area.</summary>
    public bool Read => _read > 0;
    public void Reset() => _read = _next = _times = 0;

    /// <summary>Total of this expedition, placed ones included. <paramref name="hudLeft"/> = what the game shows, -1 when it can't be read: a
    /// blink of the HUD keeps the last total. While an explosive is placed or taken back, the HUD and the entity list change at different moments
    /// and the sum is off by one, so with something placed a new total only counts when it repeats.</summary>
    public int Total(int hudLeft, int placed, int assumed)
    {
        if (hudLeft >= 0 && hudLeft + placed is > 0 and var seen)
        {
            _times = seen == _next ? _times + 1 : 1; _next = seen;
            if (placed == 0 && !Read || _times >= SameReads) _read = seen;
        }
        return Read ? _read : Math.Max(assumed, placed);
    }
}
