using POE2Overlay.Core.Game;
using POE2Overlay.App.Config;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Overlay.App;

/// <summary>
/// A unified navigation target — either a static terrain-tile landmark or an entity POI — addressed
/// by a STABLE STRING id so a selection survives world ticks and (where it matches) re-applies across
/// zones. <see cref="Id"/> is "t:&lt;path&gt;" for tiles, "e:&lt;entityId&gt;" for entities;
/// <see cref="MatchKey"/> (landmark path or entity metadata) is what auto-nav patterns match against;
/// <see cref="Grid"/> is the A* goal cell.
/// </summary>
public readonly record struct NavTarget(string Id, string Name, NumVec2 Grid, string MatchKey, bool IsEntity, bool AutoPath = false);

/// <summary>One legend row: a navigation target, the selection-order color slot it draws in (0..7, or
/// -1 when unselected), and whether it is currently selected (its own A* route is drawn).</summary>
public readonly record struct LegendEntry(NavTarget Target, int ColorSlot, bool IsSelected);

/// <summary>One selected target's smoothed A* route: the selection-order color slot (0..7) used to pick
/// its draw/legend color and the smoothed grid-cell waypoints. Empty <see cref="Points"/> = no path.</summary>
public readonly record struct SelectedPath(int ColorSlot, IReadOnlyList<(int x, int y)> Points);

/// <summary>A monster HP bar to draw, with everything expensive already decided at world rate: the style
/// (width + packed 0xAARRGGBB fill/border colors) was resolved once when the entity set was built; only
/// <see cref="World"/> + <see cref="Frac"/> are refreshed live every render frame (cheap per-entity reads)
/// so the bar tracks the moving monster smoothly. The renderer just projects + fills.</summary>
public readonly record struct HpBarTarget(Vector3 World, float Frac, float Width, uint Fill, float BorderWidth, uint Border);

/// <summary>A priced ground-item label drawn over the in-world loot icon. <see cref="World"/> is the
/// dropped item's world position (projected via the camera matrix, like HP bars). <see cref="Name"/> is
/// the resolved unique name (from the art→price map — shown even for UNIDENTIFIED items), <see cref="Value"/>
/// the formatted price, and <see cref="Highlight"/> whether it's above the configured value threshold
/// (→ border). Built at world rate in RadarApp; the renderer only projects + draws.</summary>
/// <summary><see cref="ShowName"/> = draw the resolved item NAME above the value (with a backing panel) —
/// used for UNIDENTIFIED uniques, whose name the game hides. When false (identified uniques, runes,
/// essences, currency…) only the value is drawn in a compact chip. <see cref="Highlight"/> adds a border.</summary>
public readonly record struct ItemLabel(Vector3 World, string Name, string Value, bool Highlight, bool ShowName);

/// <summary>One atlas node to highlight. <see cref="X"/>/<see cref="Y"/> are the node's canvas-space
/// RelativePos; the renderer projects them to screen via the atlas transform (scale + offset).</summary>
/// <summary><see cref="Element"/> is the node's UiElement address; the render thread re-reads its
/// RelativePos into <see cref="X"/>/<see cref="Y"/> every frame so rings track atlas pan smoothly (the
/// X/Y published by the world walk are the last-known fallback). 0 = no live element.</summary>
/// <summary><see cref="ContentIcons"/> are resolved content-icon asset basenames (e.g.
/// "AtlasIconContentBreach") drawn in a row above the node (#5); null/empty = no icons. <see cref="Visible"/>
/// is the node's live in-game visibility — icons are suppressed on visible nodes (the game draws its own
/// there) and shown on fogged/off-screen ones.</summary>
public readonly record struct AtlasMark(float X, float Y, bool Selected, bool HasContent, bool Visited, bool Unlocked, int Biome, int IconType, string? Label = null, string? Color = null, bool Arrow = false, bool Nav = false, nint Element = 0, IReadOnlyList<string>? ContentIcons = null, bool Visible = false, string? FogLabel = null, bool Rumour = false, int Focus = 0, bool Star = false);
// Star = a highlighted player hideout: gold, the largest ring, a gold chip.
// Focus (AtlasNavNearestOnly): 0 = normal, 1 = a routed target, the nearest of its Nav rule (larger/brighter, route colour),
// 2 = another Nav target that is NOT routed (ring/arrow dimmed so the routed ones stand out).

