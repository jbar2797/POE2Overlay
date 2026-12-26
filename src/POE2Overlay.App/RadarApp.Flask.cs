using POE2Overlay.App.Config;
using POE2Overlay.App.Input;
using POE2Overlay.Core.Game;

namespace POE2Overlay.App;

/// <summary>The automatic life flask and mana flask, both off until the player turns them on: they press the flask's key when life or mana is low (<see cref="LifeFlask"/> and
/// <see cref="ManaFlask"/> decide). The only part of the program that sends anything to the game. Render loop: life and mana are read there every frame. The keys are the game's own
/// (<see cref="GameKeys"/>), read in the world loop.</summary>
public sealed partial class RadarApp
{
    private static readonly string GameSettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "My Games", "Path of Exile 2", "poe2_production_Config.ini");

    private readonly LifeFlask _flask = new();
    private readonly ManaFlask _manaFlask = new();
    private bool _flaskFailed, _manaFlaskFailed;
    private volatile string? _flaskKeyProblem, _manaFlaskKeyProblem;
    private GameKeys _gameKeys = GameKeys.Default;
    private DateTime _gameKeysOf;
    private long _nextGameKeys;

    /// <summary>World loop. The game writes its file when its options are saved, so a key changed while playing is noticed.</summary>
    private void UpdateFlaskKeys()
    {
        var (s, mana) = (_settings.AutoFlask, _settings.AutoManaFlask);
        if (!s.Enabled && !mana.Enabled) return;
        if (Environment.TickCount64 >= _nextGameKeys)
        {
            _nextGameKeys = Environment.TickCount64 + 2000;
            var written = File.GetLastWriteTimeUtc(GameSettingsFile);       // 1601 when there is no file: then the game's first keys count
            if (written != _gameKeysOf && written.Year > 1700)
            {
                using var file = new StreamReader(new FileStream(GameSettingsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                var keys = GameKeys.Parse(file.ReadToEnd());
                _gameKeysOf = written;
                if (keys != _gameKeys) Console.WriteLine($"[flask] keys in the game: life {FeatureToggles.VkName(keys.Keyboard)}, mana {FeatureToggles.VkName(keys.ManaKeyboard)}, with a controller {FeatureToggles.VkName(keys.Controller)} and {FeatureToggles.VkName(keys.ManaController)}, changes input by itself: {keys.SwitchesInput}");
                _gameKeys = keys;
            }
        }
        s.Key = _gameKeys.For(_controllerMode);
        mana.Key = _gameKeys.ManaFor(_controllerMode);
        var noInput = _controllerMode && !_gameKeys.SwitchesInput ? "with a controller, the game needs its option Auto Input Method Detection turned on" : null;
        _flaskKeyProblem = noInput ?? FeatureToggles.FlaskKeyProblem(_settings, s.Key);
        _manaFlaskKeyProblem = noInput ?? FeatureToggles.FlaskKeyProblem(_settings, mana.Key, "mana");
    }

    private void TickFlasks(bool inGame, nint inGameState, nint areaInstance, nint localPlayer, Poe2Live.Vitals? life)
    {
        var (s, mana) = (_settings.AutoFlask, _settings.AutoManaFlask);
        var rule = new LifeFlask.Rule(s.Enabled, s.LifeBelow, s.WithController);
        var manaRule = new ManaFlask.Rule(mana.Enabled, mana.ManaBelow, mana.WithController);
        var needed = inGame && _flask.NeedsFlask(rule, life);
        var manaNeeded = inGame && _manaFlask.NeedsFlask(manaRule, life);
        // In this frame, not in the last pass of the world loop: after a press with a controller every moment counts.
        var controller = needed || manaNeeded ? _liveRender.ControllerMode(inGameState) : _controllerMode;
        var (key, manaKey) = (s.Key, mana.Key);
        var on = s.Enabled || mana.Enabled;
        var inFront = on && _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd;
        var screenOpen = on && inGame && _liveRender.ScreenOpen(inGameState);
        var now = Environment.TickCount64;

        var moment = !s.Enabled ? default : new LifeFlask.Moment(
            GameInFront: inFront,
            InGame: inGame,
            ScreenOpen: screenOpen,
            Controller: controller,
            LifeWrong: _watch.Wrong(Reading.Life),          // not Off(..): a wrong reading may be shown if the player wants to, never acted on
            Life: life,
            Now: now,
            Flask: needed ? _liveRender.ReadLifeFlask(areaInstance, localPlayer) : null,
            KeyProblem: _flaskKeyProblem);
        var press = _flask.Press(rule, moment);
        if (_flask.Outcome is { } o) Console.WriteLine($"[flask] {(o.Drunk ? "drunk" : "nothing happened")} after {o.Ms} ms");
        if (press) PressFlask("life", key, ref _flaskFailed, $"life at {life!.Value.HpPct:0} %", moment.Flask, controller, _flask.Reason);

        var manaMoment = !mana.Enabled ? default : new ManaFlask.Moment(
            GameInFront: inFront,
            InGame: inGame,
            ScreenOpen: screenOpen,
            Controller: controller,
            ManaWrong: _watch.Wrong(Reading.Life) || _watch.Wrong(Reading.Mana),
            LifeFirst: s.Enabled && (press || _flask.Waiting),
            Vitals: life,
            Now: now,
            Flask: manaNeeded ? _liveRender.ReadManaFlask(areaInstance, localPlayer) : null,
            KeyProblem: _manaFlaskKeyProblem);
        var pressMana = _manaFlask.Press(manaRule, manaMoment);
        if (_manaFlask.Outcome is { } mo) Console.WriteLine($"[flask] mana: {(mo.Drunk ? "drunk" : "nothing happened")} after {mo.Ms} ms");
        if (pressMana) PressFlask("mana", manaKey, ref _manaFlaskFailed, $"mana at {life!.Value.ManaPct:0} %", manaMoment.Flask, controller, _manaFlask.Reason);
    }

    private void PressFlask(string which, int key, ref bool failed, string at, Poe2Live.FlaskState? flask, bool controller, string reason)
    {
        var name = FeatureToggles.VkName(key);
        if (KeyPress.Tap(key))
        {
            failed = false;
            Console.WriteLine($"[flask] {at}, {(flask is { } f ? $"{f.Charges} charges" : "flask not read")}: pressed {name}{(controller ? " with a controller" : "")}, {reason}");
            return;
        }
        if (failed) return;
        failed = true;
        Console.Error.WriteLine($"[flask] Windows did not take the key {name}.");
        ShowToast($"The {which} flask key ({name}) could not be pressed.", 5000);
    }

    /// <summary>For the panel, with the key it found.</summary>
    private string FlaskStatus => _flask.Status is "Ready" ? $"Ready: your life flask key in the game is {FeatureToggles.VkName(_settings.AutoFlask.Key)}" : _flask.Status;
    private string ManaFlaskStatus => _manaFlask.Status is "Ready" ? $"Ready: your mana flask key in the game is {FeatureToggles.VkName(_settings.AutoManaFlask.Key)}" : _manaFlask.Status;
}
