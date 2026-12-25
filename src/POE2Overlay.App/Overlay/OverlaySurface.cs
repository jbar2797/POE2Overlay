using System.Runtime.InteropServices;
using POE2Overlay.App.Native;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Level = Vortice.Direct3D.FeatureLevel;

namespace POE2Overlay.App;

/// <summary>Where a frame of the overlay is drawn and how it gets on the screen. Every pixel has its own transparency.</summary>
internal interface IOverlaySurface : IDisposable
{
    ID2D1RenderTarget Target { get; }

    /// <summary>Something outside holds it at a few frames per second: better to use another kind.</summary>
    bool HeldBack => false;
    void Resize(int width, int height);

    /// <summary>Shows what was drawn. False when the graphics card was reset: the surface and all that was made from it are dead.</summary>
    bool Present(int left, int top);
}

/// <summary>
/// The normal way: the frame is drawn and shown by the graphics card and never comes back to the processor. The other way copies the whole window
/// to normal memory on every frame, some 5 ms at 3440x1440 with the game idle and 10 to 20 in a fight (measured live 2026-12-24).
/// Needs a window created with <c>WS_EX_NOREDIRECTIONBITMAP</c>.
/// <para>No swap chain on purpose. With the game at 95 % of the card its <c>Present</c> gave 54 to 104 frames per second, or refused a third of them; copying
/// the frame, inside the card, to a surface of the compositor gave 151 to 172. The way before gave 47.</para>
/// <para>For the driver an overlay is always a program in the background: NVIDIA's "Background Application Max Frame Rate" holds it back
/// (<see cref="HeldBack"/>), whatever way it is shown.</para>
/// </summary>
internal sealed class GpuSurface : IOverlaySurface
{
    private const Format Pixels = Format.B8G8R8A8_UNorm;

    private readonly ID3D11Device _d3d;
    private readonly ID3D11DeviceContext _gpu;
    private readonly ID2D1Device _d2d;
    private readonly ID2D1DeviceContext _target;
    private readonly IDCompositionDevice _composition;
    private readonly IDCompositionTarget _window;
    private readonly IDCompositionVisual _visual;
    private readonly ID3D11Query _drawn;                            // tells when the graphics card finished drawing the frame
    private int _slow;
    private ID3D11Texture2D? _frame;                                // what the renderer draws on
    private ID2D1Bitmap1? _canvas;
    private IDCompositionSurface? _shown;

    public ID2D1RenderTarget Target => _target;

    public GpuSurface(ID2D1Factory1 factory, nint hwnd, int width, int height)
    {
        D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [Level.Level_11_1, Level.Level_11_0, Level.Level_10_1, Level.Level_10_0], out ID3D11Device? d3d).CheckError();
        _d3d = d3d!; _gpu = _d3d.ImmediateContext;
        using var dxgi = _d3d.QueryInterface<IDXGIDevice>();
        _d2d = factory.CreateDevice(dxgi);
        _target = _d2d.CreateDeviceContext(DeviceContextOptions.None);
        _target.SetDpi(96, 96);             // one unit is one pixel
        _drawn = _d3d.CreateQuery(QueryType.Event, QueryFlags.None);
        _composition = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgi);
        _composition.CreateTargetForHwnd(hwnd, true, out _window!).CheckError();
        _visual = _composition.CreateVisual();
        _window.SetRoot(_visual).CheckError();
        Resize(width, height);
        _composition.Commit().CheckError();
    }

    public void Resize(int width, int height)
    {
        _target.Target = null; _canvas?.Dispose(); _frame?.Dispose();
        _frame = _d3d.CreateTexture2D(Pixels, (uint)width, (uint)height, 1, 1, null, BindFlags.RenderTarget | BindFlags.ShaderResource, ResourceOptionFlags.None, ResourceUsage.Default, CpuAccessFlags.None);
        using (var pixels = _frame.QueryInterface<IDXGISurface>())
            _canvas = _target.CreateBitmapFromDxgiSurface(pixels, new BitmapProperties1(new PixelFormat(Pixels, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw));
        _target.Target = _canvas;

        _composition.CreateSurface((uint)width, (uint)height, Pixels, Vortice.DXGI.AlphaMode.Premultiplied, out var surface).CheckError();
        _visual.SetContent(surface).CheckError();       // seen from the next Commit on
        _shown?.Dispose(); _shown = surface;
    }

    public bool HeldBack => _slow >= SlowInARow;
    private const int SlowInARow = 20, SlowMs = 25, GiveUpMs = 100;

    /// <summary>The window itself is moved by <see cref="OverlayWindow"/>.</summary>
    public bool Present(int left, int top)
    {
        // The game comes first on the card, so the frame takes a few milliseconds. Asleep here, or the driver would wait for it with the processor busy (0.6 cores).
        _gpu.End(_drawn); _gpu.Flush();
        for (var from = Environment.TickCount64; !_gpu.IsDataAvailable(_drawn, AsyncGetDataFlags.DoNotFlush) && Environment.TickCount64 - from < GiveUpMs;) Thread.Sleep(1);

        var start = Environment.TickCount64;
        if (_shown!.BeginDraw<ID3D11Texture2D>(null, out var page, out var at).Failure || page is null) return false;
        using (page) _gpu.CopySubresourceRegion(page, 0, (uint)at.X, (uint)at.Y, 0, _frame!, 0, null);      // the page may be part of a larger one
        if (_shown.EndDraw().Failure || _composition.Commit().Failure) return false;
        _slow = Environment.TickCount64 - start >= SlowMs ? _slow + 1 : 0;      // all that is left is a copy: only a limit makes it slow every time
        return true;
    }

    public void Dispose()
    {
        _target.Target = null; _canvas?.Dispose(); _frame?.Dispose();
        _drawn.Dispose();
        _window.Dispose(); _visual.Dispose(); _shown?.Dispose(); _composition.Dispose();
        _target.Dispose(); _d2d.Dispose(); _gpu.Dispose(); _d3d.Dispose();
    }
}

