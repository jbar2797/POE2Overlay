using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using POE2Overlay.App.Config;
using POE2Overlay.App.Native;

namespace POE2Overlay.App;

/// <summary>
/// The control panel's own app window: a plain Win32 window hosting WebView2 on its OWN STA thread, so it can
/// never stall the render loop. It shows the page served by <see cref="Web.ApiServer"/> (or, before the game is
/// attached, a small built-in waiting page). Core-only WebView2 on a raw HWND — no WinForms/WPF, which would add
/// the whole desktop runtime to the single-file exe.
/// <para>Closing the window HIDES it once the radar is running (tray icon / F3 bring it back); while still
/// waiting for the game it raises <see cref="QuitRequested"/> instead. Sends nothing to the game.</para>
/// </summary>
public sealed class PanelWindow : IDisposable
{
    private const string ClassName = "POE2OverlayPanel";
    private const string Title = "POE2Overlay";
    private const int MinWidth = 960, MinHeight = 620, DefaultWidth = 1280, DefaultHeight = 840;
    private static readonly Color Background = Color.FromArgb(0x0E, 0x11, 0x14);   // same as --steel in Web/Panel/style.css

    private const uint WM_SETFOCUS = 0x0007, WM_CLOSE = 0x0010, WM_GETMINMAXINFO = 0x0024, WM_ERASEBKGND = 0x0014,
                       WM_MOVE = 0x0003, WM_DPICHANGED = 0x02E0, WmRunQueued = OverlayNative.WM_APP + 1;
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const int SW_RESTORE = 9, SW_SHOWMAXIMIZED = 3, SW_SHOWMINNOACTIVE = 7;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _created = new();
    private readonly ConcurrentQueue<Action> _queue = new();
    private OverlayNative.WndProc _wndProc = null!;   // kept alive for the native class
    private nint _hwnd, _backBrush;
    private CoreWebView2Controller? _controller;
    private string? _url;                 // page to show; null = waiting page
    private string _waitingHtml = "";
    private volatile bool _disposed;
    private readonly bool _minimized;

    /// <summary>The user closed the window while <see cref="HideOnClose"/> is false, or pressed Quit.</summary>
    public event Action? QuitRequested;
    /// <summary>The waiting page's "reopen as administrator" button.</summary>
    public event Action? ElevateRequested;
    /// <summary>The waiting page's "Not now" button, while an update downloads.</summary>
    public event Action? SkipRequested;
    /// <summary>True once the radar is running: the X hides the window instead of quitting.</summary>
    public volatile bool HideOnClose;
    /// <summary>False when WebView2 is missing: callers fall back to the default browser.</summary>
    public bool Available { get; private set; } = true;

    private static string BoundsPath => Path.Combine(RadarSettings.ConfigDirectory, "panel_window.json");

    /// <param name="minimized">Wait in the taskbar: for a program that started itself again and must not jump over what the player is doing.</param>
    public PanelWindow(bool minimized = false)
    {
        _minimized = minimized;
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "POE2Overlay.Panel" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _created.Wait();
    }

    /// <summary>Show the panel page at <paramref name="url"/> (a loopback address).</summary>
    public void Navigate(string url) => Post(() => { _url = url; _controller?.CoreWebView2.Navigate(url); });

    /// <summary>Show the waiting page with a title, a line of help and, optionally, the elevate button.</summary>
    public void ShowWaiting(string title, string help, bool offerElevate = false, bool offerSkip = false)
    {
        var html = WaitingPage.Html(title, help, offerElevate, offerSkip);
        Post(() =>
        {
            if (_waitingHtml == html && _url == null) return;   // re-posted every retry: don't reload the same page
            _waitingHtml = html; _url = null;
            _controller?.CoreWebView2.NavigateToString(html);
        });
    }

