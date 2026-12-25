namespace POE2Overlay.App.Diagnostics;

/// <summary>
/// Runs the parts of a pass so that one that fails doesn't take the others with it: the world pass publishes the map at its very end, so an error in,
/// say, the Ritual prices used to leave every dot frozen where it was. Logs the first failure of a part and then one line a minute.
/// One instance per thread. Every part's time goes to <see cref="Timings"/>.
/// </summary>
public sealed class StepGuard(Action<string>? broken = null, Func<long>? clock = null, Timings? timings = null)
{
    /// <summary>Failures in a row before the user is told (about two seconds of world passes). Reads often fail once while an area loads.</summary>
    public const int BrokenAfter = 60;
    /// <summary>Passes in a row that work before a part the user was told about counts as recovered (about ten seconds): if it breaks again after
    /// that, it is told again. One that comes and goes is told once.</summary>
    public const int RecoveredAfter = 300;
    private const long LogEveryMs = 60_000;

    private sealed class Fault { public int InARow, Good, SinceLog; public long LoggedAt; public bool Told; }
    private readonly Dictionary<string, Fault> _faults = new();
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);

    /// <param name="reset">Clears what the part shows, so that a failing part leaves nothing old on screen.</param>
    public void Run(string part, Action work, Action? reset = null)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            work();
            if (_faults.TryGetValue(part, out var ok))
            {
                ok.InARow = 0;
                if (ok.Told && ++ok.Good >= RecoveredAfter) ok.Told = false;
            }
        }
        catch (Exception ex)
        {
            reset?.Invoke();
            var now = _clock();
            if (!_faults.TryGetValue(part, out var f)) _faults[part] = f = new Fault { LoggedAt = now - LogEveryMs };
            f.InARow++; f.SinceLog++; f.Good = 0;
            if (now - f.LoggedAt >= LogEveryMs)
            {
                Console.Error.WriteLine($"[{part}] failed ({f.SinceLog}x): {ex}");
                f.LoggedAt = now; f.SinceLog = 0;
            }
            if (f.InARow < BrokenAfter || f.Told) return;
            f.Told = true;
            broken?.Invoke(part);
        }
        finally { timings?.Add(part, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
    }
}
