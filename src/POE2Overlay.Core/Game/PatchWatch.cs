namespace POE2Overlay.Core.Game;

/// <summary>What the overlay reads from the game, by what it is for. The checks are in Poe2Live.Health.cs and in the features themselves.</summary>
public enum Reading
{
    Character, AreaName, AreaLevel, Terrain, Entities, Position, Camera, Map, Life, Mana, Side, Monsters, Rarity, Icons, Items, League, Interface,
    // Only while the player uses them.
    Expedition, Atlas, Ritual, Runeforge, Exchange, Temple,
}

public enum ReadingState { NotSeen, Good, Wrong }

/// <summary>
/// Decides, from many checks, which readings a game patch broke. Pure logic.
/// <para>The places in memory can't change while the game runs. So a reading that proved right stays right for the whole session: what looks odd
/// later is a cutscene, a loading screen or something the check didn't think of, never a patch. Only one that has never been right can be wrong, and
/// it takes many checks over some time, because an area that is still loading looks broken too.</para>
/// </summary>
public sealed class PatchWatch
{
    /// <summary>Good checks in a row that prove a reading.</summary>
    public const int Proof = 3;
    /// <summary>Bad checks, with none good in between, and the time they have to cover, before a reading counts as wrong.</summary>
    public const int BadEnough = 12;
    public const long BadForMs = 15_000;
    /// <summary>The same for what a cutscene upsets: the story opens with a long one.</summary>
    public const long CutsceneMs = 90_000;
    /// <summary>How long to wait after the first bad news, so that all of it is told at once.</summary>
    public const long GatherMs = 5_000;
    /// <summary>A gap this long between two checks (loading screen, menu) starts the count of bad ones again.</summary>
    public const long GapMs = 5_000;

    private sealed class Entry { public ReadingState State; public int Good, Bad; public long BadSince, SeenAt; public string Detail = ""; public bool Told; }
    private readonly Entry[] _all = Enum.GetValues<Reading>().Select(_ => new Entry()).ToArray();
    private readonly Lock _lock = new();
    private long _newsAt;

    public readonly record struct Row(Reading Reading, ReadingState State, string Detail);

    /// <summary>One check. <paramref name="good"/>: null = nothing to look at.</summary>
    public void Observe(Reading reading, bool? good, long now, string detail = "")
    {
        if (good is not { } ok) return;
        lock (_lock)
        {
            var e = _all[(int)reading];
            var gap = now - e.SeenAt > GapMs; e.SeenAt = now;
            if (ok)
            {
                e.Bad = 0; e.Detail = detail;
                if (e.State != ReadingState.Good && ++e.Good >= Proof) { e.State = ReadingState.Good; e.Told = false; }
                return;
            }
            e.Good = 0;
            if (e.State == ReadingState.Good) return;
            e.Detail = detail;
            if (e.State == ReadingState.Wrong) return;
            if (gap || e.Bad == 0) { e.Bad = 0; e.BadSince = now; }
            if (++e.Bad < BadEnough || now - e.BadSince < (reading is Reading.Camera or Reading.Position or Reading.Map ? CutsceneMs : BadForMs)) return;
            e.State = ReadingState.Wrong;
            if (_newsAt == 0) _newsAt = now + GatherMs;
        }
    }

    /// <summary>For a reading whose own watcher (<see cref="MonsterReadCheck"/>) proved it wrong, with evidence gathered while playing: it wins over an earlier proof.</summary>
    public void Refute(Reading reading, long now, string detail)
    {
        lock (_lock)
        {
            if (_all[(int)reading] is not { State: not ReadingState.Wrong } e) return;
            e.State = ReadingState.Wrong; e.Detail = detail; e.Good = 0;
            if (_newsAt == 0) _newsAt = now + GatherMs;
        }
    }

    public ReadingState this[Reading reading] { get { lock (_lock) return _all[(int)reading].State; } }
    public bool Wrong(Reading reading) => this[reading] == ReadingState.Wrong;
    public bool AnyWrong { get { lock (_lock) return _all.Any(e => e.State == ReadingState.Wrong); } }

    public IReadOnlyList<Row> Rows() { lock (_lock) return [.. _all.Select((e, i) => new Row((Reading)i, e.State, e.Detail))]; }

    /// <summary>The readings that went wrong and the player doesn't know about yet; empty most of the time. Each one is given once.</summary>
    public IReadOnlyList<Reading> TakeNews(long now)
    {
        lock (_lock)
        {
            if (_newsAt == 0 || now < _newsAt) return [];
            _newsAt = 0;
            var news = new List<Reading>();
            for (var i = 0; i < _all.Length; i++)
                if (_all[i] is { State: ReadingState.Wrong, Told: false } e) { e.Told = true; news.Add((Reading)i); }
            return news;
        }
    }
}
