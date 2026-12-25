using System.Drawing;
using System.Text.Json.Nodes;
using POE2Radar.Overlay.Native;

namespace POE2Radar.Overlay.Tools;

/// <summary>
/// The market scout's box, on the left of the game. How it lives with the game:
/// it never takes the keyboard; while it only scans, the mouse goes through it (the stash opens under it) and it nearly vanishes when the cursor gets
/// close; only a find can be clicked; and it shows only with the game in front.
/// </summary>
public sealed partial class ToolWindows
{
    public sealed class ScoutBoxOptions
    {
        public required Func<bool> Wanted { get; init; }
        public required Func<nint> Game { get; init; }
        /// <summary>The player dropped it here: fractions of the game window.</summary>
        public required Action<double, double> Moved { get; init; }
        public required Action OpenPanel { get; init; }
    }

    private const nuint ScoutTimer = 2;
    private const byte Full = 242, Faint = 26;
    private const int Near = 110;                    // at 1080p: reaches the field that starts under the box and ends outside it
    private readonly Popup _box = new("monitor-quadro", 240);
    private JsonObject? _boxSummary; private readonly List<JsonObject> _boxFinds = [];
    private (double X, double Y)? _boxPlace;
    private int _boxWidth = 220; private bool _boxContent, _boxScanning, _boxClickable, _boxMoving, _boxDragging, _boxNear, _boxTicking, _boxPass = true;
    private double _boxAlpha = Full; private DateTime _boxFarSince, _boxMovingUntil; private Size _boxGrab; private Rectangle _boxGame, _boxRect;

    // The bench runs on a desktop of its own, which has no window in front and no cursor.
    private readonly Func<nint> _front = OverlayNative.GetForegroundWindow;
    private readonly Func<Point?> _cursor = () => OverlayNative.GetCursorPos(out var p) ? new Point(p.X, p.Y) : null;
    private readonly Func<bool> _pressed = () => OverlayNative.GetAsyncKeyState(0x01) < 0;

    public ScoutBoxOptions? ScoutBox { get; set; }
    public bool ScoutMoving => _boxMoving;

    public void PlaceScout((double X, double Y)? place) => Post(() => { _boxPlace = place; PlaceBox(); });

    /// <summary>New state: <paramref name="content"/> = there is something to show (the list isn't empty nor paused).</summary>
    public void ScoutChanged(JsonObject summary, bool content) => Post(() => { _boxSummary = summary; _boxContent = _boxScanning = content; ToBox("monitor:resumo", summary); Watch(); });

    public void ScoutFound(JsonObject found) => Post(() =>
    {
        if (!_box.Listening) _boxFinds.Add(found); else ToBox("monitor:achado", found);
        _boxContent = true; Watch(); OpenBox();   // kept by the page even while hidden: the player may be in the browser
    });

    /// <summary>"Move the box": it shows even without the game in front and takes the mouse, until the player is done.</summary>
    public void MoveScout(bool on) => Post(() => { _boxMoving = on; _boxDragging = false; _boxMovingUntil = DateTime.UtcNow.AddMinutes(2); if (on) OpenBox(); ToBox("monitor:movendo", on); Pass(); Watch(); });

    private void ToBox(string channel, JsonNode? data) { if (_box is { Listening: true, Web: not null }) _box.Web.CoreWebView2.PostWebMessageAsJson(new JsonObject { ["canal"] = channel, ["dado"] = data?.DeepClone() }.ToJsonString()); }

    private void Watch()
    {
        if (_boxTicking || !(_boxContent || _boxMoving)) return;
        _boxTicking = true; SetTimer(_sheet, ScoutTimer, 60, 0);
    }

    /// <summary>Create the window the first time it is needed; a radar without searches never pays for it.</summary>
    private void OpenBox() { if (_box is { Web: null, Creating: false }) Send(_box, "monitor:resumo", _boxSummary?.DeepClone()); }

    /// <summary>The page is ready: everything that waited for it.</summary>
    private void BoxListening()
    {
        _box.Listening = true; _box.Pending = null; ToBox("monitor:resumo", _boxSummary); ToBox("monitor:movendo", _boxMoving);
        foreach (var f in _boxFinds) ToBox("monitor:achado", f); _boxFinds.Clear();
    }

    private bool OnBoxMessage(string? channel, JsonNode? data)
    {
        switch (channel)
        {
            // The last channel the page listens to: by then it has them all.
            case "ouvindo" when data?.ToString() == "monitor:perto": BoxListening(); return true;
            case "monitor:tamanho":
                _boxWidth = (int)Math.Clamp(MarketScout.Num(data?["largura"]), 40, 520); _box.Height = (int)Math.Clamp(MarketScout.Num(data?["altura"]), 32, 900); PlaceBox(); return true;
            case "monitor:mouse":
                // With nothing being scanned, the box is there only while it has an alert to show (the test one).
                _boxClickable = data?.ToString() == "true"; _boxContent = _boxScanning || _boxClickable; Pass(); Watch(); return true;
            case "monitor:arrastar":
                _boxDragging = _boxMoving && data?.ToString() == "true"; if (_boxDragging && _cursor() is { } c) _boxGrab = new Size(c.X - _boxRect.X, c.Y - _boxRect.Y); return true;
            case "monitor:abrir-app": ScoutBox?.OpenPanel(); return true;
            default: return false;
        }
    }

