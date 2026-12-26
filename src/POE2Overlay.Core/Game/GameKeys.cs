namespace POE2Overlay.Core.Game;

/// <summary>What the game's own settings file (poe2_production_Config.ini) says about the keys of the life and the mana flask. The game has two lists of keys and, like it, we use the
/// WASD one with a controller, whatever the player uses with the mouse. A key is 0 when it isn't set, is a mouse button or needs Ctrl, Shift or Alt.</summary>
/// <param name="SwitchesInput">"Auto Input Method Detection": without it the game ignores the keyboard while it is played with a controller.</param>
/// <param name="Keyboard">The life flask's, like <paramref name="Controller"/>.</param>
public sealed record GameKeys(int Keyboard, int Controller, bool SwitchesInput, int ManaKeyboard = 0x32, int ManaController = 0x32)
{
    /// <summary>What a new installation of the game has.</summary>
    public static readonly GameKeys Default = new(0x31, 0x31, true);

    public int For(bool controller) => controller ? Controller : Keyboard;
    public int ManaFor(bool controller) => controller ? ManaController : ManaKeyboard;

    public static GameKeys Parse(string ini)
    {
        var (section, click, wasd, usesWasd, switches) = ("", Default.Keyboard, Default.Controller, false, true);
        var (manaClick, manaWasd) = (Default.ManaKeyboard, Default.ManaController);
        foreach (var raw in ini.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line; continue; }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var (name, value) = (line[..eq].Trim(), line[(eq + 1)..].Trim());
            switch (section, name)
            {
                case ("[ACTION_KEYS]", "use_flask_in_slot1"): click = Key(value); break;
                case ("[WASD_ACTION_KEYS]", "use_flask_in_slot1"): wasd = Key(value); break;
                case ("[ACTION_KEYS]", "use_flask_in_slot2"): manaClick = Key(value); break;
                case ("[WASD_ACTION_KEYS]", "use_flask_in_slot2"): manaWasd = Key(value); break;
                case ("[GENERAL]", "user_input_mode"): usesWasd = value == "wasd"; break;
                case ("[GENERAL]", "auto_input_method_switching"): switches = value != "false"; break;
            }
        }
        return new(usesWasd ? wasd : click, wasd, switches, usesWasd ? manaWasd : manaClick, manaWasd);
    }

    // "49", or "49 2" when it goes with Ctrl (1 Shift, 2 Ctrl, 3 Alt). Below 8 are the mouse buttons.
    private static int Key(string value)
        => value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var key, .. var with] && with is [] or ["0"] && int.TryParse(key, out var vk) && vk is >= 8 and <= 0xFE ? vk : 0;
}