/// <summary>One auto-route polyline from the player's current atlas node (or the accessible frontier) to a
/// tracked target tile. <see cref="Points"/> are canvas-space node centers (relPos), projected with the
/// same atlas transform as the marks; <see cref="Color"/> is the target rule's ring colour ("#RRGGBB" or
/// null → default); <see cref="Hops"/> is the number of map steps (drawn as a chip at the target).</summary>
public readonly record struct AtlasRouteInfo(IReadOnlyList<NumVec2> Points, string? Color, int Hops, IReadOnlyList<NumVec2>? Stops = null);

/// <summary>One Expedition logbook boat (atlas "region action button", kind Ocean) linked to the UNREVEALED
/// islands of its 16x16 grid block. <see cref="Anchor"/> = the boat's node, <see cref="Islands"/> = island node
/// centres (all canvas-space relPos, projected with the atlas transform). <see cref="Labels"/>[i] is the island's
/// rumour, or null when nothing should be drawn (no rumour, or the fog label already shows it).</summary>
public readonly record struct AtlasBoatInfo(NumVec2 Anchor, IReadOnlyList<NumVec2> Islands, IReadOnlyList<string?> Labels);

/// <summary>One priced reward row in the "Runeshape Combinations" panel. <see cref="X"/>/<see cref="Y"/>/
/// <see cref="W"/>/<see cref="H"/> are the reward row's SCREEN rect (already scaled, from Poe2Runeforge);
/// the renderer draws <see cref="Text"/> (e.g. "5.4 ex") in <see cref="Color"/> (packed 0xAARRGGBB) just
/// outside the row's right edge. Built at world rate in RadarApp; the renderer only positions + draws.</summary>
public readonly record struct RuneLabel(float X, float Y, float W, float H, string Text, uint Color);

/// <summary>A priced reward in the post-ritual TRIBUTE SHOP. <see cref="X"/>/<see cref="Y"/>/<see cref="W"/>/
/// <see cref="H"/> are the reward tile's SCREEN rect (already scaled, from <c>Poe2Live.ReadRitualRewards</c>);
/// the renderer draws <see cref="Text"/> (e.g. "12 ex") in <see cref="Color"/> (packed 0xAARRGGBB) on the
/// tile, with a border when <see cref="Highlight"/>. Built at world rate in RadarApp; the renderer positions
/// + draws. Drawn whenever the tribute shop is open.</summary>
public readonly record struct RitualLabel(float X, float Y, float W, float H, string Text, uint Color, bool Highlight);

/// <summary>A value chip drawn ON the game's own loot-tag UI element. <see cref="X"/>/<see cref="Y"/>/
/// <see cref="W"/>/<see cref="H"/> are the tag's live SCREEN rect (game-computed via
/// <c>Poe2Live.TryUiElementRect</c> → no world projection, no jitter, perfectly aligned); the renderer
/// draws <see cref="Value"/> just past the right edge, with a border when <see cref="Highlight"/>. The match
/// is made at world rate (the tag's text == the item name == the price key); the rect is re-read every
/// render frame so the chip tracks the tag as the player moves.</summary>
public readonly record struct LootTagLabel(float X, float Y, float W, float H, string Value, bool Highlight);

/// <summary>The hover price bar for the item under the cursor (inventory/stash/vendor). <see cref="X"/>..<see
/// cref="H"/> is the game tooltip's content box; the renderer draws a single-line styled bar aligned to its
/// width, just below its bottom edge (snapping above the top when near the screen bottom). <see cref="Text"/>
/// is the value (stacks include the "(N × unit)" breakdown). Border/emphasis when <see cref="Highlight"/>.</summary>
public readonly record struct HoverPriceLabel(float X, float Y, float W, float H, string Text, string Sub, bool Highlight);

