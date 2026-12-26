using System.Runtime.InteropServices;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using NumVec2 = System.Numerics.Vector2;
using RawRectF = Vortice.RawRectF;

namespace POE2Overlay.App;

/// <summary>The control panel's palette (Web/Panel/style.css), for what is drawn over the game.</summary>
internal static class Skin
{
    public static readonly Color4 Steel = Hex(0x0e1114), Plate = Hex(0x151a1e), Plate2 = Hex(0x1f262b), Rivet = Hex(0x38424a), Edge = Hex(0x6a7881);
    public static readonly Color4 Ivory = Hex(0xe7ebec), Ivory2 = Hex(0xc4cbce), Mail = Hex(0x98a2a8);
    public static readonly Color4 Blue = Hex(0x6fc1d6), OnBlue = Hex(0x07171d);
    public static readonly Color4 Good = Hex(0x83c995), Wait = Hex(0xe0b15a), Bad = Hex(0xee8476);
    public static readonly Color4 Rare = Hex(0xf3ea7a), Unique = Hex(0xd98a4a);
    /// <summary>Route colours, by selection order: same lightness, hues far apart.</summary>
    public static readonly Color4[] Routes =
        { Hex(0x6fc1d6), Hex(0xe0b15a), Hex(0x83c995), Hex(0xe89ac0), Hex(0xf3ea7a), Hex(0xb3a1ee), Hex(0x5b9bf5), Hex(0xee8476) };

    private static Color4 Hex(uint c) => new(((c >> 16) & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, (c & 0xFF) / 255f, 1f);
    public static Color4 Fade(this Color4 c, float a) => new(c.R, c.G, c.B, c.A * a);
}

/// <summary>Tiny and TinyStrong are for the map, next to an icon: a tag must not be larger than what it is about.</summary>
internal enum Face { Body, Strong, Small, SmallStrong, Tiny, TinyStrong, Title }

/// <summary>
/// Text, plates and chips in the panel's look. Sizes are written for a 1080p window and grow with it (<see cref="U"/>);
/// text is measured, never estimated. Render thread only.
/// </summary>
internal sealed class OverlayPen : IDisposable
{
    private readonly ID2D1RenderTarget _rt;
    private readonly IDWriteFactory _dw;
    private readonly ID2D1SolidColorBrush _brush;
    private readonly IDWriteTypography _digits;
    private readonly IDWriteFontCollection? _fonts;
    private readonly List<IDisposable> _fontParts = new();
    private readonly List<nint> _fontData = new();
    private readonly Dictionary<Face, (IDWriteTextFormat Format, IDWriteInlineObject Ellipsis)> _formats = new();
    private readonly Dictionary<(string, Face, int), (IDWriteTextLayout Layout, float W, float H)> _layouts = new();

    /// <summary>Scale over 1080p.</summary>
    public float S { get; private set; }

    public OverlayPen(ID2D1RenderTarget rt, IDWriteFactory dw)
    {
        _rt = rt; _dw = dw;
        _brush = rt.CreateSolidColorBrush(Skin.Ivory);
        _digits = dw.CreateTypography();
        _digits.AddFontFeature(new FontFeature { NameTag = FontFeatureTag.TabularFigures, Parameter = 1 });
        _digits.AddFontFeature(new FontFeature { NameTag = FontFeatureTag.LiningFigures, Parameter = 1 });
        try { _fonts = LoadFonts(); }
        catch (Exception ex) { Console.Error.WriteLine($"Overlay fonts failed to load (using Segoe UI): {ex.Message}"); }
    }

    /// <summary>Size of a window over 1080p. The game sizes its interface by the height; in a window narrower than 4:3 the width decides, or the panels would not fit.</summary>
    public static float WindowScale(int width, int height) => MathF.Min(height / 1080f, width / 1440f);

