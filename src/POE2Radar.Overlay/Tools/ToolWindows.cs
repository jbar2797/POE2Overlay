using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using POE2Radar.Overlay.Native;

namespace POE2Radar.Overlay.Tools;

/// <summary>
/// The windows the price check, the regex menu and the market scout (ToolWindows.Scout.cs) open over the game: small WebView2 pop-ups (Web/Tools) on their OWN STA thread, so they never
/// stall the radar. They don't take the keyboard from the game, except while the player types in a number field. Behind them a dark sheet takes the
/// click that closes them, so that click doesn't move the character. <b>Nothing is ever sent to the game.</b>
/// <para>Created on first use and then kept hidden (a hidden WebView2 stops drawing). The page asks for things through messages
/// <c>{canal, dado}</c>; the names are the ones of PoE2 Round Radar's own bridge (renderer/plus/bridge.plus.ts).</para>
/// </summary>
public sealed partial class ToolWindows : IDisposable
{
    private const string ClassName = "POE2RadarTools";
    private const uint WmRun = OverlayNative.WM_APP + 1, WM_HOTKEY = 0x0312, WM_MOUSEACTIVATE = 0x0021, WM_TIMER = 0x0113, WM_LBUTTONDOWN = OverlayNative.WM_LBUTTONDOWN, WM_RBUTTONDOWN = 0x0204, WM_ERASEBKGND = 0x0014;
    private const int PriceWidth = 408, TipWidth = 340, RegexWidth = 304;                      // for a 1080p game; everything scales with its height
    private static readonly Color Background = Color.FromArgb(0x0E, 0x11, 0x14);               // --elmo of the screens
    private static readonly (int Vk, string Key)[] MenuKeys = [.. Enumerable.Range(1, 9).Select(i => (0x30 + i, i.ToString())), (0x26, "Up"), (0x28, "Down"), (0x0D, "Return")];

    private sealed class Popup(string route, int width)
    {
        public string Route => route; public int Width => width;
        public nint Hwnd; public CoreWebView2Controller? Web; public bool Creating, Listening, Visible; public int Height = 200; public JsonObject? Pending;
    }

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _created = new();
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly Popup _price = new("price", PriceWidth), _tip = new("price-tip", TipWidth), _regex = new("regex-quick", RegexWidth);
    private OverlayNative.WndProc _wndProc = null!;
    private Task<CoreWebView2Environment>? _env;
    private nint _sheet, _brush, _black;
    private volatile bool _disposed;

    private Rectangle _game;                 // the game window, in screen pixels
    private nint _gameHwnd;
    private Point _anchor;                   // where the mouse was
    private Point? _moved;                   // the player dragged the window
    private Size _grab; private bool _dragging, _pinned, _notice, _typing, _away, _keysHeld;
    private int _token, _tipRow; private DateTime _noticeUntil;

    public required string BaseUrl { get; init; }
    /// <summary>Size chosen by the player (1 = made for the game's height).</summary>
    public required Func<double> Scale { get; init; }
    /// <summary>A search picked in the regex menu: (id, variant).</summary>
    public required Action<string, int> RegexPicked { get; init; }

    public bool PriceOpen => _price.Visible;
    public bool RegexOpen => _regex.Visible;
    /// <summary>One of our windows has the keyboard (typing a minimum): the radar keeps answering its keys.</summary>
    public bool HasFocus => OverlayNative.GetForegroundWindow() is var f && f != 0 && (f == _price.Hwnd || f == _regex.Hwnd);

    public ToolWindows()
    {
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "POE2Radar.Tools" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _created.Wait();
    }

    // ── Called by the radar, from any thread ──

    /// <summary>Open the price check with the item's text, or a short notice next to the mouse when there is none (<paramref name="text"/> null).</summary>
    public void ShowPrice(nint game, string? text) => Post(() =>
    {
        HideRegex(); Place(game); _moved = null; _pinned = false; _typing = false; _notice = text == null; _dragging = false;
        if (_price.Visible) HidePrice(false);
        var token = ++_token; _noticeUntil = DateTime.UtcNow.AddMilliseconds(2600);
        Send(_price, "price:show", new JsonObject { ["text"] = text ?? "", ["notice"] = _notice, ["token"] = token, ["maxHeight"] = (int)((_game.Height - 12) / Zoom) - 8 });
    });

    public void ShowRegex(nint game, JsonObject items) => Post(() => { HidePrice(); Place(game); Send(_regex, "regex:show", items); Reveal(_regex, 1); Hold(true); });
    public void Close() => Post(() => { HidePrice(); HideRegex(); });