/// <summary>One row of the Currency Exchange order-book ladder, aggregated at world rate in RadarApp.
/// <see cref="Ratio"/> is Get/Give for the row; <see cref="Stock"/> is its listed count; <see cref="CumStock"/>
/// is the running cumulative listed count down the ladder; <see cref="Recommended"/> marks the best (first)
/// row of its side (drawn highlighted). Carried in <see cref="RenderContext"/> so the renderer just draws it.</summary>
// One ladder tier: Ratio (normalized want-per-have), Stock/CumStock in SELL units (have-currency), and the
// tier order's raw integer Give/Get amounts (for "clean lot" whole-number listing suggestions).
public readonly record struct ExchangeRow(double Ratio, long Stock, long CumStock, bool Recommended, long Give = 0, long Get = 0);

/// <summary>One reward a runeshape monolith will offer (computed BEFORE the panel is opened, from the
/// device→station read + offline catalog). <see cref="Ex"/> is the priced full-stack value in Exalted
/// (0 = unpriced); <see cref="Runes"/> is the rune pattern (for tooltips/detail).</summary>
/// <remarks>Trade = priced from the official trade API (level-20 gem, median of the cheapest listings) instead of
/// poe.ninja; Pending = that trade lookup is queued/in flight (drawn as "…").</remarks>
public readonly record struct MonolithReward(string Name, int Count, double Ex, int Size, string Runes, bool Trade = false, bool Pending = false);

/// <summary>A runeshape monolith to mark on the map. <see cref="Grid"/> is the device's grid position
/// (projected like an entity dot / landmark); <see cref="Holes"/> is N (the slot count, drawn as a badge);
/// <see cref="BestEx"/>/<see cref="BestName"/> is its most valuable offered reward; <see cref="Color"/>
/// (packed 0xAARRGGBB) is the value tier. <see cref="Rewards"/> is the full priced offer set (panel +
/// dashboard), value-sorted. Built at world rate in RadarApp; the renderer projects + draws.</summary>
public sealed record MonolithMarker(
    NumVec2 Grid, int Holes, bool IsUnique, bool Collected, string AnchorName,
    double BestEx, string BestName, uint Color, IReadOnlyList<MonolithReward> Rewards, bool BestTrade = false,
    uint IdentColor = 0xFFFFFFFFu);

/// <summary>An essence crystal (rare monster imprisoned in an essence monolith). <see cref="Grid"/> is the crystal's
/// grid position; <see cref="Label"/> the compact essence list + value; <see cref="Color"/> the value tier
/// (packed 0xAARRGGBB); <see cref="RareGrids"/> the co-located imprisoned rare(s) to ring (may be empty).</summary>
public sealed record EssenceMarker(
    NumVec2 Grid, string Label, double TotalEx, uint Color, IReadOnlyList<NumVec2> RareGrids, IReadOnlyList<string> Essences);

/// <summary>Grand Expedition planner phase (auto-detected in RadarApp): <see cref="Preparation"/> = nothing placed yet
/// (reward choices / rerolls matter, route faded); <see cref="Placement"/> = ≥1 explosive placed, not detonated (route +
/// next point; remnant tags shrink to dots); <see cref="Detonated"/> = the chain went off (everything planner-related hidden).</summary>
public enum ExpeditionPhase { Preparation, Placement, Detonated }

/// <summary>What to do at a remnant: <see cref="Ok"/> (✔ the recommended reward is already the current one, or it's fixed),
/// <see cref="Change"/> (⚠ pick a better reward), <see cref="Reroll"/> (↻ Liquid Verisium worth it), <see cref="Ignore"/>
/// (not in the plan — nothing to decide).</summary>
public enum ExpeditionDecision { Ok, Change, Reroll, Ignore }

