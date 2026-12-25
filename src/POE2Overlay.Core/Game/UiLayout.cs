namespace POE2Overlay.Core.Game;

/// <summary>
/// How the game lays its interface out in a window, at any resolution and shape. The interface is designed for 2560x1600 and every
/// element says which axis it scales with. It is never wider than <see cref="MaxAspect"/> times its height: in a wider window it is
/// centred, with an empty <see cref="Margin"/> on each side, while the 3D world keeps the full width.
///
/// <para>✓ live 2026-12-24: margin 88 in a 3424x1353 window, 0 at 3440x1440.</para>
/// </summary>
public readonly record struct UiLayout(float WinW, float WinH, float Margin)
{
    public const float MaxAspect = 2.4f;

    private sealed record Found(int Pid, nint Address);
    private sealed record Sample(int Pid, float WinW, float WinH, float Margin, long At);

    private const int SampleMs = 15;   // about a frame: a pass asks once per element, and the margin only changes with the window
    private static readonly object ScanLock = new();
    private static volatile Found? _found;
    private static volatile Sample? _sample;

    /// <summary>Finds the game's margin ahead of time. It reads the game's whole code, so do it before the loops start: after that nobody waits.</summary>
    public static void Locate(MemoryReader reader) => MarginAddress(reader);

    /// <summary>The layout in use for a window of this size. The margin is the game's own number; if a patch hides it, it is worked out.</summary>
    public static UiLayout Read(MemoryReader reader, float winW, float winH)
    {
        var pid = reader.Process.ProcessId; var now = Environment.TickCount64;
        if (_sample is { } s && s.Pid == pid && s.WinW == winW && s.WinH == winH && now - s.At < SampleMs) return new UiLayout(winW, winH, s.Margin);
        var at = MarginAddress(reader);
        var known = at != 0 && reader.TryReadStruct<int>(at, out var live) && live >= 0 && live < winW * 0.45f ? live : ExpectedMargin(winW, winH);
        _sample = new Sample(pid, winW, winH, known, now);
        return new UiLayout(winW, winH, known);
    }

    public static float ExpectedMargin(float winW, float winH) => MathF.Max(0f, MathF.Floor((winW - winH * MaxAspect) * 0.5f));

    /// <summary>Pixels per interface unit: scale index 1 follows the width, 2 the height, 3 each axis its own, anything else neither.</summary>
    public (float W, float H) Scale(byte index, float mul)
    {
        if (mul == 0f) mul = 1f;
        var w = (WinW - Margin * 2f) / (float)Poe2.UiElement.BaseResW * mul;
        var h = WinH / (float)Poe2.UiElement.BaseResH * mul;
        return index switch { 1 => (w, w), 2 => (h, h), 3 => (w, h), _ => (mul, mul) };
    }

    // The scan reads the game's whole code once, so its result is shared by every reader of the same process.
    private static nint MarginAddress(MemoryReader reader)
    {
        var pid = reader.Process.ProcessId;
        if (_found is { } known && known.Pid == pid) return known.Address;
        lock (ScanLock)
        {
            if (_found is { } other && other.Pid == pid) return other.Address;
            var found = new Found(pid, AobScanner.ScanForResolvedAddresses(reader.Process, reader, AobPatterns.UiMargin).Distinct().ToList() is [var only] ? only : 0);
            _found = found;
            return found.Address;
        }
    }
}
