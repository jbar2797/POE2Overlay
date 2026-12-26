using System.Globalization;
using System.Numerics;
using POE2Overlay.Core.Game;
using POE2Overlay.Core.Pathfinding;
using POE2Overlay.App.Config;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using NumVec2 = System.Numerics.Vector2;
using GameVec2 = POE2Overlay.Core.Game.Vector2;

namespace POE2Overlay.App;

/// <summary>
/// PoE2 radar overlay. When the large map is open, draws the walkable-terrain bitmap, entity
/// dots (enemies, NPCs, etc.), and the player blip, projected player-centered onto the map with
/// the same isometric math the PoE Radar plugin uses. Projection scale/offset are calibratable
/// at runtime (see <see cref="RadarApp"/>).
/// </summary>
public sealed partial class OverlayRenderer : IDisposable
{
    // Entity colors live per-item in RadarSettings.Styles / the display rules; everything else comes from Skin.
    private static readonly Color4 ColLowHp   = new(0.93f, 0.27f, 0.23f, 0.98f); // HP-bar fill when below 30% (rarity-independent)

    /// <summary>The color a guidance path (and its legend swatch) draws in, by selection-order color slot.</summary>
    internal static Color4 PathColor(int slot) => Skin.Routes[((slot % Skin.Routes.Length) + Skin.Routes.Length) % Skin.Routes.Length];

    /// <summary>
    /// Screen rectangles of the interactive navigation-menu widget, rebuilt every frame the widget
    /// draws (and cleared when the overlay isn't Active/InGame). RadarApp hit-tests pointer clicks
    /// against these to toggle the menu, pin a corner, or toggle a path target. Each entry pairs a
    /// rect with an Action string: <c>"menu-toggle"</c>, <c>"corner:TopLeft|TopRight|BottomLeft|
    /// BottomRight"</c>, or <c>"target:&lt;navTargetId&gt;"</c> (dropdown rows, only when expanded).
    /// </summary>
    /// <summary>Where the menu was drawn last frame: what the cursor has to rest on to open it.</summary>
    public Vortice.RawRectF NavRect => _navRect;

    public IReadOnlyList<(Vortice.RawRectF Rect, string Action)> LegendRowRects => _legendRowRects;
    private readonly List<(Vortice.RawRectF Rect, string Action)> _legendRowRects = new();

    private readonly OverlayWindow _window;
    private TerrainLayer? _terrain;
    private AtlasIconCache? _atlasIcons;   // #5: decoded atlas content-icon bitmaps (lazy per render target)

    // Per-icon-name geometry, built lazily from the SVG IconLibrary and cached for the renderer's
    // lifetime. A name that can't be resolved/parsed is mapped to the Circle geometry so something
    // always draws; the cache may therefore point several keys at one instance (deduped on Dispose).
    private readonly Dictionary<string, ID2D1PathGeometry?> _geoCache = new(StringComparer.OrdinalIgnoreCase);

    private OverlayPen? _pen;              // text, plates and chips
    private GameIconCache? _gameIcons;     // the game's own map icons
    private GameIconCache? _templeIcons;   // rooms and medallions of the Temple Console
    private ID2D1StrokeStyle? _round;      // round joints for route lines
    private ID2D1SolidColorBrush? _bPath;  // recolored per route via SetColor
    private ID2D1SolidColorBrush? _bStyle; // scratch brush for config-driven icons / HP bars (recolored per draw)
    private bool _ready;
    private int _madeFor;                  // the window's surface everything here was made from

    public OverlayRenderer(OverlayWindow window) { _window = window; }

    private void EnsureResources()
    {
        if (_ready && _madeFor == _window.Generation) return;
        if (_ready) Release();
        _madeFor = _window.Generation;
        var rt = _window.RenderTarget;
        _pen = new OverlayPen(rt, _window.DWriteFactory);
        _gameIcons = new GameIconCache(GameIcons.Map);
        _templeIcons = new GameIconCache(GameIcons.Temple);
        _round = ((ID2D1Factory)rt.Factory).CreateStrokeStyle(new StrokeStyleProperties { StartCap = CapStyle.Round, EndCap = CapStyle.Round, LineJoin = LineJoin.Round });
        _bPath     = rt.CreateSolidColorBrush(Skin.Blue);
        _bStyle    = rt.CreateSolidColorBrush(Skin.Ivory);
        _atlasIcons = new AtlasIconCache();   // decode embedded atlas content PNGs once (#5)
        _ready = true;
    }

    /// <summary>What the map did with one thing, and why. <paramref name="X"/> and <paramref name="Y"/> are window pixels, 0 when it was not drawn.</summary>
    public readonly record struct MapTrace(string Kind, uint Id, string Path, string What, string? Rule, string? Icon, float X, float Y);

    private List<MapTrace>? _trace;

    /// <summary>Goes through a frame with the large map open without showing it, and tells what the map does with each thing. For the problem reports.</summary>
    public IReadOnlyList<MapTrace> Explain(RenderContext ctx)
    {
        _trace = [];
        try { Render(ctx with { Active = true, OverlayHidden = false, AtlasOpen = false, Temple = null, Screen = GameScreen.None, Map = ctx.Map with { IsVisible = true } }, show: false); return _trace; }
        finally { _trace = null; }
    }

    public void Render(RenderContext ctx, bool show = true)
    {
        if (!_window.IsValid) return;
        EnsureResources();
        var rt = _window.RenderTarget; bool lost;
        rt.BeginDraw();
        rt.Clear(new Color4(0f, 0f, 0f, 0f));
        rt.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        _pen!.Fit(ctx.WindowWidth, ctx.WindowHeight);
        try
        {
            // Draw nothing unless PoE2 is the foreground window — so the overlay never shows
            // over other apps when you alt-tab. (The cleared frame above hides prior content.)
            _claimed.Clear();
            var draw = ctx.Active && !ctx.OverlayHidden;   // master "Overlay visible" switch (toast still shows)
            if (draw && ctx.InGame && ctx.AtlasOpen)
            {
                // The Atlas screen is open: draw the highlight rings + off-screen arrows and the F10 route,
                // never the world radar/minimap (meaningless over the atlas).
                DrawAtlasBoats(rt, ctx);                   // Expedition boat -> unrevealed island links (under everything)
                DrawAtlasRoute(rt, ctx);                   // F10 route line + START/END markers (under the rings)
                DrawAtlas(rt, ctx);                        // tracked-map rings + off-screen arrows
                _legendRowRects.Clear();
            }
            else if (draw && ctx.InGame && ctx.Temple is { } temple)
            {
                _legendRowRects.Clear();                   // the Temple Console covers the screen: no radar under it
                DrawTemple(ctx, temple);
            }
            else if (draw && ctx.InGame && ctx.Screen == GameScreen.Full)
                _legendRowRects.Clear();                   // the pause menu or a window over everything: only what belongs to that window, below
            else if (draw && ctx.InGame)
            {
                if (!ctx.Map.IsVisible && ctx.Screen == GameScreen.None)
                {
                    DrawPathsWorld(rt, ctx);               // ground lines when the map is closed (under bars and prices)
                    DrawExpeditionGround(rt, ctx);         // Grand Expedition minimal layer (route, next point, rare chests)
                }
                DrawNameplates(rt, ctx);                   // world-space HP bars over hostile mobs
                DrawItemLabels(rt, ctx);                   // priced unique drops over their loot icons
                if (ctx.Map.IsVisible)
                    DrawMap(rt, ctx);                      // terrain + dots + on-map path polylines

                // The navigation-menu widget is ALWAYS interactive in-game (map open or not). It
                // (re)builds _legendRowRects, so it must run last; nothing else touches those rects now.
                DrawNavMenu(rt, ctx);
            }
            else
            {
                _legendRowRects.Clear(); // not active/in-game: no stale click rects
            }

            // Rune-crafting reward prices: screen-space labels drawn on top of whatever's below (radar
            // or atlas), gated only on the panel being open (RuneLabels populated). No-op otherwise.
            if (draw && ctx.InGame)
            {
                DrawRuneforge(rt, ctx);
                DrawRitualRewards(rt, ctx);            // value chips on the ritual tribute-shop tiles (screen-space)
                if (ctx.Screen != GameScreen.Full) DrawLootTags(rt, ctx);                 // value chips on the game's own loot tags (screen-space)
                DrawMapItems(ctx);                     // marks and panel of the waystone and tablet guide
                DrawHoverPrice(rt, ctx);               // price chip beside the hovered item's tooltip (screen-space)
                DrawCurrencyExchange(rt, ctx);         // next to the exchange window
                if (!ctx.AtlasOpen && ctx.Temple is null && ctx.Screen == GameScreen.None)   // about the area, not about a screen that covers it
                {
                    DrawMonolithPanel(rt, ctx);        // nearby-monolith reward list (screen-space)
                    DrawExpeditionPanel(rt, ctx);      // Grand Expedition plan order + totals (screen-space, left)
                }
            }
            if (ctx.Active && ctx.Toast is { Length: > 0 } toast) DrawToast(rt, ctx, toast);
        }
        finally { lost = rt.EndDraw().Failure; }
        if (lost) _window.DropSurface(); else if (show) _window.Present();
    }

    /// <summary>The F10 atlas route: the shortest path (through the node connection graph) from the player's
    /// current node to the picked destination. Each canvas-space (relPos) waypoint is projected with the same
    /// atlas homography as the rings, then drawn as a connected polyline (dark underlay + bright cyan line for
    /// contrast over the busy atlas), with a node dot at each hop, a green START disc and a gold GOAL ring.
    /// Off-screen segments are simply clipped by Direct2D, so the route still reads when the destination has
    /// been panned off-screen. Drawn UNDER the highlight rings.</summary>
    private void DrawAtlasRoute(ID2D1RenderTarget rt, RenderContext ctx)
    {
        var start = ctx.AtlasStart; var end = ctx.AtlasEnd; var route = ctx.AtlasRoute;
        var autos = ctx.AtlasAutoRoutes; var current = ctx.AtlasCurrent;
        bool hasAuto = autos is { Count: > 0 };
        if (start is null && end is null && (route is null || route.Count == 0) && !hasAuto && current is null) return;
        float h0 = ctx.AtlasScale, h1 = ctx.AtlasShearX, h2 = ctx.AtlasOffX,
              h3 = ctx.AtlasShearY, h4 = ctx.AtlasScaleY, h5 = ctx.AtlasOffY,
              h6 = ctx.AtlasPersX, h7 = ctx.AtlasPersY;
        NumVec2 Proj(NumVec2 p) { var w = h6 * p.X + h7 * p.Y + 1f; if (MathF.Abs(w) < 1e-6f) w = 1f; return new NumVec2((h0 * p.X + h1 * p.Y + h2) / w, (h3 * p.X + h4 * p.Y + h5) / w); }
        // Off-screen (culled) atlas nodes report NOISY relPos, so segments touching them wobble and their
        // chevrons spin in random directions. Gate on projected screen position: draw a line only when a
        // segment is at least partly on-screen, and chevrons only when BOTH endpoints are on-screen (so the
        // arrow direction is trustworthy). W/H from the context; margins keep edge-crossing routes visible.
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        bool On(NumVec2 p, float m) => p.X >= -m && p.X <= W + m && p.Y >= -m && p.Y <= H + m;

        var size = _pen!.S;
        var green = Skin.Good;
        var gold = Skin.Wait;

        // ── Auto-routes (improvement 1): one polyline per tracked tile, in its rule colour, with a hop chip
        // at the target + directional chevrons (#4). Drawn UNDER the manual F10 route + the marks. ──
        if (hasAuto)
        {
            // #4 per-edge interleaving: routes from the accessible frontier share their first segments
            // constantly, so a shared edge gets each route's chevrons at a distinct phase slot — overlapping
            // colours stay visible instead of the last-drawn one overpainting. Keyed by canvas-space coords.
            var edgeRoutes = new Dictionary<(long, long, long, long), List<int>>();
            for (var ri = 0; ri < autos!.Count; ri++)
            {
                if (autos[ri].Points is not { Count: >= 2 } rp) continue;
                for (var i = 1; i < rp.Count; i++)
                {
                    var k = AtlasEdgeKey(rp[i - 1], rp[i]);
                    if (!edgeRoutes.TryGetValue(k, out var l)) edgeRoutes[k] = l = new List<int>();
                    l.Add(ri);
                }
            }
            for (var ri = 0; ri < autos.Count; ri++)
            {
                var ar = autos[ri];
                if (ar.Points is not { Count: >= 2 } rp) continue;
                // Routes sharing an edge each get their own slot for the arrows, so every colour stays visible.
                AtlasStroke(rt, ctx, rp, Proj, AtlasColor(ar.Color), 3f, i =>
                    edgeRoutes.TryGetValue(AtlasEdgeKey(rp[i - 1], rp[i]), out var sh) ? (Math.Max(0, sh.IndexOf(ri)) + 0.5f) / sh.Count : 0.5f);
                // The maps to finish before the target opens: a gold ring and their place in the order.
                if (ar.Stops is { } stops)
                    for (var i = 0; i < stops.Count; i++)
                    {
                        var p = Proj(stops[i]);
                        if (!On(p, 0f)) continue;
                        _bStyle!.Color = gold;
                        rt.DrawEllipse(new Ellipse(p, 16f * size, 16f * size), _bStyle, 3f * size);
                        var st = $"{i + 1}/{stops.Count}";
                        _pen!.Chip(st, p.X - _pen.U(24) - _pen.ChipWidth(st), p.Y - _pen.ChipHeight * 0.5f, gold);
                    }
                if (ar.Hops < 0) continue;
                // Hop-count chip at the target end (only when the target is on-screen).
                var tgt = Proj(rp[^1]);
                if (On(tgt, 0f))
                {
                    // Left of the node, clear of the largest ring (Nearest-only focus ring + halo ≈ 20 px) and
                    // mirroring the map-name chip on the right — above the node it was cut by the focus ring.
                    var ht = ar.Hops.ToString(CultureInfo.InvariantCulture);
                    _pen!.Chip(ht, tgt.X - _pen.U(24) - _pen.ChipWidth(ht), tgt.Y - _pen.ChipHeight * 0.5f, Skin.Ivory);
                }
            }
        }

        if (route is { Count: >= 2 })
        {
            AtlasStroke(rt, ctx, route, Proj, Skin.Blue, 4f, _ => 0.5f);
        }
        else if (start is { } sa && end is { } eb)
        {
            // No graph path between the two — draw a direct straight line so the link is still shown.
            _line.Clear(); _line.Add(Proj(sa)); _line.Add(Proj(eb));
            Stroke(rt, _line, gold, 3f);
        }

        // START (green disc) + END (gold ring) markers — drawn whenever set, even before a path exists.
        if (start is { } s) { var p = Proj(s); _bStyle!.Color = green; rt.DrawEllipse(new Ellipse(p, 8f * size, 8f * size), _bStyle, 3f * size); rt.DrawEllipse(new Ellipse(p, 3f * size, 3f * size), _bStyle, 2f * size); }
        if (end is { } e) { var p = Proj(e); _bStyle!.Color = gold; rt.DrawEllipse(new Ellipse(p, 11f * size, 11f * size), _bStyle, 3f * size); rt.DrawEllipse(new Ellipse(p, 4f * size, 4f * size), _bStyle, 2f * size); }

        // "YOU ARE HERE" — the player's current atlas node (improvement 1): a cyan double-ring with a dark
        // outline + filled centre so it reads as the route origin regardless of the tile underneath.
        if (current is { } cur)
        {
            var p = Proj(cur);
            _bStyle!.Color = new Color4(0f, 0f, 0f, 0.7f); rt.DrawEllipse(new Ellipse(p, 11f * size, 11f * size), _bStyle, 4.5f * size);
            _bStyle.Color = Skin.Blue;
            rt.DrawEllipse(new Ellipse(p, 11f * size, 11f * size), _bStyle, 2.5f * size);
            rt.FillEllipse(new Ellipse(p, 3f * size, 3f * size), _bStyle);
        }
    }