    /// <summary>Call once per frame: follows the game window's size.</summary>
    public void Fit(int windowWidth, int windowHeight)
    {
        var s = Math.Clamp(WindowScale(windowWidth, windowHeight), 0.85f, 4f);
        if (s == S) return;
        S = s;
        ClearText();
        foreach (var (f, e) in _formats.Values) { e.Dispose(); f.Dispose(); }
        _formats.Clear();
        // DirectWrite files "Fira Sans Condensed" under family "Fira Sans", stretch Condensed.
        Add(Face.Body, "Fira Sans", FontWeight.Normal, 15f);
        Add(Face.Strong, "Fira Sans", FontWeight.SemiBold, 15f);
        Add(Face.Small, "Fira Sans", FontWeight.Normal, 13f);
        Add(Face.SmallStrong, "Fira Sans", FontWeight.SemiBold, 13f);
        Add(Face.Tiny, "Fira Sans", FontWeight.Normal, 11f);
        Add(Face.TinyStrong, "Fira Sans", FontWeight.SemiBold, 11f);
        Add(Face.Title, "Jost", FontWeight.SemiBold, 19f);

        void Add(Face face, string family, FontWeight weight, float size)
        {
            var f = _dw.CreateTextFormat(_fonts is null ? "Segoe UI" : family, _fonts!, weight, FontStyle.Normal, family == "Jost" ? FontStretch.Normal : FontStretch.Condensed, size * s, "en-us");
            f.WordWrapping = WordWrapping.NoWrap;
            _formats[face] = (f, _dw.CreateEllipsisTrimmingSign(f));
        }
    }

    /// <summary>A 1080p measure in this window's whole pixels.</summary>
    public float U(float v) => MathF.Round(v * S);