/// <summary>A Grand Expedition remnant as drawn by the planner. <see cref="Tag"/> = the one-line decision
/// ("#3 ✔ Opulent → Exalted x3", "#3 ⚠ choose: Divine x2", "#3 ↻ reroll"); <see cref="Details"/> = the full lines
/// (current / best reward + value, runes + tier, propagation, fixed / dup) shown only for the remnant nearest the player
/// or while the detail hold key is down. <see cref="Order"/> = 1-based activation order over the whole chain (0 = not in
/// plan); <see cref="Done"/> = already inside a placed explosion; <see cref="Missed"/> = a HIGH-VALUE remnant (best reward ≥
/// <c>HighValueDiv</c>) the plan does NOT cover — drawn red with its tag ("⚠ off route: Divine x2 (5.2 div)") in every phase.</summary>
public sealed record ExpeditionRemnantView(
    NumVec2 Grid, int Order, ExpeditionDecision Decision, string Tag, IReadOnlyList<string> Details, bool Done, bool Missed = false)
{
    /// <summary>What the player calls it by: a letter, because the numbers are the explosives. "!" = valuable and off the route.</summary>
    public string Letter => Missed ? "!" : LetterOf(Order);
    public static string LetterOf(int order) => order is > 0 and <= 26 ? ((char)('A' + order - 1)).ToString() : order > 0 ? order.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
}

/// <summary>One planned explosive still to place: its chain number (counting already-placed explosives, so it matches
/// the game's own count) and grid position.</summary>
public readonly record struct ExpeditionStepView(int Number, NumVec2 Grid);

/// <summary>Grand Expedition unearth-target kind. Chest kinds come from the chest marker's MinimapIcons.dat id
/// (RewardChestCurrencyRare, RewardChestUnique, …; ✓ live 2026-12-19); an ordinary marker has no icon row.</summary>
public enum ExpeditionTargetKind { Marker, Relic, CurrencyRare, Unique, Maps, Runes, Currency, Generic }

public static class ExpeditionTargetKindExt
{
    public static bool IsChest(this ExpeditionTargetKind k) => k is not (ExpeditionTargetKind.Marker or ExpeditionTargetKind.Relic);

    public static string Label(this ExpeditionTargetKind k) => k switch
    {
        ExpeditionTargetKind.CurrencyRare => "Currency (rare)",
        ExpeditionTargetKind.Unique => "Unique",
        ExpeditionTargetKind.Maps => "Maps",
        ExpeditionTargetKind.Runes => "Runes",
        ExpeditionTargetKind.Currency => "Currency",
        ExpeditionTargetKind.Generic => "Chest",
        ExpeditionTargetKind.Relic => "Relic",
        _ => "Marker",
    };
}

/// <summary>A reward chest as drawn by the planner. <see cref="State"/>: 0 = not covered by the plan, 1 = covered by a
/// planned explosive, 2 = already inside a placed explosion.</summary>
public readonly record struct ExpeditionChestView(NumVec2 Grid, ExpeditionTargetKind Kind, int State);

/// <summary>The planner bundle for the renderer (world-space, grid). <see cref="Start"/> is the chain origin (last placed
/// explosive, or the detonator); <see cref="Steps"/> the planned explosives still to place (Steps[0] = the NEXT one);
/// <see cref="Chests"/> the reward chests by type (drawn when <see cref="ShowChests"/>; ordinary markers are never drawn).
/// Panel: <see cref="Header"/> (top line), <see cref="ActionLines"/> (remnants needing action, compact view) and
/// <see cref="FullLines"/> (full list — overlay when <see cref="FullList"/>, always on the dashboard).
/// <see cref="NextCircles"/> = how many of the next steps get a blast circle; <see cref="DetailMaxDist"/> = grid distance
/// within which the nearest remnant shows its details; <see cref="ShowOnGround"/> = minimal layer (route, next point,
/// rare chests) on the ground when the large map is closed.</summary>
public sealed record ExpeditionPlanView(
    ExpeditionPhase Phase, NumVec2 Detonator, NumVec2 Start, IReadOnlyList<ExpeditionStepView> Steps,
    IReadOnlyList<ExpeditionRemnantView> Remnants, IReadOnlyList<ExpeditionChestView> Chests, float Radius,
    string Header, IReadOnlyList<string> ActionLines, IReadOnlyList<string> FullLines,
    bool ShowPanel, bool FullList, bool ShowChests, bool ShowOnGround, int NextCircles, float DetailMaxDist, bool Grand = true)
{
    /// <summary>The way over walkable ground from the last explosive (or the detonator) to the next spot, for the arrows.</summary>
    public IReadOnlyList<NumVec2> Way { get; init; } = [];
    /// <summary>An island of the Grand Expedition, or the small one inside a map.</summary>
    public string Title => Grand ? "Grand Expedition" : "Expedition";
    public static string PhaseName(ExpeditionPhase p) => p switch
    {
        ExpeditionPhase.Preparation => "Preparation",
        ExpeditionPhase.Placement => "Placement",
        _ => "Detonated",
    };
}

