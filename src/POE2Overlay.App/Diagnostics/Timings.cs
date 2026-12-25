using System.Diagnostics;

namespace POE2Overlay.App.Diagnostics;

/// <summary>How long each part of a loop takes: average and worst since the player entered the area, and the same for the last half minute or so.
/// One loop writes, anyone reads. Goes into the problem reports, and into the log when the player leaves an area.</summary>
public sealed class Timings(Func<long>? clock = null)
{
    public const long WindowMs = 30_000;

    public readonly record struct Row(string Part, long Times, double Average, double Worst, double RecentAverage, double RecentWorst);

    private struct Sum
    {
        public long Times; public double Total, Worst;
        public void Add(double v) { Times++; Total += v; if (v > Worst) Worst = v; }
        public readonly double Average => Times == 0 ? 0 : Total / Times;
    }
    private sealed class Cell { public Sum All, Now, Before; public double Last; }

    private readonly Dictionary<string, Cell> _cells = new();
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private long _turnAt;

    public void Add(string part, double value)
    {
        lock (_cells)
        {
            Turn();
            if (!_cells.TryGetValue(part, out var c)) _cells[part] = c = new Cell();
            c.All.Add(value); c.Now.Add(value); c.Last += value;
        }
    }

    /// <summary>Runs a part and notes the milliseconds it took.</summary>
    public T Run<T>(string part, Func<T> work)
    {
        var start = Stopwatch.GetTimestamp();
        try { return work(); }
        finally { Add(part, Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
    }

    /// <summary>A new pass begins: <see cref="Slowest"/> speaks of it alone.</summary>
    public void NewPass() { lock (_cells) foreach (var c in _cells.Values) c.Last = 0; }

    /// <summary>The slowest parts of the current pass, in words.</summary>
    public string Slowest(int count)
    {
        lock (_cells) return string.Join(", ", _cells.Where(c => c.Value.Last >= 1).OrderByDescending(c => c.Value.Last).Take(count).Select(c => $"{c.Key} {c.Value.Last:0}"));
    }

    /// <summary>Forgets everything: a new area.</summary>
    public void Clear() { lock (_cells) _cells.Clear(); }

    public Row? this[string part] { get { lock (_cells) return _cells.TryGetValue(part, out var c) ? RowOf(part, c) : null; } }

    /// <summary>Every part, the one that takes most time in total first.</summary>
    public IReadOnlyList<Row> Rows()
    {
        lock (_cells) { Turn(); return _cells.OrderByDescending(c => c.Value.All.Total).Select(c => RowOf(c.Key, c.Value)).ToArray(); }
    }

    private static Row RowOf(string part, Cell c)
    {
        var recent = new Sum { Times = c.Now.Times + c.Before.Times, Total = c.Now.Total + c.Before.Total, Worst = Math.Max(c.Now.Worst, c.Before.Worst) };
        return new Row(part, c.All.Times, c.All.Average, c.All.Worst, recent.Average, recent.Worst);
    }

    private void Turn()
    {
        var now = _clock();
        if (now < _turnAt) return;
        var idle = now >= _turnAt + WindowMs;       // nothing was noted for a whole window: what is stored is old too
        _turnAt = now + WindowMs;
        foreach (var c in _cells.Values) { c.Before = idle ? default : c.Now; c.Now = default; }
    }
}