    /// <summary>Change the line of help of the waiting page in place, without loading it again.</summary>
    public void SetWaitingHelp(string help) => Post(() =>
        _ = _controller?.CoreWebView2.ExecuteScriptAsync($"document.getElementById('help')?.replaceChildren({JsonSerializer.Serialize(help)})"));

    /// <summary>Bring the panel to the front (F3, tray, second launch).</summary>
    public void Show() => Post(() =>
    {
        if (!Available) { if (_url != null) OpenInBrowser(_url); return; }
        if (_controller != null) _controller.IsVisible = true;
        ShowWindow(_hwnd, IsIconic(_hwnd) ? SW_RESTORE : OverlayNative.SW_SHOW);
        // The game owns the foreground, so Windows may refuse SetForegroundWindow. A topmost flip raises the
        // window above it without sending any key or attaching to the game's input queue.
        const uint keep = OverlayNative.SWP_NOMOVE | OverlayNative.SWP_NOSIZE | OverlayNative.SWP_SHOWWINDOW;
        OverlayNative.SetWindowPos(_hwnd, OverlayNative.HWND_TOPMOST, 0, 0, 0, 0, keep);
        OverlayNative.SetWindowPos(_hwnd, -2 /* HWND_NOTOPMOST */, 0, 0, 0, 0, keep);
        OverlayNative.SetForegroundWindow(_hwnd);
    });

    /// <summary>Whether the window is on the screen: not hidden, not in the taskbar.</summary>
    public bool OnScreen => IsWindowVisible(_hwnd) && !IsIconic(_hwnd);

    /// <summary>The radar is running: a window that waited in the taskbar goes where the X puts it, next to the clock.</summary>
    public void HideIfMinimized() => Post(() => { if (IsIconic(_hwnd)) Hide(); });

    /// <summary>Something to read in a window that waits in the taskbar: its button blinks.</summary>
    public void CallAttention() => Post(() => { if (IsIconic(_hwnd)) FlashWindow(_hwnd, true); });

    private void Hide()
    {
        SaveBounds();
        OverlayNative.ShowWindow(_hwnd, OverlayNative.SW_HIDE);
        // Hidden → the page reports document.hidden and stops polling, so a closed panel costs the game nothing.
        if (_controller != null) _controller.IsVisible = false;
    }

    private void Post(Action a)
    {
        if (_disposed) return;
        _queue.Enqueue(a);
        PostMessageW(_hwnd, WmRunQueued, 0, 0);
    }

