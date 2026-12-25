using System.Runtime.InteropServices;
using POE2Overlay.App.Native;
using Vortice.Direct2D1;
using Vortice.DirectWrite;

namespace POE2Overlay.App;

/// <summary>
/// Transparent, click-through, always-on-top overlay window in which every pixel has its own transparency. The renderer draws on
/// <see cref="RenderTarget"/> with Direct2D and <see cref="Present"/> shows it. How it gets on the screen is up to the surface
/// (<see cref="GpuSurface"/>, or <see cref="MemorySurface"/> where that one can't be made).
/// </summary>
public sealed class OverlayWindow : IDisposable
{
    private nint _hwnd;
    private nint _hInstance;
    private OverlayNative.WndProc _wndProcDelegate = null!;

    // Click-through state. The window is created WS_EX_TRANSPARENT (clicks pass through to PoE).
    // RadarApp flips this only while the cursor is over a clickable overlay region (the legend).
    // WS_EX_NOACTIVATE is set permanently so a captured click never steals focus from PoE.
    private bool _clickThrough = true;

    /// <summary>
    /// Raised on WM_LBUTTONDOWN with the click's CLIENT coordinates (x, y). The window only
    /// receives this message while it is NOT click-through (see <see cref="SetClickThrough"/>),
    /// i.e. only while the cursor is over a clickable overlay region. Purely local UI — nothing
    /// is ever sent to the game.
    /// </summary>
    public Action<int, int>? OnClientClick;

    private const uint WmTrayCallback = OverlayNative.WM_APP + 1;
    private const uint MenuExitId = 1, MenuOpenId = 2;

    /// <summary>Raised by the tray icon (left click, or its "Open panel" item): show the control panel.</summary>
    public Action? OnOpenPanel;
    public Action? OnNoticeClick;

    private bool _trayAdded;

    private ID2D1Factory1? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private IOverlaySurface? _surface;
    private bool _wantGpu;
    private long _retryAt;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int OriginX { get; private set; }
    public int OriginY { get; private set; }
    public bool IsValid => _hwnd != 0 && _surface != null;
    /// <summary>Drawn and shown by the graphics card alone.</summary>
    public bool OnGpu => _surface is GpuSurface;
    /// <summary>Changes when the surface is made again: what was made from the old <see cref="RenderTarget"/> is dead.</summary>
    public int Generation { get; private set; }

    /// <summary>The overlay's window handle (for client-coord conversion of the cursor, etc.).</summary>
    public nint Handle => _hwnd;

    public ID2D1RenderTarget RenderTarget => _surface!.Target;
    public IDWriteFactory DWriteFactory => _dwriteFactory!;

    private OverlayWindow(bool gpu) { _wantGpu = gpu; }

    /// <param name="gpu">Let the graphics card do it all when it can (setting <c>gpuDrawing</c>).</param>
    public static OverlayWindow Create(bool gpu = true)
    {
        var ow = new OverlayWindow(gpu);
        ow.Initialize();
        return ow;
    }

    private void Initialize()
    {
        _hInstance = OverlayNative.GetModuleHandleW(null);
        _wndProcDelegate = WndProc;
        RegisterWindowClass();
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
        (Width, Height) = (800, 600);
        CreateSurface();
        AddTrayIcon();
    }

    /// <summary>Add a system-tray icon so users have an obvious way to quit (right-click → Exit).</summary>
    private void AddTrayIcon()
    {
        var nid = new OverlayNative.NOTIFYICONDATAW
        {
            cbSize           = (uint)Marshal.SizeOf<OverlayNative.NOTIFYICONDATAW>(),
            hWnd             = _hwnd,
            uID              = 1,
            uFlags           = OverlayNative.NIF_MESSAGE | OverlayNative.NIF_ICON | OverlayNative.NIF_TIP,
            uCallbackMessage = WmTrayCallback,
            hIcon            = OverlayNative.LoadIconW(_hInstance, OverlayNative.IDI_APPLICATION),   // the exe's own icon
            szTip            = "POE2Overlay",
            szInfo           = "",
            szInfoTitle      = "",
        };
        _trayAdded = OverlayNative.Shell_NotifyIconW(OverlayNative.NIM_ADD, ref nid);
    }