    /// <summary>Expedition logbook boats: a semi-transparent teal line from each usable boat's node to every
    /// unrevealed island of its 16x16 grid block, a small anchor ring on the boat node, and the island's rumour in
    /// the teal rumour chip (skipped where the fog rumour label already shows it). Thickness follows the atlas
    /// zoom (AtlasScale = UIscale x zoom; ~0.57 at 1080p max zoom-out). Off-screen segments are skipped (culled
    /// nodes report noisy relPos).</summary>
    /// <summary>Liang–Barsky: clip segment a→b to the axis-aligned rect; false when it misses the rect.</summary>
    private static bool ClipSegment(NumVec2 a, NumVec2 b, float x0, float y0, float x1, float y1, out NumVec2 c0, out NumVec2 c1)
    {
        c0 = a; c1 = b;
        float dx = b.X - a.X, dy = b.Y - a.Y, t0 = 0f, t1 = 1f;
        bool Edge(float p, float q, ref float lo, ref float hi)
        {
            if (p == 0f) return q >= 0f;
            var r = q / p;
            if (p < 0f) { if (r > hi) return false; if (r > lo) lo = r; }
            else { if (r < lo) return false; if (r < hi) hi = r; }
            return true;
        }
        if (!Edge(-dx, a.X - x0, ref t0, ref t1) || !Edge(dx, x1 - a.X, ref t0, ref t1) ||
            !Edge(-dy, a.Y - y0, ref t0, ref t1) || !Edge(dy, y1 - a.Y, ref t0, ref t1)) return false;
        c0 = new NumVec2(a.X + t0 * dx, a.Y + t0 * dy);
        c1 = new NumVec2(a.X + t1 * dx, a.Y + t1 * dy);
        return true;
    }

