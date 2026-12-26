using System.Runtime.InteropServices;

namespace POE2Overlay.App.Input;

/// <summary>Presses one key, as the keyboard would (<c>SendInput</c> with a scan code). It goes to whatever window is in front, so the caller has to make sure
/// that it is the game: the life flask and the mana flask. <b>The only place that sends input to the game, and only <c>RadarApp.Flask.cs</c> may call it.</b></summary>
internal static class KeyPress
{
    private const uint Keyboard = 1, Extended = 0x0001, Up = 0x0002, ScanCode = 0x0008, VkToScanEx = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public nint Extra; }

    // 32 bytes: the size of the mouse's part, the largest one.
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct Part { [FieldOffset(0)] public KeyInput Key; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public Part Part; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")] private static extern uint MapVirtualKey(uint code, uint kind);

    /// <summary>Windows refuses the press when this is not exactly 40.</summary>
    internal static int InputSize => Marshal.SizeOf<Input>();

    /// <summary>Down and up. False when the key does not exist on this keyboard or Windows did not take it.</summary>
    public static bool Tap(int vk)
    {
        var scan = MapVirtualKey((uint)vk, VkToScanEx);
        if ((scan & 0xFF) == 0) return false;
        var flags = ScanCode | ((scan & 0xFF00) != 0 ? Extended : 0);         // arrows, Insert, Delete…
        Input Key(uint more) => new() { Type = Keyboard, Part = new() { Key = new() { Scan = (ushort)(scan & 0xFF), Flags = flags | more } } };
        Input[] both = [Key(0), Key(Up)];
        var sent = SendInput(2, both, InputSize);
        if (sent == 1) SendInput(1, [both[1]], InputSize);                    // never leave the key down
        return sent == 2;
    }
}