    private void Post(Action a) { if (_disposed) return; _queue.Enqueue(a); PostMessageW(_sheet, WmRun, 0, 0); }

    private double Zoom => ZoomFor(_game);
    private double ZoomFor(Rectangle game) => Math.Clamp(OverlayPen.WindowScale(game.Width, game.Height) * Math.Clamp(Scale(), 0.7, 1.6), 0.5, 5);

    private void Place(nint game)
    {
        _gameHwnd = game; OverlayNative.GetCursorPos(out var p); _anchor = new Point(p.X, p.Y);
        if (OverlayNative.GetClientArea(game, out var r)) _game = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    // ── Pages ──

    private async void Send(Popup w, string channel, JsonNode? data)
    {
        var message = new JsonObject { ["canal"] = channel, ["dado"] = data };
        if (w is { Listening: true, Web: not null }) { w.Web.IsVisible = true; w.Web.CoreWebView2.PostWebMessageAsJson(message.ToJsonString()); return; }
        w.Pending = message;                     // delivered when the page says it is listening
        if (w.Creating) return;
        w.Creating = true;
        try
        {
            w.Hwnd = CreateWindow(w == _box ? BoxStyle : OverlayNative.WS_EX_TOPMOST | OverlayNative.WS_EX_TOOLWINDOW | OverlayNative.WS_EX_NOACTIVATE);
            if (w == _box) Fade(Full, true);
            Dwm(w.Hwnd, 33, 2);                  // rounded corners (Windows 11), as the card inside
            // Same folder and options as the panel's window: both share one browser process.
            _env ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "POE2Radar", "WebView2"));
            var web = await (await _env).CreateCoreWebView2ControllerAsync(w.Hwnd);
            web.DefaultBackgroundColor = Background; web.ShouldDetectMonitorScaleChanges = false;   // sizes follow the game's height, not Windows' scale
            var s = web.CoreWebView2.Settings; s.AreDefaultContextMenusEnabled = s.IsStatusBarEnabled = s.AreBrowserAcceleratorKeysEnabled = s.IsZoomControlEnabled = s.IsPasswordAutosaveEnabled = s.IsGeneralAutofillEnabled = false;
            var own = BaseUrl;
            web.CoreWebView2.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith(own, StringComparison.Ordinal)) e.Cancel = true; };
            web.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
            web.CoreWebView2.WebMessageReceived += (_, e) => OnMessage(w, e.WebMessageAsJson);
            web.CoreWebView2.ProcessFailed += (_, _) => Post(() => Drop(w));
            w.Web = web; Size(w, new Rectangle(0, 0, 10, 10), false);
            web.CoreWebView2.Navigate($"{own}tools/index.html#/{w.Route}");
        }
        catch (Exception ex) { Console.Error.WriteLine($"Tool window unavailable ({ex.GetType().Name}: {ex.Message})."); _env = null; w.Creating = false; HidePrice(); HideRegex(); }
    }

    /// <summary>A page that crashed leaves an invisible window: throw it away, the next key press builds another.</summary>
    private void Drop(Popup w)
    {
        if (w == _box) HideBox(); else if (w == _regex) HideRegex(); else HidePrice();
        try { w.Web?.Close(); } catch (COMException) { }
        if (w.Hwnd != 0) OverlayNative.DestroyWindow(w.Hwnd);
        w.Hwnd = 0; w.Web = null; w.Creating = w.Listening = w.Visible = false; w.Pending = null;
    }

    private void OnMessage(Popup w, string json)
    {
        var m = JsonNode.Parse(json); var data = m?["dado"];
        if (w == _box) { OnBoxMessage(m?["canal"]?.ToString(), data); return; }
        double Num() => data is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : 0;
        switch (m?["canal"]?.ToString())
        {
            case "ouvindo" when data?.ToString() is "price:show" or "price:tip" or "regex:show":
                w.Listening = true;
                if (w.Pending is { } p) { w.Pending = null; w.Web?.CoreWebView2.PostWebMessageAsJson(p.ToJsonString()); }
                break;
            case "price:size": _price.Height = (int)Math.Clamp(Num(), 48, 2400); if (_price.Visible) PlacePrice(); break;
            case "price:ready" when (int)Num() == _token: Reveal(_price, (byte)(_notice ? 0 : 89)); if (!_notice) Hold(true); break;
            case "price:close": HidePrice(); break;
            case "price:pin": _pinned = data?.GetValue<bool>() ?? false; if (_pinned) { Sheet(0); Hold(false); } else if (_price.Visible) { Sheet(89); Raise(_price); Hold(true); } break;
            case "price:drag-start": if (OverlayNative.GetCursorPos(out var c) && OverlayNative.GetWindowRect(_price.Hwnd, out var r)) { _grab = new Size(c.X - r.Left, c.Y - r.Top); _dragging = true; Hide(_tip); SetTimer(_sheet, 1, 10, 0); } break;
            case "price:drag-end": _dragging = false; break;
            case "price:focus": Typing(true); break;
            case "price:blur": Typing(false); break;
            case "price:tip":
                if (data?["item"] is JsonObject item && _price.Visible) { _tipRow = (int)(data["rowTop"]?.GetValue<double>() ?? 0); Send(_tip, "price:tip", item.DeepClone()); if (_tip.Listening) PlaceTip(true); }
                else Hide(_tip);
                break;
            case "price:tip-size": _tip.Height = (int)Math.Clamp(Num(), 60, 1400); if (_price.Visible && (_tip.Visible || _tip.Pending == null)) PlaceTip(true); break;
            case "regex:size": _regex.Height = (int)Math.Clamp(Num(), 80, 1400); if (_regex.Visible) PlaceRegex(); break;
            case "regex:close": HideRegex(); break;
            case "regex:pick" when data is JsonObject pick: HideRegex(); RegexPicked(pick["id"]?.ToString() ?? "", (int)(pick["variant"]?.GetValue<double>() ?? 0)); break;
        }
    }

    // ── Where each window goes ──

    private void Reveal(Popup w, byte dark)
    {
        w.Visible = true; _away = false;
        Sheet(dark);
        if (w == _regex) PlaceRegex(); else PlacePrice();
        SetTimer(_sheet, 1, 60, 0);
    }

    /// <summary>Next to the game's side panel, on the other side of the screen from the mouse (that panel is 986/1600 of the height).</summary>
    private void PlacePrice()
    {
        int w = (int)(_price.Width * Zoom), h = Math.Min((int)Math.Ceiling(_price.Height * Zoom), _game.Height - 12); int x, y;
        if (_notice) { x = Math.Min(_anchor.X + 18, _game.Right - w - 8); y = Math.Min(_anchor.Y + 18, _game.Bottom - h - 8); }
        else if (_moved is { } m) { x = m.X; y = m.Y; }
        else { var side = (int)(_game.Height * (986 / 1600.0) + Core.Game.UiLayout.ExpectedMargin(_game.Width, _game.Height)); x = _anchor.X - _game.Left > _game.Width / 2 ? _game.Right - side - w : _game.Left + side; y = _game.Top + 6; }
        Size(_price, new Rectangle(Math.Clamp(x, _game.Left, Math.Max(_game.Left, _game.Right - w)), Math.Clamp(y, _game.Top, Math.Max(_game.Top, _game.Bottom - h)), w, h), true);
    }

    private void PlaceTip(bool show)
    {
        if (!OverlayNative.GetWindowRect(_price.Hwnd, out var r)) return;
        int w = (int)(_tip.Width * Zoom), h = Math.Min((int)(_tip.Height * Zoom), _game.Height - 12), x = r.Left - _game.Left >= w + 8 ? r.Left - w - 4 : r.Right + 4;
        _tip.Visible = show; Size(_tip, new Rectangle(Math.Clamp(x, _game.Left, Math.Max(_game.Left, _game.Right - w)), Math.Clamp(r.Top + (int)(_tipRow * Zoom) - 8, _game.Top + 6, Math.Max(_game.Top + 6, _game.Bottom - h - 6)), w, h), show);
    }

    private void PlaceRegex()
    {
        int w = (int)(_regex.Width * Zoom), h = Math.Min((int)(_regex.Height * Zoom), _game.Height - 20), x = _anchor.X + 24 + w > _game.Right - 10 ? _anchor.X - w - 24 : _anchor.X + 24;
        Size(_regex, new Rectangle(Math.Clamp(x, _game.Left + 10, Math.Max(_game.Left + 10, _game.Right - w - 10)), Math.Clamp(_anchor.Y - h / 3, _game.Top + 10, Math.Max(_game.Top + 10, _game.Bottom - h - 10)), w, h), true);
    }

    private void Size(Popup w, Rectangle r, bool show) => Size(w, r, show, Zoom, true);
    private static void Size(Popup w, Rectangle r, bool show, double zoom, bool visible)
    {
        if (w.Hwnd == 0) return;
        if (w.Web != null) { w.Web.RasterizationScale = zoom; w.Web.Bounds = new Rectangle(0, 0, r.Width, r.Height); w.Web.IsVisible = visible; }   // visible before the window is: the page lays out first
        OverlayNative.SetWindowPos(w.Hwnd, OverlayNative.HWND_TOPMOST, r.X, r.Y, r.Width, r.Height, OverlayNative.SWP_NOACTIVATE | (show ? OverlayNative.SWP_SHOWWINDOW : 0u));
    }

    private static void Raise(Popup w) => OverlayNative.SetWindowPos(w.Hwnd, OverlayNative.HWND_TOPMOST, 0, 0, 0, 0, OverlayNative.SWP_NOACTIVATE | OverlayNative.SWP_NOMOVE | OverlayNative.SWP_NOSIZE);

    /// <summary>The sheet behind the windows. 0 = none; 1 = invisible, it only takes the click; more = how dark.</summary>
    private void Sheet(byte alpha)
    {
        if (alpha == 0) { OverlayNative.ShowWindow(_sheet, OverlayNative.SW_HIDE); return; }
        OverlayNative.SetLayeredWindowAttributes(_sheet, 0, alpha, 2 /* LWA_ALPHA */);
        OverlayNative.SetWindowPos(_sheet, OverlayNative.HWND_TOPMOST, _game.X, _game.Y, _game.Width, _game.Height, OverlayNative.SWP_NOACTIVATE | OverlayNative.SWP_SHOWWINDOW);
    }

    private static void Hide(Popup w) { w.Visible = false; if (w.Hwnd != 0) OverlayNative.ShowWindow(w.Hwnd, OverlayNative.SW_HIDE); if (w.Web != null) w.Web.IsVisible = false; }

    private void HidePrice(bool all = true)
    {
        var focused = HasFocus; _dragging = false; _typing = false;
        Hide(_tip); if (!_price.Visible) return;
        Hide(_price); if (!all) return;
        Sheet(0); Hold(false); KillTimer(_sheet, 1);
        Activatable(false);
        if (focused && _gameHwnd != 0) OverlayNative.SetForegroundWindow(_gameHwnd);
    }

    private void HideRegex() { if (!_regex.Visible) return; Hide(_regex); Sheet(0); Hold(false); KillTimer(_sheet, 1); }

    /// <summary>The keyboard goes to the window only while a number field is being edited, and back to the game right after.</summary>
    private void Typing(bool on)
    {
        if (!_price.Visible || _typing == on) return;
        _typing = on; Activatable(on);
        if (on) { OverlayNative.SetForegroundWindow(_price.Hwnd); _price.Web?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); }
        else if (_gameHwnd != 0) OverlayNative.SetForegroundWindow(_gameHwnd);
    }

    private void Activatable(bool on)
    {
        if (_price.Hwnd == 0) return;
        var ex = OverlayNative.WS_EX_TOPMOST | OverlayNative.WS_EX_TOOLWINDOW | (on ? 0u : OverlayNative.WS_EX_NOACTIVATE);
        OverlayNative.SetWindowLongPtrW(_price.Hwnd, OverlayNative.GWL_EXSTYLE, (nint)ex);
    }

    /// <summary>Esc, and the menu's numbers and arrows, are ours only while a window is open: the game doesn't see them, and gets them back when it closes.</summary>
    private void Hold(bool on)
    {
        if (_keysHeld) { UnregisterHotKey(_sheet, 0x1B); foreach (var (vk, _) in MenuKeys) UnregisterHotKey(_sheet, vk); _keysHeld = false; }
        if (!on) return;
        _keysHeld = true; RegisterHotKey(_sheet, 0x1B, 0x4000 /* MOD_NOREPEAT */, 0x1B);
        if (_regex.Visible) foreach (var (vk, key) in MenuKeys) RegisterHotKey(_sheet, vk, key is "Up" or "Down" ? 0u : 0x4000u, (uint)vk);
    }

    private void Tick()
    {
        if (_dragging)
        {
            if (OverlayNative.GetAsyncKeyState(0x01) >= 0) { _dragging = false; SetTimer(_sheet, 1, 60, 0); return; }
            if (OverlayNative.GetCursorPos(out var p)) { _moved = new Point(p.X - _grab.Width, p.Y - _grab.Height); PlacePrice(); }
            return;
        }
        if (_notice && _price.Visible) { if (DateTime.UtcNow > _noticeUntil) HidePrice(); return; }
        // Another program in front: step aside, and come back with the game.
        var f = OverlayNative.GetForegroundWindow(); var ours = f == _price.Hwnd || f == _regex.Hwnd || f == _tip.Hwnd || (_box.Hwnd != 0 && f == _box.Hwnd); var away = f != _gameHwnd && !ours && f != 0;
        if (away != _away)
        {
            _away = away;
            foreach (var w in new[] { _price, _regex }) if (w.Visible) OverlayNative.ShowWindow(w.Hwnd, away ? OverlayNative.SW_HIDE : SW_SHOWNOACTIVATE);
            Hide(_tip); if (away) { Sheet(0); Hold(false); } else if (!_pinned) { Sheet(_regex.Visible ? (byte)1 : (byte)89); Raise(_regex.Visible ? _regex : _price); Hold(true); }
        }
        // A click on the page can hand it the keyboard even so: give it back, unless a number is being typed.
        else if (ours && !_typing && _gameHwnd != 0) OverlayNative.SetForegroundWindow(_gameHwnd);
    }

    // ── The thread and its windows ──

    private void ThreadMain()
    {
        try { SetThreadDpiAwarenessContext(-4 /* PER_MONITOR_AWARE_V2 */); } catch (EntryPointNotFoundException) { }
        SynchronizationContext.SetSynchronizationContext(new Context(this));
        _wndProc = WndProc; _brush = CreateSolidBrush((uint)ColorTranslator.ToWin32(Background)); _black = CreateSolidBrush(0);
        unsafe
        {
            fixed (char* name = ClassName)
            {
                var wc = new OverlayNative.WNDCLASSEXW { cbSize = (uint)Marshal.SizeOf<OverlayNative.WNDCLASSEXW>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc), hInstance = OverlayNative.GetModuleHandleW(null), hCursor = LoadCursorW(0, 32512), hbrBackground = _brush, lpszClassName = (nint)name };
                OverlayNative.RegisterClassExW(&wc);
            }
        }
        _sheet = CreateWindow(OverlayNative.WS_EX_TOPMOST | OverlayNative.WS_EX_TOOLWINDOW | OverlayNative.WS_EX_NOACTIVATE | OverlayNative.WS_EX_LAYERED);
        _created.Set();
        while (GetMessageW(out var msg, 0, 0, 0) > 0) { OverlayNative.TranslateMessage(ref msg); OverlayNative.DispatchMessageW(ref msg); }
    }

    private static nint CreateWindow(uint ex) => OverlayNative.CreateWindowExW(ex, ClassName, "PoE2 Round Radar Plus", OverlayNative.WS_POPUP, 0, 0, 10, 10, 0, 0, OverlayNative.GetModuleHandleW(null), 0);

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmRun: while (_queue.TryDequeue(out var a)) try { a(); } catch (Exception ex) { Console.Error.WriteLine($"Tool windows: {ex.Message}"); } return 0;
            case WM_TIMER: if (wParam == ScoutTimer) BoxTick(); else Tick(); return 0;
            case WM_MOUSEACTIVATE when hwnd != _price.Hwnd || !_typing: return 3;   // MA_NOACTIVATE
            case WM_LBUTTONDOWN or WM_RBUTTONDOWN when hwnd == _sheet: HidePrice(); HideRegex(); return 0;
            case WM_HOTKEY when wParam == 0x1B: HidePrice(); HideRegex(); return 0;
            case WM_HOTKEY: if (Array.Find(MenuKeys, k => (nuint)k.Vk == wParam).Key is { } key) Send(_regex, "regex:key", key); return 0;
            case WM_ERASEBKGND when hwnd == _sheet && GetClientRect(hwnd, out var r): FillRect((nint)wParam, ref r, _black); return 1;
            case OverlayNative.WM_DESTROY when hwnd == _sheet: OverlayNative.PostQuitMessage(0); return 0;
        }
        return OverlayNative.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Post(() => { Hold(false); foreach (var w in new[] { _price, _tip, _regex, _box }) if (w.Hwnd != 0) { w.Web?.Close(); OverlayNative.DestroyWindow(w.Hwnd); } OverlayNative.DestroyWindow(_sheet); });
        _disposed = true;
        if (Thread.CurrentThread != _thread) _thread.Join(3000);
        OverlayNative.DeleteObject(_brush); OverlayNative.DeleteObject(_black);
    }

    private sealed class Context(ToolWindows owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => owner.Post(() => d(state));
        public override SynchronizationContext CreateCopy() => this;
    }

    private const int SW_SHOWNOACTIVATE = 4;
    private static void Dwm(nint hwnd, int attr, int value) { try { _ = DwmSetWindowAttribute(hwnd, attr, ref value, 4); } catch (DllNotFoundException) { } }
    [DllImport("user32.dll")] private static extern int GetMessageW(out OverlayNative.MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint hwnd, nuint id, uint ms, nint proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out OverlayNative.RECT r);
    [DllImport("user32.dll")] private static extern int FillRect(nint hdc, ref OverlayNative.RECT r, nint brush);
    [DllImport("user32.dll")] private static extern nint LoadCursorW(nint inst, nint name);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
}
