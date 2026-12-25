using System.Numerics;
using POE2Radar.Core.Game;
using POE2Radar.Core.Pathfinding;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Vector2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>The ground and its outline on the large map. The outline has a constant width on screen and lies exactly over the one the game draws
/// (<see cref="MapOutline"/>), wide enough to hide it: two outlines side by side are what made the map hard to follow. Drawing thousands
/// of line pieces every frame is too slow, so both are painted once on a sheet larger than the window, and the sheet moves with
/// the player. It is painted again when the player nears its edge, or when the zoom, the map or the look changes.</summary>
public sealed class TerrainLayer : IDisposable
{
    /// <summary>The look, with widths in pixels. The dark edge hides what the line itself does not reach.</summary>
    public readonly record struct Look(Color4 Ground, Color4 Wall, Color4 Edge, float Width, float EdgeWidth);

    private const float Spare = 0.25f;                      // of the window, on each side
    private const int GroundShrink = 2, Piece = 48;         // the ground is a plain wash: half the pixels will do

    private readonly ID2D1RenderTarget _rt;
    private readonly ID2D1StrokeStyle _round;
    private ID2D1BitmapRenderTarget? _walls, _ground;
    private ID2D1BitmapBrush? _groundPaint;
    private ID2D1RadialGradientBrush? _fade;
    private float _fadeOpacity;
    private (IReadOnlyList<Vector2[]>? Outline, Look Look, float Scale, int W, int H) _painted;
    private Vector2 _anchor;                                // the map position in the middle of the sheet

    public TerrainLayer(ID2D1RenderTarget rt)
    {
        _rt = rt;
        _round = ((ID2D1Factory)rt.Factory).CreateStrokeStyle(new StrokeStyleProperties { StartCap = CapStyle.Round, EndCap = CapStyle.Round, LineJoin = LineJoin.Round });
    }

    /// <summary>A lifted grid position in map pixels, before the player is put in the middle.</summary>
    private static Vector2 Flat(Vector2 cell, float scale)
    {
        var p = MapProjection.GridDeltaToMapDelta(new Core.Game.Vector2 { X = cell.X, Y = cell.Y }, scale);
        return new Vector2(p.X, p.Y);
    }

    /// <summary>Is the player so far from the middle of the sheet that the window would look past its edge? <paramref name="middle"/> is where the
    /// player is on the window: the map can be dragged.</summary>
    public static bool PastEdge(Vector2 moved, Vector2 middle, Vector2 window)
    {
        var at = middle - moved - window * 0.5f;            // the sheet's middle, seen from the window's
        return MathF.Abs(at.X) > window.X * Spare || MathF.Abs(at.Y) > window.Y * Spare;
    }

    /// <param name="player">The player's grid position, lifted like the outline.</param>
    /// <param name="clear">Radius in pixels in which the ground's wash fades out around the player; 0 = none. The outline never fades: the game's would show under it.</param>
    public void Draw(Poe2Live.TerrainData terrain, Look look, Vector2 player, Vector2 middle, Vector2 window, float scale, float clear, float opacity)
    {
        if (terrain.Outline.Count == 0 || window.X < 1f || window.Y < 1f || !(scale > 0f)) return;
        var at = Flat(player, scale);
        var want = (terrain.Outline, look, scale, (int)window.X, (int)window.Y);
        if (_walls is null || !_painted.Equals(want) || PastEdge(at - _anchor, middle, window))
        {
            // Middle of the window, not the player: a dragged map would otherwise be past the edge again at once.
            _anchor = at - middle + window * 0.5f;
            Paint(terrain.Outline, look, scale, window, resized: _painted.W != want.Item4 || _painted.H != want.Item5);
            _painted = want;
        }
        var sheet = window * (1f + Spare * 2f);
        var corner = middle - (at - _anchor) - sheet * 0.5f;
        corner = new Vector2(MathF.Round(corner.X), MathF.Round(corner.Y));     // whole pixels: the line stays sharp
        if (look.Ground.A > 0f && _ground is not null)
        {
            var before = _rt.Transform;
            _rt.Transform = Matrix3x2.CreateTranslation(corner);
            var bitmap = _ground.Bitmap;                    // the target keeps it and gives the same one every time: never dispose it
            if (clear <= 0f) _rt.DrawBitmap(bitmap, new Rect(0, 0, sheet.X, sheet.Y), opacity, BitmapInterpolationMode.Linear, (Rect?)null);
            else
            {
                if (_fade is null || _fadeOpacity != opacity)
                {
                    _fade?.Dispose(); _fadeOpacity = opacity;
                    using var stops = _rt.CreateGradientStopCollection([new GradientStop(0f, new Color4(0f, 0f, 0f, opacity * 0.45f)), new GradientStop(0.35f, new Color4(0f, 0f, 0f, opacity * 0.55f)), new GradientStop(1f, new Color4(0f, 0f, 0f, opacity))]);
                    _fade = _rt.CreateRadialGradientBrush(new RadialGradientBrushProperties { RadiusX = 1f, RadiusY = 1f }, stops);
                }
                _fade.Center = middle - corner; _fade.RadiusX = _fade.RadiusY = clear;
                _groundPaint ??= _rt.CreateBitmapBrush(bitmap, new BitmapBrushProperties(ExtendMode.Clamp, ExtendMode.Clamp, BitmapInterpolationMode.Linear), new BrushProperties(1f, Matrix3x2.CreateScale(GroundShrink)));
                using var area = ((ID2D1Factory)_rt.Factory).CreateRectangleGeometry(new Rect(0, 0, sheet.X, sheet.Y));
                _rt.FillGeometry(area, _groundPaint, _fade);
            }
            _rt.Transform = before;
        }

        _rt.DrawBitmap(_walls!.Bitmap, new Rect(corner.X, corner.Y, sheet.X, sheet.Y), opacity, BitmapInterpolationMode.NearestNeighbor, (Rect?)null);
    }