    private void ThreadMain()
    {
        // Sharp text on scaled displays, for THIS thread's window only: the overlay window's pixel math is untouched.
        try { SetThreadDpiAwarenessContext(-4 /* PER_MONITOR_AWARE_V2 */); } catch (EntryPointNotFoundException) { }
        SynchronizationContext.SetSynchronizationContext(new WindowContext(this));
        CreateHwnd();
        _created.Set();
        _ = InitWebViewAsync();
        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            OverlayNative.TranslateMessage(ref msg);
            OverlayNative.DispatchMessageW(ref msg);
        }
    }

    private unsafe void CreateHwnd()
    {
        _wndProc = WndProc;
        _backBrush = CreateSolidBrush((uint)ColorTranslator.ToWin32(Background));
        var inst = OverlayNative.GetModuleHandleW(null);
        fixed (char* name = ClassName)
        {
            var wc = new OverlayNative.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<OverlayNative.WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = inst,
                hIcon = OverlayNative.LoadIconW(inst, OverlayNative.IDI_APPLICATION),   // the exe's own icon
                hCursor = LoadCursorW(0, 32512),
                hbrBackground = _backBrush,
                lpszClassName = (nint)name,
            };
            OverlayNative.RegisterClassExW(&wc);
        }
        var (r, maximized) = LoadBounds();
        _hwnd = OverlayNative.CreateWindowExW(0, ClassName, Title, WS_OVERLAPPEDWINDOW,
            r.X, r.Y, r.Width, r.Height, 0, 0, inst, 0);
        if (_hwnd == 0) throw new InvalidOperationException("Panel window could not be created");

        // Title bar in the panel's own colours (Windows 11; older versions ignore the attributes).
        SetDwm(20, 1);                                          // dark caption buttons
        SetDwm(35, ColorTranslator.ToWin32(Background));        // caption
        SetDwm(36, ColorTranslator.ToWin32(Color.FromArgb(0xED, 0xE8, 0xDC)));   // caption text
        ShowWindow(_hwnd, _minimized ? SW_SHOWMINNOACTIVE : maximized ? SW_SHOWMAXIMIZED : OverlayNative.SW_SHOW);
    }

    private void SetDwm(int attr, int value) { try { _ = DwmSetWindowAttribute(_hwnd, attr, ref value, 4); } catch (DllNotFoundException) { } }

    private async Task InitWebViewAsync()
    {
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "POE2Overlay", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, data);
            _controller = await env.CreateCoreWebView2ControllerAsync(_hwnd);
        }
        catch (Exception ex)   // runtime missing or blocked: the browser fallback still gives a working panel
        {
            Console.Error.WriteLine($"Panel window unavailable ({ex.GetType().Name}: {ex.Message}); using the browser.");
            Available = false;
            OverlayNative.ShowWindow(_hwnd, OverlayNative.SW_HIDE);
            if (_url != null) OpenInBrowser(_url);
            else MessageBoxW(0, "The panel needs the Microsoft WebView2 Runtime, which was not found on this computer.\n\nThe radar is still open, waiting for the game. In the game, F3 opens the panel in your browser.", Title, 0x40);
            return;
        }
        _controller.DefaultBackgroundColor = Background;   // no white flash while loading
        FitWebView();

        var web = _controller.CoreWebView2;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.Settings.IsStatusBarEnabled = false;
        web.Settings.IsZoomControlEnabled = true;
        web.Settings.AreBrowserAcceleratorKeysEnabled = false;   // F3/F5/Ctrl+F belong to the page
        web.Settings.IsPasswordAutosaveEnabled = false;
        web.Settings.IsGeneralAutofillEnabled = false;
        web.NavigationStarting += (_, e) => { if (!IsOwnPage(e.Uri)) { e.Cancel = true; OpenInBrowser(e.Uri); } };
        web.NewWindowRequested += (_, e) => { e.Handled = true; OpenInBrowser(e.Uri); };
        web.WebMessageReceived += (_, e) => OnPageMessage(e.TryGetWebMessageAsString());

        if (_url != null) web.Navigate(_url);
        else if (_waitingHtml.Length > 0) web.NavigateToString(_waitingHtml);
    }

    private void OnPageMessage(string message)
    {
        switch (message)
        {
            case "hide": if (HideOnClose) Hide(); break;
            case "quit": QuitRequested?.Invoke(); break;
            case "elevate": ElevateRequested?.Invoke(); break;
            case "skip": SkipRequested?.Invoke(); break;
        }
    }

    private static bool IsOwnPage(string uri)
        => uri.StartsWith("about:", StringComparison.Ordinal) || uri.StartsWith("data:text/html", StringComparison.Ordinal)
           || (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == "blob")
           || (Uri.TryCreate(uri, UriKind.Absolute, out u) && u.Scheme == "http" && u.IsLoopback);

    /// <summary>Open an http(s) address in the default browser; any other scheme is ignored.</summary>
    public static void OpenInBrowser(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Console.Error.WriteLine($"Open browser failed: {ex.Message}"); }
    }

    private void FitWebView()
    {
        if (_controller == null || !GetClientRect(_hwnd, out var r)) return;
        _controller.Bounds = new Rectangle(0, 0, r.Right, r.Bottom);
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmRunQueued:
                while (_queue.TryDequeue(out var a))
                {
                    try { a(); }
                    catch (Exception ex) { Console.Error.WriteLine($"Panel window: {ex.Message}"); }
                }
                return 0;
            case OverlayNative.WM_SIZE: FitWebView(); return 0;
            case WM_MOVE: _controller?.NotifyParentWindowPositionChanged(); return 0;
            case WM_SETFOCUS: _controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); return 0;
            case WM_GETMINMAXINFO:
                var scale = GetDpiForWindow(hwnd) / 96f;
                Marshal.WriteInt32(lParam, 24, (int)(MinWidth * scale));    // MINMAXINFO.ptMinTrackSize
                Marshal.WriteInt32(lParam, 28, (int)(MinHeight * scale));
                return 0;
            case WM_DPICHANGED:
                var to = Marshal.PtrToStructure<OverlayNative.RECT>(lParam);
                OverlayNative.SetWindowPos(hwnd, 0, to.Left, to.Top, to.Right - to.Left, to.Bottom - to.Top,
                    OverlayNative.SWP_NOZORDER | OverlayNative.SWP_NOACTIVATE);
                return 0;
            case WM_CLOSE:
                if (HideOnClose) Hide();
                else { SaveBounds(); QuitRequested?.Invoke(); }
                return 0;
            case OverlayNative.WM_DESTROY: OverlayNative.PostQuitMessage(0); return 0;
        }
        return OverlayNative.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // ── Window placement, remembered between sessions ──
    private sealed record Bounds(int X, int Y, int Width, int Height, bool Maximized);

    private static (Rectangle Rect, bool Maximized) LoadBounds()
    {
        try
        {
            if (File.Exists(BoundsPath) && JsonSerializer.Deserialize<Bounds>(File.ReadAllText(BoundsPath)) is { } b
                && b.Width >= MinWidth && b.Height >= MinHeight)
            {
                // Only reuse a spot that is still on a monitor (one may have been unplugged since).
                var probe = new OverlayNative.RECT { Left = b.X, Top = b.Y, Right = b.X + b.Width, Bottom = b.Y + 60 };
                if (MonitorFromRect(ref probe, 0) != 0) return (new Rectangle(b.X, b.Y, b.Width, b.Height), b.Maximized);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
        int w = Math.Min(DefaultWidth, sw), h = Math.Min(DefaultHeight, sh - 60);
        return (new Rectangle((sw - w) / 2, Math.Max(0, (sh - h) / 2 - 20), w, h), false);
    }

    private void SaveBounds()
    {
        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(_hwnd, ref wp)) return;
        var r = wp.normal;
        try
        {
            Directory.CreateDirectory(RadarSettings.ConfigDirectory);
            File.WriteAllText(BoundsPath, JsonSerializer.Serialize(
                new Bounds(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, wp.showCmd == SW_SHOWMAXIMIZED)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Post(() =>
        {
            if (IsWindowVisible(_hwnd)) SaveBounds();
            _controller?.Close();
            _controller = null;
            OverlayNative.DestroyWindow(_hwnd);
        });
        _disposed = true;
        if (Thread.CurrentThread != _thread) _thread.Join(3000);
        if (_backBrush != 0) { OverlayNative.DeleteObject(_backBrush); _backBrush = 0; }
    }

    /// <summary>Runs awaited continuations on the panel thread: WebView2 objects are bound to it.</summary>
    private sealed class WindowContext(PanelWindow owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => owner.Post(() => d(state));
        public override SynchronizationContext CreateCopy() => this;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length, flags, showCmd;
        public OverlayNative.POINT min, max;
        public OverlayNative.RECT normal;
    }

    [DllImport("user32.dll")] private static extern int GetMessageW(out OverlayNative.MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out OverlayNative.RECT r);
    [DllImport("user32.dll")] private static extern bool FlashWindow(nint hwnd, bool invert);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT wp);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref OverlayNative.RECT r, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint LoadCursorW(nint inst, nint name);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
}