    /// <summary>Let the mouse through, or not. The transparent style takes the page's own window along.</summary>
    private void Pass()
    {
        var pass = !(_boxClickable || _boxMoving); if (_box.Hwnd == 0 || pass == _boxPass) return; _boxPass = pass;
        OverlayNative.SetWindowLongPtrW(_box.Hwnd, OverlayNative.GWL_EXSTYLE, (nint)BoxStyle);
    }

    private uint BoxStyle => OverlayNative.WS_EX_TOPMOST | OverlayNative.WS_EX_TOOLWINDOW | OverlayNative.WS_EX_NOACTIVATE | OverlayNative.WS_EX_LAYERED | (_boxPass ? OverlayNative.WS_EX_TRANSPARENT : 0u);

    private void PlaceBox()
    {
        if (_box.Hwnd == 0) return;
        if ((ScoutBox?.Game() ?? 0) is var game && game != 0 && OverlayNative.GetClientArea(game, out var r) && r.Right - r.Left > 300) _boxGame = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        if (_boxGame.Width == 0) _boxGame = new Rectangle(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));
        // Against the left side, under the buffs and over the globes, unless the player chose a place.
        var zoom = ZoomFor(_boxGame); int w = (int)Math.Ceiling(_boxWidth * zoom), h = (int)Math.Ceiling(_box.Height * zoom);
        int x = _boxPlace is { } p ? _boxGame.X + (int)(p.X * _boxGame.Width) : _boxGame.X + (int)(10 * zoom), y = _boxPlace is { } q ? _boxGame.Y + (int)(q.Y * _boxGame.Height) : _boxGame.Y + (int)(0.2 * _boxGame.Height);
        PutBox(x, y, w, h);
    }

    private void PutBox(int x, int y, int w, int h)
    {
        var rect = new Rectangle(Math.Clamp(x, _boxGame.Left, Math.Max(_boxGame.Left, _boxGame.Right - w)), Math.Clamp(y, _boxGame.Top, Math.Max(_boxGame.Top, _boxGame.Bottom - h)), w, h);
        if (rect == _boxRect && _box.Web?.Bounds.Width == w) return;
        _boxRect = rect; Size(_box, rect, _box.Visible, ZoomFor(_boxGame), _box.Visible);
    }

    private void BoxTick()
    {
        // Nobody clicked Done (the panel was closed): the box must not keep taking the clicks of the game.
        if (_boxMoving && !_boxDragging && DateTime.UtcNow > _boxMovingUntil) MoveScout(false);
        if (!_boxContent && !_boxMoving) { HideBox(); KillTimer(_sheet, ScoutTimer); _boxTicking = false; return; }
        var f = _front(); var game = ScoutBox?.Game() ?? 0; var ours = f != 0 && (f == _price.Hwnd || f == _regex.Hwnd || f == _box.Hwnd);
        if (_boxMoving || (ScoutBox?.Wanted() == true && game != 0 && (f == game || ours))) ShowBox(); else { HideBox(); return; }
        // A click on the page can hand it the keyboard even so: give it back.
        if (f == _box.Hwnd && game != 0 && !_boxMoving) OverlayNative.SetForegroundWindow(game);
        if (_cursor() is not { } c) return;
        if (_boxDragging)
        {
            if (_pressed()) { PutBox(c.X - _boxGrab.Width, c.Y - _boxGrab.Height, _boxRect.Width, _boxRect.Height); return; }
            _boxDragging = false; _boxPlace = ((_boxRect.X - _boxGame.X) / (double)_boxGame.Width, (_boxRect.Y - _boxGame.Y) / (double)_boxGame.Height); ScoutBox?.Moved(_boxPlace.Value.X, _boxPlace.Value.Y);
        }
        var margin = (int)(Near * ZoomFor(_boxGame)); var near = Rectangle.Inflate(_boxRect, margin, margin).Contains(c);
        // In at once, out only after a moment away: a cursor that brushes the edge doesn't make it blink.
        if (near) { _boxNear = true; _boxFarSince = default; } else if (_boxNear) { if (_boxFarSince == default) _boxFarSince = DateTime.UtcNow; else if ((DateTime.UtcNow - _boxFarSince).TotalMilliseconds > 350) { _boxNear = false; _boxFarSince = default; } }
        Fade(_boxNear && _boxPass ? Faint : Full);
    }

    private void Fade(double to, bool now = false)
    {
        if (_boxAlpha == to && !now) return;
        _boxAlpha = now || Math.Abs(to - _boxAlpha) < 24 ? to : _boxAlpha + Math.Sign(to - _boxAlpha) * 24;   // about half a second, in the 60 ms steps of the timer
        OverlayNative.SetLayeredWindowAttributes(_box.Hwnd, 0, (byte)_boxAlpha, 2 /* LWA_ALPHA */);
    }

    private void ShowBox()
    {
        OpenBox(); if (!_box.Listening || _box.Visible) return;
        _box.Visible = true; _boxRect = default; Pass(); PlaceBox();
        // Born faint when the cursor is already there.
        _boxNear = _cursor() is { } c && _boxRect.Contains(c); Fade(_boxNear && _boxPass ? Faint : Full, true);
    }

    private void HideBox() { if (_box.Visible) { _boxDragging = false; Hide(_box); } }
}