/// <summary>What the PoE2 renderer needs each frame. Built fresh by <see cref="RadarApp"/>.</summary>
public sealed record RenderContext(
    bool InGame,
    bool Active,            // PoE2 is the foreground window — draw nothing when false
    int WindowWidth,
    int WindowHeight,
    // Empty pixels at each side of the game's interface in a very wide window: where its HUD starts.
    float UiMargin,
    NumVec2 PlayerGrid,
    // Live (render-rate) player world position incl. Z; anchors the world-ground guidance line at the
    // player's feet. Null when unavailable (not in game / read failed). NOT from the entity list (the
    // local player is filtered out of that), so it's correct even when alive/dead state changes.
    Vector3? PlayerWorld,
    Poe2Live.MapUi Map,
    IReadOnlyList<Poe2Live.EntityDot> Entities,
    IReadOnlyList<Poe2Live.Landmark> Landmarks,
    uint AreaHash,
    Poe2Live.TerrainData? Terrain,
    // Live projection calibration (adjustable at runtime).
    float ScaleMul,
    float OffsetX,
    float OffsetY,
    // Player pools.
    float HpPct,
    float ManaPct,
    float EsPct,
    // Area / character HUD.
    string AreaCode,
    int CharLevel,
    // WorldToScreen matrix (16 floats, row-major) for world-space nameplates; null if unavailable.
    float[]? CameraMatrix,
    // ── Phase 1 features (all gated by their settings flag below). ──
    // Feature flags mirrored from RadarSettings.
    bool HideJunk,
    bool ShowPath,
    bool UseCuratedLandmarks,
    // Radar display toggles.
    bool ShowMonsters,
    bool ShowTerrain,
    bool ShowPlayerBlip,
    // Monster HP-bar (nameplate) toggles by rarity.
    bool HpBarNormal,
    bool HpBarMagic,
    bool HpBarRare,
    bool HpBarUnique,
    // Smoothed guidance route per selected target, each carrying its selection-order color slot.
    IReadOnlyList<SelectedPath> SelectedPaths,
    // Legend rows (one per unified navigation target) for the HUD panel; never null. Each row already
    // carries its own IsSelected/ColorSlot (built at world rate), so the renderer never needs a predicate.
    IReadOnlyList<LegendEntry> Legend,
    // ── Collapsible "POE2Overlay" navigation-menu widget (always drawn when Active+InGame). ──
    bool NavMenuExpanded,         // dropdown open?
    string NavMenuCorner,         // pinned corner: TopLeft/TopRight/BottomLeft/BottomRight
    // ── User-tweakable icon style table + HP-bar geometry (mirrored from RadarSettings). ──
    RadarStyles Styles,
    HpBarSettings HpBars,
    // Monster HP bars: style decided at world rate, position/HP refreshed live each render frame so bars
    // track moving mobs smoothly. Null/empty → none. Replaces the old per-frame resolve over all entities.
    IReadOnlyList<HpBarTarget>? HpBarTargets,
    // Walkable-terrain bitmap colors/transparency (mirrored from RadarSettings).
    TerrainSettings TerrainStyle,
    // Priced ground-item labels (unique drops) to draw over their in-world loot icons. Null/empty → none.
    IReadOnlyList<ItemLabel>? ItemLabels = null,
    // ── Unified display-rule engine (Phase 1). Resolves an entity to the first matching display rule
    // (or null → not drawn); the rule says hide or how to draw (shape/color/size/label). Replaces the
    // watched/mechanic/category dot decision in DrawMap. Null only if not wired (defensive). ──
    Func<Poe2Live.EntityDot, Web.DisplayRule?>? Resolve = null,
    // Tile-landmark styling resolver (Phase 2b): given a tile path, the matching "Tile"-category rule
    // (styling pass) or null. Lets a rule restyle/hide a surfaced landmark; null → default Landmark style.
    Func<string, Web.DisplayRule?>? ResolveTile = null,
    // Always mark alive hostile rare/unique monsters (fallback icon when no rule draws them + rarity ring).
    // Mirrors RadarSettings.AlwaysMarkRareUnique.
    bool MarkRareUnique = true,
    // Remembered rares/uniques, breaches and rare chests that left the network bubble (Core SeenMemory): last-known dots,
    // drawn as a dimmed outline under the live entity markers. Null/empty when off.
    IReadOnlyList<Poe2Live.EntityDot>? Remembered = null,
    // ── Atlas overlay (takes precedence over the minimap/radar when the Atlas screen is open). ──
    bool AtlasOpen = false,                       // the Atlas screen is open → draw atlas highlights + route, suppress radar
    IReadOnlyList<AtlasMark>? AtlasNodes = null,   // tracked/arrowed nodes to highlight (canvas-space coords)
    // Atlas canvas→screen homography coefficients (h0..h7; h8=1). Shear/persp 0 ⇒ plain affine.
    float AtlasScale = 0.5f,   // h0
    float AtlasScaleY = 0.5f,  // h4
    float AtlasOffX = 0f,      // h2
    float AtlasOffY = 0f,      // h5
    float AtlasShearX = 0f,    // h1
    float AtlasShearY = 0f,    // h3
    float AtlasPersX = 0f,     // h6
    float AtlasPersY = 0f,     // h7
    // Atlas route (F10 workflow): START/END tiles in canvas-space (relPos), and the graph path between them.
    // Projected with the same atlas homography as the marks. Start/End draw as markers even before a path
    // exists; AtlasRoute (≥2 pts) is the graph polyline, else the renderer draws a straight START→END line.
    NumVec2? AtlasStart = null,
    NumVec2? AtlasEnd = null,
    IReadOnlyList<NumVec2>? AtlasRoute = null,
    // Auto-routing (improvement 1): the player's CURRENT atlas node (canvas-space relPos, drawn as a
    // "you are here" marker) and one route per tracked target from there/the accessible frontier. Both
    // projected with the atlas homography. Null/empty when auto-routing is off or no current node is known.
    NumVec2? AtlasCurrent = null,
    IReadOnlyList<AtlasRouteInfo>? AtlasAutoRoutes = null,
    // Expedition boat -> unrevealed island links (AtlasShowBoatLinks). Null when off / atlas closed.
    IReadOnlyList<AtlasBoatInfo>? AtlasBoats = null,
    // Draw a biome-coloured border around tracked atlas labels (improvement 2). Mirrored from settings.
    bool AtlasBiomeBorder = true,
    // On-node content icons (#5): master toggle + icon height (px). Icons themselves are carried per-mark
    // in AtlasMark.ContentIcons; the renderer looks each basename up in its AtlasIconCache.
    bool AtlasContentIcons = true,
    float AtlasContentIconSize = 26f,
    // Fog labels: small map-name (+ headline) text on fogged nodes (AtlasMark.FogLabel). Mirrors settings.
    bool AtlasFogLabels = true,
    // Route chevron spacing (#4): gap between directional arrowheads along a route, ×chevron size.
    float AtlasRouteArrowSpacing = 8f,
    // DEBUG: draw every node's coverage ring (mirrors RadarSettings.AtlasDrawAll). When false, only
    // tracked/nav/arrow nodes get a ring; untracked fogged nodes draw their content icons alone.
    bool AtlasDrawAll = false,
    // Priced "Runeshape Combinations" reward labels (screen-space; drawn whenever the panel is open).
    IReadOnlyList<RuneLabel>? RuneLabels = null,
    // Priced ritual tribute-shop reward labels (screen-space; drawn whenever the shop is open).
    IReadOnlyList<RitualLabel>? RitualRewards = null,
    RitualGuideView? RitualGuide = null,   // what to click now in the Favours window
    // Value chips drawn ON the game's own loot tags (screen-space rects, re-read live each frame). Covers
    // items the game already names; unidentified uniques use the world-projected ItemLabels instead.
    IReadOnlyList<LootTagLabel>? LootTags = null,
    // Where the mouse is, only when ground prices show on hover (GroundItemSettings.OnlyOnHover); null = every price shows.
    (float X, float Y)? GroundCursor = null,
    // Hover price chip for the item under the cursor (inventory/stash/vendor). Null → nothing hovered.
    HoverPriceLabel? HoverPrice = null,
    MapItemsView? MapItems = null,         // the waystones and tablets on screen (stash, inventory), rated
    // Runeshape monoliths to mark on the map (value-coloured icon + N badge + value/reward label) and
    // list in the nearby-monolith panel. World-space (grid). Null/empty → none.
    IReadOnlyList<MonolithMarker>? Monoliths = null,
    bool ShowMonolithPanel = true,
    // When true the monolith panel is shrunk to just its clickable title bar (toggled by clicking the header).
    bool MonolithPanelCollapsed = false,
    // Essence crystals (imprisoned rare + held essences) to mark on the map. World-space (grid).
    IReadOnlyList<EssenceMarker>? Essences = null,
    // Grand Expedition route plan (planned explosives, radius circles, remnant labels + order panel). Null → none.
    ExpeditionPlanView? ExpeditionPlan = null,
    // The planner's "details" hold key is down → every remnant shows its full details (not just the nearest one).
    bool ExpeditionDetail = false,
    // ── Currency Exchange (Kalguur market) order-book depth panel (screen-space, top-right). Only populated
    //    when the exchange panel is open; Offered/Wanted are the aggregated ladders, Summary the one-line
    //    best-ratio/spread header. Mirrors the RuneLabels/Monoliths render-input pattern. ──
    bool ExchangeOpen = false,
    IReadOnlyList<ExchangeRow>? ExchangeOffered = null,
    IReadOnlyList<ExchangeRow>? ExchangeWanted = null,
    string? ExchangeSummary = null,
    int ExchangeHaveQty = 0,           // the "I Have" quantity the user is selling (0 = blank/unknown)
    string? ExchangeFillNote = null,   // the recommended-sale-ratio headline for that quantity
    Box ExchangePanel = default,       // the exchange window's screen rect (empty = default corner)
    IReadOnlyList<Box>? GameWindows = null,   // the game's open windows (inventory, stash, …): panels keep off them
    Box? HoveredItem = null,           // slot of the item under the mouse: whatever is where its tooltip opens steps aside
    bool ExchangeCollapsed = false,    // card shrunk to a small "expand" tab
    // Temple Console guide (screen-space; only while the console is open). Covers the whole screen, so the map layers stay off.
    TempleGuideView? Temple = null,
    // Exalted value + name of the item → text in the chosen price unit (PriceBook.Format).
    Func<double, string?, string>? PriceText = null,
    // Master "Overlay visible" switch OFF (RadarSettings.OverlayEnabled): draw nothing but the toast.
    bool OverlayHidden = false,
    // Draw the A* guidance routes to the selected nav targets (RadarSettings.ShowNavPaths).
    bool ShowNavPaths = true,
    // Map markers: the game's own icons (RadarSettings.GameIcons), their scale, and rule texts next to them.
    bool GameIcons = true,
    float GameIconScale = 1f,
    float MapOpacity = 1f,
    bool MapClearCenter = false,
    GameScreen Screen = GameScreen.None,   // what of the game covers the world
    bool ShowIconLabels = true,
    // Brief on-screen notice (e.g. "Price unit: Divine" after the unit hotkey); null = none.
    string? Toast = null,
    // Menu animation (NavMenuMotion): 0 = only the mark, 1 = header bar; then 1 = list fully down.
    float NavOpen = 0f,
    float NavDrop = 0f);

/// <summary>None: the world. Window: one beside it, with the mouse (inventory, stash). Full: a screen that took its place (any window with a
/// controller, the pause menu).</summary>
public enum GameScreen { None, Window, Full }
