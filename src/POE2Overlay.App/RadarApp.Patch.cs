using POE2Overlay.App.Config;
using POE2Overlay.App.Diagnostics;
using POE2Overlay.Core.Game;

namespace POE2Overlay.App;

/// <summary>After a game patch: what still reads right, what was found again, and what is turned off because it can't be trusted (<see cref="PatchWatch"/>).
/// Nothing wrong is ever drawn as if it were right, and the player is told once, in plain words.</summary>
public sealed partial class RadarApp
{
    private readonly GameLayout _layout;                    // where things are in this version of the game; the readers of every thread share it
    private readonly PatchWatch _watch = new();
    private readonly GameFinder _finder;                    // world loop only: it shares that reader
    private readonly string _gameBuild;
    private long _awaySince, _lookAt;
    private bool _toldLost;
    private long _checkAt, _gameSeenAt;
    private bool _patchLogged;

    /// <summary>For trying all this without a patch: POE2OVERLAY_PRETEND_PATCH = names of <see cref="Field"/> (starts looking 0x18 off, to be found again) and of
    /// <see cref="Reading"/> (can't be read), with commas.</summary>
    private static readonly string[] Pretend = (Environment.GetEnvironmentVariable("POE2OVERLAY_PRETEND_PATCH") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static readonly HashSet<Reading> PretendWrong = [.. Pretend.Where(p => !Enum.TryParse<Field>(p, out _) && Enum.TryParse<Reading>(p, out _)).Select(Enum.Parse<Reading>)];
    internal static GameLayout NewLayout()
    {
        var layout = new GameLayout();
        foreach (var p in Pretend) if (Enum.TryParse<Field>(p, out var f)) layout.Set(f, GameLayout.Expected(f) + 0x18);
        return layout;
    }

    /// <summary>A version of the game this overlay was checked with. What looks wrong in one is a moment the checks don't know, not a patch: it is only logged.</summary>
    internal static bool IsKnown(string build) => Pretend.Length == 0 && Poe2.CheckedBuilds.Contains(build);
    private bool KnownBuild => IsKnown(_gameBuild);
    private readonly HashSet<Reading> _odd = [];

    /// <summary>World loop: one check of a reading.</summary>
    private void Saw(Reading reading, bool? good, string detail = "")
    {
        if (good == false && KnownBuild)
        {
            if (_watch[reading] != ReadingState.Good && _odd.Add(reading)) Console.WriteLine($"[patch] {reading} looks odd ({detail}), in a version that was checked: ignored.");
            return;
        }
        _watch.Observe(reading, good, Environment.TickCount64, detail);
    }

    /// <summary>Whether what needs this reading has to stay off. Setting <c>hideWrongReadings</c> is the way out if a check is ever mistaken.</summary>
    private bool Off(Reading reading) => _settings.HideWrongReadings && _watch.Wrong(reading);

    /// <summary>The game closed (to install a patch, most of the time). The program starts again and waits for it, so it always meets the new game with a clean slate.</summary>
    public bool GameClosed { get; private set; }

    /// <summary>Render loop: about once a second, whether the game is still there.</summary>
    private void WatchGame()
    {
        var now = Environment.TickCount64;
        if (now < _gameSeenAt + 1000) return;
        _gameSeenAt = now;
        if (!_process.HasExited) return;
        Console.WriteLine("The game closed.");
        GameClosed = true; _shutdown = true;
    }

    /// <summary>World loop: a character that is gone for longer than a loading screen, while the game says it is in an area. The table was right a moment ago, so
    /// nothing is searched for unless part of it was itself a find.</summary>
    private void WatchCharacter(bool inGame)
    {
        var now = Environment.TickCount64;
        if (inGame) { _awaySince = 0; _toldLost = false; return; }
        if (_awaySince == 0) { _awaySince = now; return; }
        if (now - _awaySince < 20_000 || now < _lookAt) return;
        _lookAt = now + 10_000;
        if (_finder.Look(heal: _layout.Moved.Count > 0) != GameStage.Lost || _toldLost) return;
        _toldLost = true;
        Console.Error.WriteLine($"[patch] in an area, and the character can't be found. Game version {_gameBuild}.");
        ShowToast("The overlay lost sight of your character. Going to another area usually fixes it.", 12_000);
    }

    /// <summary>World loop, with the entities as they were read: once a second, everything basic is checked.</summary>
    private void CheckReadings(nint inGameState, nint areaInstance, nint localPlayer)
    {
        var now = Environment.TickCount64;
        if (now < _checkAt) return;
        _checkAt = now + 1000;
        Saw(Reading.Character, true);
        foreach (var s in _live.Check(inGameState, areaInstance, localPlayer, _entities)) Saw(s.Reading, PretendWrong.Contains(s.Reading) ? false : s.Good, s.Detail);
        Saw(Reading.Map, _liveRender.MapFound);
        if (_live.MonsterReads is { FlagBroken: true } or { HealthBroken: true })
            _watch.Refute(Reading.Monsters, now, $"health {(_live.MonsterReads.HealthBroken ? "wrong" : "ok")}, targetable flag {(_live.MonsterReads.FlagBroken ? "wrong" : "ok")}");
        _live.ReactionWrong = Off(Reading.Side);

        if (_watch.TakeNews(now) is { Count: > 0 } news)
        {
            foreach (var row in _watch.Rows().Where(r => news.Contains(r.Reading))) Console.Error.WriteLine($"[patch] {row.Reading} reads wrong ({row.Detail}). Game version {_gameBuild}.");
            ShowToast(PatchNotes.Toast(news, !KnownBuild), 15_000);
        }
        if (!_patchLogged && now - _startedAt > 60_000)
        {
            _patchLogged = true; var rows = _watch.Rows();
            Console.WriteLine($"[patch] game version {_gameBuild}{(KnownBuild ? "" : " (not checked before)")}: {rows.Count(r => r.State == ReadingState.Good)} readings right, {rows.Count(r => r.State == ReadingState.Wrong)} wrong, "
                + $"{rows.Count(r => r.State == ReadingState.NotSeen)} not seen yet{string.Concat(_layout.Moved.Select(m => $"; {m.Field} moved 0x{m.From:X} -> 0x{m.To:X}"))}");
        }
    }

    private readonly long _startedAt = Environment.TickCount64;

    private readonly Dictionary<string, long> _tryAgain = new();

    /// <summary>A part that needs the game's windows: off, with nothing left on screen, while they can't be read. It still looks now and then, because a part that
    /// never looks could never find out that it works after all.</summary>
    private void RunWindow(string part, Reading reading, Action work, Action reset)
    {
        if (Off(Reading.Interface)) { reset(); return; }
        if (Off(reading))
        {
            var now = Environment.TickCount64;
            if (now >= _tryAgain.GetValueOrDefault(part)) { _tryAgain[part] = now + 5000; _steps.Run(part, work, reset); }
            if (Off(reading)) reset();
            return;
        }
        _steps.Run(part, work, reset);
    }

    /// <summary>"good", "adjusted" (something moved and was found again) or "limited" (something is off), for the panel.</summary>
    private string PatchState => _watch.AnyWrong ? "limited" : _layout.Moved.Count > 0 || _layout.AreaIdFromAddress ? "adjusted" : "good";

    /// <summary>API (/api/patch) and the problem report.</summary>
    private object PatchJson() => new
    {
        state = PatchState, gameVersion = _gameBuild, known = KnownBuild, hiding = _settings.HideWrongReadings,
        readings = _watch.Rows().Select(r => new { id = r.Reading.ToString(), name = PatchNotes.Of(r.Reading).Name, state = r.State switch { ReadingState.Good => "good", ReadingState.Wrong => "wrong", _ => "unseen" },
            without = PatchNotes.Of(r.Reading).Without, detail = r.Detail }),
        moved = _layout.Moved.Select(m => new { field = m.Field.ToString(), from = $"0x{m.From:X}", to = $"0x{m.To:X}" }),
    };

    /// <summary>For the first page of the problem report.</summary>
    private string PatchSummary()
    {
        var rows = _watch.Rows(); string Names(ReadingState s) => string.Join(", ", rows.Where(r => r.State == s).Select(r => s == ReadingState.Wrong ? $"{r.Reading} ({r.Detail})" : r.Reading.ToString()));
        return $"Game version {_gameBuild}{(KnownBuild ? "" : " (not in Poe2.CheckedBuilds)")}. Wrong: {(Names(ReadingState.Wrong) is { Length: > 0 } w ? w : "nothing")}. Not seen yet: {(Names(ReadingState.NotSeen) is { Length: > 0 } n ? n : "nothing")}."
            + string.Concat(_layout.Moved.Select(m => $" {m.Field} moved 0x{m.From:X} -> 0x{m.To:X}."));
    }
}