    private void Paint(IReadOnlyList<Vector2[]> outline, Look look, float scale, Vector2 window, bool resized)
    {
        var sheet = window * (1f + Spare * 2f);
        var size = new SizeI((int)MathF.Ceiling(sheet.X), (int)MathF.Ceiling(sheet.Y));
        if (resized || _walls is null)
        {
            DropSheets();
            _walls = _rt.CreateCompatibleRenderTarget(size);
            _ground = _rt.CreateCompatibleRenderTarget(new SizeI((int)MathF.Ceiling(sheet.X / GroundShrink), (int)MathF.Ceiling(sheet.Y / GroundShrink)));
        }
        var shift = sheet * 0.5f - _anchor;
        var factory = (ID2D1Factory)_rt.Factory;
        using var lines = factory.CreatePathGeometry(); using var floor = factory.CreatePathGeometry();
        using (var ls = lines.Open())
        using (var fs = floor.Open())
        {
            fs.SetFillMode(FillMode.Alternate);
            var pts = new List<Vector2>();
            foreach (var loop in outline)
            {
                pts.Clear();
                foreach (var p in loop) pts.Add(Flat(p, scale) + shift);
                fs.BeginFigure(pts[0], FigureBegin.Filled);
                for (var i = 1; i < pts.Count; i++) fs.AddLine(pts[i]);
                fs.EndFigure(FigureEnd.Closed);
                // Only the pieces that touch the sheet get a line.
                for (var from = 0; from < pts.Count; from += Piece)
                {
                    var to = Math.Min(from + Piece, pts.Count); Vector2 lo = pts[from], hi = lo;
                    for (var i = from + 1; i <= to; i++) { var p = pts[i % pts.Count]; lo = Vector2.Min(lo, p); hi = Vector2.Max(hi, p); }
                    var m = look.EdgeWidth;
                    if (hi.X < -m || hi.Y < -m || lo.X > sheet.X + m || lo.Y > sheet.Y + m) continue;
                    ls.BeginFigure(pts[from], FigureBegin.Hollow);
                    for (var i = from + 1; i <= to; i++) ls.AddLine(pts[i % pts.Count]);
                    ls.EndFigure(FigureEnd.Open);
                }
            }
            ls.Close(); fs.Close();
        }
        _walls!.BeginDraw(); _walls.Clear(new Color4(0f, 0f, 0f, 0f));
        if (look.Wall.A > 0f)
        {
            using var brush = _walls.CreateSolidColorBrush(look.Edge);
            _walls.DrawGeometry(lines, brush, look.EdgeWidth, _round);
            brush.Color = look.Wall; _walls.DrawGeometry(lines, brush, look.Width, _round);
        }
        _walls.EndDraw();
        _ground!.BeginDraw(); _ground.Clear(new Color4(0f, 0f, 0f, 0f));
        if (look.Ground.A > 0f)
        {
            _ground.Transform = Matrix3x2.CreateScale(1f / GroundShrink);
            using var brush = _ground.CreateSolidColorBrush(look.Ground); _ground.FillGeometry(floor, brush);
        }
        _ground.EndDraw();
    }

    private void DropSheets()
    {
        _groundPaint?.Dispose(); _groundPaint = null;
        _walls?.Dispose(); _walls = null; _ground?.Dispose(); _ground = null;
    }

    public void Dispose() { DropSheets(); _fade?.Dispose(); _round.Dispose(); }
}
