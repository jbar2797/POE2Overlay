namespace POE2Overlay.Core.Game;

/// <summary>What covers the game world: a screen of the game (inventory, vendor, exchange, pause menu), and the slot a controller has selected.</summary>
public sealed partial class Poe2Live
{
    private nint _hud, _hudRoot;
    private long _hudRetryAt;

    /// <summary>Whether a screen took the place of the world. ✓ live 2026-12-24 with a controller: the pause menu is one more active game state
    /// and every window hides the element named "HUD". The map's own visible bit stays on under both. With the mouse the HUD stays, so the
    /// windows are told by their size (<c>RadarApp.UpdateGameWindows</c>). A few reads: fine every frame.</summary>
    public bool ScreenOpen(nint inGameState)
    {
        var states = Ptr(_gameStateSlot);
        if (states != 0 && _reader.TryReadStruct<StdVector>(states + Poe2.GameState.CurrentStatePtr, out var active) && active.First != 0
            && ((long)active.Last - (long)active.First) / Poe2.GameState.StateSlotStride is > 1 and <= Poe2.GameState.StateSlotCount) return true;

        var root = _ui.Root(inGameState);
        if (root == 0) return false;
        if (root != _hudRoot || _hud == 0 || Ptr(_hud + Poe2.UiElement.Self) != _hud)
        {
            var now = Environment.TickCount64;
            if (root == _hudRoot && now < _hudRetryAt) return false;
            _hudRoot = root; _hudRetryAt = now + 1000; _hud = _ui.ChildNamed(root, "HUD");
        }
        return _hud != 0 && !IsVisible(_hud);
    }

    /// <summary>The centre of what the controller has selected, in window pixels: the game draws a frame the size of the slot over it, one of the
    /// last children of the root, with nothing inside. ✓ live 2026-12-24 (inventory, stash, vendor). This is the controller's mouse cursor.
    /// The game hides the frame for an instant several times a second (1 of 20 looks, for up to 30 ms; ✓ live 2026-12-25),
    /// so a frame that is gone counts as still there for a moment: without that, all that hangs on it flickers.</summary>
    public bool TryControllerFocus(nint inGameState, float winW, float winH, out float x, out float y)
    {
        var now = Environment.TickCount64;
        if (FindControllerFocus(inGameState, winW, winH, out x, out y)) { _focus = (x, y, now); return true; }
        if (now - _focus.At > FocusGapMs || !_ui.Resolve(inGameState).Controller) return false;
        (x, y) = (_focus.X, _focus.Y);
        return true;
    }
    private const int FocusGapMs = 150;
    private (float X, float Y, long At) _focus = (0f, 0f, long.MinValue / 2);

    private bool FindControllerFocus(nint inGameState, float winW, float winH, out float x, out float y)
    {
        x = y = 0f;
        var ui = _ui.Resolve(inGameState);
        if (!ui.Controller || !ChildSpan(ui.Root, out var first, out var n)) return false;
        for (var i = n - 1; i >= 0 && i >= n - 12; i--)
        {
            var el = Ptr(first + (nint)(i * 8));
            if (el == 0 || !IsVisible(el) || ChildSpan(el, out _, out var kids) && kids > 0) continue;
            if (!_reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.SizeW, out var size) || size.X is < 30f or > 900f || size.Y is < 30f or > 900f) continue;
            if (!TryUiElementRect(el, winW, winH, out var fx, out var fy, out var fw, out var fh, rescale: true)) continue;
            x = fx + fw * 0.5f; y = fy + fh * 0.5f;
            return true;
        }
        return false;
    }
}