/// <summary>The way that works everywhere: drawn on a bitmap in normal memory that Windows copies to a layered window.</summary>
internal sealed class MemorySurface : IOverlaySurface
{
    private readonly nint _hwnd;
    private readonly ID2D1DCRenderTarget _target;
    private nint _dc, _bitmap, _before;
    private int _width, _height;

    public ID2D1RenderTarget Target => _target;

    public MemorySurface(ID2D1Factory factory, nint hwnd, int width, int height)
    {
        _hwnd = hwnd;
        _target = factory.CreateDCRenderTarget(new RenderTargetProperties(RenderTargetType.Default, new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, RenderTargetUsage.None, Vortice.Direct2D1.FeatureLevel.Default));
        Resize(width, height);
    }

    public void Resize(int width, int height)
    {
        Free();
        var screen = OverlayNative.GetDC(0);
        try
        {
            _dc = OverlayNative.CreateCompatibleDC(screen);
            var info = new OverlayNative.BITMAPINFO
            {
                bmiHeader = new OverlayNative.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<OverlayNative.BITMAPINFOHEADER>(), biWidth = width, biHeight = -height,    // rows from the top
                    biPlanes = 1, biBitCount = 32, biCompression = OverlayNative.BI_RGB,
                },
            };
            _bitmap = OverlayNative.CreateDIBSection(_dc, ref info, OverlayNative.DIB_RGB_COLORS, out _, 0, 0);
            if (_bitmap == 0) throw new InvalidOperationException("CreateDIBSection failed");
            _before = OverlayNative.SelectObject(_dc, _bitmap);
            _target.BindDC(_dc, new Vortice.RawRect(0, 0, width, height));
        }
        finally { OverlayNative.ReleaseDC(0, screen); }
        (_width, _height) = (width, height);
    }

    public bool Present(int left, int top)
    {
        OverlayNative.GdiFlush();
        var screen = OverlayNative.GetDC(0);
        try
        {
            var to = new OverlayNative.POINT { X = left, Y = top }; var from = new OverlayNative.POINT(); var size = new OverlayNative.SIZE { cx = _width, cy = _height };
            var blend = new OverlayNative.BLENDFUNCTION { BlendOp = OverlayNative.AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = OverlayNative.AC_SRC_ALPHA };
            OverlayNative.UpdateLayeredWindow(_hwnd, screen, ref to, ref size, _dc, ref from, 0, ref blend, OverlayNative.ULW_ALPHA);
        }
        finally { OverlayNative.ReleaseDC(0, screen); }
        return true;
    }

    private void Free()
    {
        if (_dc != 0 && _before != 0) OverlayNative.SelectObject(_dc, _before);
        if (_bitmap != 0) OverlayNative.DeleteObject(_bitmap);
        if (_dc != 0) OverlayNative.DeleteDC(_dc);
        _dc = _bitmap = _before = 0;
    }

    public void Dispose() { _target.Dispose(); Free(); }
}
