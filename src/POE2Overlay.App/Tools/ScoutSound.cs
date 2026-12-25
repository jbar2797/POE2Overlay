using System.Runtime.InteropServices;

namespace POE2Overlay.App.Tools;

/// <summary>The scout's alert: two notes of a glass bell, made on the spot (no file, no licence). The same notes as PoE2 Round Radar's (som.ts).</summary>
public static class ScoutSound
{
    private const int Rate = 44100;
    private static readonly (double Hz, double At, double Gain)[] Notes = [(659.26, 0, 1), (987.77, 0.16, 0.8)];             // E and the B a fifth above: open, nothing like an alarm
    private static readonly (double Times, double Gain, double Lasts)[] Partials = [(1, 1, 1.15), (2.01, 0.22, 0.5), (3.02, 0.07, 0.25)];
    private static readonly Lock Gate = new();
    private static nint _wav;   // Windows reads it while it plays

    /// <summary>A 16-bit mono WAV. The volume is quadratic: half of the control sounds like half.</summary>
    public static byte[] Wav(double volume)
    {
        var samples = new double[(int)(Rate * 1.4)]; var top = 0.32 * Math.Pow(Math.Clamp(volume, 0, 1), 2);
        foreach (var (hz, at, gain) in Notes)
            foreach (var (times, part, lasts) in Partials)
                for (var i = 0; i < (int)(lasts * Rate); i++)
                {
                    double t = i / (double)Rate, peak = gain * part;   // up in 12 ms (no click), then fades by itself
                    var g = t < 0.012 ? 0.0001 * Math.Pow(peak / 0.0001, t / 0.012) : peak * Math.Pow(0.0001 / peak, (t - 0.012) / (lasts - 0.012));
                    samples[(int)(at * Rate) + i] += g * Math.Sin(2 * Math.PI * hz * times * t);
                }
        var s = new MemoryStream(); using var w = new BinaryWriter(s); var bytes = samples.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
        foreach (var x in samples) w.Write((short)(Math.Clamp(x * top, -1, 1) * short.MaxValue));
        return s.ToArray();
    }

    public static void Play(double volume)
    {
        if (volume <= 0) return; var wav = Wav(volume);
        lock (Gate)
        {
            PlaySoundW(0, 0, 0); if (_wav != 0) Marshal.FreeHGlobal(_wav);
            _wav = Marshal.AllocHGlobal(wav.Length); Marshal.Copy(wav, 0, _wav, wav.Length);
            PlaySoundW(_wav, 0, 0x0001 | 0x0002 | 0x0004 /* ASYNC | NODEFAULT | MEMORY */);
        }
    }

    [DllImport("winmm.dll")] private static extern bool PlaySoundW(nint sound, nint module, uint flags);
}