    private void DrawAtlasBoats(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.AtlasBoats is not { Count: > 0 } boats) return;
        float h0 = ctx.AtlasScale, h1 = ctx.AtlasShearX, h2 = ctx.AtlasOffX,
              h3 = ctx.AtlasShearY, h4 = ctx.AtlasScaleY, h5 = ctx.AtlasOffY,
              h6 = ctx.AtlasPersX, h7 = ctx.AtlasPersY;
        NumVec2 Proj(NumVec2 p) { var w = h6 * p.X + h7 * p.Y + 1f; if (MathF.Abs(w) < 1e-6f) w = 1f; return new NumVec2((h0 * p.X + h1 * p.Y + h2) / w, (h3 * p.X + h4 * p.Y + h5) / w); }
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        bool On(NumVec2 p, float m) => p.X >= -m && p.X <= W + m && p.Y >= -m && p.Y <= H + m;
        bool Inside(NumVec2 p, float m) => p.X >= m && p.X <= W - m && p.Y >= m && p.Y <= H - m;
        const float EdgeMargin = 40f;
        float zs = Math.Clamp(MathF.Abs(h0) / 0.574f, 0.6f, 2.2f);   // zoom factor relative to 1080p max zoom-out
        float thick = 2f * zs, under = thick + 2f, ring = 7f * zs;
        var line = ColRumour.Fade(0.55f);
        var shade = new Color4(0f, 0f, 0f, 0.35f);
        foreach (var b in boats)
        {
            var a = Proj(b.Anchor);
            // Off-screen atlas nodes' positions are unreliable (the game briefly overwrites their relPos), so
            // only draw a boat's links while the boat itself is comfortably inside the view, and only to
            // islands that are on screen too — near the edges the lines are hidden instead of flickering.
            if (!Inside(a, EdgeMargin)) continue;
            for (var i = 0; i < b.Islands.Count; i++)
            {
                var p = Proj(b.Islands[i]);
                // Clip the segment to the (margin-expanded) screen instead of culling on endpoints: a line whose
                // ends are both off-screen can still cross the view, and endpoint culling made such lines pop in
                // and out (flicker) as a pan moved an end across the margin. Clipping also keeps D2D away from
                // huge off-screen coordinates.
                if (!Inside(p, 0f)) continue;
                if (!ClipSegment(a, p, -64f, -64f, W + 64f, H + 64f, out var c0, out var c1)) continue;
                _bStyle!.Color = shade; rt.DrawLine(c0, c1, _bStyle, under);
                _bStyle.Color = line; rt.DrawLine(c0, c1, _bStyle, thick);
                if (On(p, 8f)) rt.FillEllipse(new Ellipse(p, 2.5f * zs, 2.5f * zs), _bStyle);
                var lbl = i < b.Labels.Count ? b.Labels[i] : null;
                if (lbl != null && On(p, 0f)) SmallChip(lbl, p.X, p.Y + 8f, ColRumour);
            }
            if (!On(a, 16f)) continue;   // ring only when the boat's node itself is on screen
            _bStyle!.Color = new Color4(0f, 0f, 0f, 0.6f); rt.DrawEllipse(new Ellipse(a, ring, ring), _bStyle, thick + 2f);
            _bStyle.Color = ColRumour; rt.DrawEllipse(new Ellipse(a, ring, ring), _bStyle, thick);
        }
    }

    /// <summary>
    /// Atlas overlay: highlight atlas map nodes on the open Atlas screen. Each node's canvas-space
    /// position (RelativePos) is projected to screen via the atlas transform. Tracked/arrowed maps draw a
    /// ring in their rule colour; off-screen arrowed maps get an edge arrow pointing toward them.
    /// </summary>
    private void DrawAtlas(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.AtlasNodes is not { Count: > 0 } marks) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        // Homography: w = h6·x + h7·y + 1; screen = (h0·x+h1·y+h2, h3·x+h4·y+h5) / w. (shear/persp 0 ⇒ affine)
        float h0 = ctx.AtlasScale, h1 = ctx.AtlasShearX, h2 = ctx.AtlasOffX,
              h3 = ctx.AtlasShearY, h4 = ctx.AtlasScaleY, h5 = ctx.AtlasOffY,
              h6 = ctx.AtlasPersX, h7 = ctx.AtlasPersY;
        float ccx = W * 0.5f, ccy = H * 0.5f, k = _pen!.S;      // k: the sizes below are for 1080p
        foreach (var n in marks)
        {
            var w = h6 * n.X + h7 * n.Y + 1f;
            if (MathF.Abs(w) < 1e-6f) continue;
            var sx = (h0 * n.X + h1 * n.Y + h2) / w;
            var sy = (h3 * n.X + h4 * n.Y + h5) / w;
            var onScreen = sx >= 0 && sx <= W && sy >= 0 && sy <= H;
            var col = AtlasColor(n.Color);
            // Nearest-only focus: the routed targets (one per Nav rule) are drawn larger with a white halo; the other
            // (un-routed) Nav targets are dimmed so it's obvious where the routes lead.
            var dim = n.Focus == 2;
            var focus = n.Focus == 1 || n.Star;
            if (dim) col = new Color4(col.R, col.G, col.B, 0.32f);

            // OFF-SCREEN: if this map has the arrow rule, draw an edge arrow pointing toward it; else skip.
            if (!onScreen)
            {
                if (n.Arrow || focus) DrawAtlasArrow(rt, sx, sy, ccx, ccy, W, H, col, n.Label, n.Focus, n.Star);
                continue;
            }

            var c = new NumVec2(sx, sy);
            if (n.Selected || n.Arrow || n.Nav)
            {
                // ONE clean ring in the rule colour (Citadel gold / Boss red / …) + a small filled centre.
                // Biome (when enabled) is conveyed by the CENTRE-DOT colour rather than a second full ring,
                // so a tracked node reads as a single target instead of a stack of concentric rings. Primary
                // targets (ring/arrow rules) are drawn a touch larger than nav-only route endpoints.
                var r = (n.Star ? 20f : focus ? 16f : dim ? 8f : (n.Selected || n.Arrow) ? 12f : 9f) * k;
                if (focus)
                {
                    _bStyle!.Color = new Color4(1f, 1f, 1f, 0.9f);
                    rt.DrawEllipse(new Ellipse(c, r + 3.5f * k, r + 3.5f * k), _bStyle, 1.5f * k);
                }
                _bStyle!.Color = col;
                rt.DrawEllipse(new Ellipse(c, r, r), _bStyle, (focus ? 4f : dim ? 1.5f : 2.5f) * k);
                _bStyle.Color = ctx.AtlasBiomeBorder ? BiomeColor(n.Biome) : col;
                rt.FillEllipse(new Ellipse(c, 3f * k, 3f * k), _bStyle);
            }
            else if (ctx.AtlasDrawAll && n.IconType > 0) // DEBUG (AtlasDrawAll): content-tag element
            {
                _bStyle!.Color = new Color4(1f, 0.9f, 0.2f, 0.9f);
                rt.DrawEllipse(new Ellipse(c, 7f * k, 7f * k), _bStyle, 2f * k);
            }
            else if (ctx.AtlasDrawAll && n.Visited)
            {
                _bStyle!.Color = new Color4(1f, 0.2f, 1f, 1f);
                rt.DrawEllipse(new Ellipse(c, 16f * k, 16f * k), _bStyle, 3f * k);
                rt.DrawEllipse(new Ellipse(c, 8f * k, 8f * k), _bStyle, 2f * k);
            }
            else if (ctx.AtlasDrawAll)
            {
                _bStyle!.Color = n.HasContent ? new Color4(1f, 0.62f, 0.26f, 0.95f)
                               : new Color4(0.43f, 0.91f, 0.53f, 0.85f);
                rt.DrawEllipse(new Ellipse(c, 11f * k, 11f * k), _bStyle, 2f * k);
            }

            // #5 content icons: drawn in a row above the node, but ONLY on FOGGED nodes (the game already
            // renders its own content icons on revealed ones, so we'd double up). Tracked rings + icons can
            // co-exist on a fogged tracked node. ring radius below mirrors the ring drawn above.
            if (ctx.AtlasContentIcons && !n.Visible && n.ContentIcons is { Count: > 0 } && _atlasIcons != null)
            {
                float ringR = (n.Selected || n.Arrow) ? 12f : (n.Nav ? 9f : (ctx.AtlasDrawAll ? 11f : 0f));
                ringR *= k;
                DrawAtlasContentIcons(rt, n.ContentIcons, sx, sy - ringR, ctx.AtlasContentIconSize * k);
            }

            // Fog label: small "Map · headline" text centred under a FOGGED node (local visible bit off). Skipped
            // when the node already carries the regular label chip (tracked/nav/arrow) so text never doubles up.
            if ((ctx.AtlasFogLabels || n.Rumour) && !n.Visible && n.Label == null && !string.IsNullOrEmpty(n.FogLabel))
                SmallChip(n.FogLabel!, sx, sy + 8f * k, n.Rumour ? ColRumour : Skin.Ivory2);

            var label = n.Label ?? (ctx.AtlasDrawAll && n.IconType > 0 ? n.IconType.ToString() : null);
            if (label != null) _pen!.Chip(label, sx + (n.Star ? 30f : 22f) * k, sy - _pen.ChipHeight * 0.5f, Skin.Ivory, n.Star);   // just right of the ring
        }
    }

    /// <summary>Draw a centered row of content icons (#5) above a node. <paramref name="cx"/> is the node's
    /// screen X; <paramref name="topY"/> is the node ring's top — icons sit just above it. Square cells of
    /// <paramref name="iconH"/> px; only basenames present in the cache draw. A dark backing keeps the row
    /// readable over the busy atlas art. Called only for FOGGED nodes (the game draws its own on revealed ones).</summary>
    private void DrawAtlasContentIcons(ID2D1RenderTarget rt, IReadOnlyList<string> basenames, float cx, float topY, float iconH)
    {
        if (iconH < 6f) iconH = 6f;
        var cnt = 0;
        foreach (var bn in basenames) if (_atlasIcons!.Get(rt, bn) != null) cnt++;
        if (cnt == 0) return;
        var pen = _pen!; float gap = pen.U(3), side = pen.U(4);
        float totalW = cnt * iconH + (cnt - 1) * gap;
        float ix = cx - totalW * 0.5f;
        float iy = topY - iconH - pen.U(5);
        pen.Fill(new Vortice.RawRectF(ix - side, iy - gap, ix + totalW + side, iy + iconH + gap), Skin.Plate.Fade(0.85f), side);
        foreach (var bn in basenames)
        {
            var bmp = _atlasIcons!.Get(rt, bn);
            if (bmp == null) continue;
            // Vortice's Rect ctor is (x, y, WIDTH, HEIGHT) — NOT (left, top, right, bottom) — and this
            // overload's rect is the DESTINATION (whole bitmap drawn as source). The old call passed an
            // LTRB-shaped rect to the source-only overload with no destination, so the icon drew at the
            // screen origin at native size while sampling a garbage region → invisible (only the panel showed).
            rt.DrawBitmap(bmp, new Rect(ix, iy, iconH, iconH), 1f, BitmapInterpolationMode.Linear, (Rect?)null);
            ix += iconH + gap;
        }
    }

    private static readonly Color4 ColRumour = new(0.25f, 0.88f, 0.72f, 1f);   // green enough to tell from Skin.Blue. Expedition island rumours and boat links

    /// <summary>Small tag centred under an Atlas node.</summary>
    private void SmallChip(string text, float cx, float y, Color4 color)
    {
        var pen = _pen!;
        float w = MathF.Round(pen.Width(text, Face.Small) + pen.U(10)), h = pen.U(18), x = MathF.Round(cx - w * 0.5f);
        y = MathF.Round(y);
        pen.Fill(new Vortice.RawRectF(x, y, x + w, y + h), Skin.Plate.Fade(0.88f), pen.U(3));
        pen.Text(text, Face.Small, x + pen.U(5), y, h, color);
    }

    /// <summary>A tracked map's colour. Maps outside every colour group get a neutral grey from the panel, which disappears over
    /// the Atlas art: those use the route blue.</summary>
    private static Color4 AtlasColor(string? hex) => string.IsNullOrEmpty(hex) || hex.Equals("#8a93a0", StringComparison.OrdinalIgnoreCase) ? Skin.Blue : ParseColor(hex, 1f);

    /// <summary>An Atlas route in the same stroke as the map routes: a smooth curve through every node, with small arrowheads
    /// showing the direction. <paramref name="phase"/>(i) = where the first arrow of edge i-1→i sits, 0..1 of the spacing.
    /// Off-screen (culled) nodes report NOISY positions, so an edge is drawn only when it is at least partly on screen and gets
    /// arrows only when both ends are.</summary>
    private void AtlasStroke(ID2D1RenderTarget rt, RenderContext ctx, IReadOnlyList<NumVec2> nodes, Func<NumVec2, NumVec2> proj, Color4 color, float width, Func<int, float> phase)
    {
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        bool On(NumVec2 p, float m) => p.X >= -m && p.X <= W + m && p.Y >= -m && p.Y <= H + m;
        var pts = new NumVec2[nodes.Count];
        for (var i = 0; i < pts.Length; i++) pts[i] = proj(nodes[i]);
        bool Edge(int i) => i >= 1 && i < pts.Length && (On(pts[i - 1], 64f) || On(pts[i], 64f));

        // Direction of the curve at a node: the bisector of its two edges. Where only one edge is drawn, that edge's own.
        NumVec2 Tangent(int i)
        {
            NumVec2 a = Edge(i) ? Dir(pts[i - 1], pts[i]) : default, b = Edge(i + 1) ? Dir(pts[i], pts[i + 1]) : default;
            var s = a + b;
            return s.LengthSquared() > 1e-4f ? NumVec2.Normalize(s) : b;
        }

        const int steps = 14;
        var spacing = 7f * MathF.Max(1.5f, ctx.AtlasRouteArrowSpacing) * _pen!.S;
        _line.Clear(); _arrows.Clear();
        for (var i = 1; i < pts.Length; i++)
        {
            if (!Edge(i)) { Stroke(rt, _line, color, width); _line.Clear(); continue; }
            NumVec2 a = pts[i - 1], b = pts[i];
            var third = NumVec2.Distance(a, b) / 3f;
            NumVec2 c1 = a + Tangent(i - 1) * third, c2 = b - Tangent(i) * third;
            var arrows = On(a, 0f) && On(b, 0f);
            var next = spacing * phase(i);
            var walked = 0f;
            var prev = a;
            if (_line.Count == 0) _line.Add(a);
            for (var k = 1; k <= steps; k++)
            {
                float u = (float)k / steps, v = 1f - u;
                var p = a * (v * v * v) + c1 * (3f * v * v * u) + c2 * (3f * v * u * u) + b * (u * u * u);
                var d = NumVec2.Distance(prev, p);
                for (; arrows && d > 0f && next <= walked + d; next += spacing) _arrows.Add((prev + (p - prev) * ((next - walked) / d), Dir(prev, p)));
                walked += d; prev = p;
                _line.Add(p);
            }
        }
        Stroke(rt, _line, color, width);
        foreach (var (p, dir) in _arrows) Pointer(rt, p, dir, 5.5f, color);
    }
    private readonly List<(NumVec2 P, NumVec2 Dir)> _arrows = new();

    private static NumVec2 Dir(NumVec2 a, NumVec2 b) { var d = b - a; var l = d.Length(); return l > 1e-3f ? d / l : default; }

    /// <summary>A small solid triangle with rounded corners pointing along <paramref name="dir"/>. <paramref name="size"/> =
    /// centre to tip, for 1080p.</summary>
    private void Pointer(ID2D1RenderTarget rt, NumVec2 p, NumVec2 dir, float size, Color4 color)
    {
        if (dir == default) return;
        _pointer ??= RoundedTriangle((ID2D1Factory)rt.Factory);
        size *= _pen!.S;
        var before = rt.Transform;
        rt.Transform = new Matrix3x2(dir.X * size, dir.Y * size, -dir.Y * size, dir.X * size, p.X, p.Y);
        _bStyle!.Color = Skin.Steel.Fade(0.75f * color.A);
        rt.DrawGeometry(_pointer, _bStyle, 2f * MathF.Max(1.5f, 1.5f * _pen.S) / size, _round);
        _bStyle.Color = color;
        rt.FillGeometry(_pointer, _bStyle);
        rt.Transform = before;
    }
    private ID2D1PathGeometry? _pointer;

    private static ID2D1PathGeometry RoundedTriangle(ID2D1Factory factory)
    {
        NumVec2[] c = { new(1.2f, 0f), new(-0.75f, 0.66f), new(-0.75f, -0.66f) };   // points to +x, longer than wide so the direction is clear
        const float cut = 0.34f;                                                     // how far from each corner the rounding starts
        var geo = factory.CreatePathGeometry();
        using var sink = geo.Open();
        for (var i = 0; i < 3; i++)
        {
            NumVec2 at = c[i], from = at + Dir(at, c[(i + 2) % 3]) * cut, to = at + Dir(at, c[(i + 1) % 3]) * cut;
            if (i == 0) sink.BeginFigure(from, FigureBegin.Filled); else sink.AddLine(from);
            sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = at, Point2 = to });
        }
        sink.EndFigure(FigureEnd.Closed);
        sink.Close();
        return geo;
    }

    /// <summary>Direction-independent key for a route edge (canvas-space endpoints rounded to int), so a
    /// segment shared by two routes hashes the same regardless of which way each route walks it (#4).</summary>
    private static (long, long, long, long) AtlasEdgeKey(NumVec2 a, NumVec2 b)
    {
        long ax = (long)MathF.Round(a.X), ay = (long)MathF.Round(a.Y);
        long bx = (long)MathF.Round(b.X), by = (long)MathF.Round(b.Y);
        bool aFirst = ax < bx || (ax == bx && ay <= by);
        return aFirst ? (ax, ay, bx, by) : (bx, by, ax, ay);
    }

    // Atlas biome index (0..12) → border colour (improvement 2). Order matches the dashboard BIOMES list:
    // Grass, Sand, Swamp, Forest, Snow, Stone, Volcanic, Coast, Cave, Vaal, Water, Desert, Special.
    private static readonly Color4[] BiomeColors =
    {
        new(0.45f, 0.78f, 0.36f, 1f), // 0 Grass
        new(0.85f, 0.74f, 0.36f, 1f), // 1 Sand
        new(0.40f, 0.62f, 0.35f, 1f), // 2 Swamp
        new(0.22f, 0.55f, 0.30f, 1f), // 3 Forest
        new(0.80f, 0.86f, 0.92f, 1f), // 4 Snow
        new(0.62f, 0.60f, 0.58f, 1f), // 5 Stone
        new(0.86f, 0.40f, 0.25f, 1f), // 6 Volcanic
        new(0.38f, 0.70f, 0.82f, 1f), // 7 Coast
        new(0.55f, 0.45f, 0.65f, 1f), // 8 Cave
        new(0.80f, 0.30f, 0.40f, 1f), // 9 Vaal
        new(0.30f, 0.55f, 0.85f, 1f), // 10 Water
        new(0.88f, 0.78f, 0.45f, 1f), // 11 Desert
        new(0.75f, 0.55f, 0.85f, 1f), // 12 Special
    };
    private static Color4 BiomeColor(int b) => (b >= 0 && b < BiomeColors.Length) ? BiomeColors[b] : new Color4(0.6f, 0.6f, 0.6f, 1f);

    /// <summary>Draw an edge arrow pointing from screen-centre toward an OFF-SCREEN atlas map (sx,sy), so
    /// you can pan toward high-value maps you can't zoom out far enough to see. Clamped to a screen-edge
    /// inset, coloured by the rule, labelled with the map/content.</summary>
    /// <para><paramref name="focus"/> (Nearest only): 1 = the routed target (1.6× arrow, white halo, "ROUTE"
    /// label), 2 = an un-routed Nav target (small, translucent — col already carries the low alpha — no label).</para>
    private void DrawAtlasArrow(ID2D1RenderTarget rt, float sx, float sy, float cx, float cy, float W, float H, Color4 col, string? label, int focus = 0, bool star = false)
    {
        float dx = sx - cx, dy = sy - cy;
        float len = MathF.Sqrt(dx * dx + dy * dy); if (len < 1f) return;
        float ux = dx / len, uy = dy / len;
        float margin = _pen!.U(46);
        float tX = MathF.Abs(ux) > 1e-4f ? (W * 0.5f - margin) / MathF.Abs(ux) : 1e9f;
        float tY = MathF.Abs(uy) > 1e-4f ? (H * 0.5f - margin) / MathF.Abs(uy) : 1e9f;
        float t = MathF.Min(tX, tY);
        float ex = cx + ux * t, ey = cy + uy * t;     // point on the inset screen edge
        float size = star ? 17f : focus == 1 ? 14f : focus == 2 ? 8f : 11f;
        Pointer(rt, new NumVec2(ex, ey), new NumVec2(ux, uy), size, col);
        if (focus == 2) return;                        // dimmed: no label chip (declutter)
        if (focus == 1 && label != null) label = "Route: " + label;
        if (label != null)
        {
            // Pull the label fully on-screen (inset from the arrow toward centre) and back it with a chip so
            // it stays readable over the map art and doesn't clip off the edge like the bare text did.
            float lw = _pen.ChipWidth(label), lh = _pen.ChipHeight;
            var back = (size + 10f) * _pen.S + MathF.Abs(ux) * lw * 0.5f + MathF.Abs(uy) * lh * 0.5f;     // clear of the arrowhead
            var lx = Math.Clamp(ex - ux * back - lw * 0.5f, 2f, MathF.Max(2f, W - lw - 2f));
            var ly = Math.Clamp(ey - uy * back - lh * 0.5f, 2f, H - lh - 2f);
            _pen.Chip(label, lx, ly, Skin.Ivory, star);
        }
    }

    /// <summary>
    /// World-space HP bars over monsters, projected via the camera WorldToScreen matrix. Drawn whether
    /// or not the big map is open (it's a heads-up combat overlay). HP bars are a MONSTER-ONLY concept,
    /// gated entirely by the per-rarity on/off toggles in Settings (HpBarNormal/Magic/Rare/Unique) — they
    /// are NOT a display-rule concern. The resolved rule is still consulted for two things: it must not be
    /// a Hide rule (no bars over hidden mobs), and the bar FILL follows the mob's dot color. Bar GEOMETRY
    /// (width/border/offset) is per-rarity from HpBars.
    /// </summary>
    private void DrawNameplates(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.CameraMatrix is not { } m || ctx.HpBarTargets is not { Count: > 0 } bars) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        var view = new WorldProjection(m, W, H);
        var hb = ctx.HpBars; var s = _pen!.S;      // sizes and distances are for 1080p
        var bh = hb.Height * s;
        // All the expensive per-entity decisions (rarity gate, rule resolve, colour parse) were done at
        // world rate in RadarApp.BuildHpSpecs; here we only project the LIVE position (refreshed this frame
        // so the bar tracks the moving mob) and fill. fill/border are pre-packed 0xAARRGGBB.
        foreach (var t in bars)
        {
            var w = t.World;
            if (view.Project(w.X, w.Y, w.Z) is not { } at) continue;
            float sx = at.X, sy = at.Y;
            if (sx < 0 || sx > W || sy < 0 || sy > H) continue;

            var bw = t.Width * s;
            var bx = sx - bw / 2f + hb.OffsetX * s;
            var by = sy + hb.OffsetY * s; // OffsetY is relative to the mob (negative = above)
            var barRect = new Vortice.RawRectF(bx, by, bx + bw, by + bh);
            _pen!.Fill(new Vortice.RawRectF(bx - 1f, by - 1f, bx + bw + 1f, by + bh + 1f), Skin.Steel.Fade(0.85f), 2f);
            _bStyle!.Color = t.Frac < 0.3f ? ColLowHp : ColorFromU(t.Fill);
            rt.FillRectangle(new Vortice.RawRectF(bx, by, bx + bw * t.Frac, by + bh), _bStyle);
            if (t.BorderWidth > 0f)
            {
                _bStyle.Color = ColorFromU(t.Border);
                rt.DrawRectangle(barRect, _bStyle, t.BorderWidth * s);
            }
        }
    }

    /// <summary>
    /// Priced unique ground-item labels drawn over their in-world loot icons (projected via the camera
    /// WorldToScreen matrix, same as HP bars). Each label shows the resolved unique NAME (revealing
    /// unidentified uniques) + value on a backing panel; items above the value threshold get a gold
    /// border. Drawn whether the big map is open or not — it's a heads-up loot overlay.
    /// </summary>
    private void DrawItemLabels(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.CameraMatrix is not { } m || ctx.ItemLabels is not { Count: > 0 } labels) return;
        var pen = _pen!;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        var view = new WorldProjection(m, W, H);
        foreach (var it in labels)
        {
            var w = it.World;
            if (view.Project(w.X, w.Y, w.Z) is not { } at) continue;
            float sx = at.X, sy = at.Y;
            if (sx < 0 || sx > W || sy < 0 || sy > H) continue;
            if (ctx.GroundCursor is { } gc && !(MathF.Abs(gc.X - sx) <= pen.U(110) && MathF.Abs(gc.Y - sy) <= pen.U(28))) continue;   // about the size of the game's own label

            if (it.ShowName)
            {
                // UNIDENTIFIED unique: the resolved NAME (the game hides it) in the unique colour, over the VALUE.
                float nameW = pen.Width(it.Name, Face.Strong), valueW = pen.Width(it.Value, Face.Strong), row = pen.U(20), pad = pen.U(10);
                float w2 = MathF.Round(MathF.Max(nameW, valueW) * 0.5f + pad), h = row * 2f + pen.U(8);
                float x = MathF.Round(sx), y = MathF.Round(sy - h * 0.5f);
                var r = new Vortice.RawRectF(x - w2, y, x + w2, y + h);
                pen.Plate(r);
                if (it.Highlight) pen.Frame(r, Skin.Wait, pen.U(6), MathF.Max(1.5f, 1.5f * pen.S));
                pen.Text(it.Name, Face.Strong, x - nameW * 0.5f, y + pen.U(4), row, Skin.Unique);
                pen.Text(it.Value, Face.Strong, x - valueW * 0.5f, y + pen.U(4) + row, row, it.Highlight ? Skin.Wait : Skin.Ivory);
            }
            else pen.Chip(it.Value, sx - pen.ChipWidth(it.Value) * 0.5f, sy - pen.ChipHeight * 0.5f, Skin.Ivory, it.Highlight);   // the game's tag already has the name
        }
    }

    /// <summary>Rune-crafting reward prices: a small value box just outside the right edge of each visible
    /// reward row in the "Runeshape Combinations" panel. Rects are screen-space (already scaled in
    /// Poe2Runeforge); text + tier color are precomputed in RadarApp. Screen-space, so no world projection.</summary>
    private void DrawRuneforge(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.RuneLabels is not { Count: > 0 } labels) return;
        var pen = _pen!;
        foreach (var r in labels)      // just past the row's right edge, centred on it
        {
            var at = PanelLayout.Beside(new Box(r.X, r.Y, r.W, r.H), pen.ChipWidth(r.Text), pen.ChipHeight, pen.U(8), ctx.WindowWidth, ctx.WindowHeight);
            pen.Chip(r.Text, at.X, at.Y, ColorFromU(r.Color));
        }
    }

    /// <summary>Ritual tribute-shop reward values: a value chip centered on the bottom edge of each reward
    /// tile in the open shop. Rects are screen-space (already scaled in Poe2Live.ReadRitualRewards); text +
    /// tier color are precomputed in RadarApp. High-value rewards get a gold border. No world projection.</summary>
    private void DrawRitualRewards(ID2D1RenderTarget rt, RenderContext ctx)
    {
        var pen = _pen!;
        foreach (var r in ctx.RitualRewards ?? [])      // on the tile's bottom edge
            pen.Chip(r.Text, r.X + (r.W - pen.ChipWidth(r.Text)) * 0.5f, r.Y + r.H - pen.ChipHeight, ColorFromU(r.Color), r.Highlight);
        if (ctx.RitualGuide is { } guide) DrawRitualGuide(ctx, guide);      // last: its arrow sits where the tile above shows its price
    }

    /// <summary>Value chips drawn ON the game's own loot tags. Each rect is the tag's LIVE screen rect
    /// (from Poe2Live.TryUiElementRect, re-read per frame in RadarApp) — game-computed, so the chip tracks
    /// the tag exactly with no world projection and no jitter. Covers items the game already names (currency,
    /// runes, essences, fragments, identified uniques); unidentified uniques use the world-projected reveal
    /// in DrawItemLabels. High-value matches get a gold border (same palette as the item labels).</summary>
    private void DrawLootTags(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.LootTags is not { Count: > 0 } labels) return;
        var pen = _pen!;
        foreach (var t in labels)      // just past the tag's right edge, centred on it
        {
            if (t.X + t.W < 0f || t.X > ctx.WindowWidth || t.Y + t.H < 0f || t.Y > ctx.WindowHeight) continue;
            var at = PanelLayout.Beside(new Box(t.X, t.Y, t.W, t.H), pen.ChipWidth(t.Value), pen.ChipHeight, pen.U(6), ctx.WindowWidth, ctx.WindowHeight);
            pen.Chip(t.Value, at.X, at.Y, Skin.Ivory, t.Highlight);
        }
    }

    /// <summary>Price bar for the item under the cursor: a single-line styled bar aligned to the game
    /// tooltip's content box (same left + width), drawn just below the tooltip. If the tooltip sits near the
    /// bottom of the screen the bar snaps to just ABOVE its top edge instead. Border/emphasis when highlighted.</summary>
    private void DrawHoverPrice(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.HoverPrice is not { } hp) return;
        var pen = _pen!;
        var twoRow = !string.IsNullOrEmpty(hp.Sub);
        float row = pen.U(20), pad = pen.U(10), gap = pen.U(4);
        float w = MathF.Round(MathF.Max(pen.Width(hp.Text, Face.Strong), twoRow ? pen.Width(hp.Sub, Face.Small) : 0f) + pad * 2f);
        float h = row + (twoRow ? pen.U(17) : 0f) + pen.U(6);

        // Anchor to the item icon: centre on the slot, just below it; flip above if no room below,
        // and clamp inside the screen so it never runs off an edge.
        var x = MathF.Round(Math.Clamp(hp.X + (hp.W - w) * 0.5f, 2f, MathF.Max(2f, ctx.WindowWidth - w - 2f)));
        var y = hp.Y + hp.H + gap;
        if (y + h > ctx.WindowHeight - 2f) y = hp.Y - h - gap;
        y = MathF.Round(MathF.Max(2f, y));

        var box = new Vortice.RawRectF(x, y, x + w, y + h);
        pen.Plate(box);
        if (hp.Highlight) pen.Frame(box, Skin.Wait, pen.U(6), MathF.Max(1.5f, 1.5f * pen.S));
        // Row 1: stack total. Row 2 (stacks only): per unit.
        pen.Text(hp.Text, Face.Strong, x + pad, y + pen.U(3), row, hp.Highlight ? Skin.Wait : Skin.Ivory);
        if (twoRow) pen.Text(hp.Sub, Face.Small, x + pad, y + pen.U(3) + row, pen.U(17), Skin.Mail);
    }

    /// <summary>Brief centred notice near the top of the screen (e.g. "Price unit: Divine" after the unit
    /// hotkey). RadarApp passes it only for ~1.6 s after the event.</summary>
    private void DrawToast(ID2D1RenderTarget rt, RenderContext ctx, string text)
    {
        var pen = _pen!;
        float h = pen.U(34), pad = pen.U(16), w = MathF.Min(ctx.WindowWidth - pad, MathF.Round(pen.Width(text, Face.Strong) + pad * 2f));
        float x = MathF.Round((ctx.WindowWidth - w) * 0.5f), y = MathF.Round(ctx.WindowHeight * 0.12f);
        pen.Plate(new Vortice.RawRectF(x, y, x + w, y + h));
        pen.Text(text, Face.Strong, x + pad, y, h, Skin.Ivory, w - pad * 2f);
    }

    /// <summary>Unpack a 0xAARRGGBB color (precomputed in RadarApp.BuildHpSpecs) to a Color4 — no string
    /// parse or allocation, runs per bar per frame.</summary>
    private static Color4 ColorFromU(uint u)
        => new(((u >> 16) & 0xFF) / 255f, ((u >> 8) & 0xFF) / 255f, (u & 0xFF) / 255f, ((u >> 24) & 0xFF) / 255f);

    /// <summary>Runeshape-monolith map markers: an identity-coloured ring, same colour as its Monoliths-panel entry (no hole count, no reward/value
    /// text — that lives only in the Monoliths panel). Drawn on the big map (grid → screen via the same
    /// projection as entity dots / landmarks). Augments the generic POI dot with the monolith's value.</summary>
    private void DrawMonoliths(ID2D1RenderTarget rt, RenderContext ctx, NumVec2 player, NumVec2 center, float scale)
    {
        if (ctx.Monoliths is not { Count: > 0 } monos) return;
        var pen = _pen!;
        var side = IconSide(ctx, 7f);
        foreach (var m in monos)
        {
            var p = Project(new NumVec2(m.Grid.X, m.Grid.Y), player, center, scale);
            var r = 9f * pen.S;
            if (ctx.GameIcons && DrawBadge(rt, m.Collected ? "Expedition2RemnantDeactivated" : "Expedition2RemnantActive", p, side) is > 0f and var disc) r = disc;
            Ring(rt, p, r, ColorFromU(m.IdentColor), 2f);          // identity-coloured ring (== its panel entry)
            // No reward/value label on the map: the user wants that only in the Monoliths panel (DrawMonolithPanel).
        }
    }

    /// <summary>Essence crystals: a ring around the imprisoned rare(s), a value-coloured ring on the crystal and a
    /// compact "Essence: A, B, C (≈X ex)" label to its right.</summary>
    private void DrawEssences(ID2D1RenderTarget rt, RenderContext ctx, NumVec2 player, NumVec2 center, float scale)
    {
        if (ctx.Essences is not { Count: > 0 } ess) return;
        foreach (var m in ess)
        {
            var col = ColorFromU(m.Color);
            var r = ctx.GameIcons ? IconSide(ctx, 7f) * 0.58f : 11f * _pen!.S;
            foreach (var rg in m.RareGrids) Ring(rt, Project(new NumVec2(rg.X, rg.Y), player, center, scale), r, col, 1.6f);
            Ring(rt, Project(new NumVec2(m.Grid.X, m.Grid.Y), player, center, scale), r, col, 1.6f);
            // No essence-list text: the user wants just the map marking (ring + rule icon). m.Label kept for API/debug.
        }
    }

    private static readonly Color4 ColExpPlan = Skin.Blue;      // planned chain / next explosive
    private static readonly Color4 ColExpDup = Skin.Bad;
    private static readonly Color4 ColExpOk = Skin.Good;         // ✔
    private static readonly Color4 ColExpAct = Skin.Wait;        // ⚠ / ↻ — needs action
    private static readonly Color4 ColExpIgnore = Skin.Mail;     // not in the plan

    private static Color4 ExpChestColor(ExpeditionTargetKind k) => k switch
    {
        ExpeditionTargetKind.CurrencyRare => new Color4(1f, 0.82f, 0.15f, 1f),    // gold
        ExpeditionTargetKind.Unique => new Color4(1f, 0.50f, 0.10f, 1f),          // unique orange
        ExpeditionTargetKind.Runes => new Color4(0.75f, 0.50f, 1f, 1f),           // violet
        ExpeditionTargetKind.Maps => new Color4(0.55f, 0.95f, 0.55f, 1f),         // green
        ExpeditionTargetKind.Currency => new Color4(0.95f, 0.92f, 0.65f, 1f),     // pale gold
        _ => new Color4(0.80f, 0.80f, 0.80f, 1f),                                  // generic grey
    };

    private static string? ExpChestIcon(ExpeditionTargetKind k) => k.IsChest() ? "RewardChest" + k : null;   // same names as the game's ids

    private static Color4 ExpDecisionColor(ExpeditionDecision d) => d switch
    {
        ExpeditionDecision.Ok => ColExpOk,
        ExpeditionDecision.Change or ExpeditionDecision.Reroll => ColExpAct,
        _ => ColExpIgnore,
    };

    /// <summary>Grand Expedition plan on the LARGE map (the only map the overlay projects onto): the full layer — see
    /// <see cref="DrawExpeditionLayer"/>.</summary>
    private void DrawExpeditionPlan(ID2D1RenderTarget rt, RenderContext ctx, NumVec2 player, NumVec2 center, float scale)
    {
        if (ctx.ExpeditionPlan is not { Phase: not ExpeditionPhase.Detonated } ep) return;
        DrawExpeditionLayer(rt, ctx, ep, g => Project(g, player, center, scale), full: true);
    }

    /// <summary>Large map CLOSED: the minimal planner layer (faint route, next explosive + its blast circle, rare-currency
    /// chests) projected onto the ground through the camera matrix — same projection/height as <see cref="DrawPathsWorld"/>.</summary>
    private void DrawExpeditionGround(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.ExpeditionPlan is not { Phase: not ExpeditionPhase.Detonated, ShowOnGround: true } ep || ctx.CameraMatrix is not { } m) return;
        var view = new WorldProjection(m, ctx.WindowWidth, ctx.WindowHeight);
        var z = ctx.PlayerWorld?.Z ?? 0f;
        NumVec2? P(NumVec2 g) => view.Project(g.X * GridConstants.GridToWorld, g.Y * GridConstants.GridToWorld, z);
        DrawExpeditionLayer(rt, ctx, ep, P, full: false);
    }

    /// <summary>The planner layer, by phase. Both views: faint thin route line (chain start → every remaining planned
    /// explosive, no numbers/discs), the NEXT explosive highlighted (disc + ring + chain number) and blast circles on the
    /// next <see cref="ExpeditionPlanView.NextCircles"/> points, rare-currency chests as a gold diamond (filled = covered
    /// by the plan, outline = missed). <paramref name="full"/> (large map) adds: in Preparation the other chest types as
    /// small type-coloured dots (no text) and every remnant's one-line decision tag; in Placement remnants shrink to small
    /// decision-coloured dots. Full details under a tag only for the remnant nearest the player (within
    /// <see cref="ExpeditionPlanView.DetailMaxDist"/>) or for all while the hold key is down. Chests/steps already inside a
    /// placed blast are gone. Pure drawing (no planner work).</summary>
    private void DrawExpeditionLayer(ID2D1RenderTarget rt, RenderContext ctx, ExpeditionPlanView ep, Func<NumVec2, NumVec2?> P, bool full)
    {
        var b = _bStyle!;
        var pen = _pen!;
        var prep = ep.Phase == ExpeditionPhase.Preparation;

        // chests
        if (ep.ShowChests)
            foreach (var c in ep.Chests)
            {
                if (c.State == 2) continue;                                   // already inside a placed blast
                var rare = c.Kind == ExpeditionTargetKind.CurrencyRare;
                if (!rare && !(full && prep)) continue;
                if (P(c.Grid) is not { } p) continue;
                var col = ExpChestColor(c.Kind);
                var side = IconSide(ctx, rare ? 8f : 4f);
                if (ctx.GameIcons && ExpChestIcon(c.Kind) is { } art && DrawBadge(rt, art, p, side, c.State == 1 ? 1f : 0.5f) is > 0f and var disc)
                {
                    if (rare) Ring(rt, p, disc, c.State == 1 ? Skin.Wait : Skin.Mail, c.State == 1 ? 2f : 1.2f);
                }
                else if (rare)
                {
                    b.Color = Skin.Steel.Fade(0.8f);
                    DrawIcon(rt, "Diamond", p, 8f * pen.S, b, filled: true);
                    b.Color = col;
                    DrawIcon(rt, "Diamond", p, 6.5f * pen.S, b, filled: c.State == 1);
                }
                else
                {
                    b.Color = WithAlpha(col, c.State == 1 ? 0.95f : 0.45f);
                    rt.FillEllipse(new Ellipse(p, 2.6f * pen.S, 2.6f * pen.S), b);
                }
            }

        if (!full)
        {
            foreach (var r in ep.Remnants) if (r.Letter.Length > 0 && !r.Done && (r.Missed || r.Decision is ExpeditionDecision.Change or ExpeditionDecision.Reroll) && P(r.Grid) is { } at)
                Badge(at, r.Letter, r.Missed ? ColExpDup : ColExpAct);
            DrawExpeditionSteps(rt, ctx, ep, P, full);
            return;
        }

        // remnants: one-line decision tag (Preparation) / small dot (Placement); details for the nearest or while held
        ExpeditionRemnantView? nearest = null;
        var nd = ep.DetailMaxDist;
        foreach (var r in ep.Remnants)
        {
            var d = NumVec2.Distance(r.Grid, ctx.PlayerGrid);
            if (d <= nd) { nd = d; nearest = r; }
        }
        foreach (var r in ep.Remnants)
        {
            if (P(r.Grid) is not { } p) continue;
            var col = r.Missed ? ColExpDup : ExpDecisionColor(r.Decision);   // red = high-value remnant off the route
            var details = ctx.ExpeditionDetail || ReferenceEquals(r, nearest);
            if (!prep && !details && !r.Missed)
            {
                b.Color = Skin.Steel.Fade(0.8f);
                rt.FillEllipse(new Ellipse(p, 6f * pen.S, 6f * pen.S), b);
                b.Color = col;
                rt.FillEllipse(new Ellipse(p, 4.4f * pen.S, 4.4f * pen.S), b);
                continue;
            }
            // A monolith marker (icon + identity ring) may sit here already: the decision ring goes outside it.
            var ring = ctx.GameIcons ? IconSide(ctx, 7f) * 0.58f + 4f * pen.S : 10f * pen.S;
            Ring(rt, p, ring, col, r.Missed ? 2.6f : r.Decision == ExpeditionDecision.Ignore ? 1.2f : 2f);

            var nLines = details ? r.Details.Count : 0;
            float row = pen.U(14), line = pen.U(13), pad = pen.U(5), edge = pen.U(1);
            var w = pen.Width(r.Tag, Face.TinyStrong);
            for (var i = 0; i < nLines; i++) w = MathF.Max(w, pen.Width(r.Details[i], Face.Tiny));
            float x = MathF.Round(p.X + ring + pen.U(4)), y = MathF.Round(p.Y - row * 0.5f - edge);
            pen.Plate(new Vortice.RawRectF(x, y, x + MathF.Round(w) + pad * 2f, y + row + edge * 2f + (nLines > 0 ? nLines * line + pen.U(2) : 0f)), pen.U(4));
            pen.Text(r.Tag, Face.TinyStrong, x + pad, y + edge, row, col);
            for (var i = 0; i < nLines; i++)
                pen.Text(r.Details[i], Face.Tiny, x + pad, y + edge * 2f + row + i * line, line,
                    r.Details[i].Contains("!dup", StringComparison.Ordinal) ? ColExpDup : Skin.Ivory2);
        }
        DrawExpeditionSteps(rt, ctx, ep, P, full);      // last: a remnant's tag must not cover where to place

        // The letter the panel calls this remnant by, on the ground: only where there is something to decide.
        void Badge(NumVec2 at, string letter, Color4 col)
        {
            float w = pen.U(24), x = MathF.Round(at.X - w * 0.5f), y = MathF.Round(at.Y - w * 0.5f);
            var box = new Vortice.RawRectF(x, y, x + w, y + w);
            pen.Fill(box, Skin.Plate.Fade(0.93f), pen.U(4)); pen.Frame(box, col, pen.U(4), 1.8f * pen.S);
            pen.Text(letter, Face.Strong, x + (w - pen.Width(letter, Face.Strong)) * 0.5f, y, w, col);
        }
    }

    /// <summary>Where each explosive goes: a numbered spot per explosive, and only the NEXT one stands out (filled, larger, with the edge of its
    /// blast), with arrows leading to it from the last one placed. Closed map: when the next spot is off the screen, an arrow at the edge points to it. Everything has a dark edge, because
    /// the ground can be of any color.</summary>
    private void DrawExpeditionSteps(ID2D1RenderTarget rt, RenderContext ctx, ExpeditionPlanView ep, Func<NumVec2, NumVec2?> P, bool full)
    {
        if (ep.Steps.Count == 0) return;
        var b = _bStyle!; var pen = _pen!;
        float big = pen.U(full ? 11 : 16), small = pen.U(full ? 7.5f : 12);

        void Blast(NumVec2 g, float alpha)
        {
            _line.Clear();
            for (var i = 0; i <= 40; i++)
            {
                var a = i * MathF.Tau / 40;
                if (P(g + new NumVec2(MathF.Cos(a), MathF.Sin(a)) * ep.Radius) is { } p) _line.Add(p);
            }
            for (var pass = 0; pass < 2; pass++)
            {
                b.Color = pass == 0 ? Skin.Steel.Fade(0.55f * alpha) : WithAlpha(ColExpPlan, 0.9f * alpha);
                for (var i = 1; i < _line.Count; i++) rt.DrawLine(_line[i - 1], _line[i], b, (pass == 0 ? 5f : 2.2f) * pen.S);
            }
        }
        for (var i = Math.Min(ep.NextCircles, ep.Steps.Count) - 1; i >= 0; i--) Blast(ep.Steps[i].Grid, i == 0 ? 1f : 0.35f);

        void Arrow(NumVec2 at, NumVec2 dir, float size, Color4 col, float width)
        {
            var side = new NumVec2(-dir.Y, dir.X); NumVec2 tip = at + dir * size * 0.5f, l = at - dir * size * 0.4f + side * size * 0.6f, r = at - dir * size * 0.4f - side * size * 0.6f;
            b.Color = Skin.Steel.Fade(0.65f * col.A); rt.DrawLine(l, tip, b, width + 3f * pen.S); rt.DrawLine(tip, r, b, width + 3f * pen.S);
            b.Color = col; rt.DrawLine(l, tip, b, width); rt.DrawLine(tip, r, b, width);
        }
        // Arrows along the way, evenly spaced through its corners.
        _line.Clear();
        foreach (var g in ep.Way.Count > 1 ? ep.Way : [ep.Start, ep.Steps[0].Grid]) if (P(g) is { } p) _line.Add(p);
        float total = 0f, gap = pen.U(full ? 15 : 46), size = pen.U(full ? 6 : 16), next = gap * 0.6f, done = 0f;
        for (var i = 1; i < _line.Count; i++) total += NumVec2.Distance(_line[i - 1], _line[i]);
        for (var i = 1; i < _line.Count; i++)
        {
            var d = _line[i] - _line[i - 1]; var len = d.Length();
            if (len < 0.5f) continue;
            for (; next < done + len && next < total - big - size; next += gap) Arrow(_line[i - 1] + d / len * (next - done), d / len, size, ColExpPlan, (full ? 2f : 3f) * pen.S);
            done += len;
        }

        void Spot(NumVec2 p, int number, bool next)
        {
            var r = next ? big : small;
            b.Color = Skin.Steel.Fade(0.85f); rt.FillEllipse(new Ellipse(p, r + 2.5f * pen.S, r + 2.5f * pen.S), b);
            b.Color = ColExpPlan;
            if (next) rt.FillEllipse(new Ellipse(p, r, r), b); else rt.DrawEllipse(new Ellipse(p, r, r), b, 1.8f * pen.S);
            var txt = number.ToString(CultureInfo.InvariantCulture); var face = next && !full ? Face.Title : full && !next ? Face.SmallStrong : Face.Strong;
            pen.Text(txt, face, p.X - pen.Width(txt, face) * 0.5f, p.Y - r, r * 2f, next ? Skin.OnBlue : Skin.Ivory);
        }
        for (var i = ep.Steps.Count - 1; i >= 0; i--)
        {
            if (P(ep.Steps[i].Grid) is not { } p) continue;
            if (i > 0 || full) { Spot(p, ep.Steps[i].Number, i == 0); continue; }
            // Kept clear of the orbs and of the edges. Nothing to clamp while the spot is in view.
            float mx = pen.U(70), top = pen.U(70), bottom = ctx.WindowHeight - pen.U(190), W = ctx.WindowWidth;
            var inset = big + pen.U(5);
            if (p.X >= inset && p.X <= W - inset && p.Y >= inset && p.Y <= ctx.WindowHeight - inset) { Spot(p, ep.Steps[0].Number, true); continue; }
            var c = new NumVec2(W * 0.5f, ctx.WindowHeight * 0.45f); var dir = p - c; var k = 1f;
            if (dir.X != 0) k = MathF.Min(k, ((dir.X > 0 ? W - mx : mx) - c.X) / dir.X);
            if (dir.Y != 0) k = MathF.Min(k, ((dir.Y > 0 ? bottom : top) - c.Y) / dir.Y);
            var edge = c + dir * k; dir /= dir.Length();
            Spot(edge, ep.Steps[0].Number, true); Arrow(edge + dir * (big + pen.U(16)), dir, pen.U(20), ColExpPlan, 3.5f * pen.S);
        }
    }

    /// <summary>Screen-space Grand Expedition panel (left side), compact by default: the top line (phase · explosives
    /// used/total · next chain number · rare-currency chests covered) and below it only the remnants needing action
    /// (⚠ choose / ↻ reroll, yellow) and, in red, any high-value remnant the plan misses ("⚠ off route"). Clicking the header (or the "full list" feature) switches to the full list (range,
    /// chest legend + counts, every remnant with details) — also served on the dashboard. Hidden once detonated.</summary>
    private void DrawExpeditionPanel(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (ctx.ExpeditionPlan is not { ShowPanel: true, Phase: not ExpeditionPhase.Detonated } ep) return;
        var pen = _pen!;
        float pad = pen.U(12), row = pen.U(21), head = pen.U(30), arrow = pen.U(16), gap = pen.U(14);
        IReadOnlyList<string> lines = ep.FullList ? ep.FullLines : ep.ActionLines;
        var most = Math.Max(1, (int)((ctx.WindowHeight * 0.75f - head - pen.U(46)) / row));
        if (lines.Count > most) lines = [.. lines.Take(most - 1), $"{lines.Count - most + 1} more in the panel (F3)"];
        // "Phase · fact · fact", spaced out on the line below the title.
        var facts = ep.Header.Split(" · ");
        var title = ep.Title;
        var factsW = 0f;
        for (var i = 0; i < facts.Length; i++) factsW += pen.Width(facts[i], Face.Small) + gap;
        var w = MathF.Max(factsW, arrow + pen.U(6) + pen.Width(title, Face.Title));
        foreach (var l in lines) w = MathF.Max(w, pen.Width(l, Face.Body));
        w = MathF.Round(Math.Clamp(w + pad * 2f, pen.U(260), pen.U(ep.FullList ? 640 : 520)));
        var inner = w - pad * 2f;
        var headH = pen.U(6) + head + pen.U(20);
        var h = headH + (lines.Count > 0 ? pen.U(12) + row * lines.Count + pen.U(8) : pen.U(6));
        var wantY = ctx.WindowHeight * 0.28f;
        if (!Settle(ctx, w, h, [(pen.U(10), wantY), (_navRect.Right + pen.U(8), wantY)], out var x, out var y)) return;
        pen.Plate(new Vortice.RawRectF(x, y, x + w, y + h));
        pen.Chevron(x + pad - pen.U(3), y + pen.U(6) + (head - arrow) * 0.5f, arrow, ep.FullList, Skin.Mail);
        pen.Text(title, Face.Title, x + pad + arrow + pen.U(4), y + pen.U(6), head, Skin.Ivory, inner - arrow - pen.U(4));
        var fx = x + pad;
        for (var i = 0; i < facts.Length && fx < x + w - pad; i++)
            fx += pen.Text(facts[i], i == 0 ? Face.SmallStrong : Face.Small, fx, y + pen.U(6) + head, pen.U(18), i == 0 ? Skin.Blue : Skin.Mail, x + w - pad - fx) + gap;
        _legendRowRects.Add((new Vortice.RawRectF(x, y, x + w, y + headH), "exp-full"));
        if (lines.Count == 0) return;
        pen.Rule(x + pad, x + w - pad, y + headH + pen.U(5));
        var cy = y + headH + pen.U(12);
        foreach (var line in lines)
        {
            var c = line.Contains("!dup", StringComparison.Ordinal) || line.StartsWith(RadarApp.ExpMissedPrefix, StringComparison.Ordinal) ? ColExpDup
                : line.Contains('⚠') || line.Contains('↻') ? ColExpAct
                : line.Contains('✔') ? ColExpOk
                : line.StartsWith("– ", StringComparison.Ordinal) || line.StartsWith("chests missed", StringComparison.Ordinal) ? ColExpIgnore
                : line.StartsWith("chests in plan", StringComparison.Ordinal) ? ExpChestColor(ExpeditionTargetKind.CurrencyRare)
                : Skin.Ivory2;
            pen.Text(line, Face.Body, x + pad, cy, row, c, inner);
            cy += row;
        }
    }

    /// <summary>Temple Console guide: an arrow on the card or medallion to use now and on the cell it goes to, and a panel with every step and why, between the board
    /// and the game's right column (on 16:9 it moves left as needed, over the empty corner above the board's right tip).</summary>
    private void DrawTemple(RenderContext ctx, TempleGuideView view)
    {
        var pen = _pen!;
        foreach (var a in view.Arrows)
        {
            var r = pen.U(15);
            switch (a.Spot)
            {
                case TempleSpot.Card: GuideArrow(a.X + pen.U(18), a.Y, r, 1f, 0f, true); break;
                case TempleSpot.Medallion: GuideArrow(a.X + pen.U(8), a.Y + pen.U(8), r, -1f, 0f, true); break;
                case TempleSpot.Room: GuideArrow(a.X, a.Y + pen.U(4), r, 0f, 1f, true); break;      // on the cell's top corner: the room stays in view
                default: GuideArrow(a.X, a.Y, r, 0f, 1f, true); break;
            }
        }
        if (!view.ShowPanel || view.Lines.Count == 0) return;

        float k = ctx.WindowHeight / 1079f, w = pen.U(352);
        var x = MathF.Round(MathF.Min(ctx.WindowWidth * 0.5f + 478f * k, MathF.Min(view.RightEdge, ctx.WindowWidth) - pen.U(12) - w));   // 478 = the board's right tip
        DrawGuidePanel(ctx, view.Lines, x, MathF.Round(70f * k), w);
    }

    /// <summary>The arrow of a guide, on a disc: it points the way the piece travels, or at what to click.</summary>
    private void GuideArrow(float x, float y, float r, float dx, float dy, bool ring)
    {
        var pen = _pen!; x = MathF.Round(x); y = MathF.Round(y);
        if (ring) pen.Fill(new Vortice.RawRectF(x - r - pen.U(2), y - r - pen.U(2), x + r + pen.U(2), y + r + pen.U(2)), Skin.Steel.Fade(0.85f), r + pen.U(2));
        pen.Fill(new Vortice.RawRectF(x - r, y - r, x + r, y + r), Skin.Blue, r);
        var c = new NumVec2(x, y); var d = new NumVec2(dx, dy) * r; var side = new NumVec2(-dy, dx) * r;
        var (rt, tip, w) = (_window.RenderTarget, c + d * 0.52f, r * 0.2f);
        _bStyle!.Color = Skin.OnBlue;
        rt.DrawLine(c - d * 0.52f, tip, _bStyle, w, _round);
        rt.DrawLine(tip, c + d * 0.06f + side * 0.44f, _bStyle, w, _round);
        rt.DrawLine(tip, c + d * 0.06f - side * 0.44f, _bStyle, w, _round);
    }

    /// <summary>Ritual Favours guide: the arrow on what to click now, and a panel left of the window, level with the rewards, clear of the names in
    /// the item tooltips. With less room (16:9) it gets narrower and covers the window's frame, but never the rewards.</summary>
    private void DrawRitualGuide(RenderContext ctx, RitualGuideView view)
    {
        var pen = _pen!;
        if (view.ArrowY >= 0f && !(Tooltip(ctx) is { } tip && view.ArrowX >= tip.X && view.ArrowX <= tip.Right))
            if (view.ArrowDown) GuideArrow(view.ArrowX, view.ArrowY - pen.U(11), pen.U(15), 0f, 1f, true);
            else GuideArrow(view.ArrowX + pen.U(4), view.ArrowY + pen.U(17), pen.U(15), 0.71f, 0.71f, true);   // between the price of the tile above and its own
        float k = ctx.WindowHeight / 1079f, margin = pen.U(8);
        var x = MathF.Round(MathF.Max(margin, view.Window.X + pen.U(14) - pen.U(352)));      // 14: its rect has empty margins
        var w = MathF.Min(pen.U(352), MathF.Round(view.Window.X + 147f * k) - margin - x);   // 147 = the first column of rewards
        if (w >= pen.U(190)) DrawGuidePanel(ctx, view.Lines, x, MathF.Round(308f * k), w);        // 308 = their first row
        else
        {
            w = MathF.Min(pen.U(520), ctx.WindowWidth - margin * 2f);
            DrawGuidePanel(ctx, view.Lines, MathF.Round(Math.Clamp(view.Window.X + (view.Window.W - w) * 0.5f, margin, ctx.WindowWidth - margin - w)), pen.U(4), w);
        }
    }

    private readonly List<Box> _claimed = new();   // the panels already drawn this frame

    private static Box? Tooltip(RenderContext ctx) => ctx.HoveredItem is { } item ? PanelLayout.TooltipZone(item, ctx.WindowWidth, ctx.WindowHeight) : null;

    /// <summary>Finds the place of a panel that is always there: off the HUD, the game's windows and the other panels. False = don't draw it now:
    /// only over a window is there room, or an item's tooltip opens there.</summary>
    private bool Settle(RenderContext ctx, float w, float h, IReadOnlyList<(float X, float Y)> preferred, out float x, out float y)
    {
        float W = ctx.WindowWidth, H = ctx.WindowHeight;
        var windows = ctx.GameWindows ?? [];
        var box = PanelLayout.Place(w, h, preferred, [.. windows, .. _claimed, new Box(_navRect.Left, _navRect.Top, _navRect.Right - _navRect.Left, _navRect.Bottom - _navRect.Top), .. PanelLayout.Hud(W, H, ctx.UiMargin)], W, H, _pen!.U(8));
        (x, y) = (box.X, box.Y);
        return PanelLayout.Covered(box, windows) <= 0f && Claim(ctx, box);
    }

    /// <summary>Takes the place, unless a tooltip opens there.</summary>
    private bool Claim(RenderContext ctx, Box box)
    {
        if (Tooltip(ctx) is { } tip && box.Overlap(tip) > 0f) return false;
        _claimed.Add(box);
        return true;
    }

    private void DrawGuidePanel(RenderContext ctx, IReadOnlyList<TempleLine> lines, float x, float y, float w)
    {
        var pen = _pen!; float pad = pen.U(12), inner = w - pad * 2f, disc = pen.U(20), gap = pen.U(8), big = pen.U(36), small = pen.U(24);
        // Lay the lines out first: the plate needs the height.
        var rows = new List<(TempleTone Tone, string Text, float X, float Y, float H, bool Next, bool Rule)>();
        var marks = new List<(TempleMark Mark, float X, float Y, float Side)>();
        var cy = pen.U(8); var inStep = false; var last = TempleTone.Title;
        foreach (var l in lines)
        {
            if (l.Tone == TempleTone.Hint && last == TempleTone.Text && rows.Exists(r => r.Tone == TempleTone.Name)) cy += pen.U(8);   // closing note
            last = l.Tone;
            inStep = l.Tone == TempleTone.Name || (inStep && l.Tone == TempleTone.Text);   // a step's reason lines up with its name
            cy += pen.U(l.Tone switch { TempleTone.Name => 6, TempleTone.Head => 10, _ => 0 });
            var h = pen.U(l.Tone switch { TempleTone.Title => 28, TempleTone.Name or TempleTone.Head => 21, _ => 18 });
            var ix = inStep ? disc + gap + big + gap : l.Mark.Any ? small + gap : 0f; var next = l.Next; var rule = l.Tone == TempleTone.Head;
            // A step's art spans its name and the first line of its reason; in the lists below it is one row, taller than the text.
            if (l.Mark.Any && inStep) marks.Add((l.Mark, x + pad + disc + gap, y + cy + (h + pen.U(18) - big) * 0.5f, big));
            else if (l.Mark.Any) { h = pen.U(26); marks.Add((l.Mark, x + pad, y + cy + (h - small) * 0.5f, small)); }
            foreach (var part in Wrap(l.Text, TempleFace(l.Tone), inner - ix))
            {
                rows.Add((l.Tone, part, x + pad + ix, y + cy, h, next, rule));
                cy += h; next = false; rule = false; if (!inStep) h = pen.U(l.Tone == TempleTone.Title ? 23 : 18);
            }
        }
        // The height is only known now: move the whole panel up if it would end below the screen.
        var box = PanelLayout.Inside(new Box(x, y, w, cy + pen.U(10)), ctx.WindowWidth, ctx.WindowHeight, pen.U(4));
        if (!Claim(ctx, box)) return;
        float dx = box.X - x, dy = box.Y - y; x = box.X; y = box.Y;
        rows = rows.ConvertAll(r => r with { X = r.X + dx, Y = r.Y + dy }); marks = marks.ConvertAll(m => m with { X = m.X + dx, Y = m.Y + dy });
        pen.Plate(new Vortice.RawRectF(x, y, x + w, y + box.H));
        foreach (var r in rows)
        {
            if (r.Rule) pen.Rule(x + pad, x + w - pad, r.Y - pen.U(5));
            if (r.Next) GuideArrow(x + pad + pen.U(10), r.Y + (r.H + pen.U(18)) * 0.5f, pen.U(10), 1f, 0f, false);   // level with the art
            pen.Text(r.Text, TempleFace(r.Tone), r.X, r.Y, r.H, r.Tone switch
            { TempleTone.Title or TempleTone.Name => Skin.Ivory, TempleTone.Head => Skin.Blue, TempleTone.Warn => Skin.Wait, TempleTone.Hint => Skin.Mail, _ => Skin.Ivory2 });
        }
        foreach (var m in marks) DrawTempleMark(m.Mark, MathF.Round(m.X), MathF.Round(m.Y), m.Side);
    }

    /// <summary>A room's or medallion's art; a Path is drawn as its corridors, leaning the way the board and the card show them.</summary>
    private void DrawTempleMark(TempleMark mark, float x, float y, float side)
    {
        var rt = _window.RenderTarget; var px = (int)side;
        if (mark.Icon != null) { if (_templeIcons!.Get(rt, mark.Icon, px) is { } bmp) rt.DrawBitmap(bmp, new Rect(x, y, px, px), 1f, BitmapInterpolationMode.Linear, (Rect?)null); return; }
        float x0 = 0f, x1 = 0f, y0 = 0f, y1 = 0f;       // the arms' own box, so a bend sits in the middle of its square
        foreach (var (s, dx, dy) in PathArms)
            if ((mark.Exits & s) != 0) { x0 = MathF.Min(x0, dx); x1 = MathF.Max(x1, dx); y0 = MathF.Min(y0, dy); y1 = MathF.Max(y1, dy); }
        var c = new NumVec2(x + side * (0.5f - (x0 + x1) * 0.5f), y + side * (0.5f - (y0 + y1) * 0.5f));
        for (var pass = 0; pass < 2; pass++)
        {
            _bStyle!.Color = pass == 0 ? Skin.Steel : Skin.Ivory2;
            foreach (var (s, dx, dy) in PathArms)
                if ((mark.Exits & s) != 0) rt.DrawLine(c, c + new NumVec2(dx, dy) * side, _bStyle, side * (pass == 0 ? 0.26f : 0.15f), _round);
        }
    }
    private static readonly (TempleSide Side, float X, float Y)[] PathArms =
        { (TempleSide.North, 0.4f, -0.34f), (TempleSide.East, 0.4f, 0.34f), (TempleSide.South, -0.4f, 0.34f), (TempleSide.West, -0.4f, -0.34f) };

    private static Face TempleFace(TempleTone t) => t switch
    { TempleTone.Title => Face.Title, TempleTone.Name => Face.Strong, TempleTone.Head => Face.SmallStrong, _ => Face.Small };

    /// <summary>Breaks a sentence into lines no wider than <paramref name="max"/>; a one-letter word never ends a line.</summary>
    private List<string> Wrap(string text, Face face, float max)
    {
        var lines = new List<string>(); var line = "";
        foreach (var word in text.Split(' '))
        {
            var longer = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && _pen!.Width(longer, face) > max)
            {
                var cut = line.LastIndexOf(' ');
                if (cut > 0 && cut == line.Length - 2) { lines.Add(line[..cut]); line = line[(cut + 1)..] + " " + word; }
                else { lines.Add(line); line = word; }
            }
            else line = longer;
        }
        if (line.Length > 0) lines.Add(line);
        return lines;
    }

    /// <summary>The nearby-monolith reward panel: a screen-space list (top-right) of the area's monoliths
    /// sorted by best value, each with its anchor + N + top priced rewards. Draws even with the big map
    /// closed (the values are read area-wide off the persistent devices).</summary>
    private void DrawMonolithPanel(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (!ctx.ShowMonolithPanel || ctx.Monoliths is not { Count: > 0 } monos) return;
        var pen = _pen!;
        float w = pen.U(268), pad = pen.U(12), head = pen.U(36), line = pen.U(18), titleH = pen.U(24), gap = pen.U(8), arrow = pen.U(16);
        // Left of the game's corner minimap (its frame is ~27% of the window height wide), not on top of it.
        var wantX = ctx.WindowWidth - ctx.UiMargin - ctx.WindowHeight * MinimapWidth - w - pen.U(8);
        if (ctx.NavMenuCorner == "TopRight") wantX = _navRect.Left - w - pen.U(8);

        // Title bar doubles as a click target — clicking it toggles the collapsed state (persisted by RadarApp).
        // Registered after DrawNavMenu's rect clear, so it survives and is hit-tested for both clicks and the
        // click-through gate.
        var collapsed = ctx.MonolithPanelCollapsed;
        var list = collapsed ? new List<MonolithMarker>() : monos.OrderByDescending(m => m.BestEx).Take(RadarApp.MonoPanelMax).ToList();
        var h = head;
        foreach (var m in list)
        {
            var rows = 0; foreach (var r in m.Rewards) if ((r.Ex > 0 || r.Pending) && rows < 3) rows++;
            h += gap + titleH + line * rows;
        }
        if (list.Count > 0) h += gap;
        if (!Settle(ctx, w, h, [(wantX, pen.U(8))], out var x, out var y)) return;
        pen.Plate(new Vortice.RawRectF(x, y, x + w, y + h));
        pen.Chevron(x + pad - pen.U(3), y + (head - arrow) * 0.5f, arrow, !collapsed, Skin.Mail);
        pen.Text("Monoliths", Face.Title, x + pad + arrow + pen.U(4), y, head, Skin.Ivory);
        pen.TextRight(monos.Count.ToString(CultureInfo.InvariantCulture), Face.Body, x + w - pad, y, head, Skin.Mail);
        _legendRowRects.Add((new Vortice.RawRectF(x, y, x + w, y + head), "mono-collapse"));
        if (list.Count == 0) return;

        var cy = y + head;
        foreach (var m in list)
        {
            pen.Rule(x + pad, x + w - pad, cy);
            cy += gap;
            var c = new NumVec2(x + pad + pen.U(8), cy + titleH * 0.5f);
            if (ctx.GameIcons) DrawGameIcon(rt, "Expedition2RemnantActive", c, pen.U(18));
            Ring(rt, c, pen.U(9), ColorFromU(m.IdentColor), 1.6f);               // same ring as on the map
            float tx = x + pad + pen.U(24);
            var value = m.BestEx > 0 ? Price(ctx, m.BestEx, m.BestName) : "";
            var room = x + w - pad - tx - pen.Width(value, Face.Strong) - pen.U(8);
            var used = pen.Text(m.AnchorName, Face.Strong, tx, cy, titleH, Skin.Ivory, room - pen.U(50));
            pen.Text($"{m.Holes} holes", Face.Small, tx + used + pen.U(8), cy, titleH, Skin.Mail, room - used - pen.U(8));
            pen.TextRight(value, Face.Strong, x + w - pad, cy, titleH, Skin.Ivory);
            cy += titleH;
            var shown = 0;
            foreach (var r in m.Rewards)
            {
                if ((r.Ex <= 0 && !r.Pending) || shown >= 3) continue;
                var ex = r.Ex > 0 ? Price(ctx, r.Ex, r.Name) : "…";
                pen.TextRight(ex, Face.Small, x + w - pad, cy, line, Skin.Ivory2);
                pen.Text(r.Trade || r.Ex <= 0 ? $"{r.Name} (trade)" : r.Name, Face.Small, tx, cy, line, Skin.Mail, x + w - pad - tx - pen.Width(ex, Face.Small) - pen.U(8));
                cy += line; shown++;
            }
        }
    }

    private static string Price(RenderContext ctx, double ex, string? item) => ctx.PriceText?.Invoke(ex, item) ?? $"{ex:F0} ex";

    /// <summary>The Currency Exchange "Sell Guide": a TOP-RIGHT panel (only while the exchange is open) that
    /// answers "what ratio do I list at to get the best return for what I'm selling?". The WANTED side is the
    /// RECEIVE ladder (your counterparties — what you get per unit sold); rows are best-ratio-first, shown as
    /// "list ≥ {ratio} → move up to {cumulative}". The best ratio (thin top — only a little fills there) is
    /// green; the deepest single tier (best ratio you can actually move size at) is amber. A one-line note
    /// shows the competition (other sellers, the OFFERED side's best). Screen-space; mirrors DrawRuneforge's
    /// brush/text reuse. NOTE: volume units (raw ListedCount vs ×Give/Get) pending in-game validation.</summary>
    /// <summary>What is paid per unit received. Selling the dearer one, the other way around: "1:24.75", not "0.04:1".</summary>
    internal static string Rate(double paid) => paid <= 0 ? "" : paid >= 1 ? $"{paid:0.##}:1" : $"1:{1 / paid:0.##}";

    private void DrawCurrencyExchange(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (!ctx.ExchangeOpen) return;
        // OFFERED = orders giving your have-item for your want-item = your actual SELL ladder (the ≤market
        // rows the game shows). WANTED = the opposite (buy) side. Both already in SELL units (RadarApp).
        var sell = ctx.ExchangeOffered ?? (IReadOnlyList<ExchangeRow>)Array.Empty<ExchangeRow>();
        var buy = ctx.ExchangeWanted ?? (IReadOnlyList<ExchangeRow>)Array.Empty<ExchangeRow>();
        if (sell.Count == 0) return;

        var pen = _pen!;
        float pad = pen.U(12), row = pen.U(20), head = pen.U(36), small = pen.U(18), gap = pen.U(8), arrow = pen.U(16);
        // Pin to the exchange window: the card sits just LEFT of the panel, top-aligned (the top-right corner when
        // the panel screen rect isn't available). Its title bar opens and closes it.
        var game = ctx.ExchangePanel;
        const string title = "Selling guide";
        var w = ctx.ExchangeCollapsed ? MathF.Round(pen.Width(title, Face.Title) + arrow + pen.U(4) + pad * 2f) : pen.U(320);

        const int maxRows = 6;
        var rowsShown = Math.Min(maxRows, sell.Count);
        var hasFill = ctx.ExchangeHaveQty > 0 && !string.IsNullOrEmpty(ctx.ExchangeFillNote);
        float h = ctx.ExchangeCollapsed ? head : head + small + (hasFill ? gap + pen.U(22) : 0f) + gap * 2f + small + row * rowsShown + gap;
        // Left of the window, or right of it, or wherever it covers least; never past the edge of the screen.
        var box = PanelLayout.Place(w, h, game.W > 0f ? [(game.X - w - pen.U(8), game.Y), (game.Right + pen.U(8), game.Y)] : [(ctx.WindowWidth - w, pen.U(10))],
            [game, .. ctx.GameWindows ?? [], .. _claimed], ctx.WindowWidth, ctx.WindowHeight, pen.U(8));
        if (!Claim(ctx, box)) return;
        float x = box.X, y = box.Y;
        pen.Plate(new Vortice.RawRectF(x, y, x + w, y + h));
        pen.Chevron(x + pad - pen.U(3), y + (head - arrow) * 0.5f, arrow, !ctx.ExchangeCollapsed, Skin.Mail);
        pen.Text(title, Face.Title, x + pad + arrow + pen.U(4), y, head, Skin.Ivory);
        _legendRowRects.Add((new Vortice.RawRectF(x, y, x + w, y + head), "exchange-collapse"));
        if (ctx.ExchangeCollapsed) return;

        var top = sell[0];
        // The deepest tier (max marginal volume) gets the amber bar; scale all bars to the largest tier.
        var deepIdx = 0; long maxStock = 1;
        for (var i = 0; i < rowsShown; i++) if (sell[i].Stock > maxStock) { maxStock = sell[i].Stock; deepIdx = i; }
        float lx = x + pad, rx = x + w - pad, cy = y + head;

        // Best sell/buy ratios + spread, at a glance.
        var sub = $"Sell {Rate(top.Ratio)}";
        if (buy.Count > 0 && buy[0].Ratio > 0 && top.Ratio > 0)
            sub += $", buy {Rate(buy[0].Ratio)}, spread {Math.Abs(top.Ratio - buy[0].Ratio) / Math.Min(top.Ratio, buy[0].Ratio) * 100.0:0.#}%";
        pen.Text(sub, Face.Small, lx, cy, small, Skin.Mail, rx - lx);
        cy += small;

        // The recommended sale ratio for the user's quantity (the one bold element).
        if (hasFill)
        {
            cy += gap;
            pen.Text(ctx.ExchangeFillNote!, Face.Strong, lx, cy, pen.U(22), Skin.Blue, rx - lx);
            cy += pen.U(22);
        }

        // Depth ladder: ratio | bar ∝ this tier's volume (best = green, deepest = amber) | cumulative.
        cy += gap;
        pen.Rule(lx, rx, cy);
        cy += gap;
        pen.Text("Rate", Face.Small, lx, cy, small, Skin.Mail);
        pen.TextRight("Volume so far", Face.Small, rx, cy, small, Skin.Mail);
        cy += small;
        float ratioW = pen.U(58), cumW = pen.U(62), barX = lx + ratioW, barMax = rx - cumW - barX;
        for (var i = 0; i < rowsShown; i++)
        {
            var r = sell[i];
            var mark = i == 0 ? Skin.Good : i == deepIdx ? Skin.Wait : (Color4?)null;
            var bw = MathF.Max(2f, (float)r.Stock / maxStock * barMax);
            pen.Fill(new Vortice.RawRectF(barX, cy + pen.U(5), barX + bw, cy + row - pen.U(5)), mark ?? Skin.Edge, 2f);
            pen.Text(Rate(r.Ratio), i == 0 ? Face.Strong : Face.Body, lx, cy, row, mark ?? Skin.Ivory2);
            pen.TextRight(r.CumStock.ToString("N0"), Face.Body, rx, cy, row, mark ?? Skin.Ivory2);
            cy += row;
        }
    }

    /// <summary>
    /// Draw-only guidance routes rendered on the WORLD GROUND, shown when the big map is CLOSED.
    /// Each selected target's smoothed grid waypoints are converted to world space
    /// (grid × <see cref="GridConstants.GridToWorld"/>, at the player's world-Z plane) and projected
    /// via the camera WorldToScreen matrix — the same projection used for nameplates. Lines connect
    /// consecutive waypoints; a marker dot sits on each. Z is approximated by the player's height, so
    /// the line sits at the player's feet plane (it can float/sink on steep slopes — height TBD).
    /// </summary>
    private void DrawPathsWorld(ID2D1RenderTarget rt, RenderContext ctx)
    {
        if (!ctx.ShowNavPaths || ctx.CameraMatrix is not { } m || ctx.SelectedPaths.Count == 0) return;
        var view = new WorldProjection(m, ctx.WindowWidth, ctx.WindowHeight);

        // Ground plane height = the LIVE player feet Z (read this frame, not from the world-rate entity
        // list — the local player is filtered out of that). Paths sit at the player's feet.
        var z = ctx.PlayerWorld?.Z ?? 0f;

        NumVec2? Proj(float wx, float wy) => view.Project(wx, wy, z);

        // The line head is pinned to the player's LIVE world position every frame, so the first segment is
        // always (you → next waypoint) and tracks you smoothly between world-rate path updates.
        NumVec2? anchor = ctx.PlayerWorld is { } pw ? Proj(pw.X, pw.Y) : null;

        foreach (var path in ctx.SelectedPaths)
        {
            if (path.Points.Count == 0) continue;
            var col = PathColor(path.ColorSlot);
            _line.Clear();
            if (anchor is { } a) _line.Add(a);
            foreach (var (gx, gy) in path.Points)
            {
                if (Proj(gx * GridConstants.GridToWorld, gy * GridConstants.GridToWorld) is { } p) { _line.Add(p); continue; }
                Stroke(rt, _line, col, 3f, bend: 90f); _line.Clear();     // waypoint behind camera — break the line
            }
            Stroke(rt, _line, col, 3f, bend: 90f);
            if (_line.Count > 0) DrawRouteEnd(rt, ctx, path.ColorSlot, _line[^1], withIcon: true);
        }
    }

    /// <summary>
    /// The unit-space (≈[-1,1], centered) path geometry for a named library icon, built once and cached.
    /// Each library path's <c>d</c> is parsed (<see cref="SvgPath"/>) and normalized from its viewBox into
    /// the unit space the old hardcoded geometries used, so <see cref="DrawIcon"/> can stamp it with the
    /// same scale+translate transform. Unknown/unparseable names fall back to "Circle".
    /// </summary>
    private ID2D1PathGeometry? GetGeometry(string? name)
    {
        name ??= "Circle";
        if (_geoCache.TryGetValue(name, out var cached)) return cached;

        var built = BuildGeometry(name);
        if (built is null && !name.Equals("Circle", StringComparison.OrdinalIgnoreCase))
            built = GetGeometry("Circle"); // shared fallback instance (deduped on Dispose)
        _geoCache[name] = built;
        return built;
    }

    private ID2D1PathGeometry? BuildGeometry(string name)
    {
        if (!IconLibrary.Map.TryGetValue(name, out var def)) return null;

        // viewBox → unit space: center on the viewBox, uniform-scale so the larger half-extent maps to 1
        // (aspect-preserving; a square 0 0 24 24 box puts an edge point at ±1, matching the old shapes).
        float cx = def.VbX + def.VbW / 2f, cy = def.VbY + def.VbH / 2f;
        float scale = 2f / MathF.Max(def.VbW, def.VbH);
        NumVec2 N(NumVec2 p) => new((p.X - cx) * scale, (p.Y - cy) * scale);

        return SvgPath.Geometry((ID2D1Factory)_window.RenderTarget.Factory, def.Paths, N);
    }

    /// <summary>Draw a named library icon at screen point p with radius r, by stamping its cached unit
    /// geometry via a per-call scale+translate transform.</summary>
    private void DrawIcon(ID2D1RenderTarget rt, string shape, NumVec2 p, float r, ID2D1SolidColorBrush brush, bool filled)
    {
        var geo = GetGeometry(shape);
        if (geo is null) return;
        var prev = rt.Transform;
        rt.Transform = new Matrix3x2(r, 0f, 0f, r, p.X, p.Y);
        if (filled) rt.FillGeometry(geo, brush); else rt.DrawGeometry(geo, brush, 1.5f / r);
        rt.Transform = prev;
    }

    /// <summary>Parse a <c>#RRGGBB</c> color + 0..1 opacity into a Color4 (falls back to opaque white).</summary>
    private static Color4 ParseColor(string hex, float opacity)
    {
        var a = Math.Clamp(opacity, 0f, 1f);
        if (hex is { Length: >= 7 } && hex[0] == '#'
            && byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            && byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            && byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            return new Color4(r / 255f, g / 255f, b / 255f, a);
        return new Color4(1f, 1f, 1f, a);
    }

    /// <summary>Clamp a 0..1 channel to a 0..255 byte (rounded).</summary>
    private static byte ToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);

    private void DrawMap(ID2D1RenderTarget rt, RenderContext ctx)
    {
        // MapCenter = window center + DefaultShift(0,-20) + Shift + manual offset.
        var center = new NumVec2(
            ctx.WindowWidth  * 0.5f + ctx.Map.ShiftX + ctx.OffsetX,
            ctx.WindowHeight * 0.5f + ctx.Map.ShiftY - 20f + ctx.OffsetY);
        var scale = ctx.Map.Zoom * (ctx.WindowHeight / 677f) * ctx.ScaleMul;
        var player = ctx.PlayerGrid;
        _mapAlpha = ctx.MapOpacity;
        var pits = SeenMemory.PitsUnderCoffers(ctx.Entities, ctx.Remembered ?? []);

        // Everything on the map is moved by the height of the ground under it, like the game does, so ours falls on the game's.
        _heights = ctx.Terrain; _playerLift = ctx.Terrain?.Lift(player) ?? 0f;
        if (ctx.ShowTerrain && ctx.Terrain is { } t)
        {
            _terrain ??= new TerrainLayer(rt);
            var wall = ParseColor(ctx.TerrainStyle.EdgeColor, ctx.TerrainStyle.EdgeOpacity);
            var look = new TerrainLayer.Look(ParseColor(ctx.TerrainStyle.InteriorColor, ctx.TerrainStyle.InteriorOpacity), wall, 1.8f * _pen!.S);
            _terrain.Draw(t, look, player + new NumVec2(_playerLift), center, new NumVec2(ctx.WindowWidth, ctx.WindowHeight), scale, ctx.MapClearCenter ? ctx.WindowHeight * 0.42f : 0f, ctx.MapOpacity);
        }

        // Draw-only guidance routes: one full smoothed A* polyline per selected landmark, each in its
        // own legend color (precomputed by RadarApp). Drawn whenever a target is selected (selecting =
        // intent to navigate); not gated on ShowPath.
        DrawPaths(rt, ctx, player, center, scale);

        // Remembered rares/uniques, breaches and rare chests (out of network range): drawn FIRST (under live markers) as a dimmed fill +
        // outline in the same shape/colour the live marker would use. Same rule decision as live (Hide wins;
        // no rule -> needs MarkRareUnique and uses the Monster Rare/Unique style); uniques keep a thin ring.
        if (ctx.Remembered is { Count: > 0 } remembered)
        {
            foreach (var e in remembered)
            {
                var monster = e.Category == Poe2Live.EntityCategory.Monster;
                void Say(string what, Web.DisplayRule? by = null, string? art = null, NumVec2 at = default) => _trace?.Add(new("remembered", e.Id, e.Metadata, what, by?.Name, art, at.X, at.Y));
                if (monster && !ctx.ShowMonsters) { Say("no: enemies are off"); continue; }
                if (ctx.HideJunk && JunkFilter.IsJunk(e.Metadata)) { Say("no: junk"); continue; }
                if (pits.Contains(e.Id)) { Say("no: a coffer stands on this pit"); continue; }
                var rule = ctx.Resolve?.Invoke(e);
                if (rule is { Hide: true }) { Say("no: the rule hides it", rule); continue; }
                if (monster && !SeenMemory.IsMonster(e))     // an enemy the game has not switched on yet: the same dot, a little fainter
                {
                    if (rule is null) { Say("no: no rule"); continue; }
                    var dot = Project(new NumVec2(e.Grid.X, e.Grid.Y), player, center, scale);
                    DrawMark(rt, ctx, null, rule.Shape, ParseColor(rule.Color, rule.Opacity * 0.7f), rule.Size, dot);
                    Say("yes: faint dot, still asleep", rule, null, dot);
                    continue;
                }
                if (rule is null && !(monster && ctx.MarkRareUnique)) { Say("no: no rule"); continue; }
                var isUnique = monster && e.Rarity == Poe2Live.Rarity.Unique;
                var st = isUnique ? ctx.Styles.MonsterUnique : ctx.Styles.MonsterRare;
                var size = rule?.Size ?? st.Size;
                var p = Project(new NumVec2(e.Grid.X, e.Grid.Y), player, center, scale);
                var icon = ctx.GameIcons ? GameIcons.For(e, rule?.Icon) : null;
                float r;
                Say(e.Done ? "yes: gray, finished" : "yes: last known place", rule, icon, p);
                if (icon != null) r = DrawMark(rt, ctx, icon, "", Skin.Ivory.Fade(monster ? 0.5f : 0.75f), size, p, e.Done);   // the chest art is dark: at half strength it is lost on dark ground
                else
                {
                    var shape = rule?.Shape ?? st.Shape;
                    var color = e.Done ? "#98A2A8" : rule?.Color ?? st.Color;
                    r = size * _pen!.S;
                    _bStyle!.Color = ParseColor(color, 0.25f);
                    DrawIcon(rt, shape, p, r, _bStyle, filled: true);
                    _bStyle.Color = ParseColor(color, 0.85f);
                    DrawIcon(rt, shape, p, r, _bStyle, filled: false);
                    if (isUnique) Ring(rt, p, r + 3.5f, ParseColor(st.Color, 0.6f), 1.2f);
                }
                if (!e.Done && rule is { Label.Length: > 0 } && (icon is null || ctx.ShowIconLabels))
                    _pen!.Loose(rule.Label, Face.Small, p.X + r + _pen.U(7), p.Y, Skin.Ivory2.Fade(0.6f));
            }
        }

        // Entity dots, decided by the UNIFIED display ruleset (single source of truth). Resolve picks
        // the first enabled rule that matches the entity (top-down, explicit precedence); null or a
        // Hide rule → not drawn; otherwise draw the rule's shape/color/size + optional label. (Junk is
        // still a pre-filter in Phase 1; the API serves every entity regardless for troubleshooting.)
        var planChests = ctx.GameIcons && ctx.ExpeditionPlan is { ShowChests: true, Phase: not ExpeditionPhase.Detonated };
        foreach (var e in ctx.Entities)
        {
            void Say(string what, Web.DisplayRule? by = null, string? art = null, NumVec2 at = default) => _trace?.Add(new("live", e.Id, e.Metadata, what, by?.Name, art, at.X, at.Y));
            // The planner layer draws these chests itself (size and fade say whether the plan covers them).
            if (planChests && e.IconId.StartsWith("RewardChest", StringComparison.Ordinal)) { Say("by the expedition plan"); continue; }
            if (e.Category == Poe2Live.EntityCategory.Monster && (!e.IsAlive || !ctx.ShowMonsters)) { Say(e.IsAlive ? "no: enemies are off" : "no: dead, or an effect without health"); continue; }
            if (e.Category != Poe2Live.EntityCategory.Monster && SeenMemory.IsRitualExtra(e.Metadata)) { Say("no: part of the ritual altar"); continue; }   // the altar is drawn once
            if (ctx.HideJunk && JunkFilter.IsJunk(e.Metadata)) { Say("no: junk"); continue; }
            if (pits.Contains(e.Id)) { Say("no: a coffer stands on this pit"); continue; }

            var rule = ctx.Resolve?.Invoke(e);
            if (rule is { Hide: true }) { Say("no: the rule hides it", rule); continue; }
            // AlwaysMarkRareUnique: alive hostile rares/uniques stay marked even when no enabled rule draws them.
            var rareMark = ctx.MarkRareUnique && Web.DisplayRules.IsRareOrUniqueMonster(e);
            if (rule is null && !rareMark) { Say("no: no rule"); continue; }

            var p = Project(new NumVec2(e.Grid.X, e.Grid.Y), player, center, scale);
            var isUnique = e.Rarity == Poe2Live.Rarity.Unique;
            var stMob = isUnique ? ctx.Styles.MonsterUnique : ctx.Styles.MonsterRare;   // only read for rares/uniques
            var icon = ctx.GameIcons ? GameIcons.For(e, rule?.Icon) : null;
            // A rare or boss that can't be hit right now (a phase, still in its essence) is faded until it can.
            var fade = !e.Targetable && Web.DisplayRules.IsRareOrUniqueMonster(e) ? 0.4f : 1f;
            Say(e.Done ? "yes: gray, finished" : fade < 1f ? "yes: faded, can't be hit" : "yes", rule, icon, p);
            // No rule: the Monster·Rare / Monster·Unique icon style (its Enabled flag ignored — "always").
            var r = rule is null
                ? DrawMark(rt, ctx, icon, stMob.Shape, ParseColor(stMob.Color, Math.Max(stMob.Opacity, 0.85f) * fade), stMob.Size, p)
                : DrawMark(rt, ctx, icon, rule.Shape, ParseColor(rule.Color, rule.Opacity * fade), rule.Size, p, e.Done);
            if (!e.Done && !string.IsNullOrEmpty(rule?.Label) && (icon is null || ctx.ShowIconLabels))
                _pen!.Loose(rule.Label, Face.Small, p.X + r + _pen.U(7), p.Y, Skin.Ivory2);
            // Rarity ring: always on uniques (boss marker), and on rares restyled by a non-rarity rule (e.g. a
            // mechanic rule) so a rare never looks like a plain mob. The game's skulls already say the rarity.
            if (rareMark && icon is not ("RareMonsterAlive" or "UniqueMonsterAlive") && (isUnique || (rule != null && string.IsNullOrEmpty(rule.Rarity))))
            {
                Ring(rt, p, r + 3f, ParseColor(stMob.Color, fade), 1.8f);
                if (isUnique) Ring(rt, p, r + 6.5f, ParseColor(stMob.Color, fade), 1.2f);
            }
            if (e.Aimed) Ring(rt, p, r + (isUnique ? 10f : 6f) * _pen!.S, Skin.Ivory, 1.8f);   // what the player is aiming at
        }

        // Static tile landmarks (boss arena, treasure, …). Each is styled by its matching "Tile"
        // display rule (unified ruleset) when one applies — shape/color/size/label, or hidden; with no
        // matching tile rule it falls back to the default Landmark style. The layer draws when the
        // default style is enabled OR a tile resolver is wired (so tile rules work even if the default
        // landmark icon is turned off).
        var lmStyle = ctx.Styles.Landmark;
        if (lmStyle.Enabled || ctx.ResolveTile != null)
        {
            var defColor = ParseColor(lmStyle.Color, lmStyle.Opacity);
            foreach (var lm in ctx.Landmarks)
            {
                var tr = ctx.ResolveTile?.Invoke(lm.Path);
                void Say(string what, string? art = null, NumVec2 at = default) => _trace?.Add(new("landmark", 0, lm.Path, what, tr?.Name, art, at.X, at.Y));
                if (tr is { Hide: true }) { Say("no: the rule hides it"); continue; }
                if (tr is null && !lmStyle.Enabled) { Say("no: no rule, and landmarks without one are off"); continue; }
                var shape = tr?.Shape ?? lmStyle.Shape;
                var color = tr != null ? ParseColor(tr.Color, tr.Opacity) : defColor;
                var size  = tr?.Size ?? lmStyle.Size;
                var p = Project(new NumVec2(lm.Center.X, lm.Center.Y), player, center, scale);
                var icon = tr?.Icon is { } pick ? (GameIcons.Has(pick) ? pick : null) : GameIcons.ForPath(lm.Path);
                var r = DrawMark(rt, ctx, icon, shape, color, size, p);
                Say("yes", icon, p);
                // Rule label wins; else curated friendly label (if enabled); else the derived name.
                var label = tr?.Label is { Length: > 0 } rl ? rl
                          : (ctx.UseCuratedLandmarks && lm.CuratedName is { } c ? c : lm.Name);
                if (color.A > 0f) _pen!.Loose(label, Face.Body, p.X + r + _pen.U(7), p.Y, Skin.Ivory);
            }
        }

        // A ring in the route's colour around each destination (the line itself went under the markers).
        if (ctx.ShowNavPaths)
            foreach (var path in ctx.SelectedPaths)
                if (path.Points.Count > 0) DrawRouteEnd(rt, ctx, path.ColorSlot, Project(new NumVec2(path.Points[^1].x, path.Points[^1].y), player, center, scale), withIcon: false);

        // Runeshape monoliths: value-coloured ring + N badge + value/reward label.
        DrawMonoliths(rt, ctx, player, center, scale);
        DrawEssences(rt, ctx, player, center, scale);
        DrawExpeditionPlan(rt, ctx, player, center, scale);   // Grand Expedition explosive-chain plan

        _mapAlpha = 1f;
        // Player blip on top (toggleable — some prefer no self-marker).
        if (ctx.ShowPlayerBlip)
        {
            _bStyle!.Color = Skin.OnBlue;
            rt.FillEllipse(new Ellipse(center, 6.5f * _pen!.S, 6.5f * _pen.S), _bStyle);
            _bStyle.Color = Skin.Blue;
            rt.FillEllipse(new Ellipse(center, 4.8f * _pen.S, 4.8f * _pen.S), _bStyle);
        }
    }

    /// <summary>
    /// Draw-only guidance routes. Each selected landmark gets its own smoothed walkable A* polyline
    /// (grid → screen), drawn in that landmark's legend color (<see cref="PathColor"/>). Routes are
    /// precomputed per-target by RadarApp; here we just project and stroke them.
    /// </summary>
    private void DrawPaths(ID2D1RenderTarget rt, RenderContext ctx, NumVec2 player, NumVec2 center, float scale)
    {
        if (!ctx.ShowNavPaths) return;
        foreach (var path in ctx.SelectedPaths)
        {
            if (path.Points.Count < 1) continue;
            // Anchor the line head at the live player marker (center) so the route stays attached to the
            // player every frame, even between world-rate cursor updates / replans.
            _line.Clear();
            _line.Add(center);
            foreach (var (gx, gy) in path.Points) _line.Add(Project(new NumVec2(gx, gy), player, center, scale));
            Stroke(rt, _line, PathColor(path.ColorSlot).Fade(_mapAlpha), 2.4f, bend: 28f);
        }
    }

    private readonly List<NumVec2> _line = new();   // scratch polyline
    private float _mapAlpha = 1f;                    // MapOpacity while the map is being drawn

    /// <summary>A polyline with a dark edge, so it reads over bright ground. One geometry, so the joints don't double up.
    /// <paramref name="bend"/> (1080p pixels) rounds the corners: the curve starts that far from each one, or at half the
    /// segment when it is short, so it only ever cuts the corner a little and never swings out over a wall.</summary>
    private void Stroke(ID2D1RenderTarget rt, List<NumVec2> pts, Color4 color, float width, float bend = 0f)
    {
        if (pts.Count < 2) return;
        width *= _pen!.S;
        using var geo = ((ID2D1Factory)rt.Factory).CreatePathGeometry();
        using (var sink = geo.Open())
        {
            sink.BeginFigure(pts[0], FigureBegin.Hollow);
            for (var i = 1; i < pts.Count; i++)
            {
                if (bend <= 0f || i == pts.Count - 1) { sink.AddLine(pts[i]); continue; }
                float half = MathF.Min(NumVec2.Distance(pts[i - 1], pts[i]), NumVec2.Distance(pts[i], pts[i + 1])) * 0.5f, cut = MathF.Min(bend * _pen!.S, half);
                sink.AddLine(pts[i] - Dir(pts[i - 1], pts[i]) * cut);
                sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = pts[i], Point2 = pts[i] + Dir(pts[i], pts[i + 1]) * cut });
            }
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }
        _bStyle!.Color = Skin.Steel.Fade(0.6f * color.A);
        rt.DrawGeometry(geo, _bStyle, width + 2.5f, _round);
        _bStyle.Color = color;
        rt.DrawGeometry(geo, _bStyle, width, _round);
    }

    /// <summary>Where a route ends: its target's icon (on the ground, where nothing else marks it) inside a ring of the route's colour.</summary>
    private void DrawRouteEnd(ID2D1RenderTarget rt, RenderContext ctx, int slot, NumVec2 p, bool withIcon)
    {
        var side = IconSide(ctx, 7f);
        if (withIcon)
        {
            string? icon = null;
            foreach (var row in ctx.Legend) if (row.IsSelected && row.ColorSlot == slot) { icon = TargetIcon(ctx, row.Target); break; }
            if (icon is null || DrawBadge(rt, icon, p, side) <= 0f)
            {
                _bStyle!.Color = Skin.Steel.Fade(0.82f); rt.FillEllipse(new Ellipse(p, side * 0.58f, side * 0.58f), _bStyle);
                _bStyle.Color = PathColor(slot); rt.FillEllipse(new Ellipse(p, side * 0.16f, side * 0.16f), _bStyle);
            }
        }
        Ring(rt, p, side * 0.58f + 3.5f * _pen!.S, PathColor(slot), 2f);
    }

    private static string? TargetIcon(RenderContext ctx, NavTarget t) => ctx.GameIcons ? GameIcons.ForPath(t.MatchKey) : null;

    /// <summary>Side in pixels of a game icon for a rule size (the 2–14 px radius the drawn shapes use).</summary>
    private float IconSide(RenderContext ctx, float size) => (10f + size * 1.9f) * _pen!.S * ctx.GameIconScale;

    /// <summary>Game icon centred on a point; false when that icon isn't available. Not pixel-snapped: markers glide with the map.</summary>
    private bool DrawGameIcon(ID2D1RenderTarget rt, string name, NumVec2 p, float side, float opacity = 1f, bool gray = false)
    {
        var px = (int)MathF.Round(side);
        if (_gameIcons!.Get(rt, name, px, gray) is not { } bmp) return false;
        rt.DrawBitmap(bmp, new Rect(p.X - px * 0.5f, p.Y - px * 0.5f, px, px), opacity, BitmapInterpolationMode.Linear, (Rect?)null);
        return true;
    }

    /// <summary>Game icon on a dark disc, the way the game shows map content. The disc keeps dark art readable on any ground
    /// and covers the game's own icon underneath. Returns the disc's radius, or 0 when the icon isn't available.</summary>
    private float DrawBadge(ID2D1RenderTarget rt, string name, NumVec2 p, float side, float opacity = 1f, bool gray = false)
    {
        if (_gameIcons!.Get(rt, name, (int)MathF.Round(side)) is null) return 0f;
        var r = side * 0.58f;
        _bStyle!.Color = Skin.Steel.Fade(0.6f * opacity);
        rt.FillEllipse(new Ellipse(p, r, r), _bStyle);
        _bStyle.Color = Skin.Rivet.Fade(opacity);
        rt.DrawEllipse(new Ellipse(p, r, r), _bStyle, MathF.Max(1f, _pen!.S));
        DrawGameIcon(rt, name, p, side, opacity, gray);
        return r;
    }

    /// <summary>A ring with a dark edge. <paramref name="width"/> is for 1080p.</summary>
    private void Ring(ID2D1RenderTarget rt, NumVec2 p, float r, Color4 color, float width)
    {
        width *= _pen!.S;
        _bStyle!.Color = Skin.Steel.Fade(0.7f * color.A);
        rt.DrawEllipse(new Ellipse(p, r, r), _bStyle, width + 2f);
        _bStyle.Color = color;
        rt.DrawEllipse(new Ellipse(p, r, r), _bStyle, width);
    }

    /// <summary>One thing on the map: the game's icon when there is one, else the rule's shape with a dark edge.
    /// Returns its radius, for rings and labels.</summary>
    private float DrawMark(ID2D1RenderTarget rt, RenderContext ctx, string? icon, string shape, Color4 color, float size, NumVec2 p, bool gray = false)
    {
        if (color.A <= 0f) return size;
        color = color.Fade(_mapAlpha);
        if (gray) color = Skin.Mail.Fade(color.A);
        if (ctx.GameIcons && icon != null)
        {
            var side = IconSide(ctx, size);
            if (icon == "UniqueMonsterAlive") side *= 1.25f;
            if (icon is "UniqueMonsterAlive" or "RareMonsterAlive") { if (DrawGameIcon(rt, icon, p, side, color.A)) return side * 0.5f; }   // bright art, moves: no disc
            else if (DrawBadge(rt, icon, p, side, color.A, gray) is > 0f and var disc) return disc;
        }
        size *= _pen!.S;
        _bStyle!.Color = Skin.Steel.Fade(0.75f * color.A);
        DrawIcon(rt, shape, p, size + 1.2f, _bStyle, filled: true);
        _bStyle.Color = color;
        DrawIcon(rt, shape, p, size, _bStyle, filled: true);
        return size;
    }

    // The game's HUD, in window heights.
    private const float MinimapWidth = 0.27f, BuffHeight = 0.085f, GlobeHeight = 0.27f;
    private Vortice.RawRectF _navRect;     // where the menu was drawn this frame: the other panels keep off it

    private static readonly string[] NavCorners = { "TopLeft", "TopRight", "BottomLeft", "BottomRight" };

    /// <summary>
    /// The collapsible, corner-pinnable navigation menu (only its mark until the cursor rests on it). Always drawn (map open or not)
    /// while the overlay is Active + InGame; replaces the old status line AND the bottom-left legend.
    ///
    /// <para>COLLAPSED: the title plus one dot per active route, in the route's color. EXPANDED: four corner
    /// buttons and the navigation targets (ctx.Legend) — game icon + curated name per row; selected rows get a
    /// tint and a bar in their route color. The list stops at ~60% of the window ("N more in the panel").</para>
    ///
    /// <para>Pinned via <see cref="RenderContext.NavMenuCorner"/>. The panel is anchored at the chosen
    /// corner and CLAMPED so the whole expanded dropdown stays on-screen: <c>*Right</c> right-aligns,
    /// <c>Bottom*</c> grows upward (chip pinned to the bottom edge, rows stacked above it). Every
    /// clickable rect is recorded into <see cref="LegendRowRects"/> with its Action string.</para>
    /// </summary>
    private void DrawNavMenu(ID2D1RenderTarget rt, RenderContext ctx)
    {
        _legendRowRects.Clear();
        var pen = _pen!;
        float margin = pen.U(8), pad = pen.U(12), head = pen.U(34), rowH = pen.U(28), arrow = pen.U(16), icon = pen.U(22);

        // Closed it is only the mark; `open` widens it into the header bar and `drop` lets the list down (NavMenuMotion).
        float open = ctx.NavOpen, drop = ctx.NavDrop;
        const string title = "POE2Overlay";
        var mark = pen.U(20);
        var fullW = pen.U(264);

        // As many rows as fit; the full list is in the control panel.
        var fit = Math.Max(1, (int)((ctx.WindowHeight * 0.6f - head) / rowH));
        var shown = ctx.Legend.Count <= fit ? ctx.Legend.Count : fit - 1;
        var extraRow = shown < Math.Max(1, ctx.Legend.Count) ? 1 : 0;     // "and N more", or the empty notice

        var panelW = MathF.Round(head + (fullW - head) * open);
        var panelH = MathF.Round(head + drop * ((shown + extraRow) * rowH + pen.U(8)));

        // Anchor at the chosen corner, then clamp so the whole panel (incl. dropdown) is on-screen.
        var corner = ctx.NavMenuCorner;
        var isBottom = corner is "BottomLeft" or "BottomRight";
        var isRight = corner is "TopRight" or "BottomRight";
        // Clear of the game's HUD, which scales with the window height: buffs (top left), minimap (top right), globes.
        var left = corner is "TopRight" ? ctx.WindowWidth - ctx.UiMargin - ctx.WindowHeight * MinimapWidth - margin - panelW : corner is "BottomRight" ? ctx.WindowWidth - margin - panelW : margin;
        var top = isBottom ? ctx.WindowHeight * (1f - GlobeHeight) - margin - panelH : corner is "TopRight" ? margin : ctx.WindowHeight * BuffHeight;
        left = Math.Clamp(left, margin, MathF.Max(margin, ctx.WindowWidth - margin - panelW));
        top = Math.Clamp(top, margin, MathF.Max(margin, ctx.WindowHeight - margin - panelH));
        left = MathF.Round(left); top = MathF.Round(top);
        var panel = new Vortice.RawRectF(left, top, left + panelW, top + panelH);
        _navRect = panel;
        var radius = head * 0.5f + (pen.U(6) - head * 0.5f) * open;       // a ball closed, a plate open
        pen.Fill(panel, Skin.Plate.Fade(0.93f), radius);
        pen.Frame(panel, Skin.Rivet, radius);

        // Header row: when pinned to a Bottom corner the dropdown grows UPWARD, so the header sits at
        // the BOTTOM of the panel and rows stack above it; otherwise it is at the top.
        var headerY = isBottom ? top + panelH - head : top;
        // The mark stays where the ball was, on the side of the screen it is pinned to, so it never runs from the cursor.
        var markX = (isRight ? panel.Right - head : left) + MathF.Round((head - mark) * 0.5f);
        pen.Mark(markX, headerY + MathF.Round((head - mark) * 0.5f), mark);

        if (open <= 0f)
        {
            // Closed, it still says which routes are on: one small dot per route (up to 4), in the route's colour.
            float dot = pen.U(4), gap = pen.U(2);
            var on = Math.Min(4, ctx.Legend.Count(r => r.IsSelected));
            var dx = left + (head - on * dot - (on - 1) * gap) * 0.5f;
            foreach (var row in ctx.Legend)
            {
                if (!row.IsSelected || on-- <= 0) continue;
                _bPath!.Color = PathColor(row.ColorSlot);
                rt.FillEllipse(new Ellipse(new NumVec2(dx + dot * 0.5f, headerY + head - dot * 0.5f - 1f), dot * 0.5f, dot * 0.5f), _bPath);
                dx += dot + gap;
            }
            _legendRowRects.Add((panel, "menu-toggle"));
            return;
        }

        rt.PushAxisAlignedClip(panel, AntialiasMode.PerPrimitive);
        // Click areas never reach past what is drawn this frame.
        void Click(float x0, float y0, float x1, float y1, string action)
        {
            x0 = MathF.Max(x0, panel.Left); y0 = MathF.Max(y0, panel.Top); x1 = MathF.Min(x1, panel.Right); y1 = MathF.Min(y1, panel.Bottom);
            if (x1 > x0 && y1 > y0) _legendRowRects.Add((new Vortice.RawRectF(x0, y0, x1, y1), action));
        }

        // Four corner buttons: a little screen with the corner filled in, at the far end from the mark.
        var bw = pen.U(24);
        var bx = isRight ? panel.Right - fullW + pen.U(8) : left + fullW - pen.U(8) - bw * NavCorners.Length;   // fixed: the widening bar uncovers them
        var titleW = pen.Width(title, Face.Title);
        var tx = isRight ? panel.Right - head - pen.U(2) - titleW : left + head + pen.U(2);
        pen.Text(title, Face.Title, tx, headerY, head, Skin.Ivory.Fade(open));
        pen.Chevron(isRight ? tx - pen.U(4) - arrow : tx + titleW + pen.U(4), headerY + (head - arrow) * 0.5f, arrow, ctx.NavMenuExpanded, Skin.Mail.Fade(open));
        foreach (var c in NavCorners)
        {
            var col = (c == corner ? Skin.Blue : Skin.Edge).Fade(open);
            float sw = pen.U(16), sh = pen.U(12), sx = bx + MathF.Round((bw - sw) * 0.5f), sy = headerY + MathF.Round((head - sh) * 0.5f);
            pen.Frame(new Vortice.RawRectF(sx, sy, sx + sw, sy + sh), col, 2f, MathF.Max(1f, MathF.Round(pen.S)));
            float fw = pen.U(7), fh = pen.U(5), fx = c.EndsWith("Right", StringComparison.Ordinal) ? sx + sw - fw : sx, fy = c.StartsWith("Bottom", StringComparison.Ordinal) ? sy + sh - fh : sy;
            pen.Fill(new Vortice.RawRectF(fx, fy, fx + fw, fy + fh), col, 1f);
            Click(bx, headerY, bx + bw, headerY + head, "corner:" + c);
            bx += bw;
        }
        Click(left, headerY, panel.Right, headerY + head, "menu-toggle");   // after the corners: the first match wins

        if (drop > 0f)
        {
            // Dropdown rows. For Bottom corners the header is at the bottom, so rows fill from the panel top.
            pen.Rule(left + pad, left + fullW - pad, isBottom ? headerY : headerY + head - 1f);
            var y = isBottom ? top + pen.U(4) : headerY + head + pen.U(4);
            var nameX = left + pad + icon + pen.U(8);
            for (var i = 0; i < shown; i++)
            {
                var row = ctx.Legend[i];
                Click(left, y, left + fullW, y + rowH, "target:" + row.Target.Id); // click → TogglePathTarget(id)
                if (row.IsSelected)
                {
                    // Selected: tinted row with a bar in the route's colour (matches DrawPaths).
                    var col = PathColor(row.ColorSlot);
                    pen.Fill(new Vortice.RawRectF(left + pen.U(4), y + 1f, left + fullW - pen.U(4), y + rowH - 1f), col.Fade(0.14f * drop), pen.U(4));
                    pen.Fill(new Vortice.RawRectF(left + pen.U(4), y + pen.U(5), left + pen.U(7), y + rowH - pen.U(5)), col.Fade(drop), 1.5f);
                }
                var c = new NumVec2(left + pad + icon * 0.5f, y + rowH * 0.5f);
                if (TargetIcon(ctx, row.Target) is not { } art || !DrawGameIcon(rt, art, c, icon, (row.IsSelected ? 1f : 0.85f) * drop))
                {
                    _bStyle!.Color = (row.IsSelected ? PathColor(row.ColorSlot) : Skin.Edge).Fade(drop);
                    DrawIcon(rt, "Diamond", c, pen.U(5), _bStyle, filled: row.IsSelected);
                }
                pen.Text(row.Target.Name, row.IsSelected ? Face.Strong : Face.Body, nameX, y, rowH, (row.IsSelected ? Skin.Ivory : Skin.Ivory2).Fade(drop), left + fullW - pad - nameX);
                y += rowH;
            }
            if (extraRow > 0)
                pen.Text(ctx.Legend.Count == 0 ? "No destinations in this area" : $"{ctx.Legend.Count - shown} more in the panel (F3)", Face.Small, left + pad, y, rowH, Skin.Mail.Fade(drop), fullW - pad * 2f);
        }
        rt.PopAxisAlignedClip();
    }

    private static Color4 WithAlpha(Color4 c, float a) => new(c.R, c.G, c.B, a);

    private Poe2Live.TerrainData? _heights;          // of the map being drawn
    private float _playerLift;

    /// <summary>Grid to the large map, with the height of the ground at both ends.</summary>
    private NumVec2 Project(NumVec2 cell, NumVec2 player, NumVec2 center, float scale)
    {
        var d = cell - player + new NumVec2((_heights?.Lift(cell) ?? 0f) - _playerLift);
        var md = MapProjection.GridDeltaToMapDelta(new GameVec2 { X = d.X, Y = d.Y }, scale);
        return new NumVec2(center.X + md.X, center.Y + md.Y);
    }

    public void Dispose() => Release();

    private void Release()
    {
        _ready = false;
        _pen?.Dispose(); _gameIcons?.Dispose(); _templeIcons?.Dispose(); _round?.Dispose(); _pointer?.Dispose(); _pointer = null;
        _bPath?.Dispose(); _bStyle?.Dispose();
        foreach (var geo in _geoCache.Values.Where(g => g is not null).Distinct()) geo!.Dispose();
        _geoCache.Clear();
        _terrain?.Dispose(); _terrain = null;
        _atlasIcons?.Dispose();
    }
}
