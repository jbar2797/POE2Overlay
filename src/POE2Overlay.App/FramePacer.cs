using System.Runtime.InteropServices;

namespace POE2Overlay.App;

/// <summary>Keeps an even pace without using the processor to wait: Windows' high-resolution timer, exact to about half a millisecond.</summary>
internal sealed partial class FramePacer : IDisposable
{
    private readonly nint _timer = CreateWaitableTimerExW(0, 0, 0x2 /* high resolution */, 0x1F0003 /* all access */);
    private double _due;        // when the next frame has to start, on the clock below

    private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Waits until the next frame. Returns how many milliseconds late it is already, 0 when in time.</summary>
    public double Wait(double budgetMs)
    {
        var now = Now;
        (var late, _due) = Next(_due, now, budgetMs);
        var left = _due - now;
        if (left <= 0) return late;
        var ticks = -(long)(left * 10_000);
        if (_timer != 0 && SetWaitableTimer(_timer, ref ticks, 0, 0, 0, 0)) WaitForSingleObject(_timer, 1000);
        else Thread.Sleep(Math.Max(1, (int)Math.Round(left)));
        return late;
    }

    /// <summary>The beat is kept from frame to frame, so a wait that ends a bit late doesn't slow the next ones down. A late frame starts a new beat
    /// instead of making the following ones hurry.</summary>
    internal static (double Late, double Due) Next(double due, double now, double budgetMs)
    {
        var next = due + budgetMs;
        if (next > now + budgetMs) next = now + budgetMs;       // the pace just went up
        return now > next ? (due == 0 ? 0 : now - next, now) : (0, next);
    }

    public void Dispose() { if (_timer != 0) CloseHandle(_timer); }

    [LibraryImport("kernel32.dll")] private static partial nint CreateWaitableTimerExW(nint security, nint name, uint flags, uint access);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWaitableTimer(nint timer, ref long due, int period, nint done, nint arg, int resume);
    [LibraryImport("kernel32.dll")] private static partial uint WaitForSingleObject(nint handle, uint ms);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
}