    /// <summary>A Windows notice from the tray icon, without Windows' own sound. Clicking it raises <see cref="OnNoticeClick"/>.</summary>
    public void Notify(string title, string text)
    {
        if (!_trayAdded) return;
        static string Cut(string s, int max) => s.Length > max ? s[..max] : s;
        var nid = new OverlayNative.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<OverlayNative.NOTIFYICONDATAW>(), hWnd = _hwnd, uID = 1, uFlags = OverlayNative.NIF_INFO,
            szTip = "", szInfoTitle = Cut(title, 63), szInfo = Cut(text, 255), dwInfoFlags = 0x10 /* NIIF_NOSOUND */,
        };
        OverlayNative.Shell_NotifyIconW(OverlayNative.NIM_MODIFY, ref nid);
    }

    private void RemoveTrayIcon()
    {
        if (!_trayAdded) return;
        var nid = new OverlayNative.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<OverlayNative.NOTIFYICONDATAW>(),
            hWnd = _hwnd, uID = 1, szTip = "", szInfo = "", szInfoTitle = "",
        };
        OverlayNative.Shell_NotifyIconW(OverlayNative.NIM_DELETE, ref nid);
        _trayAdded = false;
    }

    private void ShowTrayMenu()
    {
        var menu = OverlayNative.CreatePopupMenu();
        if (menu == 0) return;
        OverlayNative.AppendMenuW(menu, OverlayNative.MF_STRING, MenuOpenId, "Open panel");
        OverlayNative.AppendMenuW(menu, OverlayNative.MF_STRING, MenuExitId, "Exit POE2Overlay");
        OverlayNative.GetCursorPos(out var pt);
        OverlayNative.SetForegroundWindow(_hwnd); // standard tray-menu idiom so it dismisses correctly
        var cmd = OverlayNative.TrackPopupMenu(menu,
            OverlayNative.TPM_RIGHTBUTTON | OverlayNative.TPM_RETURNCMD, pt.X, pt.Y, 0, _hwnd, 0);
        OverlayNative.DestroyMenu(menu);
        if (cmd == (int)MenuExitId) OverlayNative.PostQuitMessage(0);
        else if (cmd == (int)MenuOpenId) OnOpenPanel?.Invoke();
    }

    private unsafe void RegisterWindowClass()
    {
        var className = "POE2OverlayWindow\0";
        fixed (char* pName = className)
        {
            var wc = new OverlayNative.WNDCLASSEXW
            {
                cbSize        = (uint)Marshal.SizeOf<OverlayNative.WNDCLASSEXW>(),
                style         = OverlayNative.CS_HREDRAW | OverlayNative.CS_VREDRAW,
                lpfnWndProc   = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance     = _hInstance,
                lpszClassName = (nint)pName,
            };
            OverlayNative.RegisterClassExW(&wc);
        }
    }

    /// <summary>The window and its surface. They go together: a window made for one kind of surface can't show the other.</summary>
    private void CreateSurface()
    {
        if (_wantGpu)
        {
            try
            {
                CreateOverlayHwnd(OverlayNative.WS_EX_NOREDIRECTIONBITMAP);
                OverlayNative.SetLayeredWindowAttributes(_hwnd, 0, 255, OverlayNative.LWA_ALPHA);    // layered only so that clicks go through
                _surface = new GpuSurface(_d2dFactory!, _hwnd, Width, Height);
                Console.WriteLine("Overlay: drawn by the graphics card.");
                return;
            }
            catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                Console.Error.WriteLine($"Overlay: the graphics card can't show it directly ({ex.Message.Trim()}). Using the slower way.");
                CloseWindow(); _wantGpu = false;
            }
        }
        CreateOverlayHwnd(0);
        _surface = new MemorySurface(_d2dFactory!, _hwnd, Width, Height);
    }

    private void CreateOverlayHwnd(uint extraStyle)
    {
        _hwnd = OverlayNative.CreateWindowExW(
            OverlayNative.WS_EX_TOPMOST | OverlayNative.WS_EX_TRANSPARENT | OverlayNative.WS_EX_LAYERED | OverlayNative.WS_EX_NOACTIVATE | OverlayNative.WS_EX_TOOLWINDOW | extraStyle,
            "POE2OverlayWindow", "POE2OverlayWindow", OverlayNative.WS_POPUP | OverlayNative.WS_VISIBLE,
            OriginX, OriginY, Width, Height, 0, 0, _hInstance, 0);
        if (_hwnd == 0) throw new InvalidOperationException("CreateWindowExW failed");
        OverlayNative.ShowWindow(_hwnd, OverlayNative.SW_SHOW);
        _clickThrough = true;
    }

    /// <summary>Destroys the window without ending the program: only the one in <c>_hwnd</c> does that (see WM_DESTROY).</summary>
    private void CloseWindow() { var old = _hwnd; _hwnd = 0; if (old != 0) OverlayNative.DestroyWindow(old); }

    /// <summary>The driver limits programs in the background and there is nothing the overlay can do about it: on to the way that has no such limit.</summary>
    private void LeaveGpu()
    {
        Console.Error.WriteLine("Overlay: the graphics driver limits the frame rate of programs in the background. Using the other way. " +
            "For the smoothest overlay turn off \"Background Application Max Frame Rate\" in the NVIDIA app and open the radar again.");
        Generation++;
        _surface?.Dispose(); _surface = null; _wantGpu = false;
        RemoveTrayIcon(); CloseWindow();
        CreateSurface();
        AddTrayIcon();
    }

    /// <summary>Shows what was drawn. After the renderer's <c>EndDraw</c>.</summary>
    public void Present()
    {
        if (_surface?.Present(OriginX, OriginY) == false) DropSurface();
        else if (_surface?.HeldBack == true) LeaveGpu();
    }

    /// <summary>The graphics card was reset (a new driver, a crash of a game, sleep): the surface is made again in <see cref="TrackGameWindow"/>.</summary>
    public void DropSurface()
    {
        if (_surface is null) return;
        Console.Error.WriteLine("Overlay: the graphics card was reset, starting the drawing again.");
        Generation++;
        _surface.Dispose(); _surface = null; _retryAt = Environment.TickCount64 + 500;
    }

    private void RestoreSurface()
    {
        if (_surface != null || Environment.TickCount64 < _retryAt) return;
        _retryAt = Environment.TickCount64 + 2000;
        try { _surface = _wantGpu ? new GpuSurface(_d2dFactory!, _hwnd, Width, Height) : new MemorySurface(_d2dFactory!, _hwnd, Width, Height); }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or InvalidOperationException) { Console.Error.WriteLine($"Overlay: not yet ({ex.Message.Trim()})."); }
    }

    /// <summary>Follow the area PoE draws in (not its title bar or borders); resize backing bitmap if dimensions changed.</summary>
    public bool TrackGameWindow(nint gameHwnd)
    {
        RestoreSurface();
        if (gameHwnd == 0) return false;
        if (!OverlayNative.GetClientArea(gameHwnd, out var rect)) return false;   // minimised: keep the last size

        var w = rect.Right  - rect.Left;
        var h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0) return false;

        if (rect.Left != OriginX || rect.Top != OriginY || w != Width || h != Height)
        {
            var resized = w != Width || h != Height;
            (OriginX, OriginY, Width, Height) = (rect.Left, rect.Top, w, h);
            if (_wantGpu) OverlayNative.SetWindowPos(_hwnd, 0, OriginX, OriginY, w, h, OverlayNative.SWP_NOZORDER | OverlayNative.SWP_NOACTIVATE);   // the other kind moves with every frame
            if (resized)
                try { _surface?.Resize(w, h); }
                catch (SharpGen.Runtime.SharpGenException) { DropSurface(); }
        }

        return true;
    }

    /// <summary>
    /// Toggle whether the overlay is click-through. When <paramref name="value"/> is true (default
    /// state) the window has <c>WS_EX_TRANSPARENT</c> and all clicks fall through to PoE; when false
    /// the window captures clicks (and receives <c>WM_LBUTTONDOWN</c>). <c>WS_EX_NOACTIVATE</c> stays
    /// set throughout, so capturing a click never steals keyboard focus from the game. Only touches
    /// this window's own ex-style — no input is ever sent to the game. No-ops when unchanged so we
    /// don't call SetWindowLongPtr every frame.
    /// </summary>
    public void SetClickThrough(bool value)
    {
        if (value == _clickThrough || _hwnd == 0) return;
        _clickThrough = value;

        var ex = (uint)OverlayNative.GetWindowLongPtrW(_hwnd, OverlayNative.GWL_EXSTYLE);
        ex = value
            ? ex | OverlayNative.WS_EX_TRANSPARENT
            : ex & ~OverlayNative.WS_EX_TRANSPARENT;
        OverlayNative.SetWindowLongPtrW(_hwnd, OverlayNative.GWL_EXSTYLE, (nint)ex);
    }

    public bool PumpMessages()
    {
        while (OverlayNative.PeekMessageW(out var msg, 0, 0, 0, OverlayNative.PM_REMOVE))
        {
            if (msg.message == OverlayNative.WM_QUIT) return false;
            OverlayNative.TranslateMessage(ref msg);
            OverlayNative.DispatchMessageW(ref msg);
        }
        return true;
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WmTrayCallback)
        {
            var ev = (uint)(lParam & 0xFFFF);
            if (ev == OverlayNative.WM_RBUTTONUP) ShowTrayMenu();
            else if (ev == OverlayNative.WM_LBUTTONUP) OnOpenPanel?.Invoke();
            else if (ev == OverlayNative.NIN_BALLOONUSERCLICK) OnNoticeClick?.Invoke();
            return 0;
        }
        if (msg == OverlayNative.WM_LBUTTONDOWN)
        {
            // Only delivered while NOT click-through (cursor is over a clickable overlay region).
            // lParam packs client coords: low word = x, high word = y (both signed 16-bit).
            var x = (short)(lParam & 0xFFFF);
            var y = (short)((lParam >> 16) & 0xFFFF);
            OnClientClick?.Invoke(x, y);
            return 0;
        }
        if (msg == OverlayNative.WM_DESTROY && hwnd == _hwnd)
        {
            OverlayNative.PostQuitMessage(0);
            return 0;
        }
        return OverlayNative.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        RemoveTrayIcon();
        _surface?.Dispose();
        _dwriteFactory?.Dispose();
        _d2dFactory?.Dispose();
        CloseWindow();
    }
}
