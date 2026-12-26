using POE2Overlay.App.Config;
using POE2Overlay.App.Input;
using POE2Overlay.Core.Game;

namespace POE2Overlay.App;

/// <summary>The automatic life flask, off until the player turns it on: presses the flask's key when life is low (<see cref="LifeFlask"/> decides). The only part
/// of the program that sends anything to the game. Render loop: life is read there every frame. The key is the game's own (<see cref="GameKeys"/>), read in the world loop.</summary>
public sealed partial class RadarApp
{
    private static readonly string GameSettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "My Games", "Path of Exile 2", "poe2_production_Config.ini");

    private readonly LifeFlask _flask = new();
    private bool _flaskFailed;
    private volatile string? _flaskKeyProblem;
    private GameKeys _gameKeys = GameKeys.Default;
    private DateTime _gameKeysOf;
    private long _nextGameKeys;

    /// <summary>World loop. The game writes its file when its options are saved, so a key changed while playing is noticed.</summary>
    private void UpdateFlaskKey()
    {
        var s = _settings.AutoFlask;
        if (!s.Enabled) return;
        if (Environment.TickCount64 >= _nextGameKeys)
        {
            _nextGameKeys = Environment.TickCount64 + 2000;
            var written = File.GetLastWriteTimeUtc(GameSettingsFile);       // 1601 when there is no file: then the game's first keys count
            if (written != _gameKeysOf && written.Year > 1700)
            {
                using var file = new StreamReader(new FileStream(GameSettingsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                var keys = GameKeys.Parse(file.ReadToEnd());
                _gameKeysOf = written;
                if (keys != _gameKeys) Console.WriteLine($"[flask] keys in the game: {FeatureToggles.VkName(keys.Keyboard)}, with a controller {FeatureToggles.VkName(keys.Controller)}, changes input by itself: {keys.SwitchesInput}");
                _gameKeys = keys;
            }
        }
        s.Key = _gameKeys.For(_controllerMode);
        _flaskKeyProblem = _controllerMode && !_gameKeys.SwitchesInput ? "with a controller, the game needs its option Auto Input Method Detection turned on"
            : FeatureToggles.FlaskKeyProblem(_settings, s.Key);
    }

    private void TickFlask(bool inGame, nint inGameState, nint areaInstance, nint localPlayer, Poe2Live.Vitals? life)
    {
        var s = _settings.AutoFlask;
        var rule = new LifeFlask.Rule(s.Enabled, s.LifeBelow, s.WithController);
        var needed = inGame && _flask.NeedsFlask(rule, life);
        // In this frame, not in the last pass of the world loop: after a press with a controller every moment counts.
        var controller = needed ? _liveRender.ControllerMode(inGameState) : _controllerMode;
        var key = s.Key;
        var moment = !s.Enabled ? default : new LifeFlask.Moment(
            GameInFront: _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd,
            InGame: inGame,
            ScreenOpen: inGame && _liveRender.ScreenOpen(inGameState),
            Controller: controller,
            LifeWrong: _watch.Wrong(Reading.Life),          // not Off(..): a wrong reading may be shown if the player wants to, never acted on
            Life: life,
            Now: Environment.TickCount64,
            Flask: needed ? _liveRender.ReadLifeFlask(areaInstance, localPlayer) : null,
            KeyProblem: _flaskKeyProblem);
        var press = _flask.Press(rule, moment);
        if (_flask.Outcome is { } o) Console.WriteLine($"[flask] {(o.Drunk ? "drunk" : "nothing happened")} after {o.Ms} ms");
        if (!press) return;

        var name = FeatureToggles.VkName(key);
        if (KeyPress.Tap(key))
        {
            _flaskFailed = false;
            Console.WriteLine($"[flask] life at {life!.Value.HpPct:0} %, {(moment.Flask is { } f ? $"{f.Charges} charges" : "flask not read")}: pressed {name}{(controller ? " with a controller" : "")}, {_flask.Reason}");
            return;
        }
        if (_flaskFailed) return;
        _flaskFailed = true;
        Console.Error.WriteLine($"[flask] Windows did not take the key {name}.");
        ShowToast($"The life flask key ({name}) could not be pressed.", 5000);
    }

    /// <summary>For the panel, with the key it found.</summary>
    private string FlaskStatus => _flask.Status is "Ready" ? $"Ready: your life flask key in the game is {FeatureToggles.VkName(_settings.AutoFlask.Key)}" : _flask.Status;
}