    private unsafe IDWriteFontCollection LoadFonts()
    {
        var f5 = _dw.QueryInterface<IDWriteFactory5>();
        _fontParts.Add(f5);
        var loader = f5.CreateInMemoryFontFileLoader();
        _dw.RegisterFontFileLoader(loader);
        _fontParts.Add(loader);
        using IDWriteFontSetBuilder1 set = f5.CreateFontSetBuilder();
        var asm = typeof(OverlayPen).Assembly;
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith("fonts/", StringComparison.Ordinal)))
        {
            using var s = asm.GetManifestResourceStream(res)!;
            var mem = Marshal.AllocHGlobal((int)s.Length);    // DirectWrite reads from it for as long as the font lives
            _fontData.Add(mem);
            s.ReadExactly(new Span<byte>((void*)mem, (int)s.Length));
            using var file = loader.CreateInMemoryFontFileReference(_dw, mem, (uint)s.Length, null!);
            set.AddFontFile(file);
        }
        using var fonts = set.CreateFontSet();
        return f5.CreateFontCollectionFromFontSet(fonts);
    }

    private (IDWriteTextLayout Layout, float W, float H) Lay(string text, Face face, float max)
    {
        var key = (text, face, max >= 4000f ? 4000 : Math.Max(1, (int)max));
        if (_layouts.TryGetValue(key, out var hit)) return hit;
        if (_layouts.Count > 1500) ClearText();               // numbers change all the time: start over now and then
        var (format, dots) = _formats[face];
        var l = _dw.CreateTextLayout(text, format, key.Item3, 200f * S);
        l.SetTypography(_digits, new TextRange(0, (uint)text.Length));
        l.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, dots);
        var m = l.Metrics;
        return _layouts[key] = (l, MathF.Min(m.WidthIncludingTrailingWhitespace, key.Item3), m.Height);
    }

    public float Width(string text, Face face) => Lay(text, face, 4000f).W;

    /// <summary>One line, centred in a row of height <paramref name="h"/>, cut with "…" at <paramref name="max"/>. Returns its width.</summary>
    public float Text(string text, Face face, float x, float y, float h, Color4 color, float max = 4000f)
    {
        var (l, w, lh) = Lay(text, face, max);
        _brush.Color = color;
        _rt.DrawTextLayout(new NumVec2(MathF.Round(x), MathF.Round(y + (h - lh) * 0.5f)), l, _brush);
        return w;
    }

    public void TextRight(string text, Face face, float right, float y, float h, Color4 color) => Text(text, face, right - Width(text, face), y, h, color);

    /// <summary>Text straight on the game (no plate): a dark edge keeps it readable over any ground.</summary>
    public void Loose(string text, Face face, float x, float midY, Color4 color)
    {
        var (l, _, lh) = Lay(text, face, 4000f);
        float px = MathF.Round(x), py = MathF.Round(midY - lh * 0.5f);
        _brush.Color = Skin.Steel.Fade(0.8f * color.A);
        foreach (var (dx, dy) in Around) _rt.DrawTextLayout(new NumVec2(px + dx, py + dy), l, _brush);
        _brush.Color = color;
        _rt.DrawTextLayout(new NumVec2(px, py), l, _brush);
    }
    private static readonly (float, float)[] Around = { (-1, 0), (1, 0), (0, -1), (0, 1), (1, 1), (0, 2) };

    public void Fill(RawRectF r, Color4 color, float radius = 0f)
    {
        _brush.Color = color;
        if (radius <= 0f) _rt.FillRectangle(r, _brush);
        else _rt.FillRoundedRectangle(Round(r, radius), _brush);
    }

    public void Frame(RawRectF r, Color4 color, float radius, float width = 1f)
    {
        _brush.Color = color;
        var i = width * 0.5f;
        _rt.DrawRoundedRectangle(Round(new RawRectF(r.Left + i, r.Top + i, r.Right - i, r.Bottom - i), radius), _brush, width);
    }

    private static RoundedRectangle Round(RawRectF r, float radius)
        => new() { Rect = new System.Drawing.RectangleF(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top), RadiusX = radius, RadiusY = radius };

    /// <summary>Background of a panel.</summary>
    public void Plate(RawRectF r) => Plate(r, U(6));
    public void Plate(RawRectF r, float radius) { Fill(r, Skin.Plate.Fade(0.93f), radius); Frame(r, Skin.Rivet, radius); }

    public void Rule(float x0, float x1, float y) => Fill(new RawRectF(x0, y, x1, y + 1f), Skin.Rivet);

    /// <summary>Open/closed arrow of a collapsible header, in a square of side <paramref name="size"/>.</summary>
    public void Chevron(float x, float y, float size, bool open, Color4 color)
    {
        _brush.Color = color;
        float c = size * 0.5f, a = size * 0.26f, b = size * 0.14f;
        var m = new NumVec2(x + c, y + c);
        NumVec2 p0 = open ? new(-a, -b) : new(-b, -a), p1 = open ? new(0, b) : new(b, 0), p2 = open ? new(a, -b) : new(-b, a);
        var w = MathF.Max(1.5f, 1.6f * S);
        _rt.DrawLine(m + p0, m + p1, _brush, w);
        _rt.DrawLine(m + p1, m + p2, _brush, w);
    }

    /// <summary>A check mark, in a square of side <paramref name="size"/>.</summary>
    public void Tick(float x, float y, float size, Color4 color)
    {
        _brush.Color = color; var w = MathF.Max(1.5f, size * 0.13f);
        NumVec2 a = new(x + size * 0.27f, y + size * 0.52f), b = new(x + size * 0.44f, y + size * 0.69f), c = new(x + size * 0.74f, y + size * 0.33f);
        _rt.DrawLine(a, b, _brush, w); _rt.DrawLine(b, c, _brush, w);
    }

    /// <summary>A plus sign, in a square of side <paramref name="size"/>.</summary>
    public void Plus(float x, float y, float size, Color4 color)
    {
        _brush.Color = color; float w = MathF.Max(1.5f, size * 0.13f), a = size * 0.24f; var c = new NumVec2(x + size * 0.5f, y + size * 0.5f);
        _rt.DrawLine(c - new NumVec2(a, 0), c + new NumVec2(a, 0), _brush, w); _rt.DrawLine(c - new NumVec2(0, a), c + new NumVec2(0, a), _brush, w);
    }

    /// <summary>An exclamation mark, in a square of side <paramref name="size"/>.</summary>
    public void Alert(float x, float y, float size, Color4 color)
    {
        _brush.Color = color; float w = MathF.Max(2f, size * 0.16f), cx = x + size * 0.5f;
        _rt.DrawLine(new(cx, y + size * 0.2f), new(cx, y + size * 0.58f), _brush, w); _rt.DrawLine(new(cx, y + size * 0.68f), new(cx, y + size * 0.68f + w), _brush, w);
    }

    /// <summary>A star, in a square of side <paramref name="size"/>.</summary>
    public void Star(float x, float y, float size, Color4 color)
    {
        _star ??= SvgPath.Geometry((ID2D1Factory)_rt.Factory, new[] { StarShape }, p => p);
        var before = _rt.Transform;
        _rt.Transform = System.Numerics.Matrix3x2.CreateScale(size / 24f) * System.Numerics.Matrix3x2.CreateTranslation(x, y) * before;
        _brush.Color = color; if (_star != null) _rt.FillGeometry(_star, _brush);
        _rt.Transform = before;
    }
    private const string StarShape = "M12 3L14.65 8.36L20.56 9.22L16.28 13.39L17.29 19.28L12 16.5L6.71 19.28L7.72 13.39L3.44 9.22L9.35 8.36Z";
    private ID2D1PathGeometry? _star;

    private const string MarkTrail = "M238.32 163.85A116 116 0 0 1 96.03 239.51L105.95 204.90A80 80 0 0 0 204.08 152.72ZM57.29 212.26A110 110 0 0 1 32.74 73.00L51.79 84.00A88 88 0 0 0 71.43 195.41Z";
    private const string MarkLit = "M128.00 6.00A122 122 0 0 1 249.33 115.25L193.64 121.10A66 66 0 0 0 128.00 62.00ZM112 84h32v28h28v32h-28v28h-32v-28h-28v-32h28Z";
    private ID2D1PathGeometry? _trail, _lit;

    /// <summary>The app's mark (the small drawing, same as Web/Panel/index.html) in a square of side <paramref name="size"/>.</summary>
    public void Mark(float x, float y, float size)
    {
        _trail ??= SvgPath.Geometry((ID2D1Factory)_rt.Factory, new[] { MarkTrail }, p => p);
        _lit ??= SvgPath.Geometry((ID2D1Factory)_rt.Factory, new[] { MarkLit }, p => p);
        var before = _rt.Transform;
        _rt.Transform = System.Numerics.Matrix3x2.CreateTranslation(-6f, -6f) * System.Numerics.Matrix3x2.CreateScale(size / 244f) * System.Numerics.Matrix3x2.CreateTranslation(x, y) * before;
        _brush.Color = Skin.Ivory; if (_trail != null) _rt.FillGeometry(_trail, _brush);
        _brush.Color = Skin.Blue; if (_lit != null) _rt.FillGeometry(_lit, _brush);
        _rt.Transform = before;
    }

    public float ChipHeight => U(22);
    public float ChipWidth(string text) => MathF.Round(Width(text, Face.Strong) + U(14));

    /// <summary>A price or name tag. <paramref name="gold"/> marks what is worth stopping for.</summary>
    public void Chip(string text, float x, float y, Color4 color, bool gold = false)
    {
        x = MathF.Round(x); y = MathF.Round(y);
        var r = new RawRectF(x, y, x + ChipWidth(text), y + ChipHeight);
        Fill(r, Skin.Plate.Fade(0.93f), U(4));
        Frame(r, gold ? Skin.Wait : Skin.Rivet, U(4), gold ? MathF.Max(1.5f, 1.5f * S) : 1f);
        Text(text, Face.Strong, x + U(7), y, ChipHeight, gold ? Skin.Wait : color);
    }

    private void ClearText() { foreach (var l in _layouts.Values) l.Layout.Dispose(); _layouts.Clear(); }

    public void Dispose()
    {
        ClearText();
        foreach (var (f, e) in _formats.Values) { e.Dispose(); f.Dispose(); }
        _formats.Clear();
        _trail?.Dispose(); _lit?.Dispose(); _star?.Dispose();
        _brush.Dispose(); _digits.Dispose(); _fonts?.Dispose();
        foreach (var p in _fontParts) p.Dispose();
        foreach (var m in _fontData) Marshal.FreeHGlobal(m);
    }
}
