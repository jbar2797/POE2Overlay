using System.Linq;
using System.Runtime.InteropServices;
using NumVec2 = System.Numerics.Vector2;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;
using POE2Overlay.App.Config;
using POE2Overlay.App.Native;
using POE2Overlay.App.Navigation;
using POE2Overlay.App.Web;

namespace POE2Overlay.App;

/// <summary>
/// Drives the PoE2 radar: per-tick resolve chain → read player/entities/terrain/map → render.
/// Read-only. Render rate is configurable (RadarSettings.FpsCap, default 60 Hz; player blip tracks
/// live); the heavier entity/terrain walk runs at ~30 Hz. Projection scale/offset are tweakable live
/// via hotkeys for calibration.
/// </summary>
public sealed partial class RadarApp : IDisposable
{
    private const int WorldHz = 30;

    private readonly ProcessHandle _process;
    // Three INDEPENDENT reader stacks over the one shared ProcessHandle (ReadProcessMemory is itself
    // concurrency-safe; the per-instance buffers + caches in MemoryReader/Poe2Live are NOT). Each thread
    // owns its own so nothing mutable is shared: _live = world thread (entity/terrain/landmark walk),
    // _liveRender = render thread (player/vitals/camera/map + HP-bar live reads), _liveApi = HTTP thread
    // (tile-path scans). _atlas is internally locked, so it's shared across all three.
    private readonly MemoryReader _reader;        // world thread
    private readonly Poe2Live _live;              // world thread
    private readonly MemoryReader _readerRender;  // render thread
    private readonly Poe2Live _liveRender;        // render thread
    private readonly MemoryReader _readerApi;     // HTTP/API thread
    private readonly Poe2Live _liveApi;           // HTTP/API thread
    private readonly Poe2Atlas _atlas;
    private readonly Poe2Runeforge _runeforge;    // world thread (reads the rune-crafting reward panel)
    private readonly Poe2CurrencyExchange _exchange; // world thread (reads the currency-exchange order book)
    private readonly OverlayWindow _window;
    private readonly OverlayRenderer _renderer;
    private readonly ApiServer _api;
    private readonly RadarSettings _settings;
    private readonly HiddenEntities _hidden;
    private readonly WatchedEntities _watched;
    private readonly LandmarkPatterns _landmarkPatterns;
    private readonly DisplayRules _displayRules;
    // Cached delegates for the per-frame RenderContext, so we don't allocate a method-group delegate +
    // closure every render frame. Bound once after _displayRules is constructed.
    private Func<Poe2Live.EntityDot, DisplayRule?>? _resolveEntity;
    private Func<string, DisplayRule?>? _resolveTileDraw;
    private readonly LandmarkStore _landmarkStore;
    private readonly ModCatalog _modCatalog;
    private readonly Pricing.PriceBook _priceBook;
    private readonly Pricing.TradeGemPricer _tradeGems;   // level-20 gem prices via the official trade API (throttled background queue)
    private int _landmarkGen;
    private int _displayRulesGen;
    private int _landmarkStoreGen;
    private int _appliedClusterGap;
    private bool _appliedMapBoss = true;
    private string _appliedLeague = "";
    private nint _areaInstanceForApi;   // current AreaInstance, for the /api/tiles tile-path lookup
    private nint _inGameStateForApi;    // current InGameState, for the /api/atlas node read
    private volatile RadarState _state = RadarState.Empty;

    // ── Atlas overlay: live node highlights (takes precedence over the radar when the atlas is open). ──
    // The render-consumed outputs (open flag + marks + route) are published as ONE immutable record the
    // world thread swaps atomically and the render thread reads lock-free — same lock-free-snapshot idiom
    // as _world / _state below.
    // A route/marker point: the node's UiElement (so the render thread re-reads live RelativePos per frame →
    // smooth pan) PLUS the world-walk's baked position as a fallback when that read is rejected (stale/freed
    // element scrolled off-screen, or garbage) — without the fallback those bad reads streaked lines.
    private readonly record struct AtlasPoint(nint El, float Bx, float By);
    // Hops < 0 = a side leg of the next spec's route (no number). Stops = the maps to finish first, in order.
    private sealed record AtlasAutoSpec(IReadOnlyList<AtlasPoint> Points, string? Color, int Hops, IReadOnlyList<AtlasPoint>? Stops = null);
    // Expedition boat -> unrevealed islands of its 16x16 block; Labels[i] = rumour or null (fog label already shows it).
    private sealed record AtlasBoatSpec(AtlasPoint Anchor, IReadOnlyList<AtlasPoint> Islands, IReadOnlyList<string?> Labels);
    private sealed record AtlasRender(bool Open, IReadOnlyList<AtlasMark> Marks, AtlasPoint? Start, AtlasPoint? End, IReadOnlyList<AtlasPoint>? Route, AtlasPoint? Current, IReadOnlyList<AtlasAutoSpec> AutoRoutes, IReadOnlyList<AtlasBoatSpec> Boats)
    {
        public static readonly AtlasRender Closed = new(false, Array.Empty<AtlasMark>(), null, null, null, null, Array.Empty<AtlasAutoSpec>(), Array.Empty<AtlasBoatSpec>());
        public static readonly AtlasRender OpenWithoutNodes = Closed with { Open = true };
    }
    private readonly List<Poe2Atlas.AtlasBoatButton> _atlasButtons = new();   // world-thread scratch: region buttons from the canvas walk
    private volatile AtlasRender _atlasRender = AtlasRender.Closed;
    // Render-thread glitch filter for boat-link endpoints: off-screen atlas nodes' RelativePos is briefly
    // overwritten with a wrong value for a few ms (seen live: a node reads its true pos, then one sample of a
    // pos hundreds of px away, then the true pos again), which made long boat lines flicker near the screen
    // edges. Each point is predicted as lastAccepted + this frame's common pan delta (median over all boat
    // points, so a glitch can't skew it); a read far from the prediction is rejected unless it persists.
    private readonly Dictionary<nint, (NumVec2 Pos, int Rejects)> _boatPosFilter = new();
    private readonly List<(nint El, NumVec2 Raw, bool Ok)> _boatRaw = new();
    private readonly List<AtlasMark> _atlasMarkFrame = new();   // render-thread scratch: marks with per-frame-fresh relPos

    // ── Runeforge ("Runeshape Combinations") priced-reward labels: same lock-free published-record idiom.
    //    Built on the world thread (panel read + price lookup), read by the render thread. ──
    private sealed record RuneRender(bool Open, IReadOnlyList<RuneLabel> Labels)
    {
        public static readonly RuneRender Closed = new(false, Array.Empty<RuneLabel>());
    }
    private volatile RuneRender _runeRender = RuneRender.Closed;

    // ── Currency Exchange (Kalguur market) order-book depth: same lock-free published-record idiom as
    //    Runeforge. Built on the world thread (panel read + ladder aggregation), read by the render thread.
    //    ExchangeRow is defined in RenderContext.cs so the ctx can carry it directly. ──
    private sealed record ExchangeRender(bool Open, IReadOnlyList<ExchangeRow> Offered, IReadOnlyList<ExchangeRow> Wanted,
        string Summary, int HaveQty, string FillNote, Box Panel, bool Collapsed)
    {
        public static readonly ExchangeRender Closed = new(false, Array.Empty<ExchangeRow>(), Array.Empty<ExchangeRow>(), "", 0, "", default, false);
    }
    private volatile ExchangeRender _exchangeRender = ExchangeRender.Closed;

    // ── Ritual tribute-shop priced-reward labels: same lock-free published-record idiom. Built on the world
    //    thread (read the 5 reward tiles' item entities + price each), drawn by the render thread on each tile.
    private sealed record RitualRender(bool Open, IReadOnlyList<RitualLabel> Labels, IReadOnlyList<Poe2Live.RitualReward> Tiles, RitualGuideView? Guide)
    {
        public static readonly RitualRender Closed = new(false, Array.Empty<RitualLabel>(), Array.Empty<Poe2Live.RitualReward>(), null);
    }
    private volatile RitualRender _ritualRender = RitualRender.Closed;

    // ── Loot-tag value chips: the WORLD thread scans the visible UI tree for tag text, matches each to a
    //    priced item by name, and publishes a spec per match (the tag's UiElement address + value). The
    //    RENDER thread re-reads each element's LIVE screen rect (game-computed → smooth) and draws on it.
    //    Same lock-free published-record idiom as the runeforge/HP-bar pipelines. ──
    private readonly record struct LootTagSpec(nint El, string TagText, string Value, bool Highlight);
    private sealed record LootTagRender(IReadOnlyList<LootTagSpec> Specs)
    {
        public static readonly LootTagRender Empty = new(Array.Empty<LootTagSpec>());
    }
    private volatile LootTagRender _lootTags = LootTagRender.Empty;
    private DateTime _nextLootScanUtc = DateTime.MinValue;        // world-thread scan throttle
    private const int LootScanThrottleMs = 200;                  // re-scan the UI tree ~5×/s (cheap, pruned)
    private readonly GroundHover _groundHover = new();
    // The mouse points at nothing in controller mode, so what depends on it falls back to always showing. World thread writes, render reads.
    private volatile bool _controllerMode;
    private bool PriceOnHoverOnly => _settings.GroundItems.OnlyOnHover && !_controllerMode;
    private readonly List<LootTagLabel> _lootTagFrame = new();   // render-thread scratch (rebuilt per frame)

    // ── Hover price: the item under the cursor in an item UI (inventory/stash/vendor). Scanned at world
    //    rate (cursor-in-rect walk → +0x4F8 item → price + the item SLOT rect), published as a spec the
    //    render thread draws as a value chip anchored to the item icon. Stacks get two lines: the stack
    //    TOTAL (Text) and the per-unit breakdown (Sub); Sub is empty for singles. ──
    private readonly record struct HoverPriceSpec(float BoxX, float BoxY, float BoxW, float BoxH,
        string Text, string Sub, bool Highlight);
    private sealed record HoverPriceRender(HoverPriceSpec Spec);  // reference wrapper (nullable struct can't be volatile)
    private volatile HoverPriceRender? _hoverPrice;               // null = nothing priced under the cursor
    private sealed record HoveredSlot(Box Slot);
    private volatile HoveredSlot? _hoveredItem;                  // any item under the cursor, priced or not: its tooltip is open
    private volatile Box[] _gameWindows = [];                    // the game's open windows: the panels keep off them
    private long _nextWindowScan;
    private nint _windowRoot;
    private HashSet<nint> _alwaysThere = new();
    private DateTime _nextHoverScanUtc = DateTime.MinValue;
    private const int HoverScanThrottleMs = 120;                 // ~8×/s (pruned visible-tree walk)
    private HoverPriceLabel? _hoverFrame;                        // render-thread scratch (this frame's bar, if any)

    // ── Runeshape monoliths (priced offered rewards, read off the in-world device — works area-wide,
    //    before the panel is opened). World-space markers; published per area-hash for the zone-load guard. ──
    private readonly RuneMonolithCatalog _monoCatalog = RuneMonolithCatalog.Instance;
    private sealed record MonolithRender(uint AreaHash, IReadOnlyList<MonolithMarker> Markers)
    {
        public static readonly MonolithRender Empty = new(0, Array.Empty<MonolithMarker>());
    }
    private volatile MonolithRender _monoRender = MonolithRender.Empty;

    private sealed record EssenceRender(uint AreaHash, IReadOnlyList<EssenceMarker> Markers)
    {
        public static readonly EssenceRender Empty = new(0, Array.Empty<EssenceMarker>());
    }
    private volatile EssenceRender _essRender = EssenceRender.Empty;
    private long _essNextMs;

    private readonly object _atlasLock = new();
    private readonly HashSet<nint> _atlasSel = new();   // selected node element addresses (from the dashboard)
    private DateTime _nextInspectAt = DateTime.MinValue; // F10 hotkey debounce (render thread)
    // F10 route workflow (manual, no memory-marker dependency): 1st F10 sets START tile, 2nd sets END tile
    // (and routes between them through the connection graph), 3rd resets. Stored by GRID coord so they
    // survive pan/zoom and the tiles going off-screen. Written by F10 (render thread), read by UpdateAtlas
    // (world thread) — guarded by _atlasLock (nullable int-tuples aren't torn-read-safe).
    private (int X, int Y)? _atlasStartGrid;
    private (int X, int Y)? _atlasGoalGrid;
    private DateTime _atlasGoodAt = DateTime.MinValue; // last tick we read nodes — debounces transient misses (world)
    private long _lastAtlasSig;          // view+inputs signature — when unchanged, marks/route stay frozen (no arrow jitter)
    private bool _builtAtlasOnce;        // marks built at least once this atlas session (world)
    // Live atlas zoom (= canvas/node scale @ +0x130; 0.85 max-out … larger zoomed in). relPos is read
    // live (pan baked in) and the projection scales by this zoom, so rings track pan AND zoom.
    private volatile float _atlasZoom = 0.85f;
    private readonly Updater _updater;
    private readonly bool _justUpdated;                    // this run is the first of a version the radar installed itself
    private static readonly TimeSpan UpdateEvery = TimeSpan.FromMinutes(30);
    // Atlas projection is derived live from the game window height (UIscale = winH/1600 × live zoom) in
    // AtlasProjection — resolution-correct, no calibration. (The 1080p reference: scale = (1080/1600)×0.85
    // ≈ 0.574 at max zoom-out, offset 0.)

    /// <summary>Directory holding the user config files (shared with <see cref="RadarSettings"/>).</summary>
    private static string ConfigDir => RadarSettings.ConfigDirectory;

    // ── World-thread working fields (written ONLY by the world tick; never read by the render thread —
    //    the render thread reads the published _world snapshot instead). ──
    private Thread? _worldThread;                           // the ~30 Hz background world loop (self-paced)
    private List<Poe2Live.EntityDot> _entities = new();     // world only
    // Monster HP-bar pipeline: the SPEC (style + which mobs get a bar + their component addresses) is
    // rebuilt at WORLD rate; _hpFrame (live position + HP) is rebuilt every RENDER frame from cheap per-mob
    // reads (via the spec's captured addresses) so bars track moving monsters smoothly without re-walking.
    private readonly record struct HpBarSpec(nint Entity, nint Render, nint Life, float Width, uint Fill, float BorderWidth, uint Border);
    private readonly List<HpBarTarget> _hpFrame = new();   // render-thread scratch (rebuilt per frame)
    // Ground-item label SPEC (world rate): the priced facts + the item's Render component address. Its
    // live world position is re-read every RENDER frame into _itemFrame so the label tracks smoothly
    // (dropped items bob, so a 30 Hz-sampled position aliases/jitters when projected at render rate —
    // same reason HP bars re-read per frame).
    private readonly record struct ItemLabelSpec(nint Render, string Name, string Value, bool Highlight, bool ShowName);
    private readonly List<ItemLabel> _itemFrame = new();   // render-thread scratch (rebuilt per frame)
    private IReadOnlyList<Poe2Live.Landmark> _landmarks = Array.Empty<Poe2Live.Landmark>(); // world only
    private Poe2Live.TerrainData? _terrain;                 // world only
    private long _terrainCheckAt;                           // world only: next walkable-grid change poll (Stopwatch ticks)
    private int _bossRescans;                               // world only: per-area "Map Boss" landmark re-scan budget
    // Per-area memory of rares/uniques, breaches and rare chests (RememberRareUnique, RememberFinds). World only.
    private readonly SeenMemory _seen = new();
    private readonly Diagnostics.StepGuard _steps;                  // world only: one failing feature must not freeze the map
    private IReadOnlyList<Poe2Live.EntityDot> _asleep = Array.Empty<Poe2Live.EntityDot>();   // breaches/chests the game has not switched on
    private long _asleepAt;                                 // next read of that list (Stopwatch ticks): it is long and nothing in it moves
    // What it remembers that is NOT in this tick's entity list (published in the snapshot; world only).
    private IReadOnlyList<Poe2Live.EntityDot> _remembered = Array.Empty<Poe2Live.EntityDot>();
    private int _charLevel;                                 // world only (published in the snapshot)
    private nint _lastAreaInstance;                         // world only: terrain-cache invalidation + atlas anchor

    // ── Published lock-free snapshot: the world tick swaps this whole immutable record; the render thread
    //    reads it once per frame. Same idiom as _state / _atlasRender. ──
    private sealed record WorldSnapshot(
        bool InGame, uint AreaHash, int AreaLevel, string AreaCode, int CharLevel,
        IReadOnlyList<Poe2Live.EntityDot> Entities,
        IReadOnlyList<Poe2Live.Landmark> Landmarks,
        Poe2Live.TerrainData? Terrain,
        IReadOnlyList<HpBarSpec> HpSpecs,
        IReadOnlyList<ItemLabelSpec> ItemLabels,
        IReadOnlyList<SelectedPath> SelectedPaths,
        IReadOnlyList<LegendEntry> Legend,
        IReadOnlyList<string> SelectedSnapshot,
        IReadOnlyList<Poe2Live.EntityDot> Remembered)
    {
        public static readonly WorldSnapshot Empty = new(
            false, 0, 0, "", 0, Array.Empty<Poe2Live.EntityDot>(), Array.Empty<Poe2Live.Landmark>(), null,
            Array.Empty<HpBarSpec>(), Array.Empty<ItemLabelSpec>(), Array.Empty<SelectedPath>(),
            Array.Empty<LegendEntry>(), Array.Empty<string>(), Array.Empty<Poe2Live.EntityDot>());
    }
    private volatile WorldSnapshot _world = WorldSnapshot.Empty;
    private NumVec2 _worldPlayer;          // the world tick's current player grid (for off-thread replans)
    private volatile float _worldMs, _renderMs;  // last world-pass / render-frame durations (ms) — /state timers
    private volatile float _fps;                  // measured render FPS (effective, over a rolling window) — /state
    private int _autoHz = 144;                     // detected refresh of the monitor the game is on (FpsCap=0 → auto; 144 = pre-detection fallback)
    private bool _autoHzLogged;                     // log the first successful detection (proves it read the monitor, not the fallback)
    private DateTime _nextHzCheckUtc = DateTime.MinValue;

    private uint _areaHash;        // render thread: live area hash (RadarState + zone-load draw gate)
    private nint _gameHwnd;
    private volatile float _uiMargin;   // empty pixels at each side of the game's interface (UiLayout); read every frame
    private volatile bool _shutdown;

    private DateTime _nextPathKeyAt = DateTime.MinValue;
    private DateTime _nextBrowserAt = DateTime.MinValue;
    private DateTime _nextUnitKeyAt = DateTime.MinValue;   // price-unit cycle hotkey debounce (render thread)
    private readonly HashSet<string> _toggleKeysHeld = new(); // user toggle hotkeys currently held (edge detect, render thread)
    private DateTime _nextFeatureToggleAt = DateTime.MinValue; // min gap between user toggle-hotkey flips
    private string? _toastText;                            // brief on-screen notice (render thread), e.g. "Prices: Divine"
    private DateTime _toastUntilUtc = DateTime.MinValue;
    private float _hpPct = 100f, _manaPct = 100f, _esPct = 100f;
    private string _charName = "";   // render thread (RadarState.CharName); area code comes from the snapshot
    private nint _charNameFor;   // local-player ptr the cached _charName was read for (re-read only on change)
    private float[]? _cameraMatrix;

    // Render inputs rebuilt at world rate (30 Hz), not per render frame: they only change with the
    // selection / nav-target list. _overlayHadContent gates the present so we skip the (resolution-
    // proportional) UpdateLayeredWindow blit while PoE2 isn't foreground — but still push ONE blank
    // frame on focus-loss so a stale overlay never lingers over other apps.
    private List<string> _selectedSnapshot = new();
    private IReadOnlyList<LegendEntry> _legend = Array.Empty<LegendEntry>();
    private bool _overlayHadContent;

    // ── Phase 1: exploration fog + draw-only path guidance (all gated by RadarSettings flags). ──
    // Unified navigation targets: a single list built each world tick from BOTH terrain-tile
    // landmarks AND entity POIs (bosses, expedition, waypoints…), each addressed by a STABLE STRING
    // id ("t:<path>" / "e:<entityId>"). Multi-select: each selected target draws its OWN full A*
    // route in its OWN color (by selection-order slot). F5 adds the nearest not-yet-selected target;
    // F7 clears the whole selection; clicking a legend row toggles that target. Selection is capped
    // at the palette size so colors stay distinct (and per-tick planning stays bounded). On a zone
    // change the selection is cleared, then the persistent auto-nav patterns re-select matching
    // targets in the new zone.
    private const int AddNearestVk = 0x74; // F5 (F6 is the regex menu; F8 is the game's own screenshot key)
    private const int ClearPathsVk = 0x76; // F7
    private const int MaxSelectedTargets = 8; // == Skin.Routes.Length
    // Background A* replanner (single reused PathPlanner on a worker thread) + one RouteTracker per
    // selected id. The tick thread does only CHEAP per-tick maintenance (cursor advance) and rebuilds
    // _selectedPaths from the trackers; the worker owns all A*. See BackgroundReplanner / RouteTracker.
    private readonly BackgroundReplanner _replanner = new();
    private readonly Dictionary<string, RouteTracker> _trackers = new(); // one per selected id; OWNED by the world thread
    // Built wholesale by the world tick; read by reference from the render thread (F6 add-nearest) and the
    // API thread (TargetLabel). volatile so those readers always see a fully-built list, never a torn one.
    private volatile List<NavTarget> _navTargets = new();                // unified targets, rebuilt each world tick
    // The ONLY state shared with the HTTP/API thread. Every read/iterate/mutate of _selectedIds is
    // done under _navLock (snapshot to a local, then work outside the lock). Trackers are reconciled
    // from this list on the tick thread only — mutators (in-game + API) just edit _selectedIds.
    private readonly object _navLock = new();
    private readonly List<string> _selectedIds = new();                  // selected target ids (order drives the color slot)
    private List<SelectedPath> _selectedPaths = new();                   // one route per selected target (from trackers)
    private bool _selectionCapWarned;                                    // log the "cap reached" notice once
    private nint _navTargetsArea = -1;                                   // AreaInstance the auto-nav was applied for
    // Per-instance nav memory: the nav selection for each AreaInstance hash, so returning to a zone
    // (e.g. after a town trip, which re-resolves a fresh AreaInstance) RESTORES what was selected
    // instead of clearing it. AreaHash is the stable per-instance id (same instance → same hash;
    // a re-rolled map → new hash → fresh auto-nav). In-session only and capped (LRU) so a long
    // session can't grow it unbounded. _selectionAreaHash is the hash _selectedIds belong to now.
    private readonly Dictionary<uint, List<string>> _zoneSelections = new();
    private readonly List<uint> _zoneOrder = new();                      // insertion order, for LRU eviction
    private uint _selectionAreaHash;
    private const int MaxRememberedZones = 64;

    // ── Collapsible "POE2Overlay" navigation menu widget state (drawn always-on; persisted corner). ──
    private bool _navMenuExpanded;                                       // dropdown open? (default collapsed)
    private readonly NavMenuMotion _navMotion = new();                    // render thread: the menu opening and closing
    private long _navStepAt;

    public void RequestShutdown() => _shutdown = true;

    private readonly Tools.ToolsHub? _tools;   // price check (F2) and regex menu (F6)
    private readonly PanelWindow? _panel;   // the control panel's own window; null = open the dashboard in the browser

    public RadarApp(ProcessHandle process, MemoryReader reader, nint gameStateSlot, PanelWindow? panel = null, Updater? updater = null, bool justUpdated = false)
    {
        _steps = new(part => ShowToast($"{part} stopped working. The rest of the radar goes on.", 8000), timings: _worldTimes);
        _panel = panel; _updater = updater ?? Updater.ForThisProgram(); _justUpdated = justUpdated;
        _process = process;
        _reader = reader;
        _settings = RadarSettings.Load();
        Console.WriteLine($"Settings: {RadarSettings.FilePath}");
        Console.WriteLine($"Entity names: {EntityNameResolver.Shared.Count} mappings; zones: {ZoneGuide.Shared.Count}");
        _live = new Poe2Live(reader, gameStateSlot);
        // Independent reader stacks for the render + API threads (see the field declarations): each owns
        // its own MemoryReader/Poe2Live so the world walk, the render-frame reads, and the API tile scan
        // never share the non-thread-safe per-instance buffers/caches. All read the one shared handle.
        _readerRender = new MemoryReader(process);
        _liveRender = new Poe2Live(_readerRender, gameStateSlot);
        _readerApi = new MemoryReader(process);
        _liveApi = new Poe2Live(_readerApi, gameStateSlot);
        UiLayout.Locate(reader);   // a scan of the game's code: here, so that no loop has to wait for it
        _atlas = new Poe2Atlas(reader, _live.Ui);
        _runeforge = new Poe2Runeforge(reader, _live.Ui);   // world-thread reader stack
        _exchange = new Poe2CurrencyExchange(reader, _live.Ui); // world-thread reader stack (same as _runeforge)
        _window = OverlayWindow.Create(_settings.GpuDrawing);
        _renderer = new OverlayRenderer(_window);
        // Clicking a legend row toggles that landmark in the path selection. Purely local UI — the
        // click lands on our own overlay window (never forwarded to the game). See UpdateClickThrough.
        _window.OnClientClick = OnOverlayClick;
        _window.OnOpenPanel = OpenDashboard;
        _hidden = new HiddenEntities(Path.Combine(ConfigDir, "hidden_entities.json"));
        _watched = new WatchedEntities(Path.Combine(ConfigDir, "watched_entities.json"));
        _landmarkPatterns = new LandmarkPatterns(Path.Combine(ConfigDir, "landmark_patterns.json"));
        _live.CustomLandmarkMatch = TileLandmarkMatch; // surface tiles via landmark patterns + Tile rules
        _landmarkGen = _landmarkPatterns.Generation;
        _live.LandmarkClusterGap = _settings.LandmarkClusterGap;
        _live.MapBossLandmarks = _appliedMapBoss = _settings.MapBossLandmarks;
        _appliedClusterGap = _settings.LandmarkClusterGap;
        // Unified display ruleset — single source of truth for the entity dot decision. On first run
        // (no display_rules.json) seed it from the legacy category styles + mechanics + watched rules
        // so behavior is identical; thereafter it's the authoritative, editable, ordered ruleset.
        _displayRules = new DisplayRules(Path.Combine(ConfigDir, "display_rules.json"));
        _resolveEntity = _displayRules.Resolve;
        _resolveTileDraw = p => _displayRules.ResolveTile(p, requireMatch: false);
        if (_displayRules.Count == 0)
        {
            _displayRules.Replace(DisplayRules.BuildDefault(
                _settings.Styles, _settings.ShowMonsters, _watched.All));
            Console.WriteLine($"Display rules: seeded {_displayRules.Count} from legacy config (first run).");
        }
        // One-time: fold any user landmark-tile patterns into Tile display rules (the unified system),
        // then clear the old config so it's retired and won't double-apply or re-migrate.
        if (_landmarkPatterns.All.Count > 0)
        {
            var rules = _displayRules.All.ToList();
            var seen = new HashSet<string>(
                rules.Where(r => r.Categories.Contains("Tile")).SelectMany(r => r.Match), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var lp in _landmarkPatterns.All)
            {
                if (!seen.Add(lp.Pattern)) continue;
                rules.Add(new DisplayRule
                {
                    Enabled = lp.Enabled, Name = string.IsNullOrWhiteSpace(lp.Label) ? lp.Pattern : lp.Label,
                    Categories = new() { "Tile" }, Match = new() { lp.Pattern },
                    Shape = "Diamond", Color = "#F259F2", Opacity = 1f, Size = 5f, Navigable = true,
                    Label = string.IsNullOrWhiteSpace(lp.Label) ? null : lp.Label,
                });
                added++;
            }
            if (added > 0) _displayRules.Replace(rules);
            foreach (var lp in _landmarkPatterns.All.ToList()) _landmarkPatterns.Remove(lp.Pattern);
            Console.WriteLine($"Migrated {added} landmark-tile pattern(s) into Tile display rules.");
        }
        // One-time: fold the old AutoNavPatterns list onto matching rules' Auto-path flag (a rule auto-
        // paths when one of its match terms overlaps a pattern), then retire the list. Preserves the
        // "auto-path to the expedition encounter on zone entry" default.
        if (_settings.AutoNavPatterns.Count > 0)
        {
            var rules = _displayRules.All.ToList();
            var pats = _settings.AutoNavPatterns;
            var changed = false;
            foreach (var r in rules)
            {
                if (r.Navigable) continue;
                if (r.Match.Any(m => pats.Any(p =>
                        m.Contains(p, StringComparison.OrdinalIgnoreCase) || p.Contains(m, StringComparison.OrdinalIgnoreCase))))
                { r.Navigable = true; changed = true; }
            }
            if (changed) _displayRules.Replace(rules);
            _settings.AutoNavPatterns = new(); _settings.Save();
            Console.WriteLine("Migrated auto-path patterns onto display rules' Auto-path flag.");
        }
        // One-time: seed a default rule that flags Abyss "Lightless" (Amanamu void) monsters — the
        // dangerous void-cloud mobs. Same idea as the community AmanamuVoidAlert plugin's PRIMARY detector:
        // match the monster's affix-mod ids (we read ObjectMagicProperties+Mods). Placed before the generic
        // "Monster · <rarity>" rules so it wins. Guarded by a seed flag so deleting it from the dashboard
        // sticks. NOTE: this matches on the affix-mod ids we read (+0x168); if the abyss faction mod proves
        // to live in the ModNames vector (+0x150) we don't currently read, this won't fire and we extend the
        // read — verify live via the dashboard Entities view on an Abyss monster.
        if (!_settings.AbyssRuleSeeded)
        {
            const string abyssRuleName = "Abyss Lightless (Void)";
            var rules = _displayRules.All.ToList();
            if (!rules.Any(r => string.Equals(r.Name, abyssRuleName, StringComparison.Ordinal)))
            {
                var idx = rules.FindIndex(r => r.Name.StartsWith("Monster ·", StringComparison.Ordinal));
                var abyssRule = new DisplayRule
                {
                    Name = abyssRuleName,
                    Categories = new() { "Monster" },
                    Mods = new() { "AbyssLightless", "LightlessWell", "Lightless" }, // affix-mod id terms (ANY-of)
                    Shape = "Exclamation", Color = "#B450FF", Opacity = 1f, Size = 6f, Label = "VOID",
                };
                if (idx >= 0) rules.Insert(idx, abyssRule); else rules.Add(abyssRule);
                _displayRules.Replace(rules);
                Console.WriteLine("Display rules: seeded default Abyss Lightless (Void) monster rule.");
            }
            _settings.AbyssRuleSeeded = true; _settings.Save();
        }
        // One-time: fold the built-in tracked-tile rules (WaygateDevice waygate, …) into existing configs.
        // Fresh configs already get these via DisplayRules.BuildDefault; this covers configs that predate them.
        // Additive + name-guarded so it never duplicates a rule and a user's deletion of one sticks.
        if (!_settings.BuiltInTileRulesSeeded)
        {
            var rules = _displayRules.All.ToList();
            var added = 0;
            foreach (var tile in DisplayRules.BuiltInTileRules())
            {
                if (rules.Any(r => string.Equals(r.Name, tile.Name, StringComparison.Ordinal) || tile.Match.All(r.Match.Contains))) continue;
                rules.Add(tile); added++;
            }
            if (added > 0)
            {
                _displayRules.Replace(rules);
                Console.WriteLine($"Display rules: seeded {added} built-in tracked-tile rule(s).");
            }
            _settings.BuiltInTileRulesSeeded = true; _settings.Save();
        }
        // One-time: the temple entrance no longer starts a route on its own (the user can turn it back on in the rule).
        if (!_settings.WaygateRuleV2)
        {
            var rules = _displayRules.All.ToList();
            if (DisplayRules.RetuneWaygate(rules)) { _displayRules.Replace(rules); Console.WriteLine("Display rules: no automatic route to the temple entrance."); }
            _settings.WaygateRuleV2 = true; _settings.Save();
        }
        // One-time (v2): apply the curated icon glyphs to the STOCK display rules. Names are matched
        // SEPARATOR-INSENSITIVELY (normalized to lowercase alphanumerics) because the stock names contain a
        // "·" whose code point didn't match a literal key in the v1 pass — silently skipping Monster·Unique
        // and the chests. Each entry only retouches a rule still on its OLD default shape, so user
        // customizations are preserved; idempotent (already-applied rules no longer match their old shape).
        if (!_settings.IconDefaultsApplied2)
        {
            static string Norm(string s)
            {
                var sb = new System.Text.StringBuilder(s.Length);
                foreach (var ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
                return sb.ToString();
            }
            var iconMap = new Dictionary<string, (string from, string to)>(StringComparer.Ordinal)
            {
                ["monsterunique"]      = ("Star", "Skull"),
                ["monstermagic"]       = ("Diamond", "Fang"),
                ["monsterrare"]        = ("Triangle", "Claw"),
                ["player"]             = ("Circle", "Person"),
                ["npc"]                = ("Plus", "Chat"),
                ["chestrare"]          = ("Square", "Chest"),
                ["chestunique"]        = ("Square", "Crown"),
                ["transition"]         = ("Diamond", "Stairs"),
                ["pointofinterest"]    = ("Circle", "MapPin"),
                ["breach"]             = ("Diamond", "Portal"),
                ["essence"]            = ("Triangle", "Flask"),
                ["expedition"]         = ("Plus", "Flag"),
                ["strongbox"]          = ("Square", "Chest"),
                ["abysslightlessvoid"] = ("Diamond", "Exclamation"),
            };
            var rules = _displayRules.All.ToList();
            var changed = 0;
            foreach (var r in rules)
                if (iconMap.TryGetValue(Norm(r.Name), out var m) && string.Equals(r.Shape, m.from, StringComparison.OrdinalIgnoreCase))
                { r.Shape = m.to; changed++; }
            if (changed > 0) _displayRules.Replace(rules);
            _settings.IconDefaultsApplied = true; _settings.IconDefaultsApplied2 = true; _settings.Save();
            Console.WriteLine($"Display rules: applied curated icon glyphs to {changed} stock rule(s).");
        }
        // One-time cleanup: the legacy "watched" defaults were seeded as Diamond, (any)-category rules placed
        // BEFORE the mechanic rules, so they shadowed them (everything drew as a diamond) — and the bare
        // "Ritual"/"Breach"/"Essence" mechanic matches with no category gate tagged the leagues' MONSTERS.
        if (!_settings.RuleCleanupV1)
        {
            static bool AnyCat(DisplayRule r) => r.Categories is null or { Count: 0 };
            var rules = _displayRules.All.ToList();
            var before = rules.Count;
            // a) Drop the stale Diamond duplicates that shadow a mechanic rule (matched by their target path).
            var dupMatches = new[] { "LeagueRitual", "Expedition2/Expedition2Encounter", "StrongBoxes", "Metadata/Shrines/" };
            rules.RemoveAll(r => string.Equals(r.Shape, "Diamond", StringComparison.OrdinalIgnoreCase)
                && AnyCat(r) && r.Match is { Count: > 0 } && r.Match.Any(m => dupMatches.Contains(m)));
            // b) Gate the broad mechanic rules to the marker (Object/Other) so they never tag monsters.
            foreach (var r in rules)
                if (AnyCat(r) && (string.Equals(r.Name, "Ritual", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(r.Name, "Breach", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(r.Name, "Essence", StringComparison.OrdinalIgnoreCase)))
                    r.Categories = new List<string> { "Object", "Other" };
            // c) Reskin the remaining navigation-POI diamonds to sensible glyphs (only if still Diamond).
            var poiIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Waypoint"] = "MapPin", ["Checkpoint"] = "Flag", ["Entrance"] = "Stairs", ["Stash"] = "Chest",
                ["Portal"] = "Portal", ["Town Portal"] = "Portal", ["Quest Chest"] = "Chest", ["Quest Object"] = "Exclamation",
                ["Quest Marker"] = "Exclamation", ["Reforging Bench"] = "Coin", ["Crafting Bench"] = "Coin", ["Abyss Crack"] = "Exclamation",
            };
            foreach (var r in rules)
                if (string.Equals(r.Shape, "Diamond", StringComparison.OrdinalIgnoreCase) && poiIcons.TryGetValue(r.Name, out var ic))
                    r.Shape = ic;
            _displayRules.Replace(rules);
            _settings.RuleCleanupV1 = true; _settings.Save();
            Console.WriteLine($"Display rules: cleanup removed {before - rules.Count} stale duplicate(s), gated mechanic rules, reskinned POIs.");
        }
        // One-time: give the non-monster mechanic/special rules a default in-game LABEL where they had none,
        // so their marker shows text (Expedition/Ritual/Breach already had labels from the legacy watched set;
        // Strongbox/Essence/Shrine/Transition/chests did not). Only fills an empty label (never overwrites).
        if (!_settings.MechanicLabelsV1)
        {
            static string Norm(string s)
            {
                var sb = new System.Text.StringBuilder(s.Length);
                foreach (var ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
                return sb.ToString();
            }
            var labelMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["strongbox"] = "Strongbox", ["essence"] = "Essence", ["shrine"] = "Shrine",
                ["transition"] = "Transition", ["chestunique"] = "Unique Chest", ["chestrare"] = "Rare Chest",
            };
            var rules = _displayRules.All.ToList();
            var n = 0;
            foreach (var r in rules)
                if (string.IsNullOrEmpty(r.Label) && labelMap.TryGetValue(Norm(r.Name), out var lbl)) { r.Label = lbl; n++; }
            if (n > 0) _displayRules.Replace(rules);
            _settings.MechanicLabelsV1 = true; _settings.Save();
            Console.WriteLine($"Display rules: added default labels to {n} non-monster rule(s).");
        }
        // One-time: 1.0 essence crystals are "Metadata/MiscellaneousObjects/Monolith" (no "Essence" in the path), so the
        // stock Essence rule never fired. Add the path to the Match of any rule named "Essence" (additive, keeps customs).
        if (!_settings.EssenceRuleV1)
        {
            const string essPath = "MiscellaneousObjects/Monolith";
            var rules = _displayRules.All.ToList();
            var n = 0;
            foreach (var r in rules)
                if (string.Equals(r.Name, "Essence", StringComparison.OrdinalIgnoreCase) && r.Match is { Count: > 0 }
                    && !r.Match.Any(m => m.Contains("Monolith", StringComparison.OrdinalIgnoreCase)))
                { r.Match = new List<string>(r.Match) { essPath }; n++; }
            if (n > 0) _displayRules.Replace(rules);
            _settings.EssenceRuleV1 = true; _settings.Save();
            Console.WriteLine($"Display rules: added the essence-crystal path to {n} Essence rule(s).");
        }
        // One-time: same for the breach, whose object is named after the league ("Brequel/BrequelInitiator", ✓ live 2026-12-23):
        // the stock Breach rule never fired and the breach drew small, as a plain point of interest.
        if (!_settings.BreachRuleV1)
        {
            var rules = _displayRules.All.ToList();
            var n = 0;
            foreach (var r in rules)
                if (string.Equals(r.Name, "Breach", StringComparison.OrdinalIgnoreCase) && r.Match is { Count: > 0 }
                    && !r.Match.Any(m => m.Contains("Brequel", StringComparison.OrdinalIgnoreCase)))
                { r.Match = new List<string>(r.Match) { SeenMemory.BreachPath }; n++; }
            if (n > 0) _displayRules.Replace(rules);
            _settings.BreachRuleV1 = true; _settings.Save();
            Console.WriteLine($"Display rules: added the breach's own path to {n} Breach rule(s).");
        }
        // One-time: the breach you defend is a separate object ("Brequel/BrequelStabiliser", ✓ live 2026-12-24) that no rule
        // matched, so it drew small. Same look as the Breach rule, plus a word to tell them apart.
        if (!_settings.BreachDefenceRuleV1)
        {
            var rules = _displayRules.All.ToList();
            if (!rules.Any(r => r.Match.Any(m => m.Contains("BrequelStabiliser", StringComparison.OrdinalIgnoreCase))))
            {
                var at = rules.FindIndex(r => string.Equals(r.Name, "Breach", StringComparison.OrdinalIgnoreCase));
                var breach = at < 0 ? null : rules[at];
                rules.Insert(at + 1, new DisplayRule
                {
                    Name = "Breach Defence", Match = new() { SeenMemory.DefencePath }, Categories = new() { "Object", "Other" },
                    Shape = breach?.Shape ?? "Portal", Color = breach?.Color ?? "#A64DFF", Opacity = 1f, Size = breach?.Size ?? 7f, Label = "Defend",
                });
                _displayRules.Replace(rules);
                Console.WriteLine("Display rules: added the Breach Defence rule.");
            }
            _settings.BreachDefenceRuleV1 = true; _settings.Save();
        }
        // One-time: the Abyss pits get a rule of their own; without it they drew small, as a plain point of interest.
        if (!_settings.AbyssRuleV1)
        {
            var rules = _displayRules.All.ToList();
            if (!rules.Any(r => r.Match.Any(m => m.Contains("AbyssFinalNode", StringComparison.OrdinalIgnoreCase))))
            {
                var at = rules.FindIndex(r => string.Equals(r.Name, "Breach", StringComparison.OrdinalIgnoreCase));
                rules.Insert(at < 0 ? 0 : at + 1, new DisplayRule
                {
                    Name = "Abyss", Match = new() { SeenMemory.AbyssPath }, Categories = new() { "Object", "Other" },
                    Shape = "Diamond", Color = "#9BE22D", Opacity = 1f, Size = 7f,
                });
                _displayRules.Replace(rules);
                Console.WriteLine("Display rules: added the Abyss pit rule.");
            }
            _settings.AbyssRuleV1 = true; _settings.Save();
        }
        // One-time: Abyss coffers. Only the rare ones had a rule; the others left the finished pit under them as the only marker.
        if (!_settings.CofferRuleV1)
        {
            var rules = _displayRules.All.ToList();
            if (!rules.Any(r => r.Match.Any(m => m.Contains("Chests/Abyss", StringComparison.OrdinalIgnoreCase))))
            {
                var at = rules.FindIndex(r => string.Equals(r.Name, "Abyss", StringComparison.OrdinalIgnoreCase));
                rules.Insert(at + 1, new DisplayRule
                {
                    Name = "Abyss coffer", Match = new() { SeenMemory.CofferPath }, Categories = new() { "Chest" }, Chest = "Unopened",
                    Shape = "Chest", Color = "#9BE22D", Opacity = 1f, Size = 7f, Label = "Coffer",
                });
                _displayRules.Replace(rules);
                Console.WriteLine("Display rules: added the Abyss coffer rule.");
            }
            _settings.CofferRuleV1 = true; _settings.Save();
        }
        if (!_settings.MapLookV1) { _settings.Terrain.LightenIfStock(); _settings.MapLookV1 = true; _settings.Save(); }
        if (!_settings.MapLookV3) { _settings.Terrain.LikeTheGameIfStock(); _settings.MapLookV3 = true; _settings.Save(); }
        // One-time: 1.0 league (Conquerors of Wraeclast) supply chests — "Metadata/Chests/Conquerors/SuppliesChestCampaign"
        // (✓ live 2026-12-17, Magic rarity, MinimapIcon POI). Own marker while UNOPENED; inserted first (rules are
        // first-match) so the generic magic-chest style doesn't swallow it. Skipped if a rule already targets it.
        if (!_settings.SuppliesRuleV1)
        {
            var rules = _displayRules.All.ToList();
            if (!rules.Any(r => r.Match.Any(m => m.Contains("Conquerors/Supplies", StringComparison.OrdinalIgnoreCase))))
            {
                rules.Insert(0, new DisplayRule
                {
                    Name = "Supplies", Match = new() { "Chests/Conquerors/Supplies" }, Categories = new() { "Chest" },
                    Chest = "Unopened", Shape = "Chest", Color = "#7CFF4F", Opacity = 1f, Size = 7f, Label = "Supplies",
                });
                _displayRules.Replace(rules);
                Console.WriteLine("Display rules: added the Supplies chest rule.");
            }
            _settings.SuppliesRuleV1 = true; _settings.Save();
        }
        // One-time, after the ones above (they look for the old terms).
        if (!_settings.ExactMechanicRulesV1)
        {
            var rules = _displayRules.All.ToList();
            if (DisplayRules.TightenMechanics(rules)) { _displayRules.Replace(rules); Console.WriteLine("Display rules: mechanics match their own path."); }
            _settings.ExactMechanicRulesV1 = true; _settings.Save();
        }
        // One-time: broaden the ground-item categories from the old 4 to the full high-value set (now that
        // non-uniques actually price + draw). Only replaces the EXACT old default, so a custom set is kept.
        if (!_settings.GroundDefaultsV2)
        {
            var cur = _settings.GroundItems.Categories ?? new();
            var old = new HashSet<string>(new[] { "Uniques", "Runes", "Essences", "Currency" }, StringComparer.OrdinalIgnoreCase);
            if (cur.Count == old.Count && cur.All(old.Contains))
            {
                _settings.GroundItems.Categories = new GroundItemSettings().Categories; // the new broad default
                Console.WriteLine("Ground items: broadened category set to the full high-value default.");
            }
            _settings.GroundDefaultsV2 = true; _settings.Save();
        }
        // One-time: bump monster Magic/Rare/Unique rule sizes — the Fang/Claw/Skull glyphs are far less
        // legible than the old flat shapes at the same radar size. Only retouches a rule still on its OLD
        // default size (within a small epsilon), so a size you've customized is preserved.
        if (!_settings.IconSizesV1)
        {
            static string Norm(string s)
            {
                var sb = new System.Text.StringBuilder(s.Length);
                foreach (var ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
                return sb.ToString();
            }
            var sizeMap = new Dictionary<string, (float from, float to)>(StringComparer.Ordinal)
            {
                ["monstermagic"]  = (3.4f, 5.5f),
                ["monsterrare"]   = (5.5f, 7.5f),
                ["monsterunique"] = (6.5f, 8.0f),
            };
            var rules = _displayRules.All.ToList();
            var n = 0;
            foreach (var r in rules)
                if (sizeMap.TryGetValue(Norm(r.Name), out var m) && Math.Abs(r.Size - m.from) < 0.05f)
                { r.Size = m.to; n++; }
            if (n > 0) _displayRules.Replace(rules);
            _settings.IconSizesV1 = true; _settings.Save();
            Console.WriteLine($"Display rules: bumped {n} monster icon size(s) for glyph legibility.");
        }
        _displayRulesGen = _displayRules.Generation;
        // User-editable overlay on the baked curated landmark table (the "Landmarks" tab). Inject its
        // lookup so the landmark scan honors user edits on top of the shipped community data.
        _landmarkStore = new LandmarkStore(Path.Combine(ConfigDir, "landmarks.json"));
        _live.CuratedLookup = _landmarkStore.Lookup;
        _landmarkStoreGen = _landmarkStore.Generation;
        _modCatalog = new ModCatalog(Path.Combine(ConfigDir, "known_mods.json"));
        _priceBook = new Pricing.PriceBook(Path.Combine(ConfigDir, "price_cache.json"), _settings.GroundItems.League);
        _tradeGems = new Pricing.TradeGemPricer(Path.Combine(ConfigDir, "trade_gem_cache.json"),
            () => _priceBook.League, () => _priceBook.ExPerDivine, () => _priceBook.ExPerChaos, Updater.Current);
        Console.WriteLine($"Hidden entities: {_hidden.Count} pattern(s); display rules: {_displayRules.Count}; known mods: {_modCatalog.Count}");
        _api = new ApiServer(() => _state, _settings, GetNavSelection, ToggleNavTarget, ClearNavSelection,
                             _hidden, _displayRules, _landmarkStore, CurrentTilePaths, () => _modCatalog.All, PricesJson, AtlasJson, SetAtlasSelection,
                             SetAtlasHighlight, VersionJson, _settings.ApiPort, AtlasHideoutsJson,
                             () => HideoutCatalog.Json(n => _priceBook.TryByName(n)?.Exalted, _priceBook.Format), StartUpdate);
        try
        {
            _tools = new Tools.ToolsHub(_settings, new MemoryReader(process), gameStateSlot, () => _priceBook.League, ShowToast, game: () => _gameHwnd);
            _tools.Scout.Notice = _window.Notify; _tools.Scout.OpenPanel = OpenPanelAt; _window.OnNoticeClick = () => OpenPanelAt("market");
            _tradeGems.Sent = _tools.Trade.CountOther; _tradeGems.SiteBlocked = () => _tools.Trade.Blocked;
            _api.Tools = _tools;
        }
        catch (Exception ex) { Console.Error.WriteLine($"Price check and regex menu disabled: {ex.Message}"); }
        _api.Report = note => SaveReport(note, fromPanel: true);
        try
        {
            _api.Start();
            Console.WriteLine($"API on http://localhost:{_settings.ApiPort} (dashboard at /)");
            _panel?.Navigate($"http://localhost:{_settings.ApiPort}/");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"API server disabled: {ex.Message}");
            _panel?.ShowWaiting("The panel did not open", $"Port {_settings.ApiPort} is in use by another program. The radar works in the game, but there is no settings screen until the port is free.");
        }
        if (_panel != null) _panel.HideOnClose = true;   // from here on the X only hides it; F3 / tray bring it back
        Console.WriteLine("Hotkeys: F2=price check  F3=control panel  F4=problem report  F5=add nearest path target  F6=regex menu  F7=clear path targets  "
                          + "F9=quit  F11=cycle price unit");
        Console.WriteLine("         F10 (Atlas open) = inspect hovered tile (dumps map name + code + content"
                          + " to console for web-UI filters) and set route START->END (3rd press resets)");
        if (_settings.ToggleHotkeys.Count > 0)
            Console.WriteLine("Toggle hotkeys: " + string.Join("  ", _settings.ToggleHotkeys.Select(h =>
                $"{FeatureToggles.ComboName(h)}={FeatureToggles.TryGet(h.FeatureId)?.Name ?? h.FeatureId}")));
        if (FeatureToggles.Unregistered() is { Count: > 0 } unreg)
            Console.WriteLine("[features] bool settings not in FeatureToggles (register them): " + string.Join(", ", unreg));
        _ = Task.Run(WatchForUpdatesAsync);
    }

    /// <summary>PriceBook status for the dashboard ground-item panel.</summary>
    private object PricesJson() => new
    {
        loaded = _priceBook.IsLoaded,
        league = _priceBook.League,
        count = _priceBook.ItemCount,
        exPerDivine = _priceBook.ExPerDivine,
        exPerChaos = _priceBook.ExPerChaos,
        lastFetchUtc = _priceBook.LastFetchUtc,
        status = _priceBook.Status,
        tradeGems = _tradeGems.Status,
    };

    /// <summary>Asks GitHub for a newer version at the start and every half hour, and says so in the game once per version.</summary>
    private async Task WatchForUpdatesAsync()
    {
        string? told = null;
        while (!_shutdown)
        {
            if (await _updater.CheckAsync() && _updater.Newer is { } v && v.Version != told)
            {
                told = v.Version;
                ShowToast($"Version {v.Version} is out. Press F3 to update.", 10000);
            }
            await Task.Delay(UpdateEvery);
        }
    }

    /// <summary>True when the radar stopped to start again as the version just installed (Program.cs starts it).</summary>
    public bool RestartRequested { get; private set; }

    /// <summary>API (POST /api/update): the "Update now" button. Null = started, or the reason it can't.</summary>
    private string? StartUpdate()
    {
        if (!_updater.CanInstall) return "This copy can't update itself.";
        _ = Task.Run(async () => { if (await _updater.InstallAsync()) { RestartRequested = true; RequestShutdown(); } });
        return null;
    }

    /// <summary>API (/api/version): this version, a newer one if there is, and how its installation is going.</summary>
    private object VersionJson()
    {
        var v = _updater.Newer;
        return new
        {
            current = Updater.Current, latest = _updater.Latest, updateAvailable = v != null, url = v?.Url ?? Updater.ReleasesPage,
            canInstall = _updater.CanInstall, step = _updater.State.ToString().ToLowerInvariant(), percent = _updater.Percent, error = _updater.Error, justUpdated = _justUpdated,
        };
    }

    public void Run()
    {
        _gameHwnd = OverlayNative.FindWindowForProcess(_process.ProcessId);
        // The heavy world-rate walk runs on its OWN thread (Phase 3); the render loop below only does
        // fast per-frame reads + draw, so a slow world pass (big pack, zone load) never hitches frames.
        _worldThread = new Thread(WorldLoop) { IsBackground = true, Name = "POE2Overlay.World" };
        _worldThread.Start();
        timeBeginPeriod(1);   // the short sleeps while the graphics card draws (GpuSurface) are exact to 1 ms
        try
        {
            using var pacer = new FramePacer();
            var fpsSw = System.Diagnostics.Stopwatch.StartNew();
            var fpsFrames = 0;
            while (!_shutdown)
            {
                if (_gameHwnd == 0) _gameHwnd = OverlayNative.FindWindowForProcess(_process.ProcessId);
                if (_gameHwnd != 0) { _window.TrackGameWindow(_gameHwnd); _uiMargin = UiLayout.Read(_readerRender, _window.Width, _window.Height).Margin; Diagnostics.RadarLog.NoteGameWindow(_window.Width, _window.Height, (int)_uiMargin); }
                if (!_window.PumpMessages()) break;
                Tick();

                // Effective render FPS over a rolling ~500 ms window (actual loop iterations/sec, after
                // pacing) — exposed via /state so we can verify we're truly hitting FpsCap, not just asking.
                if (++fpsFrames >= 1 && fpsSw.ElapsedMilliseconds >= 500)
                {
                    _fps = (float)(fpsFrames * 1000.0 / fpsSw.Elapsed.TotalMilliseconds);
                    fpsFrames = 0; fpsSw.Restart();
                }
                // Pace to the configured cap against ELAPSED time (incl. the Tick render cost), not a fixed
                // sleep on top of it — otherwise effective fps = 1000/(budget+renderMs), always below the cap.
                // FpsCap <= 0 means "auto-match the monitor the game is on" (re-detected ~1/s; logged on change).
                // Read live so dashboard edits apply immediately.
                int hz;
                if (_settings.FpsCap > 0) hz = Math.Clamp(_settings.FpsCap, 15, 360);
                else
                {
                    var nowHz = DateTime.UtcNow;
                    if (nowHz >= _nextHzCheckUtc)
                    {
                        _nextHzCheckUtc = nowHz.AddSeconds(1);
                        var det = DetectGameMonitorHz(_gameHwnd);
                        if (det > 0)
                        {
                            var clamped = Math.Clamp(det, 30, 360);
                            if (clamped != _autoHz || !_autoHzLogged)
                            {
                                _autoHz = clamped; _autoHzLogged = true;
                                Console.WriteLine($"Auto FPS cap: {_autoHz} Hz (game monitor refresh).");
                            }
                        }
                    }
                    hz = _autoHz;
                }
                if (!_overlayHadContent) hz = Math.Min(hz, IdleHz);       // nothing on screen (another window is in front): only the keys to look at
                var budgetMs = 1000.0 / hz;
                var late = pacer.Wait(budgetMs);
                if (_overlayHadContent && late > budgetMs) _frameTimes.Add(LateFrame, late);
            }
        }
        finally { timeEndPeriod(1); }
    }

    private const string WholePass = "(whole pass)", WholeFrame = "(whole frame)", LateFrame = "(late by, over 1 frame)";
    private const float SlowPassMs = 60f;
    private const int IdleHz = 30;
    private long _nextSlowLog;

    /// <summary>The background world loop (~<see cref="WorldHz"/> Hz, adaptive): resolve the chain on its
    /// own reader stack and run <see cref="WorldTick"/>, then sleep the remainder of the frame budget. All
    /// heavy reads live here so the render thread is never blocked. Never throws out (a read failure mid
    /// zone-load just publishes nothing this pass).</summary>
    private void WorldLoop()
    {
        var sw = new System.Diagnostics.Stopwatch();
        var budgetMs = 1000 / WorldHz;
        while (!_shutdown)
        {
            sw.Restart();
            var inGame = false; nint inGameState = 0, areaInstance = 0, localPlayer = 0;
            var reads = _reader.ReadCount;
            _worldTimes.NewPass();
            try
            {
                inGame = _live.TryResolve(out inGameState, out areaInstance, out localPlayer);
                if (inGame) WorldTick(inGameState, areaInstance, localPlayer);
                else PublishEmptyWorld();
            }
            catch (Exception ex) { Console.Error.WriteLine($"World tick error: {ex.Message}"); }
            _worldMs = (float)sw.Elapsed.TotalMilliseconds;
            if (inGame)
            {
                if (_worldMs > SlowPassMs && Environment.TickCount64 >= _nextSlowLog)
                {
                    _nextSlowLog = Environment.TickCount64 + 10_000;
                    Console.WriteLine($"[slow] a world pass took {_worldMs:0} ms: {_worldTimes.Slowest(4)}");
                }
                _worldTimes.Add(WholePass, _worldMs); _worldTimes.Add("(memory reads, not ms)", _reader.ReadCount - reads);
            }
            FillReport(inGame, inGameState, areaInstance, localPlayer);
            Thread.Sleep(Math.Max(1, budgetMs - (int)sw.ElapsedMilliseconds));
        }
    }

    /// <summary>Not in game: publish an empty world snapshot + closed atlas so the render thread draws no
    /// stale entities/route (the selection itself is left intact so a loading screen keeps it).</summary>
    private void PublishEmptyWorld()
    {
        if (!ReferenceEquals(_world, WorldSnapshot.Empty)) _world = WorldSnapshot.Empty;
        if (!ReferenceEquals(_atlasRender, AtlasRender.Closed))
        {
            _atlasRender = AtlasRender.Closed;
            _builtAtlasOnce = false; _lastAtlasSig = 0;
        }
        if (!ReferenceEquals(_runeRender, RuneRender.Closed)) _runeRender = RuneRender.Closed;
        if (!ReferenceEquals(_ritualRender, RitualRender.Closed)) _ritualRender = RitualRender.Closed;
        if (!ReferenceEquals(_exchangeRender, ExchangeRender.Closed)) _exchangeRender = ExchangeRender.Closed;
        if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
        _templeView = null;
    }

    // ── Temple Console guide: board and cards read here (world thread), the plan computed on a worker (up to ~0.1 s). ──
    private volatile TempleGuideView? _templeView;
    private string _templeKey = "";
    private Task<TemplePlan>? _templeJob;
    private bool _templeLogged;
    private long _templeNextRead;

    private void UpdateTemple(nint inGameState)
    {
        var cfg = _settings.Temple;
        if (!cfg.Enabled) { _templeView = null; return; }
        if (Environment.TickCount64 < _templeNextRead) return;
        _templeNextRead = Environment.TickCount64 + 120;
        if (_live.ReadTemple(inGameState, _window.Width, _window.Height) is not { } v) { _templeView = null; return; }

        var key = $"{cfg.Aim} {(cfg.FullTree ? "IV" : "III")} {TempleGrid(v.Board)} | {string.Join(" ", v.Cards.Select(c => $"{c.Room}:{(int)c.Exits}"))} | {string.Join(" ", v.Medallions.Select(m => $"{m.Kind}:{m.Room}"))}";
        if (_templeJob == null || key != _templeKey)
        {
            if (_templeJob is { IsCompleted: false }) return;      // one plan at a time: the new hand is picked up on the next read
            _templeKey = key; _templeLogged = false;
            _templeView = null;                                    // never leave the arrows of the previous hand on the board
            var (goal, tree) = (cfg.Aim, cfg.FullTree);
            _templeJob = Task.Run(() => TemplePlanner.Decide(v.Board, v.Cards, v.Medallions, goal, tree));
            return;
        }
        if (!_templeJob.IsCompleted) return;
        if (!_templeJob.IsCompletedSuccessfully)
        {
            if (!_templeLogged) Console.Error.WriteLine($"[temple] plan failed: {_templeJob.Exception?.GetBaseException()}");
            _templeLogged = true; return;
        }
        var plan = _templeJob.Result;
        if (!_templeLogged)
        {
            _templeLogged = true;
            Console.WriteLine($"[temple] {key} => {string.Join("; ", plan.Steps.Select(s => $"{s.Room} {s.Cell % 9},{s.Cell / 9}"))} | {string.Join("; ", plan.Uses.Select(u => $"{v.Medallions[u.Medallion].Kind} {(u.Now ? $"now {u.Cell % 9},{u.Cell / 9}" : u.Hold)}"))}");
        }
        _templeView = TempleGuide.Build(v, plan, cfg.Aim, cfg.FullTree, cfg.ShowPanel);
    }

    /// <summary>The board as one log line, rows from Atziri's side to the entrance.</summary>
    private static string TempleGrid(TempleCell[] b) => string.Join("/", Enumerable.Range(0, 9).Select(r => string.Join(",", b.Skip(r * 9).Take(9)
        .Select(c => c.Empty ? "." : c.Room == TempleRoom.Path ? $"P{(int)c.Exits}" : $"{c.Room}{c.Tier}{(c.Boosted ? "+" : "")}"))));

    /// <summary>Read the open "Runeshape Combinations" panel (cheap when closed) and publish a priced label
    /// per visible reward (stack-total = unit × count, in Exalted, colored by value tier) for the renderer
    /// to draw on each row. Screen rects are scaled for the current game-window size. World thread.</summary>
    private void UpdateRuneforge(nint inGameState)
    {
        var cfg = _settings.GroundItems;   // shares the ground-item pricing toggle + league
        if (!cfg.Enabled || !cfg.ShowRuneforge || !_priceBook.IsLoaded)
        {
            if (!ReferenceEquals(_runeRender, RuneRender.Closed)) _runeRender = RuneRender.Closed;
            return;
        }
        var rewards = _runeforge.ReadRewards(inGameState, _window.Width, _window.Height);
        if (!_runeforge.PanelOpen || rewards.Count == 0)
        {
            if (!ReferenceEquals(_runeRender, RuneRender.Closed)) _runeRender = RuneRender.Closed;
            return;
        }
        var labels = new List<RuneLabel>(rewards.Count);
        foreach (var r in rewards)
        {
            var count = Math.Max(1, r.Count);
            double totalEx; string text;
            if (_priceBook.TryByName(r.Name) is { } pr)
            {
                totalEx = pr.Exalted * count;
                // Show ONLY the value of the offer itself (full-stack value) — no "N×" count prefix, which
                // read confusingly next to the price (e.g. "2× greater chaos orbs" → just its value).
                text = _priceBook.Format(totalEx, pr.Name);
            }
            else if (_settings.Monoliths.TradeGemPrices && Level20GemName(r.Name) is { } gem)
            {
                // "Skill Level 20: Bitter Dead" — no poe.ninja market; official trade API (lazy/throttled/cached).
                var tp = _tradeGems.TryGet(gem, out var pending);
                if (tp is { Found: true } t) { totalEx = t.Exalted * count; text = _priceBook.Format(totalEx) + " trade"; }
                else if (pending) { labels.Add(new RuneLabel(r.X, r.Y, r.W, r.H, "… trade", 0xFF98A2A8u)); continue; }
                else continue;                                            // no listings → no label
            }
            else continue;                                                // unknown reward → no label
            // Value tier (absolute Exalted): ≥5 ex green, <0.5 ex dim red, else amber.
            var color = totalEx >= 5.0 ? 0xFF83C995u : totalEx < 0.5 ? 0xFFEE8476u : 0xFFE0B15Au;
            labels.Add(new RuneLabel(r.X, r.Y, r.W, r.H, text, color));
        }
        _runeRender = new RuneRender(labels.Count > 0, labels);
    }

    /// <summary>The gem name from a runeforge panel row that offers a level-20 gem ("Skill Level 20: Bitter Dead",
    /// "Support Level 20: Fist Of Kalguur"); null for any other row.</summary>
    private static string? Level20GemName(string? row)
    {
        if (string.IsNullOrEmpty(row)) return null;
        var i = row.IndexOf("Level 20:", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var name = row[(i + "Level 20:".Length)..].Trim();
        return name.Length > 0 ? name : null;
    }

    /// <summary>Read the open Currency Exchange (Kalguur market) order book (cheap when closed — the reader
    /// returns <c>Book.Closed</c> without a panel) and publish an aggregated depth ladder per side for the
    /// renderer to draw in the top-right corner. OFFERED ("I Have") is sorted best-ratio-first (Ratio
    /// descending), WANTED ("I Want") best-first too (Ratio ascending); the "&lt; rest" everything-below bucket
    /// is excluded from the drawn rows. Mirrors <see cref="UpdateRuneforge"/>'s gate→read→publish shape. World thread.</summary>
    private void UpdateCurrencyExchange(nint inGameState)
    {
        var cfg = _settings.CurrencyExchange;
        if (!cfg.Enabled)
        {
            if (!ReferenceEquals(_exchangeRender, ExchangeRender.Closed)) _exchangeRender = ExchangeRender.Closed;
            return;
        }
        var book = _exchange.Read(inGameState);
        if (!book.Open)
        {
            if (!ReferenceEquals(_exchangeRender, ExchangeRender.Closed)) _exchangeRender = ExchangeRender.Closed;
            return;
        }

        // Build the OFFERED ladder — the orders the user actually transacts with. Validated live 2026-06-29
        // (Research --exchange-read, Exalt→Divine): each OFFERED entry is a counterparty selling the user's
        // WANT currency. The user PAYS `Get` units of their HAVE currency and RECEIVES `Give` units of their
        // WANT currency, so rate = Get/Give = HAVE-per-WANT (LOWER is the better price for the user), and
        // `ListedCount` is that order's depth in HAVE currency (the cap on how much the user can pay into it).
        // Sort cheapest-rate-first (the order the game fills) and accumulate HAVE-currency depth. The "< rest"
        // everything-below bucket is dropped from the drawn rows.
        static List<ExchangeRow> BuildSellLadder(IReadOnlyList<Poe2CurrencyExchange.StockEntry> side)
        {
            var priced = new List<Poe2CurrencyExchange.StockEntry>(side.Count);
            foreach (var e in side) if (!e.IsRest && e.Get > 0 && e.Give > 0 && e.ListedCount > 0) priced.Add(e);
            priced.Sort((a, b) => a.Ratio.CompareTo(b.Ratio));   // Ratio = Get/Give = have-per-want; cheapest first
            var rows = new List<ExchangeRow>(priced.Count);
            long cum = 0;
            for (var i = 0; i < priced.Count; i++)
            {
                long depthHave = priced[i].ListedCount;          // depth in HAVE currency (what the user pays)
                cum += depthHave;
                rows.Add(new ExchangeRow(priced[i].Ratio, depthHave, cum, Recommended: i == 0, Give: priced[i].Give, Get: priced[i].Get));
            }
            return rows;
        }

        var offered = BuildSellLadder(book.Offered);
        // WANTED = competing buyers (people paying their HAVE for the user's WANT). For the spread display only,
        // express their bid in the SAME have-per-want unit: a WANTED entry GETS `Get` want-units and GIVES
        // `Give` have-units, so its bid = Give/Get. Highest bid first.
        var wanted = new List<ExchangeRow>();
        {
            var bids = new List<Poe2CurrencyExchange.StockEntry>(book.Wanted.Count);
            foreach (var e in book.Wanted) if (!e.IsRest && e.Get > 0 && e.Give > 0 && e.ListedCount > 0) bids.Add(e);
            bids.Sort((a, b) => (b.Give / (double)b.Get).CompareTo(a.Give / (double)a.Get));
            long cum = 0;
            foreach (var e in bids) { var rate = e.Give / (double)e.Get; cum += e.ListedCount; wanted.Add(new ExchangeRow(rate, e.ListedCount, cum, Recommended: false, Give: e.Give, Get: e.Get)); }
        }

        var bestOfferedRatio = offered.Count > 0 ? offered[0].Ratio : 0.0;   // best (cheapest) price the user pays
        var bestWantedRatio = wanted.Count > 0 ? wanted[0].Ratio : 0.0;      // best competing buy bid

        // Summary (API + subtitle source): best price each side + the spread between them, all have-per-want.
        var parts = new List<string>(3);
        if (offered.Count > 0) parts.Add($"buy @ {OverlayRenderer.Rate(bestOfferedRatio)}");
        if (wanted.Count > 0) parts.Add($"bid {OverlayRenderer.Rate(bestWantedRatio)}");
        if (offered.Count > 0 && wanted.Count > 0 && bestOfferedRatio > 0 && bestWantedRatio > 0)
        {
            var spreadPct = System.Math.Abs(bestOfferedRatio - bestWantedRatio) / System.Math.Min(bestOfferedRatio, bestWantedRatio) * 100.0;
            parts.Add($"spread {spreadPct:0.#}%");
        }

        // RECOMMENDED FILL (the headline): simulate the game filling the user's "I Have" quantity against the
        // sell ladder, cheapest tier first, accumulating the WANT units received (= pay / rate). Then recommend
        // the clean WHOLE-want-unit result: the HAVE spent to receive exactly `whole` want units, the blended
        // rate, and any HAVE left over. (e.g. 1000 exalt → "spend 974 → get 2  @ 487:1  ·  26 left".)
        var fillNote = "";
        var haveQty = book.HaveQty;
        if (offered.Count > 0)
        {
            if (haveQty <= 0)
            {
                fillNote = $"Best rate {OverlayRenderer.Rate(bestOfferedRatio)}. Fill in I Have.";
            }
            else
            {
                long remaining = haveQty;   // HAVE-currency still to spend
                double received = 0;        // WANT-currency received (fractional)
                foreach (var r in offered)
                {
                    if (remaining <= 0) break;
                    long pay = System.Math.Min(remaining, r.Stock);   // r.Stock = HAVE-currency depth at this tier
                    if (r.Ratio > 0) received += pay / r.Ratio;       // want received = have paid / (have-per-want)
                    remaining -= pay;
                }
                var whole = (long)System.Math.Floor(received);
                if (whole <= 0)
                {
                    // not even one whole want-unit fills — show the fractional result + effective rate
                    var eff = received > 0 ? (haveQty - remaining) / received : bestOfferedRatio;
                    fillNote = $"{haveQty:N0} gives {received:0.##} ({OverlayRenderer.Rate(eff)})";
                }
                else
                {
                    // HAVE needed for exactly `whole` want units: re-sweep, stopping once `whole` is reached.
                    long payForWhole = 0; double acc = 0;
                    foreach (var r in offered)
                    {
                        if (acc >= whole || r.Ratio <= 0) break;
                        var needWant = whole - acc;                                  // want units still needed
                        var canWant = System.Math.Min(needWant, r.Stock / r.Ratio);  // want available at this tier
                        payForWhole += (long)System.Math.Ceiling(canWant * r.Ratio); // have for that
                        acc += canWant;
                    }
                    var effRate = payForWhole / (double)whole;
                    var leftover = haveQty - payForWhole;
                    fillNote = leftover > 0
                        ? $"Spend {payForWhole:N0}, get {whole:N0} ({OverlayRenderer.Rate(effRate)}), {leftover:N0} left"
                        : $"Spend {payForWhole:N0}, get {whole:N0} ({OverlayRenderer.Rate(effRate)})";
                }
            }
        }
        // Pin anchor: the exchange panel's screen rect (read live on its own element) so the renderer can
        // place the card next to it. An empty box → renderer uses its default corner.
        var panel = default(Box);
        if (book.PanelAddr != 0 && _live.TryUiElementRect(book.PanelAddr, _window.Width, _window.Height, out var px, out var py, out var pw, out var ph, rescale: _controllerMode))
            panel = new Box(px, py, pw, ph);

        _exchangeRender = new ExchangeRender(true, offered, wanted, string.Join(" · ", parts), haveQty, fillNote,
            panel, _settings.CurrencyExchange.Collapsed);
    }

    private double _ritualFee = 0.1;      // share of the price the game asks to defer; passives change it, so it is learned from the window

    /// <summary>Read the open Ritual Favours window (cheap when closed) and publish a price label per offered reward and the guide's next
    /// step. Uniques price by 2D-art basename, everything else by base-type name (same rule as ground items). Shares the ground-item
    /// pricing toggle + league. World thread.</summary>
    private void UpdateRitualRewards(nint inGameState)
    {
        var cfg = _settings.GroundItems;
        var view = cfg.Enabled && (cfg.ShowRitual || cfg.RitualGuide) && _priceBook.IsLoaded ? _live.ReadRitual(inGameState, _window.Width, _window.Height) : null;
        if (view is not { Rewards.Count: > 0 })
        {
            if (!ReferenceEquals(_ritualRender, RitualRender.Closed)) _ritualRender = RitualRender.Closed;
            return;
        }
        var labels = new List<RitualLabel>(); var names = new List<string>(); var items = new List<string?>(); var values = new List<double?>();
        foreach (var r in view.Rewards)
        {
            // Uniques key off art (each has its own icon; an unID unique's name is hidden); everything else
            // keys off the base-type name (currency/omen tiers share one art). Same logic as BuildItemLabels.
            var pr = r.Rarity == Poe2Live.Rarity.Unique
                ? _priceBook.TryByArt(r.Art)
                : (r.Name is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
            items.Add(pr?.Name); names.Add((pr?.Name ?? r.Name ?? "unnamed item") + (r.Stack > 1 ? $" ({r.Stack})" : ""));
            var ex = pr?.Exalted * r.Stack;
            values.Add(ex is { } e && _priceBook.ExPerDivine > 1 ? e / _priceBook.ExPerDivine : null);
            if (!cfg.ShowRitual || ex is not { } total) continue;    // unknown reward → no label
            // Value tier (absolute Exalted): ≥5 ex green, <0.5 ex dim red, else amber (same palette as runeforge).
            var color = total >= 5.0 ? 0xFF83C995u : total < 0.5 ? 0xFFEE8476u : 0xFFE0B15Au;
            labels.Add(new RitualLabel(r.X, r.Y, r.W, r.H, _priceBook.Format(total, pr?.Name), color, total >= cfg.HighlightMinEx));
        }
        RitualGuideView? guide = null;
        if (cfg.RitualGuide && _priceBook.ExPerDivine > 1 && RitualGuide.Readable(view, values))
        {
            if (view.Deferring && view.Rewards.Where(r => r.FullCost >= 500).Select(r => (double)r.Cost / r.FullCost).DefaultIfEmpty(0).Max() is > 0 and < 0.5 and var fee) _ritualFee = fee;
            var plan = RitualPlanner.Plan(view.Rewards.Select((r, k) => new RitualOffer(values[k], r.FullCost == 0 ? r.Cost : view.Deferring ? r.FullCost : r.Cost, r.Deferred)).ToList(), view.Tribute, view.Rerolls, view.KingButton.W > 0, _ritualFee);
            guide = RitualGuide.Build(view, names, values, plan, _ritualFee, k => _priceBook.Format(values[k]!.Value * _priceBook.ExPerDivine, items[k]));
        }
        _ritualRender = new RitualRender(true, labels, view.Rewards, guide);
    }

    /// <summary>The price labels to draw now. The game's item tooltip opens over the neighbouring tiles, so with the mouse on an item only
    /// that item keeps its price. Render thread, every frame.</summary>
    private IReadOnlyList<RitualLabel>? VisibleRitualLabels(RitualRender rit)
    {
        if (!rit.Open) return null;
        if (_controllerMode || !OverlayNative.GetCursorPos(out var pt)) return rit.Labels;
        var (cx, cy) = ScreenToClientPoint(pt);
        bool On(float x, float y, float w, float h) => cx >= x && cx < x + w && cy >= y && cy < y + h;
        return rit.Tiles.Any(t => On(t.X, t.Y, t.W, t.H)) ? rit.Labels.Where(l => On(l.X, l.Y, l.W, l.H)).ToList() : rit.Labels;
    }

    /// <summary>Scan the visible UI tree for loot-tag text (world thread, THROTTLED + invisible-subtree
    /// pruned, so it's cheap) and match each tag's first line to a priced item by NAME — the tag's text IS
    /// the item name, so no item-entity link is needed. Publishes a spec per match (the tag's UiElement
    /// address + formatted value + highlight); the render thread reads each element's LIVE screen rect
    /// (<see cref="Poe2Live.TryUiElementRect"/> → game-computed, smooth, perfectly aligned) and draws a value
    /// chip on it. Covers everything the game already names — currency, runes, essences, fragments, IDENTIFIED
    /// uniques — leaving only UNIDENTIFIED uniques (name hidden by the game) to the world-projected reveal in
    /// <see cref="BuildItemLabels"/>. Cheap no-op when disabled or between throttle windows.</summary>
    private void UpdateLootTags(nint inGameState)
    {
        var cfg = _settings.GroundItems;
        var enabled = cfg.Categories is { Count: > 0 }
            ? new HashSet<string>(cfg.Categories, StringComparer.OrdinalIgnoreCase) : null;
        if (!cfg.Enabled || !cfg.AnchorValuesToTags || !_priceBook.IsLoaded || (enabled is null && !PriceOnHoverOnly))
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            return;
        }

        // ScanLootLabels grabs EVERY visible UI text element, including the open "Runeshape Combinations"
        // (monolith) reward panel rows ("3x Glassblower's Bauble"). Those would be priced at the UNIT value
        // (StripCount drops the "3x") and chipped on top of the runeforge stack-total chip — two overlapping
        // labels. While that panel is open you're interacting with it, not the ground, so suppress ground
        // tags (UpdateRuneforge ran earlier this tick, so PanelOpen is current).
        if (_runeforge.PanelOpen)
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            return;
        }

        var now = DateTime.UtcNow;
        if (now < _nextLootScanUtc) return;   // between scans: keep the last published specs (render re-reads rects live)
        _nextLootScanUtc = now.AddMilliseconds(LootScanThrottleMs);

        var tags = _live.ScanLootLabels(inGameState);
        if (tags.Count == 0)
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            return;
        }

        var specs = new List<LootTagSpec>();
        var seen = new HashSet<nint>();
        foreach (var (el, text) in tags)
        {
            if (!seen.Add(el)) continue;
            // The tag's text is the item name; stacks may read "5x Chaos Orb" — try the raw line, then the
            // count-stripped name. Uniques are indexed by name too, so identified-unique tags resolve here.
            var pr = _priceBook.TryByName(text) ?? _priceBook.TryByName(StripCount(text));
            if (pr is not { } p) continue;
            var group = CategoryGroup(p.Category);
            if (!PriceOnHoverOnly && (!enabled!.Contains(group) || p.Exalted < GroundFloor(group))) continue;   // category off, or below its value floor
            // Low-listing confidence: a price backed by fewer than MinQuantity live listings is flagged
            // with a "?" rather than hidden (0 volume = no data, not low confidence — see LowConfidence).
            var value = _priceBook.Format(p.Exalted, p.Name);
            if (LowConfidence(p.Quantity)) value += " ?";
            specs.Add(new LootTagSpec(el, text, value, p.Exalted >= cfg.HighlightMinEx));
        }
        _lootTags = specs.Count > 0 ? new LootTagRender(specs) : LootTagRender.Empty;
    }

    /// <summary>Hover price: resolve the item under the cursor in any item UI (inventory/stash/vendor),
    /// price it (uniques by art — works on unidentified ones — everything else by base name), and publish a
    /// <see cref="HoverPriceSpec"/> the render thread anchors beside the game tooltip. Ignores the ground
    /// value floors/toggles (hovering is explicit intent). Stacks carry per-unit + total. Throttled + gated
    /// to PoE2 foreground; publishes null when nothing priceable is hovered. World thread.</summary>
    private void UpdateHoverPrice(nint inGameState)
    {
        var cfg = _settings.HoverPrice;
        if (!cfg.Enabled || !_priceBook.IsLoaded)
        {
            if (_hoverPrice != null) _hoverPrice = null;
            if (_hoveredItem != null) _hoveredItem = null;
            return;
        }
        var now = DateTime.UtcNow;
        if (now < _nextHoverScanUtc) return;
        _nextHoverScanUtc = now.AddMilliseconds(HoverScanThrottleMs);

        // Cursor in overlay-client pixels (same space as TryUiElementRect); only while PoE2 is foreground.
        if (GetForegroundWindow() != _gameHwnd || !OverlayNative.GetCursorPos(out var pt)) { _hoverPrice = null; _hoveredItem = null; return; }
        var (cx, cy) = ScreenToClientPoint(pt);
        if (_live.TryControllerFocus(inGameState, _window.Width, _window.Height, out var fx, out var fy)) (cx, cy) = ((int)fx, (int)fy);   // the slot the controller has selected
        else if (_controllerMode) { _hoverPrice = null; _hoveredItem = null; return; }
        var hov = _live.ReadHoveredItem(inGameState, _window.Width, _window.Height, cx, cy);
        _hoveredItem = hov is { } on ? new HoveredSlot(new Box(on.BoxX, on.BoxY, on.BoxW, on.BoxH)) : null;
        if (hov is not { } h) { _hoverPrice = null; return; }

        // Ritual tribute shop: each priced tile already carries its own value chip (UpdateRitualRewards ran
        // earlier this tick), so hovering one would show the same value twice. Suppress the hover chip only
        // for the hovered item that sits on a chipped tile (cursor or hovered slot centre inside its rect).
        if (cfg.SuppressOnRitualTiles && _ritualRender is { Open: true } rit)
        {
            float hx = h.BoxX + h.BoxW * 0.5f, hy = h.BoxY + h.BoxH * 0.5f;
            foreach (var t in rit.Labels)
            {
                bool In(float px, float py) => px >= t.X && px <= t.X + t.W && py >= t.Y && py <= t.Y + t.H;
                if (In(cx, cy) || In(hx, hy)) { _hoverPrice = null; return; }
            }
        }

        // Uniques key off art (each has its own icon, and an unID unique's name is hidden); the rest off name.
        var isUnique = h.Rarity == Poe2Live.Rarity.Unique;
        var pr = isUnique ? _priceBook.TryByArt(h.Art)
                          : (h.Name is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
        if (pr is not { } p) { _hoverPrice = null; return; }

        // Anchored to the item icon (small slot), so keep it to two short lines: the headline stack TOTAL,
        // and a per-unit breakdown beneath it for stacks (empty for singles). Both stay narrow so they line up.
        var stack = h.Stack > 1 ? h.Stack : 1;
        var text = _priceBook.Format(p.Exalted * stack, p.Name);
        var sub = stack > 1 ? $"{stack} × {_priceBook.Format(p.Exalted, p.Name)}" : "";
        // Same low-listing "?" confidence flag as the ground overlay (shared MinQuantity threshold).
        if (LowConfidence(p.Quantity)) text += " ?";
        var highlight = p.Exalted * stack >= cfg.HighlightMinEx;

        _hoverPrice = new HoverPriceRender(new HoverPriceSpec(
            h.BoxX, h.BoxY, h.BoxW, h.BoxH, text, sub, highlight));
    }

    /// <summary>Which of the game's windows are open and where, four times a second. World thread.</summary>
    private void UpdateGameWindows(nint inGameState)
    {
        var now = Environment.TickCount64;
        if (now < _nextWindowScan) return;
        _nextWindowScan = now + 250;
        float w = _window.Width, h = _window.Height;
        // What has been there since the interface was built is part of the HUD, not a window somebody opened.
        var tall = _live.TallElements(inGameState, w, h).Where(e => PanelLayout.IsWindow(new Box(e.X, e.Y, e.W, e.H), w, h)).ToList();
        if (_live.UiRoot(inGameState) is var root && root != _windowRoot) { _windowRoot = root; _alwaysThere = tall.Select(e => e.El).ToHashSet(); }
        else _alwaysThere.IntersectWith(tall.Select(e => e.El));
        _gameWindows = tall.Where(e => _controllerMode || !_alwaysThere.Contains(e.El)).Select(e => new Box(e.X, e.Y, e.W, e.H)).Distinct().ToArray();
    }

    /// <summary>Strip a leading "&lt;count&gt;x " from a stack tag ("5x Chaos Orb" → "Chaos Orb") so the name
    /// matches the PriceBook key; returns the input trimmed when there's no count prefix.</summary>
    private static string StripCount(string raw)
    {
        var name = raw?.Trim() ?? "";
        var i = 0;
        while (i < name.Length && char.IsDigit(name[i])) i++;
        return i > 0 && i < name.Length && (name[i] == 'x' || name[i] == 'X')
            ? name[(i + 1)..].TrimStart() : name;
    }

    /// <summary>Resolve every runeshape-monolith device in the area (the persistent Expedition2Encounter
    /// POI entities, already in <see cref="_entities"/>), read its hole count + anchor rune off the device→
    /// station chain, compute the rewards it will offer (<see cref="RuneMonolithCatalog"/>, level-gated),
    /// price each via the PriceBook, and publish a value-coloured <see cref="MonolithRender"/> bundle. Works
    /// area-wide and BEFORE the panel is opened (the station persists out of the network bubble).</summary>
    private void UpdateMonoliths(nint areaInstance, int areaLevel, uint areaHash)
    {
        var cfg = _settings.Monoliths;
        if (!cfg.Enabled || !_priceBook.IsLoaded || !_monoCatalog.IsLoaded)
        {
            if (_monoRender.Markers.Count > 0) _monoRender = MonolithRender.Empty;
            return;
        }

        if (_monoIdentArea != areaHash) { _monoIdentArea = areaHash; _monoIdent.Clear(); }
        var markers = new List<MonolithMarker>();
        var ids = new List<uint>();
        foreach (var e in _entities)
        {
            if (e.Metadata.IndexOf("Expedition2Encounter", StringComparison.OrdinalIgnoreCase) < 0) continue;
            var m = _live.ReadMonolith(e.Address);
            if (!m.Resolved) continue;
            if (cfg.HideCollected && m.Collected) continue;

            var offers = _monoCatalog.Offers(m.AnchorIdx, m.AnchorPos, m.HoleCount, m.IsUnique, areaLevel);
            var rewards = new List<MonolithReward>(offers.Count);
            double best = 0; var bestName = ""; var bestTrade = false;
            foreach (var o in offers)
            {
                var ex = o.Name.Length > 0 && _priceBook.TryByName(o.Name) is { } pr ? pr.Exalted * Math.Max(1, o.Count) : 0;
                bool trade = false, pending = false;
                // Level-20 Kalguran gems have no poe.ninja market → official trade API (lazy, throttled, cached).
                if (ex <= 0 && o.IsGemLevel20 && o.Name.Length > 0 && cfg.TradeGemPrices)
                {
                    var tp = _tradeGems.TryGet(o.Name, out pending);
                    if (tp is { Found: true } t) { ex = t.Exalted * Math.Max(1, o.Count); trade = true; }
                }
                rewards.Add(new MonolithReward(o.Name.Length > 0 ? o.Name : o.Description, o.Count, ex, o.Size, o.Runes, trade, pending));
                if (ex > best) { best = ex; bestName = o.Name; bestTrade = trade; }
            }
            // Whole-structure value gate: below the floor, surface nothing (no icon/panel) — and, because
            // BuildNavTargets keys auto-pathing off a surviving marker, no auto-route either.
            if (cfg.MinValueEx > 0 && best < cfg.MinValueEx) continue;
            rewards.Sort((a, b) => b.Ex.CompareTo(a.Ex));

            var anchor = m.IsUnique ? "Unique" : m.AnchorIdx >= 0 ? _monoCatalog.RuneName(m.AnchorIdx) : "?";
            markers.Add(new MonolithMarker(
                e.Grid, m.HoleCount, m.IsUnique, m.Collected, anchor, best, bestName,
                MonolithColor(best, cfg.HighlightMinEx), rewards, bestTrade));
            ids.Add(e.Id);
        }
        // Identity colours only for the monoliths the panel lists (top MonoPanelMax by value, same order as
        // OverlayRenderer.DrawMonolithPanel); every other ring stays white.
        var top = Enumerable.Range(0, markers.Count).OrderByDescending(i => markers[i].BestEx).Take(MonoPanelMax).ToHashSet();
        for (var i = 0; i < markers.Count; i++)
            markers[i] = markers[i] with { IdentColor = top.Contains(i) ? MonolithIdentColor(ids[i]) : 0xFFFFFFFFu };
        _monoRender = new MonolithRender(areaHash, markers);
    }

    // Per-monolith IDENTITY colour (map ring == its panel entry), stable for the area: assigned in first-seen order.
    private static readonly uint[] MonoIdentPalette =
    {
        0xFF4FC3F7u, 0xFFFF8A65u, 0xFFBA68C8u, 0xFFAED581u, 0xFFFFD54Fu, 0xFFF06292u,
        0xFF4DB6ACu, 0xFF9575CDu, 0xFFE0E0E0u, 0xFFFFB74Du, 0xFF81D4FAu, 0xFFDCE775u,
    };
    public const int MonoPanelMax = 6; // the Monoliths panel lists this many (by value); only these get an identity colour
    private readonly Dictionary<uint, int> _monoIdent = new();
    private uint _monoIdentArea;
    private uint MonolithIdentColor(uint entityId)
    {
        if (!_monoIdent.TryGetValue(entityId, out var i)) _monoIdent[entityId] = i = _monoIdent.Count;
        return MonoIdentPalette[i % MonoIdentPalette.Length];
    }

    // ── Grand Expedition route planner (world thread) ──────────────────────────────────────────────────
    private sealed record ExpPlanRender(uint AreaHash, ExpeditionPlanView? View)
    {
        public static readonly ExpPlanRender Empty = new(0, null);
    }
    private volatile ExpPlanRender _expPlanRender = ExpPlanRender.Empty;
    private uint _expArea;
    // Markers/relics/chests/explosives stream in and out with the network bubble → cache every one seen in this area (by
    // entity id). Targets (markers/chests/relics) are NEVER dropped before the detonation (they can't vanish before it —
    // a stream-out or a missed entity walk must not change the plan inputs); an explosive is dropped only when it has been
    // missing for ExpGoneChecks checks in a row while the player is close enough that it SHOULD be streamed in (= the
    // player undid it / it detonated). The whole cache is dropped on an area change. A marker's kind (ordinary / chest
    // type) comes from its MinimapIcons.dat id (Poe2Live.ReadMinimapIconId, cached per entity).
    private readonly record struct ExpTarget(NumVec2 Pos, ExpeditionTargetKind Kind);
    private readonly Dictionary<uint, ExpTarget> _expTargets = new();
    private readonly Dictionary<uint, NumVec2> _expExplosives = new();
    private readonly Dictionary<uint, int> _expGoneStreak = new();   // explosive id → consecutive checks it was missing nearby
    // Remnants: the last GOOD read per entity id — a transient read failure or a stream-out keeps it; collected → dropped.
    private readonly Dictionary<uint, (Poe2Live.EntityDot E, Poe2Live.MonolithState M)> _expRemCache = new();
    private NumVec2? _expDetonator;
    private nint _expHudEl;
    private long _expHudNextMs, _expNextMs, _expFirstSeenMs;
    private int _expModScans;
    private bool _expModsSeen;
    private float _expModRangePct, _expModRadiusPct;
    private int _expMinRuneSlots;                            // "All Verisium Remnants have at least N Rune slots" map mod (0 = not seen)
    private int _expSig;                                     // view signature (re-publish only when something shown changed)
    // The current (possibly frozen) plan and what it was computed on — see UpdateExpeditionPlanner for the replan rules.
    private ExpeditionPlanner.Plan? _expPlan;
    private uint[] _expPlanPlacedIds = Array.Empty<uint>(); // placed chain the plan was computed on (its fixed prefix)
    private ExpeditionInputs? _expPlanInputs;                // what the plan was computed on
    private bool _expPlanAssumed;                            // … with a guessed number of explosives
    private HashSet<uint> _expPlanRemIds = new(), _expPlanChestIds = new();    // remnants / high-value chests it knew
    private int _expPlanTotal, _expReplanSeen, _expReplans;
    private int _expPendingSig, _expPendingCount;            // Preparation debounce: changed input state + checks in a row seen
    private string _expPlanReason = "";
    private int _expMatchKey;                                // placed-set key of the cached match (null cache = chain broken)
    private int[]? _expMatchCache;
    private readonly ExpeditionBudget _expBudget = new();
    private const float ExpStreamCheckDist = 60f;   // grid; well inside the entity network bubble
    private const int ExpGoneChecks = 2;            // an explosive must be missing this many checks (500 ms apart) in a row
    private const int ExpSettleChecks = 2;          // Preparation: a changed input state must be seen this many checks in a row
    private const long ExpFirstPlanSettleMs = 1500; // first plan of an area: wait this long after the detonator appears…
    private const long ExpTerrainWaitMs = 4000;     // …and for the terrain grid (up to this long) — no half-loaded first plan
    private const double ExpChangeMinGainEx = 1.0;  // a "choose" (⚠) also needs at least this absolute gain (Exalted)
    /// <summary>Tag/panel prefix of a high-value remnant the plan doesn't cover (the renderer colours these lines red).</summary>
    public const string ExpMissedPrefix = "⚠ off route: ";
    // Phase detection (see UpdateExpeditionPlanner 2b): detonator entity, latched "detonated".
    private bool? _expDetUsed;                              // the detonator's last "activated"
    private nint _expDetAddr;
    private bool _expDetonated;
    // Offered reward set per remnant (catalog, level-gated), keyed by anchor/holes/level — recomputed only when those change.
    private readonly Dictionary<uint, (int Key, List<RuneMonolithCatalog.Offer> Offers)> _expOffers = new();

    /// <summary>A remnant with its reward decision (see <see cref="ExpReadRemnant"/>). <see cref="ValueEx"/> = what the
    /// remnant is worth to the planner (best offered reward; the current one when fixed); <see cref="RerollCand"/> = passes
    /// the ↻ thresholds (the per-map cap is applied afterwards, cheapest first).</summary>
    private sealed record ExpRem(Poe2Live.EntityDot E, Poe2Live.MonolithState M, IReadOnlyList<int> Prop, IReadOnlyList<int> PropTiers,
        string CurName, int CurCount, double CurEx, string BestName, int BestCount, double BestEx, bool BestIsCurrent,
        ExpeditionDecision Decision, double ValueEx, bool RerollCand);

    private static readonly System.Text.RegularExpressions.Regex ExpModRx = new(
        @"(\d+)%\s+(increased|reduced)\s+.*Explosive\s+(Placement Range|Radius)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    // "All Verisium Remnants have at least 6 Rune slots" (wording UNVERIFIED — matched loosely; the texts are logged once per
    // area as "[expedition] map mods: …" so the real line can be confirmed).
    private static readonly System.Text.RegularExpressions.Regex ExpRuneSlotRx = new(
        @"Remnants?\b.*?(?:at least|minimum(?:\s+of)?)\s+(\d+)\s+(?:\w+\s+)?Rune\s*Slots?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Chest kind from a chest marker's MinimapIcons.dat id (✓ live 2026-12-19); "" / non-chest id = ordinary marker.</summary>
    private static ExpeditionTargetKind ExpChestKind(string iconId) => iconId switch
    {
        "RewardChestCurrencyRare" => ExpeditionTargetKind.CurrencyRare,
        "RewardChestUnique" => ExpeditionTargetKind.Unique,
        "RewardChestMaps" => ExpeditionTargetKind.Maps,
        "RewardChestRunes" => ExpeditionTargetKind.Runes,
        "RewardChestCurrency" => ExpeditionTargetKind.Currency,
        _ when iconId.StartsWith("RewardChest", StringComparison.Ordinal) => ExpeditionTargetKind.Generic,
        _ => ExpeditionTargetKind.Marker,
    };

    private static float ExpTargetWeight(ExpeditionTargetKind k, ExpeditionTargetWeights w) => k switch
    {
        ExpeditionTargetKind.CurrencyRare => w.CurrencyRare,
        ExpeditionTargetKind.Unique => w.Unique,
        ExpeditionTargetKind.Maps => w.Maps,
        ExpeditionTargetKind.Runes => w.Runes,
        ExpeditionTargetKind.Currency => w.Currency,
        ExpeditionTargetKind.Generic => w.Generic,
        ExpeditionTargetKind.Relic => w.Relic,
        _ => w.Marker,
    };

    /// <summary>Grand Expedition planner: gathers the detonator, placed explosives (chain order = entity-id order), remnants
    /// (Expedition2Encounter → <see cref="Poe2Live.ReadMonolith"/>: recipe, propagated runes, fixed flag; last good read kept),
    /// cached markers/chests/relics (weighted by kind) and the explosives-left HUD counter, then runs <see cref="ExpeditionPlanner"/>
    /// (≤2 Hz check). Publishes an immutable <see cref="ExpeditionPlanView"/>.
    /// <para>OBJECTIVE: each remnant enters the planner with a value in target-weight units = best offered reward (divines)
    /// × <c>RemnantWeightPerDiv</c> + its best propagated rune tier + 1; ≥ <c>HighValueDiv</c> divines = PRIORITY (never
    /// dropped/traded while something cheaper can go). A high-value remnant the plan still doesn't cover is flagged
    /// "⚠ off route" (red) on the map and at the top of the panel.</para>
    /// <para>REPLAN RULES. The input is split into named components (remnants, recipes, fixed, propagate, values, chests,
    /// markers, detonator, range/radius, budget, settings, terrain); every replan logs which ones changed.
    /// <list type="bullet">
    /// <item>First plan of an area: only once the inputs settled (detonator seen ≥ 1.5 s, terrain grid loaded or 4 s
    /// passed, same input state on 2 checks in a row) — no half-loaded first plan that flips a second later.</item>
    /// <item>Preparation (nothing placed): any component except "recipes" (picking a reward only updates the tag) re-plans,
    /// but only after the new state was seen on <see cref="ExpSettleChecks"/> checks in a row (an alternating read never
    /// re-plans).</item>
    /// <item>Placement (≥1 placed, FreezeRoute): the plan is FROZEN — terrain re-reads, budget/HUD changes, recipe / reward
    /// picks, propagation, prices, markers streaming do NOT re-plan. Only: the "replan now" action; an already-placed
    /// explosive removed; a placed explosive matching no planned point (deviation, MatchTolerance); the rest of the chain no
    /// longer legal; a NEW remnant not in the plan; a NEW chest of weight ≥ <c>ReplanChestMinWeight</c> not covered by the
    /// plan. An area change drops everything.</item>
    /// <item><c>FreezeRoute = false</c>: v1 behaviour (any component change or new placement re-plans at once).</item>
    /// </list></para>
    /// <para>PHASES (<see cref="ExpeditionPhase"/>): Preparation = nothing placed; Placement = ≥1 placed; Detonated (latched per
    /// area, hides everything when <c>HideAfterDetonation</c>; no planner work) = the detonator
    /// says "activated" (<see cref="Poe2Live.DetonatorUsed"/>; explosives taken back are not a detonation). Remnant decisions: <see cref="ExpReadRemnant"/>
    /// + the soft per-map reroll cap (see <see cref="ExpeditionPlannerSettings.RerollMaxPerMap"/>).</para></summary>
    private void UpdateExpeditionPlanner(nint inGameState, uint areaHash, string areaCode, NumVec2 player, int areaLevel)
    {
        var cfg = _settings.ExpeditionPlanner;
        if (areaHash != _expArea)
        {
            _expArea = areaHash;
            _expTargets.Clear(); _expExplosives.Clear(); _expGoneStreak.Clear(); _expRemCache.Clear(); _expDetonator = null;
            _expHudEl = 0; _expHudNextMs = 0; _expModScans = 0; _expModsSeen = false; _expFirstSeenMs = 0;
            _expModRangePct = 0f; _expModRadiusPct = 0f; _expMinRuneSlots = 0; _expSig = 0;
            _expPlan = null; _expPlanPlacedIds = Array.Empty<uint>(); _expPlanReason = "";
            _expPlanInputs = null; _expPlanRemIds = new(); _expPlanChestIds = new(); _expPendingSig = 0; _expPendingCount = 0;
            _expMatchKey = 0; _expMatchCache = null; _expBudget.Reset();
            _expDetAddr = 0; _expDetUsed = null; _expDetonated = false;
            _expOffers.Clear();
            if (_expPlanRender.View != null) _expPlanRender = ExpPlanRender.Empty;
        }
        if (!cfg.Enabled)
        {
            if (_expPlanRender.View != null) { _expPlanRender = ExpPlanRender.Empty; _expSig = 0; }
            _expPlan = null;
            return;
        }
        var now = Environment.TickCount64;
        if (now < _expNextMs) return;
        _expNextMs = now + 500;

        // 1) entities → caches
        _expDetAddr = 0;
        var seen = new HashSet<uint>();
        var remnantEnts = new List<Poe2Live.EntityDot>();
        foreach (var e in _entities)
        {
            var m = e.Metadata;
            if (m.IndexOf("Expedition", StringComparison.Ordinal) < 0) continue;
            if (m.Contains("Expedition/ExpeditionDetonator", StringComparison.Ordinal)) { _expDetonator = e.Grid; _expDetAddr = e.Address; }
            else if (m.Contains("Expedition/ExpeditionExplosive", StringComparison.Ordinal))
            {
                if (m.Contains("Fuse", StringComparison.Ordinal)) continue;
                _expExplosives[e.Id] = e.Grid; seen.Add(e.Id);
            }
            else if (m.Contains("Expedition/ExpeditionMarker", StringComparison.Ordinal))
            {
                _expTargets[e.Id] = new ExpTarget(e.Grid, ExpChestKind(_live.ReadMinimapIconId(e.Address))); seen.Add(e.Id);
            }
            else if (m.Contains("Expedition/ExpeditionRelic", StringComparison.Ordinal)) { _expTargets[e.Id] = new ExpTarget(e.Grid, ExpeditionTargetKind.Relic); seen.Add(e.Id); }
            else if (m.Contains("Expedition2/Expedition2Encounter", StringComparison.Ordinal)) remnantEnts.Add(e);
        }
        if (_expDetonator is not { } det)
        {
            if (_expPlanRender.View != null) _expPlanRender = ExpPlanRender.Empty;
            return;   // no expedition here (or detonator never streamed in yet)
        }
        if (_expFirstSeenMs == 0) _expFirstSeenMs = now;
        List<uint>? gone = null;
        if (_expDetonated)   // targets only vanish when unearthed (= after the detonation)
            foreach (var (id, t) in _expTargets)
                if (!seen.Contains(id) && NumVec2.Distance(t.Pos, player) < ExpStreamCheckDist) (gone ??= new()).Add(id);
        foreach (var (id, p) in _expExplosives)
        {
            if (seen.Contains(id) || NumVec2.Distance(p, player) >= ExpStreamCheckDist) { _expGoneStreak.Remove(id); continue; }
            var n = _expGoneStreak.GetValueOrDefault(id) + 1;
            _expGoneStreak[id] = n;
            if (n >= ExpGoneChecks) (gone ??= new()).Add(id);   // missing twice in a row → really gone (one missed walk isn't)
        }
        if (gone != null)
        {
            foreach (var id in gone) { _expTargets.Remove(id); _expExplosives.Remove(id); _expGoneStreak.Remove(id); }
        }

        // 2) HUD explosives counter (+ map-mod texts) — the UI search is throttled; the counter read is cheap.
        var wantMods = cfg.AutoMapMods && !_expModsSeen && _expModScans < 4;
        if ((_expHudEl == 0 || wantMods) && now >= _expHudNextMs)
        {
            _expHudNextMs = now + 3000;
            var scan = _live.ScanExpeditionUi(inGameState, wantMods);
            if (scan.HudElement != 0) _expHudEl = scan.HudElement;
            if (wantMods) ExpParseMapMods(scan.ExplosiveTexts);
        }
        var hudLeft = _live.ReadExpeditionExplosivesLeft(_expHudEl);
        if (hudLeft < 0) _expHudEl = 0;

        var placedIds = _expExplosives.Keys.Order().ToArray();
        var placedOrdered = placedIds.Select(id => _expExplosives[id]).ToList();

        // 2b) phase. Detonated = the detonator itself says so (kept while it is out of range). "Replan now" shows the plan again anyway.
        if (_live.DetonatorUsed(_expDetAddr) is { } used && used != _expDetUsed)
        {
            _expDetUsed = used;
            if (used) ExpMarkDetonated("detonator activated"); else _expDetonated = false;
        }
        var replanReq = ExpeditionPlannerSettings.ReplanRequests;
        if (_expDetonated && replanReq != _expReplanSeen)
        {
            _expDetonated = false;
            Console.WriteLine("[expedition] detonated phase cleared (replan requested)");
        }
        if (_expDetonated && cfg.HideAfterDetonation)
        {
            if (_expPlanRender.AreaHash != areaHash || _expPlanRender.View is not { Phase: ExpeditionPhase.Detonated })
                _expPlanRender = new ExpPlanRender(areaHash, new ExpeditionPlanView(ExpeditionPhase.Detonated, det, det,
                    Array.Empty<ExpeditionStepView>(), Array.Empty<ExpeditionRemnantView>(), Array.Empty<ExpeditionChestView>(), 0f,
                    ExpeditionPlanView.PhaseName(ExpeditionPhase.Detonated), Array.Empty<string>(),
                    new[] { "planner hidden after the detonation (\"replan now\" shows it again)" },
                    cfg.ShowPanel, false, false, false, 0, 0f, ExpeditionBudget.IsGrand(areaCode)));
            _expSig = 0;
            return;
        }
        var phase = placedOrdered.Count == 0 ? ExpeditionPhase.Preparation : ExpeditionPhase.Placement;

        var grand = ExpeditionBudget.IsGrand(areaCode);
        var total = _expBudget.Total(hudLeft, placedOrdered.Count, grand ? cfg.DefaultExplosives : cfg.MapExplosives);
        // The Atlas passives add explosives to the ones in maps: what the game shows here is the best guess for the next map.
        if (!grand && hudLeft > 0 && placedOrdered.Count == 0 && cfg.MapExplosives != hudLeft)
        {
            Console.WriteLine($"[expedition] explosives in a map: {cfg.MapExplosives} -> {hudLeft}");
            cfg.MapExplosives = hudLeft; _settings.Save();
        }
        var budget = Math.Max(0, total - placedOrdered.Count);
        var modR = cfg.AutoMapMods ? _expModRangePct : 0f;
        var modA = cfg.AutoMapMods ? _expModRadiusPct : 0f;
        // The Atlas passives lengthen the range: a step the game accepted in a map is possible in the next one too.
        if (!grand)
            for (var i = 0; i < placedOrdered.Count; i++)
                if (NumVec2.Distance(i == 0 ? det : placedOrdered[i - 1], placedOrdered[i]) is var step && modR == 0f && cfg.ExtraRangePct == 0f && step > cfg.MapRange + 1f && step < cfg.MapRange * 2f)
                {
                    Console.WriteLine($"[expedition] range in a map: {cfg.MapRange:F0} -> {step:F0}");
                    cfg.MapRange = step; _settings.Save();
                }
        var range = (grand ? cfg.BaseRange : cfg.MapRange) * MathF.Max(0.1f, 1f + (modR + cfg.ExtraRangePct) / 100f);
        var radius = (grand ? cfg.BaseRadius : cfg.MapRadius) * MathF.Max(0.1f, 1f + (modA + cfg.ExtraRadiusPct) / 100f);
        var w = cfg.Weights ?? new ExpeditionTargetWeights();

        // Terrain: the planner only sees a walkability predicate over the (immutable per instance) grid snapshot.
        Func<int, int, bool>? walk = null;
        if (cfg.UseTerrain && _terrain is { Width: > 0, Height: > 0 } ter)
        {
            var wa = ter.Walkable; int tw = ter.Width, th = ter.Height;
            walk = (x, y) => (uint)x < (uint)tw && (uint)y < (uint)th && wa[y * tw + x] != 0;
        }

        // 3) remnants (current recipe, offered set, priced, decision — see ExpReadRemnant). The LAST GOOD read per remnant is
        // kept: a failed read or a remnant streaming out of the bubble never removes it (that alone used to re-plan).
        var cat = _monoCatalog;
        // live poe.ninja rates when loaded, else the configured fallbacks (Divine ≈ 355 ex, Liquid Verisium ≈ 20 ex)
        var divEx = _priceBook.IsLoaded && _priceBook.ExPerDivine > 1 ? _priceBook.ExPerDivine : Math.Max(0, cfg.FallbackExPerDiv);
        foreach (var e in remnantEnts)
        {
            var m = _live.ReadMonolith(e.Address);
            if (!m.Resolved) continue;
            if (m.Collected) _expRemCache.Remove(e.Id); else _expRemCache[e.Id] = (e, m);
        }
        var aggressive = _expMinRuneSlots >= 5;
        var verisiumLive = ExpPrice("Liquid Verisium", 1, false);
        var verisiumEx = verisiumLive > 0 ? verisiumLive : Math.Max(0, cfg.FallbackVerisiumEx);
        var rerollMaxEx = (aggressive ? cfg.RerollAggressiveCostMultiple : cfg.RerollCostMultiple) * verisiumEx;
        var rems = new List<ExpRem>();
        foreach (var (_, (e, m)) in _expRemCache) rems.Add(ExpReadRemnant(e, m, areaLevel, cfg, rerollMaxEx));
        rems.Sort((a, b) => a.E.Id.CompareTo(b.E.Id));
        bool HighValue(ExpRem r) => divEx > 0 && r.ValueEx >= cfg.HighValueDiv * divEx;
        double ValueW(ExpRem r) => (divEx > 0 ? r.ValueEx / divEx * cfg.RemnantWeightPerDiv : 0) + (r.PropTiers.Count > 0 ? r.PropTiers.Max() : 0) + 1.0;
        bool HighChest(ExpTarget t) => t.Kind != ExpeditionTargetKind.Marker && ExpTargetWeight(t.Kind, w) >= cfg.ReplanChestMinWeight;

        // 4) input components (named, so every replan can say WHAT changed)
        var inputs = new ExpeditionInputs(); var comps = inputs.Parts;
        void Comp(string name, string info, Action<ExpeditionInputs.Mark> f) => inputs.Set(name, info, f);
        Comp("remnants", rems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), h => { foreach (var r in rems) { h.Add(r.E.Id); h.Add((int)r.E.Grid.X); h.Add((int)r.E.Grid.Y); } });
        Comp("recipes", "", h => { foreach (var r in rems) h.Add(r.M.RecipeId); });
        Comp("fixed", rems.Count(r => r.M.Fixed).ToString(System.Globalization.CultureInfo.InvariantCulture), h => { foreach (var r in rems) h.Add(r.M.Fixed); });
        Comp("propagate", "", h => { foreach (var r in rems) { h.Add(r.E.Id); foreach (var p in r.Prop) h.Add(p); } });
        Comp("values", "", h => { foreach (var r in rems) { h.Add(HighValue(r)); h.Add((int)Math.Round(ValueW(r))); } });
        var chestN = _expTargets.Count(kv => kv.Value.Kind != ExpeditionTargetKind.Marker);
        Comp("chests", chestN.ToString(System.Globalization.CultureInfo.InvariantCulture), h => { foreach (var kv in _expTargets.OrderBy(kv => kv.Key)) if (kv.Value.Kind != ExpeditionTargetKind.Marker) { h.Add(kv.Key); h.Add((int)kv.Value.Kind); } });
        Comp("markers", (_expTargets.Count - chestN).ToString(System.Globalization.CultureInfo.InvariantCulture), h => { foreach (var kv in _expTargets.OrderBy(kv => kv.Key)) if (kv.Value.Kind == ExpeditionTargetKind.Marker) h.Add(kv.Key); });
        Comp("detonator", "", h => { h.Add((int)det.X); h.Add((int)det.Y); });
        Comp("range/radius", $"{range:F0}/{radius:F0}", h => { h.Add(range); h.Add(radius); });
        Comp("budget", total.ToString(System.Globalization.CultureInfo.InvariantCulture), h => h.Add(total));
        Comp("settings", "", h =>
        {
            h.Add(cfg.TierWeight); h.Add(cfg.OverlapPenalty); h.Add(cfg.UseTerrain); h.Add(cfg.RemnantWeightPerDiv); h.Add(cfg.HighValueDiv);
            h.Add(w.CurrencyRare); h.Add(w.Unique); h.Add(w.Maps); h.Add(w.Runes); h.Add(w.Currency); h.Add(w.Generic); h.Add(w.Marker); h.Add(w.Relic);
        });
        Comp("terrain", walk == null ? "none" : "grid", h => h.Add(walk != null ? _terrain?.Shape ?? 0UL : 0UL));
        var changed = inputs.ChangedSince(_expPlanInputs);
        string Describe(IEnumerable<string> names) => string.Join(", ", names.Select(n =>
            _expPlanInputs is { } was && was.Parts.TryGetValue(n, out var o) && o.Info != comps[n].Info && comps[n].Info.Length > 0 ? $"{n} {o.Info}→{comps[n].Info}" : n));
        // Preparation debounce over every component but "recipes"; true once the same changed state was seen N checks in a row
        bool Settled()
        {
            var h = new HashCode();
            foreach (var kv in comps.OrderBy(kv => kv.Key, StringComparer.Ordinal)) if (kv.Key != "recipes") h.Add(kv.Value.Sig);
            var s = h.ToHashCode();
            if (s == _expPendingSig) _expPendingCount++; else { _expPendingSig = s; _expPendingCount = 1; }
            return _expPendingCount >= ExpSettleChecks;
        }

        // 5) keep the frozen plan, or re-plan (see the summary for the rules)
        string? reason = null;
        var quiet = false;   // ordinary markers streaming in (Preparation) re-plan without a log line
        int[]? match = null;
        var prefix = new HashSet<uint>(_expPlanPlacedIds);
        var newIds = placedIds.Where(id => !prefix.Contains(id)).ToArray();
        if (_expPlan is null)
        {
            var age = now - _expFirstSeenMs;
            var ready = age >= ExpFirstPlanSettleMs && (walk != null || !cfg.UseTerrain || age >= ExpTerrainWaitMs);
            if (Settled() && ready) reason = "new plan";
            else return;   // still settling — nothing shown yet
        }
        else if (replanReq != _expReplanSeen) reason = "requested";
        else if (_expPlanPlacedIds.Any(id => !_expExplosives.ContainsKey(id))) reason = "explosive removed";
        else if (!cfg.FreezeRoute)
        {
            if (changed.Count > 0) reason = "inputs changed: " + Describe(changed);
            else if (newIds.Length > 0) reason = "explosive placed";
        }
        else if (placedIds.Length == 0)
        {
            // Preparation: everything but a reward pick is material — once it has settled
            var mat = changed.Where(c => c != "recipes").ToList();
            if (mat.Count == 0) _expPendingCount = 0;
            else if (Settled()) { reason = "inputs changed: " + Describe(mat); quiet = mat.All(c => c == "markers"); }
        }
        else
        {
            // Placement — FROZEN: only a new remnant / new high-value chest, or the placed chain itself, can re-plan
            var newRem = rems.Where(r => !_expPlanRemIds.Contains(r.E.Id)).Select(r => r.E.Id).ToList();
            var circles = new List<NumVec2>(placedOrdered); circles.AddRange(_expPlan.Steps.Select(s => s.Pos));
            var newChest = _expTargets.Where(kv => HighChest(kv.Value) && !_expPlanChestIds.Contains(kv.Key)
                                                   && !circles.Any(c => NumVec2.Distance(c, kv.Value.Pos) <= radius)).ToList();
            if (_expPlanAssumed && _expBudget.Read && total != _expPlanTotal) reason = $"explosives {_expPlanTotal}→{total}";   // planned on a guess
            else if (newRem.Count > 0) reason = $"new remnant {string.Join(",", newRem)}";
            else if (newChest.Count > 0) reason = "new chest " + string.Join(", ", newChest.Select(kv => $"{kv.Value.Kind}#{kv.Key}"));
            else if (newIds.Length > 0)
            {
                // matching + chain check only when the placed set changed since the last check (the fuse check may path-search)
                var mk = new HashCode(); mk.Add(_expReplans); mk.Add(cfg.MatchTolerance); foreach (var id in newIds) mk.Add(id);
                var mkV = mk.ToHashCode();
                if (mkV == _expMatchKey && _expMatchCache != null) match = _expMatchCache;
                else
                {
                    var planned = _expPlan.Steps.Select(s => s.Pos).ToList();
                    match = ExpeditionPlanner.MatchPlaced(planned, newIds.Select(id => _expExplosives[id]).ToList(), cfg.MatchTolerance);
                    if (match.All(i => i >= 0))
                    {
                        var remaining = Enumerable.Range(0, planned.Count).Where(i => Array.IndexOf(match, i) < 0).Select(i => planned[i]).ToList();
                        if (!ExpeditionPlanner.ChainLegal(placedOrdered[^1], remaining, range, walk, cfg.MatchTolerance)) match = null;
                    }
                    _expMatchKey = mkV; _expMatchCache = match;
                }
                if (match is null) reason = "chain broken";
                else if (match.Any(i => i < 0)) reason = "deviation";
            }
        }

        if (reason != null)
        {
            _expReplanSeen = replanReq; _expPendingCount = 0; match = null;
            var inputRems = rems.Select(r => new ExpeditionPlanner.Remnant(r.E.Id, r.E.Grid, r.Prop, r.PropTiers, ValueW(r), HighValue(r))).ToList();
            var targetsIn = _expTargets.OrderBy(kv => kv.Key)
                .Select(kv => new ExpeditionPlanner.Target(kv.Key, kv.Value.Pos, ExpTargetWeight(kv.Value.Kind, w))).ToList();
            _expPlan = ExpeditionPlanner.Compute(new ExpeditionPlanner.Input(det, placedOrdered, inputRems, targetsIn, budget, range, radius,
                cfg.TierWeight, walk, cfg.OverlapPenalty));
            _expPlanPlacedIds = placedIds; _expPlanInputs = inputs; _expPlanTotal = total; _expPlanAssumed = !_expBudget.Read;
            _expPlanRemIds = rems.Select(r => r.E.Id).ToHashSet();
            _expPlanChestIds = _expTargets.Where(kv => HighChest(kv.Value)).Select(kv => kv.Key).ToHashSet();
            _expPlanReason = reason; _expReplans++;
            if (!quiet)
            {
                var inPlan = _expPlan.AlreadyCovered.Concat(_expPlan.Order).ToHashSet();
                var remDiv = divEx > 0 ? rems.Where(r => inPlan.Contains(r.E.Id)).Sum(r => r.ValueEx) / divEx : 0;
                Console.WriteLine($"[expedition] plan ({reason}): {_expPlan.Used}/{budget} explosives, remnants {inPlan.Count}/{rems.Count} " +
                                  $"({remDiv:F1} div, value {_expPlan.RemnantValue:F1}) + chests/markers {_expPlan.WeightCovered:F1}, " +
                                  $"{placedOrdered.Count} placed, {_expPlan.ImproveMoves} moves, {_expPlan.ComputeMs:F1} ms");
            }
        }
        var plan = _expPlan!;

        // activation order over the whole chain: remnants the plan's placed prefix covers, then the planned order
        var orderIdx = new Dictionary<uint, int>();
        foreach (var id in plan.AlreadyCovered.Concat(plan.Order)) if (!orderIdx.ContainsKey(id)) orderIdx[id] = orderIdx.Count + 1;
        // reroll cap per map: remnants already rerolled (fixed) count; the cheapest in-plan candidates get the rest
        var spend = cfg.SpendsVerisium(grand);     // off = never advise a reroll: the rest of the advice stays
        var rerollCap = !spend ? 0 : aggressive ? cfg.RerollMaxPerMapAggressive : cfg.RerollMaxPerMap;
        var rerollUsed = rems.Count(r => r.M.Fixed);
        var rerollIds = rems.Where(r => r.RerollCand && orderIdx.ContainsKey(r.E.Id))
            .OrderBy(r => r.BestEx).ThenBy(r => r.E.Id).Take(Math.Max(0, rerollCap - rerollUsed)).Select(r => r.E.Id).ToHashSet();
        var doneIds = new HashSet<uint>();   // remnants inside a CURRENTLY placed explosion
        foreach (var r in rems)
            foreach (var p in placedOrdered) if (NumVec2.Distance(p, r.E.Grid) <= radius) { doneIds.Add(r.E.Id); break; }
        var missedIds = rems.Where(r => HighValue(r) && !doneIds.Contains(r.E.Id) && !orderIdx.ContainsKey(r.E.Id)).Select(r => r.E.Id).ToHashSet();

        // 6) view — only rebuilt when something it shows changed
        var vs = new HashCode();
        vs.Add(_expReplans); vs.Add(budget); vs.Add(hudLeft); vs.Add(phase); vs.Add(cfg.ShowPanel); vs.Add(cfg.ShowChests); vs.Add(cfg.FreezeRoute);
        vs.Add(cfg.PanelFullList); vs.Add(cfg.ShowOnGround); vs.Add(cfg.NextCircles); vs.Add(cfg.DetailMaxDist);
        vs.Add(_expMinRuneSlots); vs.Add(rerollCap); vs.Add(_priceBook.Unit);
        foreach (var id in placedIds) vs.Add(id);
        foreach (var id in _expTargets.Keys.Order()) vs.Add(id);
        foreach (var r in rems)
        {
            vs.Add(r.E.Id); vs.Add((int)r.CurEx); vs.Add((int)r.BestEx); vs.Add(r.Decision); vs.Add(r.M.Fixed);
            vs.Add(rerollIds.Contains(r.E.Id)); vs.Add(missedIds.Contains(r.E.Id));
        }
        var vsV = vs.ToHashCode();
        if (vsV == _expSig && _expPlanRender.AreaHash == areaHash && _expPlanRender.View != null) return;
        _expSig = vsV;

        var matchedIdx = match is null ? new HashSet<int>() : match.Where(i => i >= 0).ToHashSet();
        var remainingSteps = plan.Steps.Where((_, i) => !matchedIdx.Contains(i)).ToList();
        var startPos = placedOrdered.Count > 0 ? placedOrdered[^1] : det;

        string RuneNm(int i) => i >= 0 ? cat.RuneName(i) : "?";
        string RuneT(int i) => $"{RuneNm(i)} {ExpeditionPlanner.TierLabel(i >= 0 ? ExpeditionPlanner.RuneTier(cat.RuneName(i)) : 0)}";
        var dupIds = plan.DuplicateProps.Select(d => d.Id).ToHashSet();
        var droppedIds = plan.Dropped.ToHashSet();
        var blockedIds = plan.Unreachable.ToHashSet();

        var remViews = new List<ExpeditionRemnantView>();
        foreach (var r in rems)
        {
            var order = orderIdx.GetValueOrDefault(r.E.Id);
            var missed = missedIds.Contains(r.E.Id);
            var dec = order == 0 ? ExpeditionDecision.Ignore : rerollIds.Contains(r.E.Id) ? ExpeditionDecision.Reroll : r.Decision;
            var cur = ExpShort(r.CurName, r.CurCount);
            var propBest = r.Prop.Count == 0 ? -1 : r.Prop.OrderByDescending(i => i >= 0 ? ExpeditionPlanner.RuneTier(cat.RuneName(i)) : 0).First();
            var head = order > 0 ? ExpeditionRemnantView.LetterOf(order) + "  " : "";
            var why = droppedIds.Contains(r.E.Id) ? " · budget" : blockedIds.Contains(r.E.Id) ? " · unreachable (terrain)" : "";
            var tag = missed
                ? ExpMissedPrefix + (r.M.Fixed ? cur : ExpShort(r.BestName, r.BestCount)) + $" ({_priceBook.Format(r.ValueEx, r.M.Fixed ? r.CurName : r.BestName)})" + why
                : dec switch
                {
                    ExpeditionDecision.Ok => head + "✔ " + (propBest >= 0 ? $"{RuneNm(propBest)} → " : "") + cur + (r.M.Fixed ? " (fixed)" : ""),
                    ExpeditionDecision.Change => head + "⚠ choose: " + ExpShort(r.BestName, r.BestCount),
                    ExpeditionDecision.Reroll => head + $"↻ reroll: now {_priceBook.Format(r.ValueEx)} < {_priceBook.Format(rerollMaxEx)} (cost {_priceBook.Format(verisiumEx)})",
                    _ => "– " + cur + " · not in plan",
                };
            var det2 = new List<string>
            {
                "now: " + ExpFull(r.CurName, r.CurCount) + (r.CurEx > 0 ? $" ({_priceBook.Format(r.CurEx, r.CurName)})" : ""),
            };
            if (!r.BestIsCurrent && r.BestName.Length > 0)
                det2.Add("best: " + ExpFull(r.BestName, r.BestCount) + (r.BestEx > 0 ? $" ({_priceBook.Format(r.BestEx, r.BestName)})" : ""));
            if (r.M.RecipeRunes is { Count: > 0 } rr) det2.Add("runes: " + string.Join(", ", rr.Select(RuneT)));
            if (r.Prop.Count > 0) det2.Add("propagates: " + string.Join(" + ", r.Prop.Select(RuneT)) + (dupIds.Contains(r.E.Id) ? " !dup" : ""));
            det2.Add($"{r.M.HoleCount} holes"
                     + (r.M.Fixed ? " · fixed (Liquid Verisium)" : "")
                     + (dec == ExpeditionDecision.Reroll ? $" · ↻ best {_priceBook.Format(r.ValueEx)} < {_priceBook.Format(rerollMaxEx)} = {(aggressive ? cfg.RerollAggressiveCostMultiple : cfg.RerollCostMultiple):0.#}× cost {_priceBook.Format(verisiumEx)}{(verisiumLive > 0 ? "" : " (fallback)")}, no rune ≥{ExpeditionPlanner.TierLabel(cfg.RerollKeepTier)}" : "")
                     + (order == 0 && droppedIds.Contains(r.E.Id) ? " · over budget" : "")
                     + (order == 0 && blockedIds.Contains(r.E.Id) ? " · unreachable (terrain)" : "")
                     + (doneIds.Contains(r.E.Id) ? " · already covered" : ""));
            remViews.Add(new ExpeditionRemnantView(r.E.Grid, order, dec, tag, det2, doneIds.Contains(r.E.Id), missed));
        }
        var prefixN = _expPlanPlacedIds.Length;
        var steps = remainingSteps.Select(s => new ExpeditionStepView(prefixN + s.Number, s.Pos)).ToList();

        // chests by type and plan state (ordinary markers/relics still count for the planner but are never drawn)
        var chests = new List<ExpeditionChestView>();
        var chestPlanned = new Dictionary<ExpeditionTargetKind, int>();
        var chestDone = new Dictionary<ExpeditionTargetKind, int>();
        var chestMissed = new Dictionary<ExpeditionTargetKind, int>();
        var raresCovered = 0;
        foreach (var (_, t) in _expTargets.OrderBy(kv => kv.Key))
        {
            if (!t.Kind.IsChest()) continue;
            var state = 0;
            foreach (var p in placedOrdered) if (NumVec2.Distance(p, t.Pos) <= radius) { state = 2; break; }
            if (state == 0) foreach (var s in remainingSteps) if (NumVec2.Distance(s.Pos, t.Pos) <= radius) { state = 1; break; }
            chests.Add(new ExpeditionChestView(t.Pos, t.Kind, state));
            var dict = state == 2 ? chestDone : state == 1 ? chestPlanned : chestMissed;
            dict[t.Kind] = dict.GetValueOrDefault(t.Kind) + 1;
            if (state > 0 && t.Kind == ExpeditionTargetKind.CurrencyRare) raresCovered++;
        }
        static string Summ(Dictionary<ExpeditionTargetKind, int> d) =>
            string.Join(", ", d.OrderBy(kv => kv.Key).Select(kv => kv.Value > 1 ? $"{ExpKindName(kv.Key)} x{kv.Value}" : ExpKindName(kv.Key)));

        var rerollLabel = aggressive
            ? $"rerolls: aggressive (map ≥{_expMinRuneSlots} runes) {rerollUsed + rerollIds.Count}" + (rerollCap < 99 ? $"/{rerollCap}" : "")
            : $"rerolls: conservative {rerollUsed + rerollIds.Count}/{rerollCap}";
        var header = $"{ExpeditionPlanView.PhaseName(phase)} · Explosives {placedOrdered.Count + steps.Count}/{total}{(_expBudget.Read ? "" : " (assumed)")} · next: "
                     + (steps.Count > 0 ? $"#{steps[0].Number}" : "—") + $" · {raresCovered} rare{(raresCovered == 1 ? "" : "s")} covered"
                     + (spend ? " · " + rerollLabel : "");

        var ordered = remViews.OrderBy(v => v.Missed ? 0 : v.Order == 0 ? int.MaxValue : v.Order).ToList();
        var actions = ordered.Where(v => v.Missed || v.Decision is ExpeditionDecision.Change or ExpeditionDecision.Reroll).Select(v => v.Tag).ToList();
        if (actions.Count == 0 && remViews.Count > 0) actions.Add("✔ nothing to change in the Remnants");

        var lines = new List<string>
        {
            $"range {range:F0} · radius {radius:F0}" + (_expModsSeen && cfg.AutoMapMods ? " (map mods)" : "")
                + (hudLeft < 0 ? $" · HUD not read, assuming {budget}" : "") + (walk == null ? " · no terrain" : ""),
            (cfg.FreezeRoute ? $"route frozen · {matchedIdx.Count} placed on plan" : "re-planning live") + $" · last re-plan: {_expPlanReason}",
            !spend ? "rerolls: off, not spending Liquid Verisium" : rerollLabel + $" · ↻ when best < {_priceBook.Format(rerollMaxEx)} ({(aggressive ? cfg.RerollAggressiveCostMultiple : cfg.RerollCostMultiple):0.#}× Liquid Verisium {_priceBook.Format(verisiumEx)}"
                + (verisiumLive > 0 ? "" : " fallback") + $"), no rune ≥{ExpeditionPlanner.TierLabel(cfg.RerollKeepTier)}, ≥{cfg.RerollMinHoles} holes",
            "chest legend: ◆ gold = rare Currency · orange = Unique · violet = Runes · green = Maps · beige = Currency · grey = other",
        };
        if (chestPlanned.Count > 0) lines.Add("chests in plan: " + Summ(chestPlanned));
        if (chestDone.Count > 0) lines.Add("chests already covered: " + Summ(chestDone));
        if (chestMissed.Count > 0) lines.Add("chests missed: " + Summ(chestMissed));
        foreach (var v in ordered) lines.Add(v.Tag + "  |  " + string.Join(" · ", v.Details));
        if (plan.Dropped.Count > 0) lines.Add($"{plan.Dropped.Count} remnant(s) over budget");
        if (plan.Unreachable.Count > 0) lines.Add($"{plan.Unreachable.Count} remnant(s) unreachable (terrain)");
        if (plan.DuplicateProps.Count > 0)
            lines.Add("repeated propagation (!dup): " + string.Join(", ", plan.DuplicateProps.Select(d => RuneNm(d.Rune)).Distinct()));

        _expPlanRender = new ExpPlanRender(areaHash, new ExpeditionPlanView(phase, det, startPos, steps, remViews, chests, radius,
            header, actions, lines, cfg.ShowPanel, cfg.PanelFullList, cfg.ShowChests, cfg.ShowOnGround,
            Math.Clamp(cfg.NextCircles, 0, 5), cfg.DetailMaxDist, grand) { Way = steps.Count > 0 ? ExpeditionFuse.Path(startPos, steps[0].Grid, walk) : [] });
    }

    /// <summary>One map-mod UI scan's texts (see <see cref="Poe2Live.ScanExpeditionUi"/>): "% increased/reduced Explosive
    /// Placement Range / Radius" (summed) and "Remnants have at least N Rune slots" (→ aggressive reroll mode). Committed
    /// only from a scan that found any expedition text (so repeated scans can't double-count); logged ONCE per area as
    /// "[expedition] map mods: …" — the overlay has no mod-id read path for area mods, so the texts are what to confirm.</summary>
    private void ExpParseMapMods(IReadOnlyList<string> rawTexts)
    {
        _expModScans++;
        var texts = rawTexts.Select(raw => System.Text.RegularExpressions.Regex.Replace(raw, @"\[[^\]|]*\|([^\]]*)\]", "$1"))   // "[A|B]" → "B"
                            .Where(t => t.Any(char.IsDigit))   // a mod always has a number: the quest "The Grand Expedition" is not one
                            .Distinct().ToList();
        if (texts.Count == 0)
        {
            if (_expModScans >= 4) Console.WriteLine("[expedition] map mods: (no expedition mod text visible in 4 scans)");
            return;
        }
        float rangePct = 0f, radiusPct = 0f; var slots = 0;
        foreach (var t in texts)
        {
            var mm = ExpModRx.Match(t);
            if (mm.Success && float.TryParse(mm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct))
            {
                if (mm.Groups[2].Value.Equals("reduced", StringComparison.OrdinalIgnoreCase)) pct = -pct;
                if (mm.Groups[3].Value.StartsWith("Placement", StringComparison.OrdinalIgnoreCase)) rangePct += pct; else radiusPct += pct;
            }
            var rs = ExpRuneSlotRx.Match(t);
            if (rs.Success && int.TryParse(rs.Groups[1].Value, out var n)) slots = Math.Max(slots, n);
            else if (t.Contains("Remnant", StringComparison.OrdinalIgnoreCase) && t.Contains("Rune", StringComparison.OrdinalIgnoreCase)
                     && t.Contains("slot", StringComparison.OrdinalIgnoreCase)
                     && System.Text.RegularExpressions.Regex.Match(t, @"\d+") is { Success: true } d && int.TryParse(d.Value, out var n2))
                slots = Math.Max(slots, n2);   // looser fallback for an unexpected wording
        }
        _expModRangePct = rangePct; _expModRadiusPct = radiusPct; _expMinRuneSlots = slots; _expModsSeen = true;
        Console.WriteLine($"[expedition] map mods: {string.Join(" | ", texts)}");
        Console.WriteLine($"[expedition] map mods parsed: range {rangePct:+0;-0;0}%, radius {radiusPct:+0;-0;0}%, remnant min rune slots {(slots > 0 ? slots.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—")} → rerolls {(slots >= 5 ? "agressivo" : "conservador")}");
    }

    private void ExpMarkDetonated(string why)
    {
        if (_expDetonated) return;
        _expDetonated = true;
        Console.WriteLine($"[expedition] detonated ({why}) — planner hidden for this area" + (_settings.ExpeditionPlanner.HideAfterDetonation ? "" : " (hiding disabled)"));
    }

    /// <summary>A remnant as the planner view needs it: current recipe reward (+ex), the best priced reward of its offered set
    /// (<see cref="RuneMonolithCatalog.Offers"/>, level-gated — the same set + pricing v1's monolith markers use), the
    /// propagated runes + tiers, its planner value and the decision. Decision rules (thresholds in <see cref="ExpeditionPlannerSettings"/>):
    /// <list type="bullet">
    /// <item>Fixed (rerolled by Liquid Verisium, RuneStation +0x5C) → ✔ Ok: it can't be chosen or rerolled again.</item>
    /// <item>↻ Reroll CANDIDATE (expected-value rule — the soft per-map cap, cheapest-in-plan first, is applied by the
    /// caller): not fixed AND best priced offer &lt; <paramref name="rerollMaxEx"/> = RerollCostMultiple (2) × the Liquid
    /// Verisium price (live poe.ninja, else FallbackVerisiumEx ≈ 20 ex → 40 ex) AND no anchor / current-recipe / propagated
    /// rune of tier ≥ RerollKeepTier (S/SS worth keeping) AND holes ≥ RerollMinHoles (5 — a guideline: fewer holes = a
    /// smaller reward pool, so the reroll EV is lower; configurable). Rationale: a reroll stakes V (reward thrown away) + C
    /// (Verisium); with V &lt; 2C it pays off whenever an average rerolled reward is worth ≥ 3C (≈ 60 ex), which a 5+ hole
    /// remnant comfortably clears. On a map with the "Remnants have at least N Rune slots" mod (Fubgun: reroll
    /// aggressively) the multiple is RerollAggressiveCostMultiple (8 → ≈ 160 ex). Unpriced reward → never suggested.</item>
    /// <item>⚠ Change: the best offer isn't the current recipe and is worth &gt; current × (1 + ChangeMinGainPct/100) and
    /// at least <see cref="ExpChangeMinGainEx"/> more.</item>
    /// <item>else ✔ Ok. (The view turns any remnant outside the plan into grey Ignore.)</item>
    /// </list>
    /// "Best" is by price only — it ignores which rune the alternative recipe would propagate.</summary>
    private ExpRem ExpReadRemnant(Poe2Live.EntityDot e, Poe2Live.MonolithState m, int areaLevel, ExpeditionPlannerSettings cfg, double rerollMaxEx)
    {
        var cat = _monoCatalog;
        string curName = ""; var curCount = 0; double curEx = 0; RuneMonolithCatalog.Offer? curOffer = null;
        if (cat.TryRecipe(m.RecipeId, out var offer, out _))
        {
            curOffer = offer;
            curName = offer.Name.Length > 0 ? offer.Name : offer.Description;
            curCount = m.RecipeRewardCount > 0 ? m.RecipeRewardCount : offer.Count;
            curEx = ExpPrice(offer.Name, curCount, offer.IsGemLevel20);
        }
        else if (m.RecipeId.Length > 0) curName = m.RecipeId;

        // offered set — cached per remnant + anchor/holes/level (a reroll can change the anchor)
        var key = HashCode.Combine(m.AnchorIdx, m.AnchorPos, m.HoleCount, m.IsUnique, areaLevel);
        if (!_expOffers.TryGetValue(e.Id, out var oc) || oc.Key != key)
            _expOffers[e.Id] = oc = (key, cat.IsLoaded ? cat.Offers(m.AnchorIdx, m.AnchorPos, m.HoleCount, m.IsUnique, areaLevel) : new List<RuneMonolithCatalog.Offer>());
        string bestName = ""; var bestCount = 0; double bestEx = 0; var bestIsCur = false;
        foreach (var o in oc.Offers)
        {
            if (o.Name.Length == 0) continue;
            var ex = ExpPrice(o.Name, o.Count, o.IsGemLevel20);
            if (ex <= bestEx) continue;
            bestEx = ex; bestName = o.Name; bestCount = o.Count;
            bestIsCur = curOffer is { } c && c.Name == o.Name && c.Runes == o.Runes;
        }
        if (curEx >= bestEx && curName.Length > 0) { bestEx = curEx; bestName = curName; bestCount = curCount; bestIsCur = true; }

        var prop = m.PropagatedRunes();
        var propTiers = prop.Select(i => i >= 0 ? ExpeditionPlanner.RuneTier(cat.RuneName(i)) : 0).ToList();
        var maxTier = propTiers.Count > 0 ? propTiers.Max() : 0;
        if (m.RecipeRunes is { } rr) foreach (var i in rr) if (i >= 0) maxTier = Math.Max(maxTier, ExpeditionPlanner.RuneTier(cat.RuneName(i)));
        if (!m.IsUnique && m.AnchorIdx >= 0) maxTier = Math.Max(maxTier, ExpeditionPlanner.RuneTier(cat.RuneName(m.AnchorIdx)));

        var rerollCand = !m.Fixed && bestEx > 0 && m.HoleCount >= cfg.RerollMinHoles && maxTier < cfg.RerollKeepTier && bestEx < rerollMaxEx;
        ExpeditionDecision d;
        if (m.Fixed) d = ExpeditionDecision.Ok;
        else if (!bestIsCur && bestEx - curEx >= ExpChangeMinGainEx && bestEx > curEx * (1.0 + cfg.ChangeMinGainPct / 100.0)) d = ExpeditionDecision.Change;
        else d = ExpeditionDecision.Ok;
        var valueEx = m.Fixed ? curEx : bestEx;   // a fixed remnant's reward is locked; otherwise the user can pick the best
        return new ExpRem(e, m, prop, propTiers, curName, curCount, curEx, bestName, bestCount, bestEx, bestIsCur, d, valueEx, rerollCand);
    }

    /// <summary>Full-stack value in Exalted of an offered reward (poe.ninja; level-20 gems via the trade pricer only when the
    /// monolith feature already prices them, so the planner never starts trade lookups of its own). 0 = unpriced.</summary>
    private double ExpPrice(string name, int count, bool gem20)
    {
        if (name.Length == 0) return 0;
        var n = Math.Max(1, count);
        if (_priceBook.IsLoaded && _priceBook.TryByName(name) is { Exalted: > 0.0 } pr) return pr.Exalted * n;
        var mono = _settings.Monoliths;
        if (gem20 && mono.Enabled && mono.TradeGemPrices && _tradeGems.TryGet(name, out _) is { Found: true } t) return t.Exalted * n;
        return 0;
    }

    /// <summary>Short reward label for a map tag: "Divine Orb" ×2 → "Divine x2", "Orb of Annulment" → "Annulment".</summary>
    private static string ExpShort(string name, int count)
    {
        if (name.Length == 0) return "?";
        var s = name.StartsWith("Orb of ", StringComparison.Ordinal) ? name[7..]
              : name.EndsWith(" Orb", StringComparison.Ordinal) ? name[..^4] : name;
        if (s.Length > 20) s = s[..19] + "…";
        return count > 1 ? $"{s} x{count}" : s;
    }

    private static string ExpFull(string name, int count) => name.Length == 0 ? "?" : count > 1 ? $"{count}x {name}" : name;

    private static string ExpKindName(ExpeditionTargetKind k) => k switch
    {
        ExpeditionTargetKind.CurrencyRare => "Rare Currency",
        ExpeditionTargetKind.Unique => "Unique",
        ExpeditionTargetKind.Maps => "Maps",
        ExpeditionTargetKind.Runes => "Runes",
        ExpeditionTargetKind.Currency => "Currency",
        ExpeditionTargetKind.Relic => "Relic",
        _ => "Chest",
    };

    /// <summary>Essence crystals: for each "MiscellaneousObjects/Monolith" entity, read its held essences, price them
    /// (poe.ninja via PriceBook) and publish a compact label + the co-located imprisoned rare(s) (Monster/Rare within
    /// ±2 grid). Throttled to ~3 Hz (rows are static; the vector only changes when the crystal is released).</summary>
    private void UpdateEssences(nint areaInstance, uint areaHash)
    {
        var cfg = _settings.Essences;
        if (!cfg.Enabled)
        {
            if (_essRender.Markers.Count > 0) _essRender = EssenceRender.Empty;
            return;
        }
        var now = Environment.TickCount64;
        if (now < _essNextMs && _essRender.AreaHash == areaHash) return;
        _essNextMs = now + 350;

        var markers = new List<EssenceMarker>();
        foreach (var e in _entities)
        {
            if (!e.Metadata.EndsWith(POE2Overlay.Core.Game.Poe2.EssenceMonolith.EntityMetadata, StringComparison.OrdinalIgnoreCase)) continue;
            var info = _live.ReadEssenceMonolith(e.Address, areaInstance);
            if (info == null || info.Essences.Count == 0) continue;   // released / unreadable → nothing

            double total = 0; var names = new List<string>(info.Essences.Count);
            foreach (var (_, name) in info.Essences)
            {
                var s = name.Replace("Essence of the ", "", StringComparison.OrdinalIgnoreCase)
                            .Replace("Essence of ", "", StringComparison.OrdinalIgnoreCase);
                names.Add(s);
                if (_priceBook.IsLoaded && _priceBook.TryByName(name) is { } pr) total += pr.Exalted;
            }
            var label = "Essence: " + string.Join(", ", names)
                      + (total > 0 ? $"  (≈{_priceBook.Format(total)})" : "");

            var rares = new List<NumVec2>();
            if (cfg.HighlightRare)
                foreach (var m in _entities)
                    if (m.Category == Poe2Live.EntityCategory.Monster && m.Rarity == Poe2Live.Rarity.Rare && m.IsAlive
                        && Math.Abs(m.Grid.X - e.Grid.X) <= 2f && Math.Abs(m.Grid.Y - e.Grid.Y) <= 2f)
                        rares.Add(m.Grid);

            markers.Add(new EssenceMarker(e.Grid, label, total, EssenceColor(total, cfg.HighlightMinEx), rares, names));
        }
        _essRender = new EssenceRender(areaHash, markers);
    }

    private static uint EssenceColor(double ex, double threshold)
    {
        if (ex <= 0 || threshold <= 0) return 0xFF6FC1D6u;        // cyan (stock Essence colour)
        if (ex >= threshold) return 0xFF83C995u;                  // green
        if (ex >= 0.6 * threshold) return 0xFFE0B15Au;            // amber
        return 0xFF6FC1D6u;
    }

    /// <summary>Value tier for a monolith's best reward (packed 0xAARRGGBB): green at/above the threshold,
    /// yellow from 0.6×, neutral white below (or when nothing priced). Mirrors the ground-item tiers.</summary>
    private static uint MonolithColor(double bestEx, double threshold)
    {
        if (bestEx <= 0 || threshold <= 0) return 0xFFFFFFFFu;
        if (bestEx >= threshold) return 0xFF83C995u;          // green
        if (bestEx >= 0.6 * threshold) return 0xFFE0B15Au;    // amber
        return 0xFFFFFFFFu;                                   // neutral
    }

    /// <summary>One RENDER frame (render thread): fast per-frame reads on the render reader stack
    /// (player/vitals/camera/map + HP-bar live pos), then draw from the lock-free world
    /// snapshot. The heavy walk is on <see cref="WorldLoop"/>.</summary>
    private void Tick()
    {
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();   // no per-frame Stopwatch allocation
        HandleHotkeys();

        var inGame = _liveRender.TryResolve(out var inGameState, out var areaInstance, out var localPlayer);
        var player = NumVec2.Zero;
        POE2Overlay.Core.Game.Vector3? playerWorld = null;   // live player feet (incl. Z) for the world-ground route anchor
        var map = default(Poe2Live.MapUi);
        var screen = GameScreen.None;
        // Atlas routes/markers re-read per frame (positions from node elements) so they track pan at full FPS.
        NumVec2? atlasStart = null, atlasEnd = null, atlasCurrent = null;
        List<NumVec2>? atlasRoute = null;
        List<AtlasRouteInfo>? atlasAutoRoutes = null;
        (float X, float Y)? groundCursor = null;
        List<AtlasBoatInfo>? atlasBoats = null;

        // One lock-free read each of the two published snapshots — everything drawn this frame comes from
        // these two + the live render-rate reads below.
        var snap = _world;
        var ar = _atlasRender;
        var rr = _runeRender;
        var ex = _exchangeRender;
        var rit = _ritualRender;
        var mr = _monoRender;
        var lt = _lootTags;

        if (inGame)
        {
            _areaInstanceForApi = areaInstance; // for /api/tiles (read by _liveApi on the HTTP thread)
            _inGameStateForApi = inGameState;   // for /api/atlas + F10 route pick
            _areaHash = _liveRender.AreaHash(areaInstance);

            player = _liveRender.PlayerGrid(localPlayer) ?? NumVec2.Zero;
            playerWorld = _liveRender.PlayerWorld(localPlayer);   // same Render read PlayerGrid uses; live each frame
            map = _liveRender.ReadMap(inGameState, areaInstance);
            screen = !_settings.HideMapOnScreens ? GameScreen.None : _liveRender.ScreenOpen(inGameState) ? GameScreen.Full : !_controllerMode && _gameWindows.Length > 0 ? GameScreen.Window : GameScreen.None;
            // Player name reads a StdWString (allocates a string) — read it only when the local-player
            // pointer changes (i.e. once per session), not every render frame.
            if (localPlayer != _charNameFor) { _charNameFor = localPlayer; _charName = _liveRender.PlayerName(localPlayer); Diagnostics.RadarLog.AddCharacterName(_charName); }
            _cameraMatrix = _liveRender.CameraMatrix(inGameState);
            ReadVitals(localPlayer);

            // Refresh each HP-bar mob's live position + HP from the world tick's spec (which captured the
            // mob's Render/Life component addresses) using the RENDER reader — so bars track moving mobs
            // smoothly with no shared cache. Cheap: two tiny reads per bar, only the ~dozens of bar mobs.
            _hpFrame.Clear();
            foreach (var spec in snap.HpSpecs)
            {
                if (!_liveRender.TryLiveBarAt(spec.Render, spec.Life, out var w, out var cur, out var max) || max <= 0 || cur <= 0) continue;
                _hpFrame.Add(new HpBarTarget(w, Math.Clamp((float)cur / max, 0f, 1f), spec.Width, spec.Fill, spec.BorderWidth, spec.Border));
            }

            // Ground-item labels: re-read each priced item's live world position THIS frame (dropped items
            // bob), so the renderer projects a current position — the same per-frame reposition that keeps
            // HP bars smooth. life arg 0 → world-pos only.
            _itemFrame.Clear();
            foreach (var s in snap.ItemLabels)
            {
                if (!_liveRender.TryLiveBarAt(s.Render, 0, out var w, out _, out _)) continue;
                _itemFrame.Add(new ItemLabel(w, s.Name, s.Value, s.Highlight, s.ShowName));
            }

            // Loot-tag chips: re-read each matched tag's LIVE screen rect this frame on the render reader.
            // TryUiElementRect returns false for a tag that's gone invisible (panel/map open) or whose
            // element is stale after a zone change → it simply drops out. No projection → no jitter.
            _lootTagFrame.Clear();
            foreach (var s in lt.Specs)
            {
                if (!_liveRender.TryUiElementRect(s.El, _window.Width, _window.Height, out var rx, out var ry, out var rw, out var rh, requireFirstLine: s.TagText)) continue;
                _lootTagFrame.Add(new LootTagLabel(rx, ry, rw, rh, s.Value, s.Highlight));
            }
            if (PriceOnHoverOnly) { groundCursor = (-1f, -1f); if (OverlayNative.GetCursorPos(out var gp)) groundCursor = ScreenToClientPoint(gp); }
            if (groundCursor is { } gc) _groundHover.Keep(_lootTagFrame, gc.Item1, gc.Item2, OverlayNative.GetAsyncKeyState(0x01) < 0, snap.AreaHash);

            // Hover price bar: the world scan resolved the tooltip's content box (aligned + placed by the
            // renderer). Box positions are static while a tooltip is up, so no per-frame re-read is needed.
            _hoverFrame = _hoverPrice is { Spec: var hs }
                ? new HoverPriceLabel(hs.BoxX, hs.BoxY, hs.BoxW, hs.BoxH, hs.Text, hs.Sub, hs.Highlight)
                : null;

            // Atlas marks/routes: re-read each node's live RelativePos this frame so the rings + route lines
            // track the atlas pan at full FPS (the world walk only refreshes baked positions ~30 Hz). Cheap —
            // only the handful of DRAWN marks + route points, one atomic 8-byte read each; a stale/closed node
            // falls back to its baked position (marks) or drops out (routes).
            _atlasMarkFrame.Clear();
            if (ar.Open)
            {
                // Fog-label-only marks (hundreds when the atlas is mostly fogged) are NOT re-read one by one:
                // all nodes are siblings on one canvas, so a pan shifts every relPos by the same delta. Take
                // that delta from one live-read reference mark and apply it to the fog-only marks.
                float pdx = 0f, pdy = 0f; var havePan = false;
                foreach (var m in ar.Marks)
                {
                    var fogOnly = m.FogLabel != null && !m.Selected && !m.Arrow && !m.Nav && m.Label == null && m.ContentIcons is not { Count: > 0 };
                    if (fogOnly && havePan) { _atlasMarkFrame.Add(m with { X = m.X + pdx, Y = m.Y + pdy }); continue; }
                    if (m.Element != 0 && _liveRender.TryRelPos(m.Element, out var mx, out var my))
                    {
                        if (!havePan) { pdx = mx - m.X; pdy = my - m.Y; havePan = true; }
                        _atlasMarkFrame.Add(m with { X = mx, Y = my });
                    }
                    else _atlasMarkFrame.Add(m);
                }

                // Fresh live pos when the read validates, else the world-walk's baked pos — never a garbage
                // coordinate (which would streak route lines off-screen). Points stay contiguous (no dropping).
                NumVec2 Pt(AtlasPoint p) => p.El != 0 && _liveRender.TryRelPos(p.El, out var rx, out var ry) ? new NumVec2(rx, ry) : new NumVec2(p.Bx, p.By);
                atlasStart = ar.Start is { } sp ? Pt(sp) : (NumVec2?)null;
                atlasEnd = ar.End is { } ep ? Pt(ep) : (NumVec2?)null;
                atlasCurrent = ar.Current is { } cp ? Pt(cp) : (NumVec2?)null;
                if (ar.Route is { Count: >= 2 })
                {
                    var rl = new List<NumVec2>(ar.Route.Count);
                    foreach (var p in ar.Route) rl.Add(Pt(p));
                    atlasRoute = rl;
                }
                if (ar.AutoRoutes is { Count: > 0 })
                {
                    atlasAutoRoutes = new List<AtlasRouteInfo>(ar.AutoRoutes.Count);
                    foreach (var spec in ar.AutoRoutes)
                    {
                        var pl = new List<NumVec2>(spec.Points.Count);
                        foreach (var p in spec.Points) pl.Add(Pt(p));
                        if (pl.Count >= 2) atlasAutoRoutes.Add(new AtlasRouteInfo(pl, spec.Color, spec.Hops, spec.Stops?.Select(Pt).ToList()));
                    }
                }
                if (ar.Boats is { Count: > 0 } && _settings.AtlasShowBoatLinks)
                {
                    // 1) raw live reads for every boat endpoint
                    _boatRaw.Clear();
                    void Raw(AtlasPoint p)
                    {
                        float rx = 0f, ry = 0f;
                        var ok = p.El != 0 && _liveRender.TryRelPos(p.El, out rx, out ry);
                        _boatRaw.Add((p.El, ok ? new NumVec2(rx, ry) : new NumVec2(p.Bx, p.By), ok));
                    }
                    foreach (var b in ar.Boats) { Raw(b.Anchor); foreach (var p in b.Islands) Raw(p); }
                    // 2) common pan delta = median of (raw - lastAccepted) over points with history
                    var dxs = new List<float>(_boatRaw.Count); var dys = new List<float>(_boatRaw.Count);
                    foreach (var r in _boatRaw)
                        if (r.Ok && _boatPosFilter.TryGetValue(r.El, out var h)) { dxs.Add(r.Raw.X - h.Pos.X); dys.Add(r.Raw.Y - h.Pos.Y); }
                    float mdx = 0f, mdy = 0f;
                    if (dxs.Count > 0) { dxs.Sort(); dys.Sort(); mdx = dxs[dxs.Count / 2]; mdy = dys[dys.Count / 2]; }
                    // 3) accept reads close to the prediction; reject isolated jumps (accept after 3 frames in a row)
                    const float tol = 24f;
                    var filtered = new Dictionary<nint, NumVec2>(_boatRaw.Count);
                    foreach (var r in _boatRaw)
                    {
                        if (r.El == 0 || filtered.ContainsKey(r.El)) continue;
                        NumVec2 pos;
                        if (!_boatPosFilter.TryGetValue(r.El, out var h)) { pos = r.Raw; _boatPosFilter[r.El] = (pos, 0); }
                        else
                        {
                            var pred = new NumVec2(h.Pos.X + mdx, h.Pos.Y + mdy);
                            if (r.Ok && (NumVec2.Distance(r.Raw, pred) <= tol || h.Rejects >= 2)) { pos = r.Raw; _boatPosFilter[r.El] = (pos, 0); }
                            else { pos = pred; _boatPosFilter[r.El] = (pos, h.Rejects + 1); }
                        }
                        filtered[r.El] = pos;
                    }
                    if (_boatPosFilter.Count > 4 * filtered.Count + 256)   // drop history of elements no longer drawn
                        foreach (var k in _boatPosFilter.Keys.ToList()) if (!filtered.ContainsKey(k)) _boatPosFilter.Remove(k);
                    NumVec2 F(AtlasPoint p) => p.El != 0 && filtered.TryGetValue(p.El, out var v) ? v : new NumVec2(p.Bx, p.By);
                    atlasBoats = new List<AtlasBoatInfo>(ar.Boats.Count);
                    foreach (var b in ar.Boats)
                    {
                        var il = new NumVec2[b.Islands.Count];
                        for (var i = 0; i < il.Length; i++) il[i] = F(b.Islands[i]);
                        atlasBoats.Add(new AtlasBoatInfo(F(b.Anchor), il, b.Labels));
                    }
                }
            }
        }
        else { if (_hpFrame.Count > 0) _hpFrame.Clear(); if (_itemFrame.Count > 0) _itemFrame.Clear(); if (_lootTagFrame.Count > 0) _lootTagFrame.Clear(); if (_atlasMarkFrame.Count > 0) _atlasMarkFrame.Clear(); _hoverFrame = null; }

        // Zone-load guard: the world snapshot lags the live chain by up to one world pass, so right after a
        // zone change its entities/terrain/route still belong to the PREVIOUS area. Only draw them once the
        // snapshot's area hash matches the live one; otherwise draw none this frame (player blip + map still
        // draw). The API still serves the latest snapshot regardless (no visual artifact there).
        var worldFresh = inGame && snap.InGame && snap.AreaHash == _areaHash;
        var entities = worldFresh ? snap.Entities : Array.Empty<Poe2Live.EntityDot>();
        var landmarks = worldFresh ? snap.Landmarks : Array.Empty<Poe2Live.Landmark>();
        var terrain = worldFresh ? snap.Terrain : null;
        var remembered = worldFresh ? snap.Remembered : Array.Empty<Poe2Live.EntityDot>();
        var selectedPaths = worldFresh ? snap.SelectedPaths : Array.Empty<SelectedPath>();
        var legend = worldFresh ? snap.Legend : (IReadOnlyList<LegendEntry>)Array.Empty<LegendEntry>();
        var hpTargets = worldFresh ? (IReadOnlyList<HpBarTarget>)_hpFrame : Array.Empty<HpBarTarget>();
        var itemLabels = worldFresh ? (IReadOnlyList<ItemLabel>)_itemFrame : Array.Empty<ItemLabel>();
        // Monoliths are world-space (grid) → gate on the same zone-load guard, and only when the bundle's
        // own area hash matches the live area (the bundle is published independently of the world snapshot).
        var monoliths = worldFresh && mr.AreaHash == _areaHash
            ? mr.Markers : (IReadOnlyList<MonolithMarker>)Array.Empty<MonolithMarker>();

        _state = new RadarState(inGame, snap.AreaHash, snap.AreaLevel, map.IsVisible, map.Zoom, player,
            snap.Entities, snap.Landmarks, _hpPct, _manaPct, _esPct,
            snap.AreaCode, _charName, snap.CharLevel, _worldMs, _renderMs, mr.Markers, _fps,
            ex.Open, ex.Summary, ex.Offered, ex.Wanted, ex.HaveQty, ex.FillNote,
            _expPlanRender is { View: { } epState } eprState && eprState.AreaHash == snap.AreaHash ? epState : null);

        var realActive = _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd;
        // "Always show" draws the overlay even when PoE2 isn't focused (for dashboard calibration).
        var drawActive = realActive || _settings.AlwaysShowOverlay;
        var atlasProj = AtlasProjection(); // resolution-correct (auto from window height) or manual calib
        var (navOpen, navDrop) = StepNavMenu(realActive);
        var ctx = new RenderContext(
            InGame: inGame,
            Active: drawActive,
            WindowWidth: _window.Width,
            WindowHeight: _window.Height,
            UiMargin: _uiMargin,
            PlayerGrid: player,
            PlayerWorld: playerWorld,
            Map: screen == GameScreen.None ? map : map with { IsVisible = false },   // the game leaves its map "visible" under a screen
            Screen: screen,
            Entities: entities,
            Landmarks: landmarks,
            AreaHash: _areaHash,
            Terrain: terrain,
            ScaleMul: _settings.ScaleMul,
            OffsetX: _settings.OffX,
            OffsetY: _settings.OffY,
            HpPct: _hpPct,
            ManaPct: _manaPct,
            EsPct: _esPct,
            AreaCode: snap.AreaCode,
            CharLevel: snap.CharLevel,
            CameraMatrix: _cameraMatrix,
            HideJunk: _settings.HideJunk,
            ShowPath: _settings.ShowPath,
            UseCuratedLandmarks: _settings.UseCuratedLandmarks,
            ShowMonsters: _settings.ShowMonsters,
            ShowTerrain: _settings.ShowTerrain,
            ShowPlayerBlip: _settings.ShowPlayerBlip,
            HpBarNormal: _settings.HpBarNormal,
            HpBarMagic: _settings.HpBarMagic,
            HpBarRare: _settings.HpBarRare,
            HpBarUnique: _settings.HpBarUnique,
            SelectedPaths: selectedPaths,
            Legend: legend,
            NavMenuExpanded: _navMenuExpanded,
            NavOpen: navOpen,
            NavDrop: navDrop,
            NavMenuCorner: _settings.NavMenuCorner,
            Styles: _settings.Styles,
            HpBars: _settings.HpBars,
            HpBarTargets: hpTargets,
            TerrainStyle: _settings.Terrain,
            ItemLabels: itemLabels,
            Resolve: _resolveEntity,
            ResolveTile: _resolveTileDraw,
            MarkRareUnique: _settings.AlwaysMarkRareUnique,
            Remembered: remembered,
            AtlasOpen: ar.Open,
            AtlasNodes: _atlasMarkFrame,   // marks with per-frame-fresh relPos (smooth pan), not the baked world-walk positions
            // Projection: derived live from the window height (UIscale = winH/1600) × live zoom. relPos is
            // read live so pan is already handled; the zoom term is folded into the scale. atlasProj is the
            // 8-coeff homography layout {h0..h7}. This is what makes non-1080p resolutions line up.
            AtlasScale: (float)atlasProj[0],
            AtlasScaleY: (float)atlasProj[4],
            AtlasOffX: (float)atlasProj[2],
            AtlasOffY: (float)atlasProj[5],
            AtlasShearX: (float)atlasProj[1],
            AtlasShearY: (float)atlasProj[3],
            AtlasPersX: (float)atlasProj[6],
            AtlasPersY: (float)atlasProj[7],
            // F10 route: START/END markers + the graph path between them (from the atlas render bundle).
            AtlasStart: (ar.Open && _settings.AtlasShowRoute) ? atlasStart : null,
            AtlasEnd: (ar.Open && _settings.AtlasShowRoute) ? atlasEnd : null,
            AtlasRoute: (ar.Open && _settings.AtlasShowRoute) ? atlasRoute : null,
            // Auto-route from the current node to tracked tiles + the "you are here" marker (improvement 1).
            AtlasCurrent: (ar.Open && _settings.AtlasShowRoute) ? atlasCurrent : null,
            AtlasAutoRoutes: (ar.Open && _settings.AtlasShowRoute && _settings.AtlasAutoRoute) ? atlasAutoRoutes : null,
            AtlasBoats: (ar.Open && _settings.AtlasShowBoatLinks) ? atlasBoats : null,
            AtlasBiomeBorder: _settings.AtlasShowBiomeBorder,
            AtlasContentIcons: _settings.AtlasShowContentIcons,
            AtlasContentIconSize: _settings.AtlasContentIconSize,
            AtlasFogLabels: _settings.AtlasShowFogLabels,
            AtlasRouteArrowSpacing: _settings.AtlasRouteArrowSpacing,
            AtlasDrawAll: _settings.AtlasDrawAll,
            // Rune-crafting reward prices (screen-space; only when the panel is open).
            RuneLabels: rr.Open ? rr.Labels : null,
            // Ritual tribute-shop reward prices (screen-space; only when the shop is open).
            RitualRewards: VisibleRitualLabels(rit),
            RitualGuide: rit.Guide,
            // Loot-tag value chips (screen-space; rects re-read live each frame, so no zone-load gate needed —
            // a stale element just fails the rect read and drops out).
            LootTags: _lootTagFrame.Count > 0 ? _lootTagFrame : null,
            GroundCursor: groundCursor,
            HoverPrice: _hoverFrame,
            // Runeshape monoliths: value-coloured map markers + nearby reward panel (world-space).
            Monoliths: monoliths,
            Essences: worldFresh && _essRender.AreaHash == _areaHash ? _essRender.Markers : null,
            ExpeditionPlan: worldFresh && _expPlanRender is { View: { } epv } epr && epr.AreaHash == _areaHash ? epv : null,
            ExpeditionDetail: ExpeditionPlannerSettings.DetailHeld,
            ShowMonolithPanel: _settings.Monoliths.ShowPanel,
            MonolithPanelCollapsed: _settings.Monoliths.PanelCollapsed,
            // Currency Exchange order-book depth panel (screen-space; only when the exchange panel is open).
            // RenderContext can't reference the private ExchangeRender record, so pass its pieces.
            ExchangeOpen: ex.Open,
            ExchangeOffered: ex.Open ? ex.Offered : null,
            ExchangeWanted: ex.Open ? ex.Wanted : null,
            ExchangeSummary: ex.Open ? ex.Summary : null,
            ExchangeHaveQty: ex.Open ? ex.HaveQty : 0,
            ExchangeFillNote: ex.Open ? ex.FillNote : null,
            ExchangePanel: ex.Open ? ex.Panel : default,
            GameWindows: _gameWindows,
            HoveredItem: _hoveredItem?.Slot,
            ExchangeCollapsed: ex.Open && ex.Collapsed,
            Temple: _templeView,
            PriceText: _priceBook.Format,
            OverlayHidden: !_settings.OverlayEnabled,
            ShowNavPaths: _settings.ShowNavPaths,
            GameIcons: _settings.GameIcons,
            GameIconScale: _settings.GameIconScale,
            MapOpacity: _settings.MapOpacity,
            MapClearCenter: _settings.MapClearCenter,
            ShowIconLabels: _settings.ShowIconLabels,
            Toast: DateTime.UtcNow < _toastUntilUtc ? _toastText : null);
        // The overlay is only visible while PoE2 is foreground (Render draws nothing otherwise). Skip
        // the whole draw + UpdateLayeredWindow blit when unfocused — but render once on the focus-loss
        // transition so the last visible frame is cleared rather than left frozen on screen.
        // With the master "Overlay visible" switch off, only a pending toast is drawn — so skip the blit
        // entirely once the frame is clear (no per-frame cost while hidden).
        var hasContent = ctx.Active && (!ctx.OverlayHidden || ctx.Toast != null);
        if (hasContent || _overlayHadContent)
        {
            var drawing = System.Diagnostics.Stopwatch.GetTimestamp();
            _renderer.Render(ctx);
            if (inGame && hasContent) _frameTimes.Add("Drawing and showing", System.Diagnostics.Stopwatch.GetElapsedTime(drawing).TotalMilliseconds);
            _overlayHadContent = hasContent;
        }

        // Make the overlay grab clicks only while the cursor is over a clickable legend row;
        // otherwise stay click-through so the game receives the clicks. Runs after Render so
        // LegendRowRects reflects the frame just drawn. Gate on REAL focus (never grab clicks when
        // PoE2 isn't foreground, even if "always show overlay" is keeping it drawn).
        UpdateClickThrough(realActive);
        _renderMs = (float)System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (inGame && hasContent) _frameTimes.Add(WholeFrame, _renderMs);
        FillReport(ctx, realActive);
    }

    /// <summary>
    /// The world-rate pass (~30 Hz), run on the dedicated <see cref="WorldLoop"/> thread: the heavy
    /// entity/terrain/landmark walk + mod catalog + HP-bar specs + item labels + atlas update +
    /// nav-target/route maintenance, on the world reader stack (<see cref="_live"/>). Publishes an
    /// immutable <see cref="WorldSnapshot"/> at the end for the render thread to consume lock-free.
    /// </summary>
    private void WorldTick(nint inGameState, nint areaInstance, nint localPlayer)
    {
        // AreaInstance is a fresh object per area — use its address to invalidate per-area caches.
        if (areaInstance != _lastAreaInstance)
        {
            _terrain = null; _terrainJob = null; _lastAreaInstance = areaInstance;
            // First grid-change / boss re-scan poll 2 s in (by then _landmarks belongs to THIS area).
            _bossRescans = 0;
            _terrainCheckAt = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency * 2;
            _seen.Clear(); _asleep = Array.Empty<Poe2Live.EntityDot>(); _asleepAt = 0;
        }
        var areaHash = _live.AreaHash(areaInstance);
        var areaLevel = _live.AreaLevel(areaInstance);
        var areaCode = _live.AreaCode(areaInstance);
        if (areaInstance != _loggedArea) { _loggedArea = areaInstance; LogNewArea(_live.AreaName(areaInstance), areaCode, areaLevel); }
        var player = _live.PlayerGrid(localPlayer) ?? NumVec2.Zero;
        _worldPlayer = player;   // for off-thread replans (EnqueueReplan)

        // Tick the player's vitals on THIS (world) reader too (the displayed values come from the render
        // thread's _liveRender) for the side effect: it self-heals _live's Health-offset (drift) which
        // backs the monster HP reads in Entities()/ReadHp. Pre-split the one _live instance did both, so the
        // heal benefited monster bars; with split readers, _live must heal independently. Result discarded.
        _ = _live.PlayerVitals(localPlayer);
        _charLevel = _live.PlayerLevel(localPlayer);   // changes ~never; 30 Hz is plenty
        UpdateTerrain(areaInstance, areaCode);
        _steps.Run("Terrain changes", () => RefreshTerrainIfChanged(areaInstance, areaCode));
        _entities = _worldTimes.Run("Entities", () => _live.Entities(areaInstance, localPlayer));
        WarnIfMonsterReadsBroke();
        // Drop the local player's own entity — it lives in the AwakeEntities map like any
        // other Player, but the dedicated center blip already represents "you" (gated by
        // ShowPlayerBlip). Without this, a Player-category dot renders at map-center even with
        // the blip off. Filtering here (not the renderer) keeps the nav builder and HTTP API
        // consistent, and still leaves party members visible as Player dots.
        // Drop user-hidden entities + the local player's own entity in ONE in-place pass (the list is a
        // fresh List from Entities() and isn't published yet) — so the renderer, nav-target builder, and the
        // published RadarState (HTTP API) all see the same filtered list, without copying it twice.
        var culling = _hidden.Count > 0;
        if (localPlayer != 0 || culling)
            _entities.RemoveAll(e => e.Address == localPlayer || (culling && _hidden.IsHidden(e.Metadata)));
        // Accumulate any newly-seen monster mod ids into the persistent catalog (debounced write)
        // so the dashboard rule editor can offer them and they survive restarts / new content.
        _steps.Run("Monster mods", () => _modCatalog.Observe(_entities));
        var nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!_settings.RememberFinds && !_settings.ShowMonsters) _asleep = Array.Empty<Poe2Live.EntityDot>();
        else if (nowTicks >= _asleepAt) { _asleep = _worldTimes.Run("Entities asleep", () => _live.SleepingFinds(areaInstance)); _asleepAt = nowTicks + System.Diagnostics.Stopwatch.Frequency / 3; }
        _remembered = _seen.Update(_entities, _asleep, player, _settings.RememberRareUnique, _settings.RememberFinds);
        // If the user edited the custom landmark patterns, drop the cached per-area scan so it
        // rebuilds with the new patterns this tick (otherwise it only refreshes on zone change).
        if (_landmarkPatterns.Generation != _landmarkGen)
        {
            _landmarkGen = _landmarkPatterns.Generation;
            _live.InvalidateLandmarks();
        }
        // A changed display ruleset can add/remove "Tile" rules that surface tiles — rebuild.
        if (_displayRules.Generation != _displayRulesGen)
        {
            _displayRulesGen = _displayRules.Generation;
            _live.InvalidateLandmarks();
        }
        // Curated-landmark edits (Landmarks tab) change what surfaces + the labels — rebuild.
        if (_landmarkStore.Generation != _landmarkStoreGen)
        {
            _landmarkStoreGen = _landmarkStore.Generation;
            _live.InvalidateLandmarks();
        }
        // Live-apply a changed cluster radius (dashboard/config edit) the same way.
        if (_settings.LandmarkClusterGap != _appliedClusterGap)
        {
            _appliedClusterGap = _settings.LandmarkClusterGap;
            _live.LandmarkClusterGap = _appliedClusterGap;
            _live.InvalidateLandmarks();
        }
        if (_settings.MapBossLandmarks != _appliedMapBoss)
        {
            _appliedMapBoss = _settings.MapBossLandmarks;
            _live.MapBossLandmarks = _appliedMapBoss;
            _live.InvalidateLandmarks();
        }
        // Live-apply a changed price league (dashboard/config edit) → re-fetch for that league.
        if (_settings.GroundItems.League != _appliedLeague)
        {
            _appliedLeague = _settings.GroundItems.League;
            _priceBook.SetLeagueOverride(_appliedLeague);
        }
        // Auto-detect the league from game memory (HC vs SC) so prices match the character's actual
        // league when no manual override is set. Cached per area in Poe2Live; SetDetectedLeague no-ops
        // unless it changed (and triggers a re-fetch only while auto-detecting).
        _priceBook.SetDetectedLeague(_live.LeagueName(areaInstance));
        _landmarks = _worldTimes.Run("Landmarks", () => _live.Landmarks(areaInstance)); // cached per area in Poe2Live

        // Decide which mobs get an HP bar + their style ONCE here (rule resolve + colour parse) —
        // the per-render-frame path then only re-reads position/HP for this small set. Returns a fresh
        // immutable list so the render thread can read it lock-free off the published snapshot.
        var hpSpecs = new List<HpBarSpec>();
        _steps.Run("Health bars", () => hpSpecs = BuildHpSpecs());

        if (_live.ControllerMode(inGameState) is var controller && controller != _controllerMode)
        {
            _controllerMode = controller;
            Console.WriteLine($"\n[ui] the game switched to {(controller ? "controller" : "mouse and keyboard")} mode");
        }

        // Resolve + price unique ground drops (art basename → name + ex value) for the loot overlay.
        _steps.Run("Price list", _priceBook.RefreshIfDue);
        _priceBook.Unit = Pricing.PriceBook.NormalizeUnit(_settings.HoverPrice.PriceUnit);   // display unit for every chip
        _tradeGems.Enabled = _settings.Monoliths.TradeGemPrices;   // off → queue drains, nothing new is requested
        var itemLabels = new List<ItemLabelSpec>();
        _steps.Run("Ground prices", () => itemLabels = BuildItemLabels());

        // Atlas F10 route — ReadNodes is cheap when the atlas is closed (it gates on the atlas
        // panel's visible bit before any whole-tree scan), so this is safe each world tick. Publishes
        // its own _atlasRender bundle.
        _steps.Run("Atlas", () => UpdateAtlas(inGameState), () => { _atlasRender = AtlasRender.Closed; _builtAtlasOnce = false; _lastAtlasSig = 0; });

        // Rune-crafting reward prices — cheap when the panel is closed (the fingerprint walk bails at the
        // visible-gate step). Publishes its own _runeRender bundle.
        _steps.Run("Runeforge prices", () => UpdateRuneforge(inGameState), () => _runeRender = RuneRender.Closed);
        _steps.Run("Ritual guide", () => UpdateRitualRewards(inGameState), () => _ritualRender = RitualRender.Closed);

        // Currency Exchange (Kalguur market) order book — cheap when the panel is closed (the reader returns
        // Book.Closed without resolving). Publishes its own _exchangeRender bundle.
        _steps.Run("Currency Exchange", () => UpdateCurrencyExchange(inGameState), () => _exchangeRender = ExchangeRender.Closed);
        _steps.Run("Temple guide", () => UpdateTemple(inGameState), () => _templeView = null);

        // Loot-tag value chips — throttled, invisible-subtree-pruned UI scan; matches tag text → price.
        // Publishes its own _lootTags bundle (render thread re-reads each tag's live rect).
        _steps.Run("Loot prices", () => UpdateLootTags(inGameState), () => _lootTags = LootTagRender.Empty);

        // Hover price — the item under the cursor in an item UI (inventory/stash/vendor), priced + published
        // as a spec the render thread anchors beside the game tooltip (its rect re-read live).
        _steps.Run("Item prices", () => UpdateHoverPrice(inGameState), () => { _hoverPrice = null; _hoveredItem = null; });
        _steps.Run("Game windows", () => UpdateGameWindows(inGameState), () => _gameWindows = []);

        // Runeshape monolith rewards — resolve each in-world monolith device + price its offered rewards
        // (area-wide, before the panel is opened). Publishes its own _monoRender bundle.
        _steps.Run("Monoliths", () => UpdateMonoliths(areaInstance, areaLevel, areaHash), () => _monoRender = MonolithRender.Empty);
        _steps.Run("Essences", () => UpdateEssences(areaInstance, areaHash), () => _essRender = EssenceRender.Empty);
        // Grand Expedition route planner — only does work in an area with an ExpeditionDetonator; recomputes the
        // plan only when its inputs change. Publishes its own _expPlanRender bundle.
        _steps.Run("Expedition planner", () => UpdateExpeditionPlanner(inGameState, areaHash, areaCode, player, areaLevel), () => { _expPlanRender = ExpPlanRender.Empty; _expPlanInputs = null; });


        // Rebuild the unified navigation-target list (tiles + entity POIs) for this tick.
        // If it fails in a new area, the old area's targets and selection go (entity ids repeat between areas) and the area counts as
        // entered on the first pass that works, so its automatic routes are not lost.
        var newArea = areaInstance != _navTargetsArea; var targetsBuilt = false;
        _steps.Run("Map targets", () => { _navTargets = BuildNavTargets(player); targetsBuilt = true; },
            () => { if (newArea) { _navTargets = new(); LeaveArea(); } });

        // On a zone change: drop the (now-stale) selection, then apply the persistent
        // auto-nav patterns against the new zone's targets. Keyed off the AreaInstance
        // address (a fresh object per area), same signal the per-area caches use.
        if (newArea && targetsBuilt)
        {
            _navTargetsArea = areaInstance;
            OnAreaChanged(areaHash, areaCode);
        }

        // Auto-deselect entity targets the game has marked complete (e.g. a looted expedition):
        // they're already gone from the map + nav-target list, but the still-present (faded)
        // entity would otherwise keep resolving, so the route would keep pathing to it.
        PruneCompletedTargets();
        // …and targets the display rules now hide (rule toggled off / Hide), so their routes disappear too.
        PruneHiddenTargets();

        // Per-tick route maintenance (draw-only, NO A* on this thread). For each selected
        // target: cheaply advance its cursor; fire a BACKGROUND replan only on a real trigger.
        // Then drain finished routes and rebuild _selectedPaths from the trackers' cursors.
        _steps.Run("Routes", () => MaintainRoutes(player));

        // Selection snapshot + legend are render inputs that change only with the selection /
        // nav-target list — rebuild them here (30 Hz) rather than every render frame.
        _selectedSnapshot = SnapshotSelection();
        _legend = BuildLegend(_selectedSnapshot);

        // Publish the whole immutable world snapshot atomically for the render thread.
        _world = new WorldSnapshot(true, areaHash, areaLevel, areaCode, _charLevel,
            _entities, _landmarks, _terrain, hpSpecs, itemLabels, _selectedPaths, _legend, _selectedSnapshot,
            _remembered);
    }

    private nint _loggedArea;
    private volatile string _areaName = "";          // as the game shows it

    /// <summary>One line when the player enters an area, with how the last one went.</summary>
    private void LogNewArea(string areaName, string areaCode, int areaLevel)
    {
        _areaName = areaName;
        var last = _worldTimes[WholePass]; var frame = _frameTimes[WholeFrame]; var late = _frameTimes[LateFrame];
        var before = last is { } w ? $"; the last one: {(DateTime.Now - _areaSince).TotalMinutes:0.0} min, world pass {w.Average:0.0} ms (worst {w.Worst:0}), frame {frame?.Average ?? 0:0.0} ms (worst {frame?.Worst ?? 0:0}), {late?.Times ?? 0} late frames" : "";
        _worldTimes.Clear(); _frameTimes.Clear(); _areaSince = DateTime.Now;
        Console.WriteLine($"[area] {areaName} ({areaCode}), level {areaLevel}{before}");
    }

    private bool _toldMonsterReads;

    /// <summary>Says it once when a game patch moved what tells a living enemy from the rest, instead of leaving a map that looks fine and isn't.</summary>
    private void WarnIfMonsterReadsBroke()
    {
        var reads = _live.MonsterReads;
        if (_toldMonsterReads || !(reads.FlagBroken || reads.HealthBroken)) return;
        _toldMonsterReads = true;
        Console.Error.WriteLine($"[monsters] readings moved, probably a game patch: health {(reads.HealthBroken ? "WRONG (Poe2.Life)" : "ok")}, "
            + $"targetable flag {(reads.FlagBroken ? "WRONG (Poe2.Targetable)" : "ok")}. Showing every monster until the offsets are updated.");
        ShowToast("The game changed: enemy dots may be wrong until the radar is updated.", 12000);
    }

    /// <summary>
    /// Per-frame click-through toggle. The overlay captures clicks (click-through OFF) only while the
    /// overlay is active (PoE2 foreground) AND the cursor is currently over a legend row. In every
    /// other case — overlay hidden, PoE2 not foreground, or the map closed (legend empty) — it stays
    /// click-through so we never eat the user's game clicks. Reads only the cursor; sends nothing.
    /// </summary>
    private void UpdateClickThrough(bool active)
    {
        var overWidget = active
                         && _renderer.LegendRowRects.Count > 0
                         && OverlayNative.GetCursorPos(out var pt)
                         && HitTestWidget(ScreenToClientPoint(pt)) is not null;
        _window.SetClickThrough(!overWidget);
    }

    /// <summary>Advance the menu animation: it opens while the cursor rests on it (read only) or while its list is pinned.</summary>
    private (float Open, float Drop) StepNavMenu(bool active)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var seconds = (float)((now - _navStepAt) / (double)System.Diagnostics.Stopwatch.Frequency);
        _navStepAt = now;
        var hovered = false;
        if (active && _renderer.LegendRowRects.Any(r => r.Action == "menu-toggle") && OverlayNative.GetCursorPos(out var pt))
        {
            var (x, y) = ScreenToClientPoint(pt);
            var r = _renderer.NavRect;
            hovered = x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        }
        return _navMotion.Step(hovered, _navMenuExpanded, seconds);
    }

    /// <summary>Convert a screen-space cursor point to the overlay window's client coords.</summary>
    private (int X, int Y) ScreenToClientPoint(OverlayNative.POINT screen)
    {
        var p = screen;
        OverlayNative.ScreenToClient(_window.Handle, ref p);
        return (p.X, p.Y);
    }

    /// <summary>
    /// Hit-test a client-space point against the renderer's navigation-menu rects. Returns the
    /// matched Action string (e.g. "menu-toggle", "corner:TopRight", "target:e:123") or null if the
    /// point is over no widget rect. LegendRowRects are in overlay client pixels (D2D renders at
    /// 96 DPI into a DIB sized to the game window's physical client rect, so 1 DIP == 1 device
    /// pixel == 1 client pixel), the same space ScreenToClient yields.
    /// </summary>
    private string? HitTestWidget((int X, int Y) p)
    {
        foreach (var (rect, action) in _renderer.LegendRowRects)
            if (p.X >= rect.Left && p.X < rect.Right && p.Y >= rect.Top && p.Y < rect.Bottom)
                return action;
        return null;
    }

    /// <summary>
    /// WM_LBUTTONDOWN handler (wired to <see cref="OverlayWindow.OnClientClick"/>): dispatch the
    /// click on the navigation-menu widget. "menu-toggle" flips the dropdown; "corner:X" pins the
    /// widget to that screen corner (persisted); "target:&lt;id&gt;" toggles that nav target's selection;
    /// "mono-collapse" collapses/expands the nearby-monolith reward panel (persisted); "exp-full" flips the Grand
    /// Expedition panel between compact and full list (persisted).
    /// Client coords arrive directly from the window, in the same space as LegendRowRects. Purely
    /// local UI — nothing is ever sent to the game.
    /// </summary>
    private void OnOverlayClick(int clientX, int clientY)
    {
        var action = HitTestWidget((clientX, clientY));
        if (action is null) return;

        if (action == "menu-toggle")
        {
            _navMenuExpanded = !_navMenuExpanded;
        }
        else if (action.StartsWith("corner:", StringComparison.Ordinal))
        {
            _settings.NavMenuCorner = action.Substring("corner:".Length);
            _settings.Save();
        }
        else if (action.StartsWith("target:", StringComparison.Ordinal))
        {
            TogglePathTarget(action.Substring("target:".Length));
        }
        else if (action == "mono-collapse")
        {
            _settings.Monoliths.PanelCollapsed = !_settings.Monoliths.PanelCollapsed;
            _settings.Save();   // persist so the panel stays as the user left it across restarts
        }
        else if (action == "exp-full")
        {
            // Grand Expedition panel header: compact (top line + remnants needing action) ↔ full list. Persisted.
            _settings.ExpeditionPlanner.PanelFullList = !_settings.ExpeditionPlanner.PanelFullList;
            _settings.Save();
        }
        else if (action == "exchange-collapse")
        {
            // X on the card collapses it to a small "expand" tab pinned to the exchange window; clicking the
            // tab expands it again. Persisted so it stays as the user left it.
            _settings.CurrencyExchange.Collapsed = !_settings.CurrencyExchange.Collapsed;
            _settings.Save();
        }
    }

    /// <summary>Decide which monsters get an HP bar and precompute each bar's style (width + packed
    /// fill/border colours) at WORLD rate. This is the work that used to run per entity per render frame in
    /// the renderer (rarity gate + rule resolve + colour parse); doing it once per world tick — only for
    /// mobs with a live HP pool — leaves the render-frame path to just re-read position/HP and draw, which
    /// is what keeps 50–100 bars smooth without re-resolving thousands of entities every frame.</summary>
    private List<HpBarSpec> BuildHpSpecs()
    {
        var specs = new List<HpBarSpec>();
        var hb = _settings.HpBars;
        foreach (var e in _entities)
        {
            if (!e.IsAlive || e.HpMax <= 0) continue;                 // needs a live HP pool
            var on = e.Rarity switch                                   // per-rarity master toggle (Settings)
            {
                Poe2Live.Rarity.Normal => _settings.HpBarNormal,
                Poe2Live.Rarity.Magic  => _settings.HpBarMagic,
                Poe2Live.Rarity.Rare   => _settings.HpBarRare,
                Poe2Live.Rarity.Unique => _settings.HpBarUnique,
                _                      => false,
            };
            if (!on) continue;
            var rule = _displayRules.Resolve(e);
            if (rule is null || rule.Hide) continue;                   // no bars over hidden mobs
            var (bw, fillHex, borderW, borderHex) = e.Rarity switch    // geometry per rarity; fill = dot colour
            {
                Poe2Live.Rarity.Normal => (hb.WidthNormal, rule.Color, hb.BorderNormal, hb.BorderColorNormal),
                Poe2Live.Rarity.Magic  => (hb.WidthMagic,  rule.Color, hb.BorderMagic,  hb.BorderColorMagic),
                Poe2Live.Rarity.Rare   => (hb.WidthRare,   rule.Color, hb.BorderRare,   hb.BorderColorRare),
                Poe2Live.Rarity.Unique => (hb.WidthUnique, rule.Color, hb.BorderUnique, hb.BorderColorUnique),
                _                      => (0f, "#FFFFFF", 0f, "#FFFFFF"),
            };
            if (bw <= 0f) continue;
            // Capture the mob's Render/Life component addresses (resolved by the Entities() walk just now,
            // on THIS world reader) so the render thread can read live pos/HP off its own reader stack.
            if (!_live.TryBarComponents(e.Address, out var render, out var life)) continue;
            specs.Add(new HpBarSpec(e.Address, render, life, bw, PackColor(fillHex), borderW, PackColor(borderHex)));
        }
        return specs;
    }

    /// <summary>
    /// Build the priced ground-item label set (world rate): for each dropped UNIQUE (its art basename
    /// read by Poe2Live), look up the name + Exalted value in the PriceBook and emit a label at the item's
    /// world position. The label shows the resolved unique name (so UNIDENTIFIED uniques reveal what they
    /// are) + value, and flags Highlight when the value clears the configured threshold (→ border). Gated
    /// by the GroundItems setting; cheap (a dictionary lookup per drop, no memory reads here).
    /// </summary>
    private List<ItemLabelSpec> BuildItemLabels()
    {
        var labels = new List<ItemLabelSpec>();
        var cfg = _settings.GroundItems;
        if (!cfg.Enabled || !_priceBook.IsLoaded) return labels;
        // User-enabled value categories (group keys). Empty ⇒ nothing shows.
        var enabled = cfg.Categories is { Count: > 0 }
            ? new HashSet<string>(cfg.Categories, StringComparer.OrdinalIgnoreCase) : null;
        if (enabled is null && !PriceOnHoverOnly) return labels;
        foreach (var e in _entities)
        {
            // Needs at least an art (uniques) or a rendered name (everything else) to resolve.
            if (e.ItemArt is not { Length: > 0 } && e.ItemName is not { Length: > 0 }) continue;

            // RESOLVE by the rendered base NAME for everything EXCEPT uniques. Currency/runes/essences share
            // one .dds art across tiers, so art mis-prices them (a plain Exalted read as Perfect's 678ex);
            // the exact name does not. UNIQUES use art — each unique has its own icon (no collision) AND an
            // unidentified unique's name is hidden by the game, so art is the only key that works for them.
            var isUnique = e.Rarity == Poe2Live.Rarity.Unique;
            // When values are anchored to the game's loot tags, the world-projected label is reserved for
            // UNIDENTIFIED uniques only — the game hides their name, so there's no tag text to match. Every
            // other priced drop (currency/runes/essences/identified uniques) is drawn on its loot tag in
            // UpdateLootTags instead, so skip it here to avoid a double label.
            if (cfg.AnchorValuesToTags && !(isUnique && !e.ItemIdentified)) continue;
            var lookup = isUnique
                ? _priceBook.TryByArt(e.ItemArt)
                : (e.ItemName is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
            if (lookup is not { } pr) continue;
            var group = CategoryGroup(pr.Category);
            if (!PriceOnHoverOnly && (!enabled!.Contains(group) || pr.Exalted < GroundFloor(group))) continue;   // category off, or below its value floor
            if (!_live.TryBarComponents(e.Address, out var render, out _)) continue;
            // Reveal the NAME only for an UNIDENTIFIED unique (the game's tag hides it). Everything else —
            // identified uniques, currency, runes, essences, … — draws a value-only chip over the drop.
            var showName = isUnique && !e.ItemIdentified;
            // Low-listing confidence: flag a price backed by a positive-but-sub-threshold listing count
            // with a "?" rather than hiding it (see LowConfidence — 0 volume = no data, still trusted).
            var value = _priceBook.Format(pr.Exalted, pr.Name);
            if (LowConfidence(pr.Quantity)) value += " ?";
            labels.Add(new ItemLabelSpec(render, pr.Name, value, pr.Exalted >= cfg.HighlightMinEx, ShowName: showName));
        }
        return labels;
    }

    /// <summary>Map a PriceBook category (the poe.ninja overview TYPE string — "Currency", "UniqueWeapons",
    /// "SoulCores", …) to the user-facing ground-item GROUP key (<see cref="GroundItemSettings.Categories"/>).
    /// The unique sub-types collapse to "Uniques"; the rest pass through. (Earlier this switched on poe2scout's
    /// lowercase names and so returned "Other" for every poe.ninja type — the bug that hid all non-uniques.)</summary>
    private static string CategoryGroup(string category)
    {
        if (category.StartsWith("Unique", StringComparison.OrdinalIgnoreCase)) return "Uniques";
        return category switch
        {
            "PrecursorTablets" => "Tablets",
            "Currency"   => "Currency",
            "Runes"      => "Runes",
            "SoulCores"  => "SoulCores",
            "Essences"   => "Essences",
            "Fragments"  => "Fragments",
            "UncutGems"  => "UncutGems",
            "Delirium"   => "Delirium",
            "Breach"     => "Breach",
            "Ritual"     => "Ritual",
            "Abyss"      => "Abyss",
            "Expedition" => "Expedition",
            "Verisium"   => "Verisium",
            "Idols"      => "Idols",
            "LineageSupportGems" => "Gems",
            _ => "Other",
        };
    }

    /// <summary>The Exalted value FLOOR for a group, from its threshold bucket (Uniques / Currency / Other).</summary>
    private double GroundFloor(string group) => group switch
    {
        "Uniques"  => _settings.GroundItems.UniqueMinEx,
        "Currency" => _settings.GroundItems.CurrencyMinEx,
        _          => _settings.GroundItems.OtherMinEx,
    };

    /// <summary>True when a PriceBook listing is backed by a positive-but-sub-threshold live-listing count
    /// (<see cref="GroundItemSettings.MinQuantity"/>) — the low-confidence signal the overlay flags with a
    /// "?" suffix on the value. poe.ninja reports volume=0 for many legitimately-priced fungibles (most
    /// runes), so 0 means "no volume data", NOT low confidence — it's trusted. Only qty in [1,Min) flags.
    /// The threshold lives on GroundItems as the shared pricing-confidence setting (ground + hover).</summary>
    private bool LowConfidence(int quantity)
    {
        var min = _settings.GroundItems.MinQuantity;
        return min > 0 && quantity > 0 && quantity < min;
    }

    /// <summary>Parse a "#RRGGBB" hex colour to packed 0xFFRRGGBB once (opacity = 1, matching the old
    /// per-frame ParseColor(hex, 1f) for HP bars). Falls back to opaque white on a malformed string.</summary>
    private static uint PackColor(string hex)
    {
        if (hex is { Length: >= 7 } && hex[0] == '#'
            && byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out var r)
            && byte.TryParse(hex.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out var g)
            && byte.TryParse(hex.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        return 0xFFFFFFFFu;
    }

    /// <summary>Life, mana and Energy Shield for the API and the panel; an unreadable tick keeps the last values.</summary>
    private void ReadVitals(nint localPlayer)
    {
        if (_liveRender.PlayerVitals(localPlayer) is { } v) { _hpPct = v.HpPct; _manaPct = v.ManaPct; _esPct = v.EsPct; }
    }

    /// <summary>Poll overlay hotkeys: F9 quit, F3 control panel, F5/F7 path targets.
    /// Map calibration is web-config-only (no in-game keys, to avoid accidental presses).</summary>
    private void HandleHotkeys()
    {
        // F9 quits the overlay (besides the tray-icon Exit).
        if (Down(0x78)) { Console.WriteLine("\nF9 — exiting."); RequestShutdown(); }

        // F3 brings the control panel (never F12: that is the Steam screenshot key) to the front — only while PoE2 is the foreground window (debounced).
        // Purely shows a window; sends nothing to the game.
        if (Down(FeatureToggles.PanelVk) && DateTime.UtcNow >= _nextBrowserAt
            && _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd)
        {
            _nextBrowserAt = DateTime.UtcNow.AddMilliseconds(800);
            OpenDashboard();
        }

        // Price-unit cycle (default F11, HoverPrice.UnitHotkey; 0 = off): the next of PriceBook.Units for every
        // price chip. Foreground-gated + debounced; persisted; a short toast confirms the new unit. Draw-only.
        var unitVk = _settings.HoverPrice.UnitHotkey;
        if (unitVk > 0 && Down(unitVk) && DateTime.UtcNow >= _nextUnitKeyAt
            && _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd)
        {
            _nextUnitKeyAt = DateTime.UtcNow.AddMilliseconds(350);
            var units = Pricing.PriceBook.Units;
            var cur = Array.IndexOf(units, Pricing.PriceBook.NormalizeUnit(_settings.HoverPrice.PriceUnit));
            var next = units[(cur + 1) % units.Length];
            _settings.HoverPrice.PriceUnit = next;
            _priceBook.Unit = next;
            _settings.Save();
            _toastText = $"Prices in {Pricing.PriceBook.UnitName(next)}";
            _toastUntilUtc = DateTime.UtcNow.AddMilliseconds(1600);
            Console.WriteLine($"\nPrice unit: {next}");
        }

        HandleToolKeys();
        HandleReportKey();

        // F5 adds the nearest not-yet-selected landmark to the path selection; F7 clears it.
        // Both debounced.
        if (DateTime.UtcNow >= _nextPathKeyAt)
        {
            if (Down(AddNearestVk))
            {
                AddNearestPathTarget();
                _nextPathKeyAt = DateTime.UtcNow.AddMilliseconds(300);
            }
            else if (Down(ClearPathsVk))
            {
                ClearPathTargets();
                _nextPathKeyAt = DateTime.UtcNow.AddMilliseconds(300);
            }
        }

        // Atlas tile inspector: F10 = dump the tile under the cursor (map/content/biome/flags) as an
        // on-atlas tooltip so you can see what to set as a web-UI filter.
        if (Down(0x79) && DateTime.UtcNow >= _nextInspectAt) // F10
        {
            _nextInspectAt = DateTime.UtcNow.AddMilliseconds(250);
            AtlasRoutePick();
        }

        HandleToggleHotkeys();
    }

    private bool _toolKeyDown;

    /// <summary>F2 opens the price check of the item under the mouse, F6 the menu of saved searches; the same key closes them. Only with the game,
    /// or one of those windows, in front.</summary>
    private void HandleToolKeys()
    {
        var pc = _settings.PriceCheck; var rx = _settings.RegexMenu;
        bool price = pc is { Enabled: true, Hotkey: > 0 } && Down(pc.Hotkey), regex = rx is { Enabled: true, Hotkey: > 0 } && Down(rx.Hotkey);
        if (!price && !regex) { _toolKeyDown = false; return; }
        if (_toolKeyDown || _tools == null || _gameHwnd == 0) return;
        _toolKeyDown = true;
        if (GetForegroundWindow() != _gameHwnd && !_tools.HasFocus) return;
        if (price) _tools.PriceKey(_gameHwnd, _window.Width, _window.Height, ScreenToClientPoint); else _tools.RegexKey(_gameHwnd);
    }

    private void ShowToast(string text) => ShowToast(text, 1600);
    private void ShowToast(string text, int milliseconds)
    {
        _toastText = text;
        _toastUntilUtc = DateTime.UtcNow.AddMilliseconds(milliseconds);
        Console.WriteLine("\n" + text);
    }

    /// <summary>User-bound feature toggle hotkeys (<see cref="RadarSettings.ToggleHotkeys"/>, edited in the
    /// dashboard Hotkeys tab). Edge-triggered on the key going down with EXACTLY the bound Ctrl/Alt/Shift state,
    /// only while PoE2 is the foreground window. Flips the <see cref="FeatureToggles"/> feature, persists, and
    /// toasts "&lt;Feature&gt;: ON/OFF". Side effects (landmark invalidation, atlas re-solve, …) follow from the
    /// overlay's per-tick settings diffing, same as a dashboard edit. Built-in F-keys are rejected by the API.
    /// HOLD features (<see cref="FeatureToggles.Feature.IsHold"/>) are level-triggered instead: on while the key is down,
    /// released otherwise (and whenever PoE2 loses focus) — no toast, nothing persisted.</summary>
    private void HandleToggleHotkeys()
    {
        var binds = _settings.ToggleHotkeys;   // replaced wholesale by the API, never mutated → safe to iterate
        HashSet<string>? holdDown = null;
        void ReleaseHolds()
        {
            foreach (var hf in FeatureToggles.All)
                if (hf.IsHold && (holdDown is null || !holdDown.Contains(hf.Id)) && hf.Get(_settings)) hf.Set(_settings, false);
        }
        if (binds is null || binds.Count == 0) { _toggleKeysHeld.Clear(); ReleaseHolds(); return; }
        if (_gameHwnd == 0 || GetForegroundWindow() != _gameHwnd) { _toggleKeysHeld.Clear(); ReleaseHolds(); return; }

        bool ctrl = Down(0x11), alt = Down(0x12), shift = Down(0x10);
        foreach (var h in binds)
        {
            if (h is null || h.Vk <= 0) continue;
            var key = $"{h.FeatureId}|{h.Vk}|{h.Ctrl}|{h.Alt}|{h.Shift}";
            var pressed = Down(h.Vk) && ctrl == h.Ctrl && alt == h.Alt && shift == h.Shift;
            if (FeatureToggles.TryGet(h.FeatureId) is { IsHold: true } hold)
            {
                if (pressed)
                {
                    (holdDown ??= new(StringComparer.OrdinalIgnoreCase)).Add(hold.Id);
                    if (!hold.Get(_settings)) hold.Set(_settings, true);
                }
                continue;   // level-triggered: no edge / debounce / toast / save
            }
            if (!pressed) { _toggleKeysHeld.Remove(key); continue; }
            if (!_toggleKeysHeld.Add(key)) continue;            // still held from a previous frame
            if (DateTime.UtcNow < _nextFeatureToggleAt) continue;
            _nextFeatureToggleAt = DateTime.UtcNow.AddMilliseconds(200);

            if (FeatureToggles.TryGet(h.FeatureId) is not { } f) continue;
            if (f.IsAction)
            {
                f.Set(_settings, true);   // one-shot: nothing to persist
                ShowToast(f.Name);
                continue;
            }
            var on = !f.Get(_settings);
            f.Set(_settings, on);
            _settings.Save();
            ShowToast($"{f.Name}: {(on ? "ON" : "OFF")}");
        }
        ReleaseHolds();
    }

    /// <summary>F10: pick the atlas tile under the cursor and advance the route workflow (START → END → reset).
    /// Inverts the same projection the renderer draws with (relPos = screen / scale) to map the cursor into
    /// canvas space, then picks the tile whose box CONTAINS it (fallback: nearest centre). Stores the pick by
    /// GRID coord so the route survives pan/zoom and tiles going off-screen. (No on-screen tile-details
    /// tooltip — that interfered with the point-to-point selection; the pick is just echoed to the console.)</summary>
    private void AtlasRoutePick()
    {
        if (_inGameStateForApi == 0 || !GetCursorPos(out var pt)) { Console.WriteLine("\n[atlas route] not in game."); return; }
        // Invert the shared projection (shear/persp = 0), from the overlay's own corner and the edge of the game's interface.
        var (px, py) = ScreenToClientPoint(new OverlayNative.POINT { X = pt.X, Y = pt.Y });
        var proj = AtlasProjection();
        double scaleX = Math.Abs(proj[0]) > 1e-6 ? proj[0] : 1, scaleY = Math.Abs(proj[4]) > 1e-6 ? proj[4] : 1;
        double curX = (px - _uiMargin) / scaleX, curY = py / scaleY; // cursor in canvas/relPos units

        Poe2Atlas.AtlasNodeLive? bestIn = null, bestAny = null; double bdIn = 1e18, bdAny = 1e18;
        foreach (var n in _atlas.ReadNodes(_inGameStateForApi))
        {
            // Consider EVERY node (not just the local-Visible ones): the game leaves the visible bit OFF for
            // undiscovered / fog-of-war tiles even though it draws them at a valid relPos, so filtering it made
            // F10 skip fogged tiles and snap to the nearest visible neighbour. Routing must reach those tiles.
            if (!float.IsFinite(n.X) || !float.IsFinite(n.Y)) continue;
            double dx = curX - n.X, dy = curY - n.Y, d = dx * dx + dy * dy;
            if (d < bdAny) { bdAny = d; bestAny = n; }     // nearest centre (fallback)
            double hw = (n.W > 1 ? n.W : 40) * 0.5, hh = (n.H > 1 ? n.H : 40) * 0.5; // tile half-extents (canvas units)
            if (Math.Abs(dx) <= hw && Math.Abs(dy) <= hh && d < bdIn) { bdIn = d; bestIn = n; } // cursor inside the tile box
        }
        if ((bestIn ?? bestAny) is not { } b) { Console.WriteLine("\n[atlas route] no tile under cursor (is the Atlas open?)."); return; }

        // Dump the hovered tile's full identity so the user can set web-UI filters even when the display
        // name is unusual: the REAL map name (WorldAreas +0x08), the raw internal code (never localized,
        // always a safe match key), the rolled content tags, biome and grid coord.
        var content = b.Tags.Count > 0 ? string.Join(", ", b.Tags) : "(none)";
        Console.WriteLine($"\n[atlas tile] \"{b.MapName}\"  code={b.MapCode}  kind={b.Kind}  grid={b.Grid}  biome={b.Biome}");
        // Status cross-validation (improvement 1): deeper-model accessible/completed vs the element flag bits.
        Console.WriteLine($"            accessible={b.Accessible} completed={b.Completed}  (elem flags=0x{b.Flags:X2}: unlocked={b.Unlocked} visited={b.Visited})");
        Console.WriteLine($"             content: {content}");
        Console.WriteLine($"             web-UI filters -> Map: \"{b.MapName}\"" + (b.Tags.Count > 0 ? $"   Content: {content}" : ""));

        // 1st press → set START · 2nd press → set END (route computed each tick) · 3rd → reset. The grids
        // are read by the world thread (UpdateAtlas/BuildAtlasRoute), so mutate them under _atlasLock —
        // a nullable int-tuple isn't a torn-read-safe field.
        string stage;
        lock (_atlasLock)
        {
            if (_atlasStartGrid is null) { _atlasStartGrid = b.Grid; _atlasGoalGrid = null; stage = $"START = {b.Grid} '{b.MapName}'  (F10 another tile to set END)"; }
            else if (_atlasGoalGrid is null) { _atlasGoalGrid = b.Grid; stage = $"END = {b.Grid} '{b.MapName}'  (routing from {_atlasStartGrid}; F10 again to reset)"; }
            else { _atlasStartGrid = null; _atlasGoalGrid = null; stage = "route RESET (F10 a tile to set a new START)"; }
        }
        Console.WriteLine($"\n[atlas route] {stage}");
    }

    /// <summary>The atlas projection, derived LIVE from the game window height and live atlas zoom:
    /// screen = relPos × (UIscale×zoom), UIscale = winH/1600. Pure uniform scale from the left edge of the
    /// game's interface (UiLayout margin: 0 up to 2.4:1); relPos already has pan baked in (the long-proven
    /// 1080p default was scale≈0.572 / offset 0). This is what lines up at any resolution with no hand-calibration.
    /// The node position is the upper-left of a standard 40×40 icon. Center the overlay on that icon.</summary>
    private double[] AtlasProjection()
    {
        float uiScale = _window.Height > 0 ? _window.Height / 1600f : 1080f / 1600f;
        float scale = uiScale * (_atlasZoom > 0.01f ? _atlasZoom : 0.85f);
        float center = 20f * scale;
        return new double[] { scale, 0, _uiMargin + center, 0, scale, center, 0, 0 };
    }

    // ── Unified navigation-target selection (draw-only guidance, multi-select). ──────────────
    // Model: _navTargets is one list built each world tick from BOTH tile landmarks AND entity POIs,
    // each addressed by a STABLE STRING id ("t:<path>" / "e:<entityId>"). _selectedIds is the ordered
    // set of selected ids; an id's position in that list is its color SLOT (0..7), so each selected
    // target draws its own A* route + legend swatch in its own color. F6 adds the nearest not-yet-
    // selected target; F7 clears all; clicking a legend row toggles that target. The selection is
    // capped at MaxSelectedTargets (palette size) so colors stay distinct and per-tick planning is
    // bounded. On a zone change the selection is cleared and the persistent auto-nav patterns re-
    // select matching targets.

    /// <summary>
    /// Build the unified navigation-target list for this world tick: every tile landmark first, then
    /// qualifying entity POIs nearest-first. An entity qualifies (is selectable) when it's alive AND
    /// (game-flagged POI, OR a unique monster, OR its display rule has the Auto-path flag). Each target
    /// carries <see cref="NavTarget.AutoPath"/> — true when its display rule opts into auto-pathing —
    /// which drives the zone-entry auto-selection (replacing the old AutoNavPatterns list). Deduped by id.
    /// </summary>
    /// <summary>Whether an Expedition2 monolith entity clears the configured whole-structure value gate
    /// for auto-pathing. A monolith passes iff <see cref="UpdateMonoliths"/> published a surviving marker
    /// for it this tick (markers below <c>MinValueEx</c> are dropped there). Non-monolith entities — and a
    /// 0 gate (the default) — always pass, so existing behavior is unchanged unless the user opts in.</summary>
    private bool MonolithNavAllowed(in Poe2Live.EntityDot e)
    {
        if (_settings.Monoliths.MinValueEx <= 0) return true;
        if (e.Metadata.IndexOf("Expedition2Encounter", StringComparison.OrdinalIgnoreCase) < 0) return true;
        foreach (var mk in _monoRender.Markers)
            if (NumVec2.DistanceSquared(mk.Grid, e.Grid) < 1f) return true;  // same-tick grid → exact match
        return false;
    }

    /// <summary>Whether the map renderer draws this entity (same decision as OverlayRenderer.DrawMap): not junk
    /// (when HideJunk is on) and resolved to an enabled, non-Hide display rule — or, with no rule, an alive
    /// hostile rare/unique kept by AlwaysMarkRareUnique. Nav targeting uses this so an entity the rules hide
    /// (or whose rule is disabled) is never auto-selected / F6-picked, and an existing route to it is dropped.</summary>
    private bool EntityShownByRules(in Poe2Live.EntityDot e)
    {
        if (_settings.HideJunk && JunkFilter.IsJunk(e.Metadata)) return false;
        var rule = _displayRules.Resolve(e);
        if (rule is null) return _settings.AlwaysMarkRareUnique && DisplayRules.IsRareOrUniqueMonster(e);
        return !rule.Hide;
    }

    /// <summary>Whether the map renderer draws this tile landmark (same decision as OverlayRenderer.DrawMap):
    /// its styling Tile rule isn't a Hide rule, and either a rule matches or the default Landmark style is on.</summary>
    private bool LandmarkShownByRules(string path)
    {
        var tr = _displayRules.ResolveTile(path, requireMatch: false);
        if (tr is { Hide: true }) return false;
        return tr != null || _settings.Styles.Landmark.Enabled;
    }

    private List<NavTarget> BuildNavTargets(NumVec2 player)
    {
        var targets = new List<NavTarget>(_landmarks.Count + 16);
        var seen = new HashSet<string>();

        // (a) Tile landmarks — id "t:<key>" (per-cluster). Auto-path when a Tile rule opts in. Landmarks the
        // display rules hide are not targets (so they're never auto-selected / F6-picked).
        foreach (var lm in _landmarks)
        {
            var id = "t:" + lm.Key;
            if (!LandmarkShownByRules(lm.Path)) continue;
            if (!seen.Add(id)) continue;
            var autoPath = _displayRules.ResolveTile(lm.Path, requireMatch: false)?.Navigable ?? false;
            targets.Add(new NavTarget(id, LandmarkLabel(lm), lm.Center, lm.Path, IsEntity: false, AutoPath: autoPath));
        }

        // (b) Entity POIs — id "e:<entityId>", nearest-first. Selectable if POI/unique/Auto-path rule;
        // AutoPath true only when the matched rule's Auto-path flag is set.
        // Only entities the map actually draws: a disabled/Hide rule (e.g. the user turned the Breach rule off)
        // removes the icon AND its eligibility as a nav target.
        var pois = _entities
            .Where(e => e.IsAlive && !e.IconComplete && !e.Done && !SeenMemory.IsRitualExtra(e.Metadata) && EntityShownByRules(e))
            .Select(e => (e, nav: (_displayRules.Resolve(e)?.Navigable ?? false) && MonolithNavAllowed(e)))
            .Where(x => x.e.Poi || SeenMemory.Fixed(x.e.Metadata) != FixedMechanic.None
                        || (x.e.Category == Poe2Live.EntityCategory.Monster && x.e.Rarity == Poe2Live.Rarity.Unique)
                        || x.nav)
            .OrderBy(x => NumVec2.DistanceSquared(x.e.Grid, player));
        foreach (var (e, nav) in pois)
        {
            var id = "e:" + e.Id;
            if (!seen.Add(id)) continue;
            targets.Add(new NavTarget(id, EntityLabel(e.Metadata), e.Grid, e.Metadata, IsEntity: true, AutoPath: nav));
        }

        // (c) Remembered rares/uniques, breaches and chests (out of network range): same id scheme and the same eligibility
        // as (b), so a boss or a breach seen once stays pickable/routable to its last-known spot; TryResolveTargetGrid
        // falls back to the remembered position.
        foreach (var e in _remembered.OrderBy(r => NumVec2.DistanceSquared(r.Grid, player)))
        {
            if (e.Done || !EntityShownByRules(e)) continue;
            var nav = _displayRules.Resolve(e)?.Navigable ?? false;
            if (!e.Poi && !(e.Category == Poe2Live.EntityCategory.Monster && e.Rarity == Poe2Live.Rarity.Unique) && !nav) continue;
            var id = "e:" + e.Id;
            if (!seen.Add(id)) continue;
            targets.Add(new NavTarget(id, EntityLabel(e.Metadata) + (SeenMemory.IsMonster(e) ? " (last seen)" : ""), e.Grid, e.Metadata, IsEntity: true, AutoPath: nav));
        }

        return targets;
    }

    /// <summary>The Vaal Ruins with the Temple Console: the waygate is a few steps away, so no route starts on its own (F6 still picks it).</summary>
    private const string TempleHub = "IncursionHubEndgame";

    /// <summary>Saves what was selected in the area we left and clears it, before the new area's targets are known.</summary>
    private void LeaveArea()
    {
        lock (_navLock)
        {
            if (_selectionAreaHash == 0) return;   // already left
            RememberZoneSelection(_selectionAreaHash, _selectedIds);
            _selectedIds.Clear();
            _selectionAreaHash = 0;
        }
        _selectedPaths = new List<SelectedPath>();
    }

    /// <summary>Zone change: remember the leaving zone's selection (by its instance hash), then either
    /// RESTORE the selection we previously had for the zone we're entering (so a town round-trip keeps
    /// your pathing) or — on a first visit — seed it from the persistent auto-nav patterns. Trackers are
    /// NOT touched here — the per-tick reconciliation (ReconcileTrackers) syncs them to _selectedIds.</summary>
    private void OnAreaChanged(uint areaHash, string areaCode)
    {
        int count; bool restored;
        lock (_navLock)
        {
            // Save what was selected in the zone we're leaving, keyed by ITS instance hash.
            if (_selectionAreaHash != 0) RememberZoneSelection(_selectionAreaHash, _selectedIds);

            _selectedIds.Clear();
            _selectionCapWarned = false;
            _selectionAreaHash = areaHash;

            // Returning to a remembered instance → restore its selection verbatim (the user's explicit
            // choices win, including an intentionally-empty one, so a zone they cleared stays cleared).
            List<string>? remembered = null;
            restored = areaHash != 0 && _zoneSelections.TryGetValue(areaHash, out remembered);
            if (restored)
            {
                foreach (var id in remembered!)
                {
                    if (_selectedIds.Count >= MaxSelectedTargets) break;
                    if (!_selectedIds.Contains(id)) _selectedIds.Add(id);
                }
            }
            else if (areaCode != TempleHub)
            {
                // First visit to this instance: auto-select every target whose display rule opted into
                // auto-pathing (the per-rule "Auto-path" flag), capped so colors/planning stay bounded.
                foreach (var t in _navTargets)
                {
                    if (_selectedIds.Count >= MaxSelectedTargets) break;
                    if (t.AutoPath && !_selectedIds.Contains(t.Id))
                        _selectedIds.Add(t.Id);
                }
            }
            count = _selectedIds.Count;
        }
        _selectedPaths = new List<SelectedPath>();

        if (count > 0)
            Console.WriteLine($"\nNav: {(restored ? "restored" : "auto-selected")} {count} target(s) on zone change.");
    }

    /// <summary>
    /// Drop selected ENTITY targets the game has marked complete (IconComplete — e.g. a claimed
    /// expedition / used incursion device). Such an entity is hidden from the map and excluded from
    /// the nav-target list, but it lingers (faded) in the live entity set, so <see cref="TryResolveTargetGrid"/>
    /// would still resolve it and the route would keep pathing there. Pruning the id stops the route
    /// (its tracker is removed by the next ReconcileTrackers) and "sticks" via the per-zone memory.
    /// <para>Only prunes targets whose entity is PRESENT-and-complete — an entity merely out of network
    /// range (temporarily absent) is left selected so it resumes when you return to it.</para>
    /// </summary>
    private void PruneCompletedTargets()
    {
        lock (_navLock)
        {
            if (_selectedIds.Count == 0) return;
            _selectedIds.RemoveAll(id =>
            {
                if (!id.StartsWith("e:", StringComparison.Ordinal) || !uint.TryParse(id.AsSpan(2), out var eid))
                    return false;
                foreach (var e in _entities)
                    if (e.Id == eid) return e.IconComplete; // present → prune iff completed; else keep
                return false; // absent (out of range) → keep; it may return
            });
        }
    }

    /// <summary>
    /// Drop selected targets the display rules now HIDE (rule disabled / Hide rule / junk), so toggling a
    /// rule off in the dashboard also removes the route to that entity/landmark (in-game + map), not just its
    /// icon. Like <see cref="PruneCompletedTargets"/>, only targets PRESENT this tick are judged — an entity
    /// out of network range stays selected.
    /// </summary>
    private void PruneHiddenTargets()
    {
        lock (_navLock)
        {
            if (_selectedIds.Count == 0) return;
            _selectedIds.RemoveAll(id =>
            {
                if (id.StartsWith("e:", StringComparison.Ordinal) && uint.TryParse(id.AsSpan(2), out var eid))
                {
                    foreach (var e in _entities)
                        if (e.Id == eid) return !EntityShownByRules(e);
                    return false;
                }
                if (id.StartsWith("t:", StringComparison.Ordinal))
                {
                    var key = id[2..];
                    foreach (var lm in _landmarks)
                        if (lm.Key == key) return !LandmarkShownByRules(lm.Path);
                }
                return false;
            });
        }
    }

    /// <summary>Store a copy of <paramref name="ids"/> under <paramref name="hash"/>, evicting the
    /// oldest remembered zone when the table is full. Call under <see cref="_navLock"/>.</summary>
    private void RememberZoneSelection(uint hash, List<string> ids)
    {
        if (!_zoneSelections.ContainsKey(hash))
        {
            if (_zoneOrder.Count >= MaxRememberedZones)
            {
                _zoneSelections.Remove(_zoneOrder[0]);
                _zoneOrder.RemoveAt(0);
            }
            _zoneOrder.Add(hash);
        }
        _zoneSelections[hash] = new List<string>(ids);
    }

    /// <summary>Surfacing matcher fed to Poe2Live: a terrain tile surfaces as a landmark when a user
    /// landmark pattern matches OR a (non-hide) "Tile" display rule with explicit match terms matches.
    /// Returns the label to show (empty string = use the tile's derived name), or null to not surface.</summary>
    private string? TileLandmarkMatch(string tilePath)
    {
        var tr = _displayRules.ResolveTile(tilePath, requireMatch: true);
        return tr is { Hide: false } ? (tr.Label ?? "") : null;
    }

    /// <summary>Distinct terrain-tile paths for the current area (served by /api/tiles for the add-rule
    /// picker). Empty when not in game. Cached per area inside Poe2Live. Runs on the HTTP thread, so it
    /// uses the API's OWN reader stack (_liveApi) — never the world thread's _live.</summary>
    private IReadOnlyList<string> CurrentTilePaths()
        => _areaInstanceForApi != 0 ? _liveApi.TilePaths(_areaInstanceForApi) : Array.Empty<string>();


    /// <summary>F6 (render thread): add the nearest navigation target not already selected into the
    /// selection.</summary>
    private void AddNearestPathTarget()
    {
        var targets = _navTargets;   // one volatile read — work off this fully-built list
        if (targets.Count == 0) return;
        var player = _state.Player;

        // _navTargets isn't fully distance-sorted (tiles come first), so scan for the nearest
        // unselected target by grid distance. Snapshot the selection to test membership.
        var selected = SnapshotSelection();
        var bestId = (string?)null;
        var bestD = float.MaxValue;
        foreach (var t in targets)
        {
            if (selected.Contains(t.Id)) continue;
            var d = NumVec2.DistanceSquared(t.Grid, player);
            if (d < bestD) { bestD = d; bestId = t.Id; }
        }
        if (bestId is not null) ToggleSelectionCore(bestId); // shares the cap check + locked mutate + log
    }

    /// <summary>F7: clear the entire path selection. Only edits _selectedIds (under the lock); the
    /// per-tick reconciliation removes the now-orphaned trackers.</summary>
    private void ClearPathTargets()
    {
        bool wasEmpty;
        lock (_navLock)
        {
            wasEmpty = _selectedIds.Count == 0;
            _selectedIds.Clear();
            _selectionCapWarned = false;
        }
        if (!wasEmpty) Console.WriteLine("\nPath targets: cleared");
    }

    /// <summary>
    /// Toggle a navigation target by its stable id (legend-row click / F6 / API). Delegates to the
    /// single locked toggle core so in-game and API mutations share identical semantics.
    /// </summary>
    private void TogglePathTarget(string id) => ToggleSelectionCore(id);

    /// <summary>
    /// THE one place the selection set is mutated. Adds the id if absent (unless at the cap), removes
    /// it if present — all under <see cref="_navLock"/>. Does NOT touch trackers (those are created/
    /// removed by the tick-thread reconciliation from _selectedIds), so it is safe to call from the
    /// HTTP thread. Returns the new selection labels for logging.
    /// </summary>
    private void ToggleSelectionCore(string id)
    {
        if (string.IsNullOrEmpty(id)) return;

        bool changed;
        string labels;
        lock (_navLock)
        {
            if (_selectedIds.Remove(id))
            {
                _selectionCapWarned = false;
                changed = true;
            }
            else if (_selectedIds.Count >= MaxSelectedTargets)
            {
                if (!_selectionCapWarned)
                {
                    Console.WriteLine($"\nPath targets: selection full ({MaxSelectedTargets}); ignoring add.");
                    _selectionCapWarned = true;
                }
                return; // over cap — ignore the add
            }
            else
            {
                _selectedIds.Add(id);
                changed = true;
            }

            labels = _selectedIds.Count == 0 ? "none" : string.Join(", ", _selectedIds.Select(TargetLabel));
        }

        if (changed) Console.WriteLine($"\nPath targets: {labels}");
    }

    /// <summary>Snapshot the current selection ids (under the lock) into a fresh list — the standard
    /// way every reader observes the selection without holding the lock during its work.</summary>
    private List<string> SnapshotSelection()
    {
        lock (_navLock) return new List<string>(_selectedIds);
    }

    /// <summary>
    /// Tick-thread tracker reconciliation: bring the (tick-thread-owned) <see cref="_trackers"/> map in
    /// line with the selection. Creates a <see cref="RouteTracker"/> (and enqueues its initial replan)
    /// for any selected id lacking one, and removes trackers whose id is no longer selected (their
    /// in-flight results are ignored on drain). This is the ONLY code that adds/removes trackers, so
    /// API-thread selection edits never race the tracker map. Takes a selection snapshot.
    /// </summary>
    private void ReconcileTrackers(List<string> selected)
    {
        // Remove trackers no longer selected.
        if (_trackers.Count > 0)
        {
            var live = new HashSet<string>(selected);
            var stale = _trackers.Keys.Where(k => !live.Contains(k)).ToList();
            foreach (var id in stale) _trackers.Remove(id);
        }

        // Create trackers for newly-selected ids and kick off their first plan.
        foreach (var id in selected)
        {
            if (_trackers.ContainsKey(id)) continue;
            var tracker = new RouteTracker();
            _trackers[id] = tracker;
            if (TryResolveTargetGrid(id, out var grid))
                EnqueueReplan(id, tracker, grid);
        }
    }

    /// <summary>
    /// Resolve ANY selected id to its current goal grid against the live world (not just the curated
    /// <see cref="_navTargets"/> menu), so the dashboard can navigate to any entity/landmark:
    /// <list type="bullet">
    /// <item>"t:&lt;path&gt;" → the landmark in <see cref="_landmarks"/> whose Path matches; grid = Center.</item>
    /// <item>"e:&lt;id&gt;" → the entity in <see cref="_entities"/> whose Id matches; grid = Grid.</item>
    /// </list>
    /// Returns false if the id is malformed or the target isn't present this tick (despawned / other
    /// zone) — callers keep the id selected and simply skip planning until it resolves.
    /// </summary>
    private bool TryResolveTargetGrid(string id, out NumVec2 grid)
    {
        grid = default;
        if (string.IsNullOrEmpty(id) || id.Length < 2) return false;

        if (id.StartsWith("t:", StringComparison.Ordinal))
        {
            var key = id[2..];
            foreach (var lm in _landmarks)
                if (lm.Key == key) { grid = lm.Center; return true; }
            return false;
        }

        if (id.StartsWith("e:", StringComparison.Ordinal))
        {
            if (!uint.TryParse(id[2..], out var entityId)) return false;
            foreach (var e in _entities)
                if (e.Id == entityId) { grid = e.Grid; return true; }
            if (_seen.TryGet(entityId, out var remembered)) { grid = remembered.Grid; return true; }
            return false;
        }

        return false;
    }

    /// <summary>
    /// Per-tick route maintenance — runs on the tick thread, NEVER calls A*. Snapshots the selection
    /// (once, under the lock), reconciles the tracker map to it, then for each selected target:
    /// advance its cursor (cheap), and if a trigger fires and no replan is in flight, enqueue a
    /// BACKGROUND replan toward the target's resolved grid. Then drain finished routes into the
    /// trackers and rebuild <see cref="_selectedPaths"/> from the trackers' cursors.
    /// </summary>
    private void MaintainRoutes(NumVec2 player)
    {
        // Snapshot the selection ONCE; everything below works off this local list (tick-thread only).
        var selected = SnapshotSelection();

        // (a) Bring the tick-thread-owned tracker map in line with the selection (create/remove).
        ReconcileTrackers(selected);

        // (b) Drain completed background routes FIRST, then maintain. Applying a fresh path resets the
        //     cursor to 0; advancing it (in (c) below) in the SAME tick — before RebuildSelectedPaths
        //     reads CurrentPoints — prevents a one-frame "backward tail" pop when the waypoints swap.
        if (_replanner.TryDrainResults(out var results))
        {
            foreach (var r in results)
            {
                if (!_trackers.TryGetValue(r.TargetId, out var tracker)) continue; // deselected → ignore
                tracker.ApplyResult(r.Waypoints, new NumVec2(r.Goal.x, r.Goal.y));
            }
        }

        // (c) Maintain (advance cursor, cheap) + trigger replans. Resolve each id to its live grid; if it
        //     doesn't resolve this tick (despawned / not yet present) keep it selected but skip planning.
        foreach (var id in selected)
        {
            if (!_trackers.TryGetValue(id, out var tracker)) continue;
            tracker.Maintain(player);
            if (!TryResolveTargetGrid(id, out var goal)) continue;
            if (!tracker.ReplanInFlight && tracker.ShouldReplan(player, goal))
                EnqueueReplan(id, tracker, goal);
        }

        // (d) Cheap rebuild of the draw list from each tracker's current (cursor-advanced) points.
        RebuildSelectedPaths(selected);
    }

    private Task<Poe2Live.TerrainData>? _terrainJob;     // the heights and the outline take a while: never in the world loop

    private void StartTerrain(nint areaInstance)
    {
        if (_worldTimes.Run("Terrain, reading", () => _live.ReadTerrain(areaInstance)) is not { } bytes) return;
        var before = _terrain;
        _terrainJob = Task.Run(() => Poe2Live.BuildTerrain(bytes, before));
    }

    /// <summary>World thread, every pass: asks for the terrain of a new area and takes what the worker has ready.</summary>
    private void UpdateTerrain(nint areaInstance, string areaCode)
    {
        if (_terrainJob is null) { if (_terrain is null) StartTerrain(areaInstance); return; }
        if (!_terrainJob.IsCompleted) return;
        var job = _terrainJob; _terrainJob = null;
        if (!job.IsCompletedSuccessfully) { Console.Error.WriteLine($"[terrain] {job.Exception?.GetBaseException()}"); return; }
        var (before, fresh) = (_terrain, job.Result);
        _terrain = fresh;
        if (before is null || ReferenceEquals(before.Outline, fresh.Outline)) return;      // new area, or a change that doesn't show
        if (before.TileKinds != fresh.TileKinds) _live.InvalidateLandmarks();
        Console.WriteLine($"[terrain] the ground changed in {areaCode}: {before.Width}x{before.Height} -> {fresh.Width}x{fresh.Height}");
    }

    /// <summary>
    /// Every ~2 s (world thread): (1) poll a cheap hash of the packed walkable grid and, when it differs from
    /// the grid we have, read it again (<see cref="UpdateTerrain"/>) — the terrain is NOT static in every area (the Breachstone "Twisted
    /// Domain" grows its arena as the breach expands; doors/bridges open; a grid read during load can be
    /// partially streamed), and the old read-once-per-area cache left the radar map incomplete. A new
    /// <see cref="Poe2Live.TerrainData"/> instance makes the renderer re-bake and new replans use it; the
    /// tile landmarks are re-scanned too (tiles can be swapped with the grid). (2) In boss-landmark areas
    /// without a "Map Boss" yet, re-scan the tiles a bounded number of times (late tile streaming).
    /// </summary>
    private void RefreshTerrainIfChanged(nint areaInstance, string areaCode)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now < _terrainCheckAt) return;
        _terrainCheckAt = now + System.Diagnostics.Stopwatch.Frequency * 2;

        if (_terrainJob is null && _terrain is { } cur && _live.TerrainSignature(areaInstance) is var sig && sig != 0 && sig != cur.Signature)
            StartTerrain(areaInstance);

        if (_settings.MapBossLandmarks && _bossRescans < 15 && Poe2Live.IsBossLandmarkArea(areaCode)
            && !_landmarks.Any(l => l.CuratedName == "Map Boss"))
        {
            _bossRescans++;
            _live.InvalidateLandmarks();
        }
    }

    /// <summary>Snapshot the immutable terrain + player/goal and hand a replan request to the worker
    /// (marks the tracker in-flight). No A* on this thread.</summary>
    private void EnqueueReplan(string id, RouteTracker tracker, NumVec2 goal)
    {
        if (_terrain is not { } terrain) return; // can't plan without terrain yet
        var player = _worldPlayer;   // the world tick's current player (this all runs on the world thread)
        tracker.MarkReplanRequested(player);
        _replanner.Enqueue(new BackgroundReplanner.Request(
            id, terrain, ((int)player.X, (int)player.Y), ((int)goal.X, (int)goal.Y)));
    }

    /// <summary>Rebuild <see cref="_selectedPaths"/> from the trackers' CurrentPoints, each colored by
    /// its id's selection-order slot (capped at the palette size). CHEAP — no A*. Takes a selection
    /// snapshot so it never touches _selectedIds directly.</summary>
    private void RebuildSelectedPaths(List<string> selected)
    {
        var paths = new List<SelectedPath>(selected.Count);
        var planning = _expPlanRender.View is { Phase: not ExpeditionPhase.Detonated };
        for (var i = 0; i < selected.Count; i++)
        {
            if (!_trackers.TryGetValue(selected[i], out var tracker)) continue;
            // While the expedition is being planned, the way to go is the next explosive: lines to the remnants only cover it.
            if (planning && selected[i].StartsWith("e:", StringComparison.Ordinal) && uint.TryParse(selected[i].AsSpan(2), out var eid) && _expRemCache.ContainsKey(eid)) continue;
            var pts = tracker.CurrentPoints;
            if (pts.Count > 0) paths.Add(new SelectedPath(Math.Min(i, MaxSelectedTargets - 1), pts));
        }
        _selectedPaths = paths;
    }

    /// <summary>Display label for a selected id (its NavTarget name if still present, else the raw id).
    /// Callable from the API thread (via ToggleSelectionCore), so it reads the volatile _navTargets once.</summary>
    private string TargetLabel(string id)
    {
        foreach (var t in _navTargets) if (t.Id == id) return t.Name;
        return id;
    }

    /// <summary>Friendly display label for a tile landmark (curated if enabled + present, else derived).</summary>
    private string LandmarkLabel(Poe2Live.Landmark lm)
        => _settings.UseCuratedLandmarks && lm.CuratedName is { } c ? c : lm.Name;

    /// <summary>
    /// Turn an entity metadata path into a readable label: take the last '/'-segment, strip a trailing
    /// "_NN"/digit run, and insert spaces before interior capitals
    /// (e.g. ".../Expedition2/Expedition2Encounter" → "Expedition Encounter";
    /// "Waypoint_LongActivationRadius" → "Waypoint Long Activation Radius").
    /// </summary>
    private static string EntityLabel(string metadata)
    {
        if (string.IsNullOrEmpty(metadata)) return "(entity)";
        if (SeenMemory.Fixed(metadata) is var kind and not FixedMechanic.None) return kind == FixedMechanic.Supply ? "Supply Chest" : kind == FixedMechanic.BreachDefence ? "Breach Defence" : kind.ToString();

        // Prefer a curated friendly name from the entity-name table when one exists
        // (e.g. "Lightning Wraith"); fall back to the path-derived prettifier below.
        if (EntityNameResolver.Shared.Resolve(metadata) is { Length: > 0 } resolved)
            return resolved;

        var slash = metadata.LastIndexOf('/');
        var seg = slash >= 0 ? metadata[(slash + 1)..] : metadata;

        // Strip a trailing "_NN" or trailing digit run (e.g. "Expedition2Encounter" keeps the
        // interior "2"; "Encounter_03" → "Encounter").
        var end = seg.Length;
        while (end > 0 && char.IsDigit(seg[end - 1])) end--;
        if (end > 0 && seg[end - 1] == '_') end--;
        if (end > 0) seg = seg[..end];

        // Insert spaces before interior capitals / before a digit-to-letter or letter-to-digit edge.
        var sb = new System.Text.StringBuilder(seg.Length + 8);
        for (var i = 0; i < seg.Length; i++)
        {
            var ch = seg[i];
            if (i > 0)
            {
                var prev = seg[i - 1];
                var boundary = (char.IsUpper(ch) && (char.IsLower(prev) || char.IsDigit(prev)))
                               || (char.IsDigit(ch) && char.IsLetter(prev) && !char.IsDigit(prev));
                if (boundary && sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            sb.Append(ch);
        }
        var label = sb.ToString().Trim();
        return label.Length == 0 ? "(entity)" : label;
    }

    /// <summary>Build the legend rows (one per unified navigation target), marking the selected targets
    /// and their selection-order color slot (-1 when unselected). Takes a selection snapshot so it
    /// doesn't touch _selectedIds while the API thread may be mutating it.</summary>
    private List<LegendEntry> BuildLegend(List<string> selected)
    {
        var legend = new List<LegendEntry>(_navTargets.Count);
        foreach (var t in _navTargets)
        {
            var slot = selected.IndexOf(t.Id);
            legend.Add(new LegendEntry(t, slot, slot >= 0));
        }
        return legend;
    }

    // ── Public navigation accessors (callable from the API/HTTP thread; all _navLock-guarded). ──

    /// <summary>API: a snapshot of the selected ids with their slot (index in selection order).
    /// Safe to call concurrently with the tick loop.</summary>
    public IReadOnlyList<(string Id, int Slot)> GetNavSelection()
    {
        lock (_navLock)
        {
            var list = new List<(string, int)>(_selectedIds.Count);
            for (var i = 0; i < _selectedIds.Count; i++) list.Add((_selectedIds[i], i));
            return list;
        }
    }

    /// <summary>API: toggle a nav target by id — add if absent (respecting the cap), remove if present.
    /// Shares the exact locked core the in-game toggle uses; only edits _selectedIds (trackers are
    /// reconciled on the tick thread). Safe to call concurrently with the tick loop.</summary>
    public void ToggleNavTarget(string id) => ToggleSelectionCore(id);

    /// <summary>API: clear the whole nav selection. Safe to call concurrently with the tick loop.</summary>
    public void ClearNavSelection() => ClearPathTargets();

    /// <summary>API (/api/atlas): a JSON-ready snapshot of the atlas map-data we can read — the full
    /// map-archetype catalog and the set of map types present in the current atlas region. Inspection /
    /// validation only (no spatial graph yet — see resources/atlas-research-notes.md). The reader scans
    /// + caches, so the first call after entering the atlas may take a moment; called on the API thread.</summary>
    private object AtlasJson()
    {
        // Anchor the scan to the live game-heap slab (the catalog shares the arena with AreaInstance).
        var d = _atlas.Read(_lastAreaInstance);
        // Live node graph (atlas nodes are UiElements) — summary + the locally-visible highlight set.
        var apiButtons = new List<Poe2Atlas.AtlasBoatButton>();
        var nodes = _inGameStateForApi != 0 ? _atlas.ReadNodes(_inGameStateForApi, apiButtons) : new List<Poe2Atlas.AtlasNodeLive>();
        var vis = nodes.Where(n => n.Visible).ToList();
        var apiBoats = Poe2Atlas.LinkBoats(apiButtons, nodes, visibleOnly: false);
        return new
        {
            located = d.Located,
            note = d.Note,
            catalogAddr = $"0x{d.CatalogAddr:X}",
            catalogCount = d.CatalogCount,
            regionCount = d.Region.Count,
            catalog = d.Catalog.Select(m => new { id = m.Id, code = m.Code, name = m.Name, kind = m.Kind, parsedObj = $"0x{m.ParsedObj:X}" }),
            region = d.Region.Select(r => new { code = r.Code, name = r.Name, kind = r.Kind }),
            nodes = new
            {
                total = nodes.Count,
                visible = vis.Count,
                hasContent = nodes.Count(n => n.HasContent),
                unvisited = nodes.Count(n => !n.Visited),
                unlocked = nodes.Count(n => n.Unlocked),
                biomes = nodes.GroupBy(n => (int)n.Biome).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            },
            // Every distinct content tag currently on the atlas (+ count), for the dashboard's filter /
            // highlight-rule pickers. These are the readable content/mechanic names (Powerful Map Boss,
            // Breach, Delirium, …) resolved from each node's EndgameMapAtlas row.
            allTags = nodes.SelectMany(n => n.Tags).GroupBy(t => t).OrderByDescending(g => g.Count())
                .Select(g => new { tag = g.Key, count = g.Count(), desc = AtlasMapData.Shared.ContentDesc(g.Key), icon = AtlasMapData.Shared.ContentIcon(g.Key) }),
            // Distinct MAP NAMES (Sun Temple, Precursor Tower, Vaal City, …) — the separate "Map" filter
            // group, so towers/temples/specific maps are highlightable independently of rolled content.
            // Expedition-area islands are keyed "Island:<name>" (the rule that targets them — a plain name only
            // matches normal maps) and labelled "<name> (island)".
            allMaps = nodes.Where(n => !string.IsNullOrEmpty(n.MapName)).GroupBy(n => n.RuleName)
                .OrderBy(g => g.First().MapName).ThenBy(g => g.Key)
                .Select(g => new { tag = g.Key, count = g.Count(), label = g.First().IsExpeditionArea ? g.First().MapName + " (island)" : null, island = g.First().IsExpeditionArea }),
            // Map-archetype KINDS present (Citadel / Boss / Tower / Unique / Merchant) — first-class track
            // targets (improvement 3): tracking "Tower" rings/routes EVERY tower without listing each name.
            // + the virtual "Expedition Island" kind (every ocean island, AtlasNodeLive.IsExpeditionIsland).
            allKinds = nodes.Where(n => !string.IsNullOrEmpty(n.Kind) && n.Kind != "Normal").GroupBy(n => n.Kind)
                .Select(g => (tag: g.Key, count: g.Count()))
                .Append((tag: Poe2Atlas.AtlasNodeLive.ExpeditionIslandTag, count: nodes.Count(n => n.IsExpeditionIsland)))
                .Where(t => t.count > 0).OrderByDescending(t => t.count).Select(t => new { tag = t.tag, count = t.count }),
            // maps.json classification tokens (#7): the map TYPE (e.g. "unique") + cross-cutting TAGS
            // (lineage/arbiter). Selectable as one-click route/track targets like allKinds. De-duped union.
            allDataTags = nodes.SelectMany(n =>
                    (string.IsNullOrEmpty(n.MapType) || n.MapType == "normal" ? Enumerable.Empty<string>() : new[] { n.MapType })
                    .Concat(n.MapDataTags ?? Array.Empty<string>()))
                .GroupBy(t => t).OrderByDescending(g => g.Count()).Select(g => new { tag = g.Key, count = g.Count() }),
            // The currently active rules (persisted): tracked tags (rings) + arrow tags (off-screen
            // direction). Match against BOTH content tags and map names.
            highlightTags = _settings.AtlasHighlightTags,
            navTags = _settings.AtlasNavTags,
            arrowTags = _settings.AtlasArrowTags,
            colors = _settings.AtlasHighlightColors,   // of the saved rules, by tag
            // Route-pipeline diagnostics (post-patch triage): what the world thread last PUBLISHED for the
            // renderer, plus the graph/current-node inputs it routes from. If marks>0 but autoRoutes==0 the
            // graph or the nav set is the problem, not the projection.
            routing = new
            {
                graphNodes = _atlas.GraphNodeCount,
                graphVersion = _atlas.GraphVersion,
                navPlan = _lastNavLog,
                currentGrid = _atlas.CurrentNodeGrid() is { } cgd ? $"{cgd.X},{cgd.Y}" : null,
                accessible = nodes.Count(n => n.Accessible),
                completed = nodes.Count(n => n.Completed),
                published = _atlasRender is { } arn ? new
                {
                    open = arn.Open,
                    marks = arn.Marks.Count,
                    navMarks = arn.Marks.Count(m => m.Nav),
                    current = arn.Current != null,
                    autoRoutes = arn.AutoRoutes.Count(r => r.Hops >= 0),
                    hops = arn.AutoRoutes.Where(r => r.Hops >= 0).Select(r => r.Hops).ToArray(),
                    f10Route = arn.Route?.Count ?? 0,
                } : null,
            },
            // Expedition boats (Ocean region action buttons) -> their 16x16 block's islands. Debug view of what
            // the "Boat -> islands" overlay draws (it uses visible boats with a streamed-in anchor, unrevealed islands).
            boats = new
            {
                buttons = apiButtons.Count,
                ocean = apiBoats.Count,
                visible = apiBoats.Count(b => b.Visible),
                published = _atlasRender.Boats.Count,
                list = apiBoats.OrderByDescending(b => b.Visible).Select(b => new
                {
                    grid = new[] { b.Grid.X, b.Grid.Y },
                    block = new[] { b.Block.X, b.Block.Y },
                    visible = b.Visible,
                    anchor = b.Anchor >= 0 ? nodes[b.Anchor].MapName : null,
                    islands = b.Islands.Select(i => nodes[i]).Select(n => new
                    {
                        grid = new[] { n.GridX, n.GridY }, map = n.MapName, rumour = n.Rumour, revealed = n.Revealed, visible = n.Visible,
                    }),
                }),
            },
            // Public player hideouts (owner / hideout map / reward / grid / fogged) + whether each passes the filter.
            playerHideouts = PlayerHideoutRows(nodes),
            // The individual live nodes for the dashboard's grid. On-screen first, then content/unvisited.
            nodeList = nodes
                .OrderByDescending(n => n.Visible).ThenByDescending(n => n.HasContent).ThenByDescending(n => !n.Visited)
                .Take(2000)
                .Select(n => new
                {
                    el = ((long)n.Element).ToString(), // unique stable key (element address) for selection
                    id = n.Id, biome = (int)n.Biome, type = n.IconType, hasContent = n.HasContent,
                    unlocked = n.Unlocked, visited = n.Visited, visible = n.Visible,
                    accessible = n.Accessible, completed = n.Completed, kind = n.Kind,
                    x = (int)n.X, y = (int)n.Y, map = n.MapName, tags = n.Tags,
                    island = n.IsExpeditionIsland, expeditionArea = n.IsExpeditionArea, areaId = n.EndgameRowId, code = n.MapCode,
                    rumour = n.Rumour, revealed = n.Revealed, grid = new[] { n.GridX, n.GridY },
                }),
            // Beams from a map to the locked map it helps open.
            links = _atlas.Links.Select(l => new { from = new[] { l.From.X, l.From.Y }, to = new[] { l.To.X, l.To.Y }, kind = l.Kind }),
        };
    }

    // Built-in "Map Targets" preset (#6) — high-value maps to ring/route/arrow on first open, matched by
    // exact internal MapId (reliable via the maps.json layer). Ported from the GameHelper2 Atlas plugin's
    // BuiltInTargets. On=true → seeded as an active default; off targets are discoverable in the dashboard.
    /// <summary>JSON rows for every public PLAYER hideout node (shared by /api/atlas and /api/atlas-hideouts).</summary>
    private object[] PlayerHideoutRows(IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes)
    {
        var filter = _settings.AtlasHideoutRewardFilter ?? "";
        var unselected = new HashSet<string>(_settings.AtlasHideoutUnselected ?? new(), StringComparer.Ordinal);
        return nodes.Where(n => n.IsPlayerHideout)
            .OrderBy(n => n.HideoutReward ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(n => n.HideoutOwner, StringComparer.OrdinalIgnoreCase)
            .Select(n => (object)new
            {
                el = ((long)n.Element).ToString(),
                owner = n.HideoutOwner, map = n.MapName, reward = n.HideoutReward, rewardId = n.HideoutRewardId,
                grid = new[] { n.GridX, n.GridY }, fogged = !n.Visible, matches = AtlasNav.MatchHideoutFilter(filter, n),
                pick = HideoutRewards.Pick(_settings.AtlasHideoutRewards, _settings.AtlasHideoutOthers, n.HideoutReward).ToString().ToLowerInvariant(),   // hidden | shown | star
                // Dashboard checkbox: key (owner, or "@x,y") + whether the user left it checked.
                key = AtlasNav.HideoutKey(n), selected = !unselected.Contains(AtlasNav.HideoutKey(n)),
            }).ToArray();
    }

    /// <summary>API (/api/atlas-hideouts): the public player hideouts on the open Atlas — the dashboard's live table.</summary>
    private object AtlasHideoutsJson()
    {
        var nodes = _inGameStateForApi != 0 ? _atlas.ReadNodes(_inGameStateForApi) : new List<Poe2Atlas.AtlasNodeLive>();
        return new
        {
            open = nodes.Count > 0,
            show = _settings.AtlasShowPlayerHideouts,
            filter = _settings.AtlasHideoutRewardFilter ?? "",
            list = PlayerHideoutRows(nodes),
            rumours = RumourRows(nodes),
        };
    }

    /// <summary>Distinct island rumours currently seen on unrevealed atlas nodes (+ count), plus every previously-hidden
    /// rumour (count 0 when not visible now) so it can be re-enabled. Sorted alphabetically.</summary>
    private object[] RumourRows(IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in nodes)
            if (!string.IsNullOrEmpty(n.Rumour) && (!n.Visible || !n.Revealed))
                counts[n.Rumour] = counts.TryGetValue(n.Rumour, out var c) ? c + 1 : 1;
        var hidden = new HashSet<string>(_settings.AtlasRumourHidden ?? new(), StringComparer.OrdinalIgnoreCase);
        var arrows = new HashSet<string>(_settings.AtlasRumourArrows ?? new(), StringComparer.OrdinalIgnoreCase);
        foreach (var h in hidden) counts.TryAdd(h, 0);
        foreach (var a in arrows) counts.TryAdd(a, 0);
        return counts.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (object)new { text = kv.Key, count = kv.Value, hidden = hidden.Contains(kv.Key), arrow = arrows.Contains(kv.Key) }).ToArray();
    }

    // Ring/arrow colour of matched public player hideouts (magenta — distinct from the rule/group palette).
    private const string PlayerHideoutColor = "#FF4FD8";
    // Highlighted ones (reward table): the gold of everything worth stopping for (Skin.Wait).
    private const string StarHideoutColor = "#E0B15A";
    // Ring/arrow colour of islands whose rumour is ticked for an arrow (the teal of the rumour fog labels).
    private const string RumourArrowColor = "#40EBE0";

    private static readonly (string Code, string Color, bool On)[] BuiltInAtlasTargets =
    {
        ("MapUberBoss_StoneCitadel",   "#e0b341", true),   // Citadel gold
        ("MapUberBoss_IronCitadel",    "#e0b341", true),
        ("MapUberBoss_CopperCitadel",  "#e0b341", true),
        ("MapMothersoul_Male",         "#e0b341", true),   // Halls
        ("MapMothersoul_Female",       "#e0b341", true),
        ("MapDerelictMansion",         "#058f3b", true),   // green specials
        ("MapCavernCity",              "#058f3b", true),
        ("MapVaalVault",               "#058f3b", true),
        ("MapUberBoss_JadeCitadel",    "#058f3b", true),
        ("MapUniqueUntaintedParadise", "#ff9933", false),  // orange uniques (off by default)
        ("MapUniqueCastaway",          "#ff9933", false),
    };

    // Default colour groups (#7), adopted from the plugin's Map Styles. Seeded once (AtlasGroupsSeeded).
    private static readonly (string Name, string Color, string[] Maps)[] DefaultAtlasGroups =
    {
        ("Citadels", "#e0b341", new[] { "The Copper Citadel", "The Iron Citadel", "The Stone Citadel" }),
        ("Halls",    "#e0b341", new[] { "The Matriarch Halls", "The Patriarch Halls" }),
        ("Uniques",  "#ff9933", new[] { "Untainted Paradise", "Castaway", "The Fractured Lake",
            "The Ezomyte Megaliths", "Moment of Zen", "The Viridian Wildwood" }),
        // Expedition boss/special islands — "Island:" keys so they never colour a same-named normal map.
        ("Expedition", "#fff0d9", new[] { "Island:Sprawling Jungle", "Island:Secluded Temple", "Island:Obscure Island",
            "Island:Mournful Cliffside", "Island:Moor of Fallen Skies" }),
    };

    /// <summary>One-time seed (#6 + #7) of the built-in target rules + colour groups, gated on first full
    /// node read (AllTagsResolved) so names/ids are available. Idempotent via the two settings guards; any
    /// later dashboard edit keeps its own state (AtlasRulesInitialized locks out re-seeding the rules).</summary>
    private void SeedAtlasDefaults(IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes)
    {
        if (!_atlas.AllTagsResolved) return;
        var changed = false;

        if (!_settings.AtlasTargetsSeeded)
        {
            // Resolve each built-in MapId to its live display name so the rules are dashboard-editable.
            var byCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in nodes)
                if (!string.IsNullOrEmpty(n.MapCode) && !string.IsNullOrEmpty(n.MapName))
                    byCode.TryAdd(n.MapCode, n.RuleName);
            // ADDITIVE: add each built-in target name to the rule lists if not already present, never
            // clearing the user's own rules. Seeds once (the AtlasTargetsSeeded guard), independent of the
            // legacy AtlasRulesInitialized so it also reaches configs from before this preset existed.
            _settings.AtlasHighlightTags ??= new List<string>();
            _settings.AtlasNavTags ??= new List<string>();
            _settings.AtlasArrowTags ??= new List<string>();
            void AddOnce(List<string> list, string name) { if (!list.Contains(name)) list.Add(name); }
            foreach (var (code, color, on) in BuiltInAtlasTargets)
            {
                if (!on || !byCode.TryGetValue(code, out var name)) continue;
                AddOnce(_settings.AtlasHighlightTags, name); // ring
                AddOnce(_settings.AtlasNavTags, name);       // + auto-route
                AddOnce(_settings.AtlasArrowTags, name);     // + off-screen arrow
                _settings.AtlasHighlightColors[name] = color;
            }
            _settings.AtlasTargetsSeeded = true;
            _settings.AtlasRulesInitialized = true;
            changed = true;
        }

        if (!_settings.AtlasGroupsSeeded)
        {
            _settings.AtlasGroups ??= new List<AtlasMapGroup>();
            if (_settings.AtlasGroups.Count == 0)
                foreach (var (name, color, maps) in DefaultAtlasGroups)
                    _settings.AtlasGroups.Add(new AtlasMapGroup { Name = name, Color = color, Maps = new List<string>(maps) });
            _settings.AtlasGroupsSeeded = true;
            changed = true;
        }

        if (!_settings.AtlasIslandRulesMigrated)
        {
            // Plain map names no longer match Expedition-area islands (AtlasNav.Match). Keep older configs working:
            // a plain rule / group entry / colour key naming a map that exists on this atlas ONLY as an Expedition-area
            // island (no normal map of that name) is rewritten to "Island:<name>". Names shared with a normal map stay
            // plain (they now target the normal map — the point of the change).
            var islandOnly = new HashSet<string>(nodes.Where(n => n.IsExpeditionArea && n.MapName.Length > 0).Select(n => n.MapName), StringComparer.OrdinalIgnoreCase);
            islandOnly.ExceptWith(nodes.Where(n => !n.IsExpeditionArea && n.MapName.Length > 0).Select(n => n.MapName));
            // The old plain-name "Expedition" preset always meant the islands, even if they aren't streamed in now.
            islandOnly.UnionWith(new[] { "Sprawling Jungle", "Secluded Temple", "Obscure Island", "Mournful Cliffside", "Moor of Fallen Skies" });
            string Mig(string? s) { var t = s ?? ""; return islandOnly.Contains(t) ? Poe2Atlas.AtlasNodeLive.AtlasIslandPrefix + t : t; }
            void MigList(List<string>? l) { if (l == null) return; for (var i = 0; i < l.Count; i++) l[i] = Mig(l[i]); var d = l.Distinct(StringComparer.OrdinalIgnoreCase).ToList(); l.Clear(); l.AddRange(d); }
            MigList(_settings.AtlasHighlightTags); MigList(_settings.AtlasNavTags); MigList(_settings.AtlasArrowTags);
            if (_settings.AtlasGroups != null) foreach (var g in _settings.AtlasGroups) MigList(g?.Maps);
            if (_settings.AtlasHighlightColors is { Count: > 0 } cols)
                foreach (var k in cols.Keys.Where(k => islandOnly.Contains(k)).ToList())
                { cols.TryAdd(Poe2Atlas.AtlasNodeLive.AtlasIslandPrefix + k, cols[k]); cols.Remove(k); }
            _settings.AtlasIslandRulesMigrated = true;
            changed = true;
        }

        if (changed) _settings.Save();
    }

    /// <summary>Read the live atlas nodes and rebuild the highlight marks + F10 route, publishing them as a
    /// single immutable <see cref="AtlasRender"/> the render thread reads lock-free. Runs on the world thread.
    /// Cheap when the atlas is closed (ReadNodes returns empty via its visibility gate). Rides over transient
    /// empty reads so the route doesn't flicker; freezes the marks when the view is static (no arrow jitter).</summary>
    private void UpdateAtlas(nint inGameState)
    {
        var nodes = _atlas.ReadNodes(inGameState, _atlasButtons);
        if (nodes.Count == 0)
        {
            // Empty read: ride over TRANSIENT misses (a node read hiccupping ~1×/sec was the ~0.1s route
            // flicker) so the route doesn't blink out. Treat the atlas as CLOSED only when the panel's visible
            // bit reads closed AND we've had no good read for a short grace — that absorbs both the node-read
            // miss and a racy visible-bit read, while still clearing promptly on a real close.
            var worldOpen = _atlas.IsWorldOpen(inGameState);
            var atlasOpen = worldOpen && _atlas.IsAtlasOpen(inGameState);
            var grace = !worldOpen && (DateTime.UtcNow - _atlasGoodAt).TotalSeconds < 0.4;
            if (_atlasRender.Open && (atlasOpen || grace)) return;
            _builtAtlasOnce = false; _lastAtlasSig = 0;      // force a rebuild on reopen
            _atlasRender = worldOpen ? AtlasRender.OpenWithoutNodes : AtlasRender.Closed;
            return;                                          // (manual START/END grids persist)
        }
        _atlasGoodAt = DateTime.UtcNow;
        // Live zoom = the nodes' shared canvas scale (+0x130). Use the median (robust to a stray 0/odd node).
        // Drives both the ring projection and the route projection (relPos × winH/1600 × zoom).
        var scales = nodes.Where(n => n.Scale > 0.01f).Select(n => n.Scale).OrderBy(s => s).ToList();
        if (scales.Count > 0) _atlasZoom = scales[scales.Count / 2];

        // Snapshot the cross-thread inputs ONCE under the lock: the F10 START/END grids (written by the
        // render thread) and the dashboard node selection (written by the API thread).
        (int X, int Y)? startGrid, goalGrid; HashSet<nint> sel;
        lock (_atlasLock) { startGrid = _atlasStartGrid; goalGrid = _atlasGoalGrid; sel = new HashSet<nint>(_atlasSel); }
        // The player's CURRENT atlas node (the route source for auto-navigation). Changes only on zone
        // change, but it MUST feed the freeze signature so the auto-routes re-solve as the player advances.
        var curGrid = _atlas.CurrentNodeGrid();

        // ARROW JITTER FIX — freeze the marks when the atlas view is static. PoE2 doesn't keep CULLED
        // (off-screen) UI elements' relPos cleanly updated, so off-screen nodes' positions are noisy — which
        // is why the off-screen ARROWS jitter while on-screen rings (properly laid out) stay still. Arrows
        // are only a direction hint, so we don't need to re-read them every tick: build a signature from the
        // live zoom + the centroid of FIRMLY on-screen nodes (stable when idle) + the inputs that affect the
        // marks (route endpoints, rule/selection counts). If it's unchanged, KEEP the previous marks/route
        // frozen → no jitter. Rebuild only when the view pans/zooms or an input changes. (Stay live until tag
        // resolution finishes so all default highlights get seeded first.)
        float pscale = (_window.Height > 0 ? _window.Height / 1600f : 0.675f) * (_atlasZoom > 0.01f ? _atlasZoom : 0.85f);
        double cxSum = 0, cySum = 0; int onCount = 0; float vw = _window.Width, vh = _window.Height; const float vm = 80f;
        foreach (var n in nodes)
        {
            float sx = _uiMargin + n.X * pscale, sy = n.Y * pscale;
            if (sx > vm && sx < vw - vm && sy > vm && sy < vh - vm) { cxSum += n.X; cySum += n.Y; onCount++; }
        }
        long viewSig = onCount == 0 ? 0
            : (long)Math.Round(cxSum / onCount) * 73856093L
            ^ (long)Math.Round(cySum / onCount) * 19349663L
            ^ (long)Math.Round(_atlasZoom * 2000f) * 83492791L;
        long inputSig = (long)(startGrid?.GetHashCode() ?? 0)
            ^ ((long)(goalGrid?.GetHashCode() ?? 0) << 1)
            ^ ((long)(_settings.AtlasHighlightTags?.Count ?? 0) << 20)
            ^ ((long)(_settings.AtlasArrowTags?.Count ?? 0) << 28)
            ^ ((long)sel.Count << 36)
            ^ (_settings.AtlasDrawAll ? 1L << 44 : 0L);
        long sig = viewSig * 2654435761L ^ inputSig;
        sig = sig * 1000003L ^ (curGrid?.GetHashCode() ?? 0);                       // re-solve routes as the player moves
        sig = sig * 1000003L ^ (_settings.AtlasAutoRoute ? 1L : 0L) ^ ((long)_settings.AtlasAutoRouteMaxHops << 1);
        sig = sig * 1000003L ^ (long)(_settings.AtlasNavTags?.Count ?? 0);          // re-solve when the nav set changes
        if (_settings.AtlasNavTags is { } navT)                                      // …incl. a same-size edit (rename)
            foreach (var t in navT) sig = sig * 31L ^ StringComparer.OrdinalIgnoreCase.GetHashCode(t ?? "");
        sig = sig * 1000003L ^ _atlas.GraphVersion;                                  // re-solve when the graph grows (atlas streams in)
        var links = _atlas.Links;                                                    // beams to locked maps: read a moment after the nodes
        foreach (var l in links) sig = sig * 31L ^ l.GetHashCode();
        // Expedition boats: visible boats + their unrevealed islands (changes when a boat becomes usable or a
        // block is sailed). Linking is pure/O(nodes), no extra memory reads.
        var boats = _settings.AtlasShowBoatLinks ? Poe2Atlas.LinkBoats(_atlasButtons, nodes, visibleOnly: true) : new List<Poe2Atlas.AtlasBoatLive>();
        sig = sig * 1000003L ^ (_settings.AtlasShowBoatLinks ? 1L : 0L);
        foreach (var b in boats)
        {
            sig = sig * 31L ^ b.Grid.GetHashCode() ^ ((long)b.Anchor << 20);
            foreach (var ii in b.Islands) if (!nodes[ii].Revealed) sig = sig * 31L ^ ii;
        }
        // Rebuild when the #3 hide filters, #5 icon toggle, or #7 group set change.
        sig = sig * 1000003L ^ (_settings.AtlasHideCompleted ? 2L : 0L) ^ (_settings.AtlasHideAccessible ? 4L : 0L)
            ^ (_settings.AtlasShowContentIcons ? 8L : 0L) ^ (_settings.AtlasShowFogLabels ? 16L : 0L) ^ (_settings.AtlasShowRumours ? 1L << 40 : 0L) ^ ((long)(_settings.AtlasGroups?.Count ?? 0) << 5);
        // Player hideouts: toggle + filter text + the hideouts' owner/reward (a reward read that resolves late, or
        // a hideout appearing/disappearing, must rebuild the frozen marks).
        var hideoutFilter = _settings.AtlasHideoutRewardFilter ?? "";
        var hideoutRewards = _settings.AtlasHideoutRewards; var hideoutOthers = _settings.AtlasHideoutOthers;
        sig = sig * 1000003L ^ HideoutRewards.Signature(hideoutRewards, hideoutOthers);
        sig = sig * 1000003L ^ (_settings.AtlasShowPlayerHideouts ? 1L : 0L) ^ ((long)StringComparer.OrdinalIgnoreCase.GetHashCode(hideoutFilter) << 2);
        if (_settings.AtlasShowPlayerHideouts)
            foreach (var n in nodes)
                if (n.IsPlayerHideout)
                    sig = sig * 31L ^ n.Grid.GetHashCode() ^ StringComparer.Ordinal.GetHashCode(n.HideoutOwner ?? "") ^ ((long)StringComparer.Ordinal.GetHashCode(n.HideoutReward ?? "") << 16);
        // Per-hideout dashboard checkboxes (unchecked keys), nearest-only routing, fog-label radius.
        var hideoutUnselected = new HashSet<string>(_settings.AtlasHideoutUnselected ?? new(), StringComparer.Ordinal);
        foreach (var k in hideoutUnselected) sig = sig * 31L ^ StringComparer.Ordinal.GetHashCode(k);
        sig = sig * 1000003L ^ (long)hideoutUnselected.Count ^ (_settings.AtlasNavNearestOnly ? 1L << 8 : 0L) ^ ((long)_settings.AtlasFogLabelRadius << 10);
        // Hidden island rumours (dashboard Expeditions → Rumours checkboxes).
        var rumourHidden = new HashSet<string>(_settings.AtlasRumourHidden ?? new(), StringComparer.OrdinalIgnoreCase);
        foreach (var k in rumourHidden) sig = sig * 31L ^ StringComparer.OrdinalIgnoreCase.GetHashCode(k);
        sig = sig * 1000003L ^ (long)rumourHidden.Count;
        // Rumours ticked for an arrow (dashboard Expeditions → Rumours "arrow" toggles).
        var rumourArrows = new HashSet<string>(_settings.AtlasRumourArrows ?? new(), StringComparer.OrdinalIgnoreCase);
        foreach (var k in rumourArrows) sig = sig * 37L ^ StringComparer.OrdinalIgnoreCase.GetHashCode(k);
        sig = sig * 1000003L ^ ((long)rumourArrows.Count << 3);
        if (_builtAtlasOnce && _atlas.AllTagsResolved && sig == _lastAtlasSig)
            return;   // view + inputs unchanged → marks/route stay frozen (off-screen arrows don't jitter)
        _lastAtlasSig = sig; _builtAtlasOnce = true;

        // One-time defaults (#6 + #7): seed the built-in "Map Targets" preset (Citadels/bosses/key uniques,
        // matched by exact internal MapId via the maps.json layer and resolved to the live display name so
        // the rules stay editable in the dashboard) + the colour groups. Waits for AllTagsResolved (tag
        // resolution is budget-limited per tick) so the full node set — incl. names/ids — is available.
        SeedAtlasDefaults(nodes);

        // A node matches a rule set if its map name or one of its content tags is in the set; returns the
        // matched tag (drives label + colour). Track set ⇒ draw a ring; Arrow set ⇒ off-screen edge arrow.
        var hlTrack = new HashSet<string>(_settings.AtlasHighlightTags ?? new(), StringComparer.OrdinalIgnoreCase);
        var hlNav = new HashSet<string>(_settings.AtlasNavTags ?? new(), StringComparer.OrdinalIgnoreCase);
        var hlArrow = new HashSet<string>(_settings.AtlasArrowTags ?? new(), StringComparer.OrdinalIgnoreCase);
        // A node matches a rule set if its map name / MapId, one of its content tags, its map-archetype KIND, or
        // its maps.json type/tags is in the set (shared with Research --atlas-nav-debug via Core AtlasNav).
        static string? Match(HashSet<string> set, in Poe2Atlas.AtlasNodeLive nd) => AtlasNav.Match(set, nd);
        // #7 colour groups: map display name → group colour (the first group containing it). A matched node
        // with no per-rule colour falls back to its group colour. Built once per rebuild.
        Dictionary<string, string>? groupColor = null;
        if (_settings.AtlasGroups is { Count: > 0 } groups)
        {
            groupColor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var grp in groups)
                if (grp?.Maps is { Count: > 0 } && !string.IsNullOrEmpty(grp.Color))
                    foreach (var m in grp.Maps)
                        if (!string.IsNullOrWhiteSpace(m)) groupColor.TryAdd(m, grp.Color);
        }
        var marks = new List<AtlasMark>(128);
        HashSet<nint>? rumourLabelled = null;   // nodes whose teal fog rumour label is drawn (boat links skip their label)
        HashSet<(int X, int Y)>? completedGrids = null;
        var markGrids = new List<(int X, int Y)>(128);   // parallel to marks: each mark's grid (nearest-only focus pass)
        // Routing inputs gathered alongside the marks: grid→node ELEMENT (so the render thread re-reads each
        // route point's live relPos per frame), the tracked tiles to route to, and each tile's ring colour.
        var gridToPoint = new Dictionary<(int, int), AtlasPoint>(nodes.Count);
        var trackedGrids = new List<(int, int)>();
        var gridColor = new Dictionary<(int, int), string?>();
        foreach (var n in nodes) gridToPoint[n.Grid] = new AtlasPoint(n.Element, n.X, n.Y);
        HideoutPick PickOf(in Poe2Atlas.AtlasNodeLive nd) => HideoutRewards.Pick(hideoutRewards, hideoutOthers, nd.HideoutReward);
        // A PLAYER hideout is drawn/routed only when the "Player hideouts" toggle is on, the reward table and the text
        // filter let it through AND the user hasn't unchecked it in the dashboard table. Any other player hideout is dropped
        // entirely (no ring/label/arrow/fog label, and never a route goal — even if a Track/Nav/Arrow rule such
        // as "Player Hideout" would match it), so the toggle + checkboxes fully control hideout markers.
        bool HideoutAllowed(in Poe2Atlas.AtlasNodeLive nd)
            => _settings.AtlasShowPlayerHideouts && AtlasNav.MatchHideoutFilter(hideoutFilter, nd) && PickOf(nd) != HideoutPick.Hidden
               && !hideoutUnselected.Contains(AtlasNav.HideoutKey(nd));
        bool StarHideout(Poe2Atlas.AtlasNodeLive nd) => nd.IsPlayerHideout && HideoutAllowed(nd) && PickOf(nd) == HideoutPick.Star;
        // Fog-label radius: hop distance from the accessible frontier, computed once per rebuild only when a
        // limit is set. Fogged nodes farther than the radius (or not in the graph) get no fog-only mark.
        Dictionary<(int X, int Y), int>? fogDist = null;
        if (_settings.AtlasFogLabelRadius > 0)
            fogDist = _atlas.HopDistances(AtlasNav.Sources(_atlas, nodes, curGrid), _settings.AtlasFogLabelRadius);
        foreach (var n in nodes)
        {
            if (n.IsPlayerHideout && !HideoutAllowed(n)) continue;
            var selected = sel.Contains(n.Element);
            var mTrack = Match(hlTrack, n);
            var mNav = Match(hlNav, n);
            var mArrow = Match(hlArrow, n);
            // Public PLAYER hideout matching the reward filter: ring + "Owner · Reward" label (fogged or not) +
            // off-screen arrow. Exempt from the declutter filters below (you're explicitly hunting it).
            var hideoutLabel = n.IsPlayerHideout ? AtlasNav.HideoutLabel(n) : null;   // (allowed — checked above)
            var isHideout = hideoutLabel != null;
            var isStar = isHideout && PickOf(n) == HideoutPick.Star;
            // Rumour arrow: an UNREVEALED island whose rumour the user ticked "arrow" for (and didn't hide) → ring +
            // off-screen arrow labelled with the rumour, in the teal rumour colour.
            var isRumourArrow = !n.Revealed && !string.IsNullOrEmpty(n.Rumour) && rumourArrows.Contains(n.Rumour) && !rumourHidden.Contains(n.Rumour);
            var isTracked = selected || mTrack != null || isHideout || isRumourArrow;   // Highlight (ring)
            var isNav = mNav != null;                     // Nav-to (route line)
            var isArrow = mArrow != null || isHideout || isRumourArrow;    // Arrow (off-screen pointer)

            // #3 declutter: hide done maps (and optionally accessible-now ones). F10 route endpoints are
            // drawn separately (BuildAtlasRoute), so they survive. Completed maps are already nav-excluded.
            if (!isHideout && !isRumourArrow && _settings.AtlasHideCompleted && n.Completed) continue;
            if (!isHideout && !isRumourArrow && _settings.AtlasHideAccessible && n.Accessible && !n.Completed) continue;

            // #5 on-node content icons: resolve this node's content tags to icon asset basenames. Drawn on
            // tracked nodes and, crucially, on FOGGED nodes the game hides icons on (surfacing what's hidden).
            IReadOnlyList<string>? contentIcons = null;
            if (_settings.AtlasShowContentIcons && n.Tags is { Count: > 0 })
            {
                List<string>? ic = null;
                foreach (var t in n.Tags)
                    if (AtlasMapData.Shared.ContentIcon(t) is { Length: > 0 } bn && (ic ??= new List<string>()).Contains(bn) == false)
                        ic!.Add(bn);
                contentIcons = ic;
            }
            // An untracked node still earns a mark when it's a FOGGED content node with a drawable icon (the
            // renderer draws icons only for !Visible nodes), so we reveal content on un-revealed maps. Otherwise
            // only highlighted/nav/arrow maps draw. AtlasDrawAll debug overrides this to draw every node.
            bool foggedIconNode = contentIcons is { Count: > 0 } && !n.Visible;
            // Fog-label radius (0 = unlimited): a fogged node beyond N hops of the accessible frontier gets no
            // fog label / rumour / icon-only mark (tracked/nav/arrow nodes are unaffected).
            var fogInRange = fogDist == null || fogDist.ContainsKey(n.Grid);
            if (!fogInRange) foggedIconNode = false;
            // Fog label: every FOGGED node (element local-visible bit, Flags +0x168 bit 0x0B, off) gets a small
            // "Map name · headline" text so un-revealed maps can be read. Independent of the tracking rules.
            // Island rumours: a fogged node whose EndgameMaps row carries an Expedition rumour (ocean islands —
            // "Warm but risky...") gets "Map · headline · rumour" in a distinct teal (AtlasMark.Rumour). Own toggle
            // (AtlasShowRumours); when off, these nodes fall back to the plain fog label.
            string? fogLabel = null; var rumourMark = false;
            if (!n.Visible && fogInRange)
            {
                var head = n.Tags is { Count: > 0 } ? n.Tags[0] : null;
                var nm = string.IsNullOrEmpty(n.MapName) ? null : n.MapName;
                var baseLabel = nm != null && head != null ? $"{nm} · {head}" : (nm ?? head);
                if (_settings.AtlasShowRumours && !string.IsNullOrEmpty(n.Rumour) && !rumourHidden.Contains(n.Rumour))
                {
                    fogLabel = baseLabel != null ? $"{baseLabel} · {n.Rumour}" : n.Rumour;
                    rumourMark = true;
                }
                else if (_settings.AtlasShowFogLabels) fogLabel = baseLabel;
            }
            if (!_settings.AtlasDrawAll && !isTracked && !isNav && !isArrow && !foggedIconNode && fogLabel == null) continue;
            var matched = mTrack ?? mNav ?? mArrow;
            var label = matched != null ? AtlasNav.Label(matched, n) : (isTracked || isNav || isArrow
                ? (n.Tags is { Count: > 0 } ? n.Tags[0] : (string.IsNullOrEmpty(n.MapName) ? null : n.MapName))
                : null);   // icon-only fogged marks carry no label (icons alone)
            if (label != null && !n.Unlocked && links.Count > 0 && AtlasNav.Needs(links, completedGrids ??= AtlasNav.CompletedGrids(nodes), n.Grid) is { Count: > 0 } needs)
                label += needs.Count == 1 ? " · finish 1 map first" : $" · finish {needs.Count} maps first";
            string? color = matched != null && _settings.AtlasHighlightColors.TryGetValue(matched, out var c) ? c
                : (groupColor != null && !string.IsNullOrEmpty(n.MapName) && groupColor.TryGetValue(n.RuleName, out var gc) ? gc : null);
            // "Island:<name>" rule → show the plain map name on the overlay.
            if (label != null && label.StartsWith(Poe2Atlas.AtlasNodeLive.AtlasIslandPrefix, StringComparison.OrdinalIgnoreCase))
                label = label[Poe2Atlas.AtlasNodeLive.AtlasIslandPrefix.Length..];
            if (isRumourArrow && matched == null && !isHideout) { label = n.Rumour; color ??= RumourArrowColor; }
            if (isHideout) { label = hideoutLabel; color = isStar ? StarHideoutColor : PlayerHideoutColor; }   // hideout label/colour win (it's what you filtered for)
            // Route to NAV tiles that aren't already done — independent of the ring/arrow toggles. (The goal set
            // itself is recomputed by AtlasNav.Solve below; this just records the ring colour per goal.)
            if ((isNav || isStar) && !n.Completed) { trackedGrids.Add(n.Grid); gridColor[n.Grid] = color; }
            marks.Add(new AtlasMark(n.X, n.Y, isTracked, n.HasContent, n.Visited, n.Unlocked, n.Biome, n.IconType, label, color, isArrow, isNav, n.Element, contentIcons, n.Visible, fogLabel, rumourMark, Star: isStar));
            markGrids.Add(n.Grid);
            if ((rumourMark && label == null) || isRumourArrow) (rumourLabelled ??= new HashSet<nint>()).Add(n.Element);
        }

        // Expedition boats -> unrevealed islands of the boat's 16x16 block. Skip a boat whose anchor node isn't
        // streamed in. Islands already carrying the teal fog rumour label get the line only (no double label).
        var boatSpecs = new List<AtlasBoatSpec>(boats.Count);
        foreach (var b in boats)
        {
            if (b.Anchor < 0) continue;
            var an = nodes[b.Anchor];
            var pts = new List<AtlasPoint>(b.Islands.Count); var lbls = new List<string?>(b.Islands.Count);
            foreach (var ii in b.Islands)
            {
                var isl = nodes[ii];
                if (isl.Revealed || ii == b.Anchor) continue;
                if (!string.IsNullOrEmpty(isl.Rumour) && rumourHidden.Contains(isl.Rumour)) continue;   // user unchecked this rumour
                pts.Add(new AtlasPoint(isl.Element, isl.X, isl.Y));
                lbls.Add(string.IsNullOrEmpty(isl.Rumour) || (rumourLabelled?.Contains(isl.Element) ?? false) ? null : isl.Rumour);
            }
            if (pts.Count > 0) boatSpecs.Add(new AtlasBoatSpec(new AtlasPoint(an.Element, an.X, an.Y), pts, lbls));
        }

        // ── Auto-routing (improvement 1): "you are here" + a route to each tracked tile ──────────────
        // Sources = the player's CURRENT atlas node when known, else the accessible-now frontier (every
        // map you can run right now). One multi-source BFS gives the fewest-hops route to each tracked tile.
        AtlasPoint? currentPt = (curGrid is { } cg && gridToPoint.TryGetValue(cg, out var ce)) ? ce : null;
        var autoRoutes = new List<AtlasAutoSpec>();
        if (_settings.AtlasAutoRoute && trackedGrids.Count > 0)
        {
            // Sources = the ACCESSIBLE-NOW frontier (every map you can run right now) — fixed regardless of
            // the mouse. We deliberately do NOT seed from the current-node marker: on some patches that
            // element tracks the HOVERED tile, which made every route re-origin from the cursor ("navs to
            // whatever I mouse over"). Fall back to the marker only when no accessible node is known (rare).
            // Shared with Research --atlas-nav-debug (Core AtlasNav): same Match, sources and BFS, so the probe
            // explains exactly what is drawn here. Capped at 30 routes, nearest first (keep the view readable).
            // "Nearest only" (AtlasNavNearestOnly) keeps the fewest-hops route of EACH Nav rule (nearest Matriarch Hall +
            // nearest Patriarch Hall). Player hideouts the toggle/filter/checkboxes disallow are never goals.
            var plan = AtlasNav.Solve(_atlas, nodes, hlNav, _settings.AtlasAutoRouteMaxHops, curGrid,
                exclude: nd => nd.IsPlayerHideout && !HideoutAllowed(nd), nearestPerRule: _settings.AtlasNavNearestOnly, always: StarHideout);
            var routed = new HashSet<(int X, int Y)>();
            foreach (var r in plan.Drawable)
            {
                List<AtlasPoint> Points(List<(int X, int Y)> grids)
                {
                    var l = new List<AtlasPoint>(grids.Count);
                    foreach (var gp in grids) if (gridToPoint.TryGetValue(gp, out var ep)) l.Add(ep);
                    return l;
                }
                var pts = Points(r.Path!);
                if (pts.Count < 2) continue;
                gridColor.TryGetValue(r.Goal, out var col);
                if (r.Legs != null)
                    foreach (var leg in r.Legs)
                        if (leg != r.Path && Points(leg) is { Count: >= 2 } side) autoRoutes.Add(new AtlasAutoSpec(side, col, -1));
                autoRoutes.Add(new AtlasAutoSpec(pts, col, r.Hops, r.Stops == null ? null : Points(r.Stops)));
                routed.Add(r.Goal);
            }
            LogNavPlanOnce(plan);

            // "Nearest only": one route per Nav rule is drawn, but every Nav target still carries its ring / off-screen
            // arrow in the same colour. Tag the ROUTED goals (Focus 1 → larger/brighter), dim the other Nav targets (Focus 2).
            // Non-Nav marks (Track/Arrow-only rules, hideouts without a Nav rule) are untouched.
            if (_settings.AtlasNavNearestOnly && routed.Count > 0)
            {
                for (var i = 0; i < marks.Count; i++)
                {
                    var m = marks[i];
                    if (routed.Contains(markGrids[i])) marks[i] = m with { Focus = 1 };
                    else if (m.Nav) marks[i] = m with { Focus = 2 };
                }
            }
        }

        var (start, end, route) = BuildAtlasRoute(nodes, startGrid, goalGrid);
        _atlasRender = new AtlasRender(true, marks, start, end, route, currentPt, autoRoutes, boatSpecs);   // publish atomically
    }

    private string? _lastNavLog;
    /// <summary>Console line describing the Nav plan (goals per status), logged only when it changes — so a
    /// "no route drawn" report shows why (not-in-graph / unreachable / too-many-hops) without a probe.</summary>
    private void LogNavPlanOnce(AtlasNav.Plan plan)
    {
        var summary = $"[atlas nav] sources={plan.Sources.Count} goals={plan.Goals.Count} graph={_atlas.GraphNodeCount}v/v{_atlas.GraphVersion} " +
            string.Join(" ", plan.Results.GroupBy(r => r.Status).Select(g => $"{g.Key}={g.Count()}"));
        if (summary == _lastNavLog) return;
        _lastNavLog = summary;
        Console.WriteLine(summary);
    }

    /// <summary>Resolve the F10 START/END grid coords to canvas-space (relPos) points for the markers, and —
    /// when both are set — A* through the connection graph for the route polyline. All keyed by grid coord,
    /// so the markers + route survive pan/zoom and tiles going off-screen (every canvas child is in
    /// <paramref name="nodes"/>, so its relPos is available even when off-screen). Returns (startPt, endPt,
    /// route) for the caller to fold into the published <see cref="AtlasRender"/>. Logs once when a freshly-set
    /// END produces (or fails to produce) a path, so we can see whether the graph connected the two.</summary>
    private (AtlasPoint? Start, AtlasPoint? End, List<AtlasPoint> Route) BuildAtlasRoute(
        IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes, (int X, int Y)? startGrid, (int X, int Y)? goalGrid)
    {
        var route = new List<AtlasPoint>();
        AtlasPoint? startPt = null, endPt = null;
        if (nodes.Count == 0) return (null, null, route);

        var gridToPoint = new Dictionary<(int, int), AtlasPoint>(nodes.Count);
        foreach (var n in nodes) gridToPoint[n.Grid] = new AtlasPoint(n.Element, n.X, n.Y);

        if (startGrid is { } s && gridToPoint.TryGetValue(s, out var sp)) startPt = sp;
        if (goalGrid is { } g && gridToPoint.TryGetValue(g, out var gp)) endPt = gp;

        if (startGrid is { } start && goalGrid is { } goal)
        {
            var links = _atlas.Links;
            var needs = AtlasNav.Needs(links, AtlasNav.CompletedGrids(nodes), goal);
            needs.Remove(start);
            var path = (needs.Count > 0 ? AtlasNav.LineWithNeeds(_atlas.GraphView(), start, needs, goal, AtlasNav.Closed(links, nodes)) : null) ?? _atlas.FindPath(start, goal);
            if (path != null) foreach (var p in path) if (gridToPoint.TryGetValue(p, out var rp)) route.Add(rp);
            // Log once per (start,goal) pair so we can see graph connectivity (or the lack of it).
            if (_loggedRoute != (start, goal))
            {
                _loggedRoute = (start, goal);
                Console.WriteLine($"[atlas route] {start}→{goal}: {(path == null ? $"NO graph path (graph has {_atlas.GraphNodeCount} nodes; start in graph={_atlas.GraphHas(start)}, goal in graph={_atlas.GraphHas(goal)})" : $"{path.Count} hops")}");
            }
        }
        else _loggedRoute = null;
        return (startPt, endPt, route);
    }
    private (( int, int) s, (int, int) g)? _loggedRoute;

    /// <summary>API: set the dashboard-selected atlas nodes (by element address) to highlight in-game.
    /// Draw-only — never sends input to the game. Safe to call from the API thread.</summary>
    public void SetAtlasSelection(IReadOnlyList<long> els)
    {
        lock (_atlasLock) { _atlasSel.Clear(); foreach (var e in els) _atlasSel.Add((nint)e); }
    }

    /// <summary>API: set the active atlas highlight rules (tag + ring colour). Only nodes whose content
    /// tags or map name match one of these are drawn in-game, in the rule's colour. Persisted; applied on
    /// the next world tick. Draw-only.</summary>
    public void SetAtlasHighlight(IReadOnlyList<(string tag, string color, bool track, bool nav, bool arrow)> rules)
    {
        var tags = new List<string>(); var navs = new List<string>(); var arrows = new List<string>();
        var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, color, track, nav, arrow) in rules)
        {
            if (string.IsNullOrWhiteSpace(tag) || !seen.Add(tag)) continue;
            if (track) tags.Add(tag);
            if (nav) navs.Add(tag);
            if (arrow) arrows.Add(tag);
            if (!string.IsNullOrWhiteSpace(color)) colors[tag] = color;
        }
        _settings.AtlasHighlightTags = tags;
        _settings.AtlasNavTags = navs;
        _settings.AtlasArrowTags = arrows;
        _settings.AtlasHighlightColors = colors;
        _settings.AtlasRulesInitialized = true;   // any explicit edit locks out the Citadel default-seed
        _settings.Save();
    }

    /// <summary>Show the control panel (F3 / tray): its own window, or the default browser when WebView2 is
    /// missing or the radar runs with --no-panel. Nothing is sent to the game.</summary>
    private void OpenDashboard()
    {
        if (_panel is { Available: true }) { _panel.Show(); return; }
        var url = $"http://localhost:{_settings.ApiPort}/";
        try
        {
            Console.WriteLine($"F3 — opening {url}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { Console.Error.WriteLine($"Open dashboard failed: {ex.Message}"); }
    }

    private void OpenPanelAt(string page)
    {
        var url = $"http://localhost:{_settings.ApiPort}/#{page}";
        if (_panel is { Available: true }) { _panel.Navigate(url); _panel.Show(); } else PanelWindow.OpenInBrowser(url);
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint p);

    // Raise the system timer resolution to 1 ms so the render-loop frame pacer (Thread.Sleep) is accurate.
    // Without this, Windows' default ~15.6 ms timer granularity caps ANY Thread.Sleep-paced loop at ~64 fps —
    // which made the overlay judder on high-refresh monitors regardless of FpsCap.
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);

    // Detect the refresh rate of the monitor the game window is currently on, so FpsCap=0 ("auto") matches it.
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(nint hMonitor, ref MonitorInfoEx lpmi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DevMode lpDevMode);

    [StructLayout(LayoutKind.Sequential)] private struct DisplayRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint cbSize;
        public DisplayRect rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    // Only the head of DEVMODEW matters up to dmDisplayFrequency; the layout below mirrors DEVMODEW exactly
    // through that field (the display union is dmPosition(8)+orientation(4)+fixedOutput(4)).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2;
        public uint dmPanningWidth, dmPanningHeight;
    }

    /// <summary>Refresh rate (Hz) of the monitor the game window is on, or 0 if it can't be determined
    /// (e.g. dmDisplayFrequency reports 0/1 = "default"). Used only when FpsCap is set to 0 (auto-match).</summary>
    private int DetectGameMonitorHz(nint hwnd)
    {
        try
        {
            if (hwnd == 0) return 0;
            var hmon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (hmon == 0) return 0;
            var mi = new MonitorInfoEx { cbSize = (uint)Marshal.SizeOf<MonitorInfoEx>() };
            if (!GetMonitorInfoW(hmon, ref mi)) return 0;
            var dm = new DevMode { dmSize = (ushort)Marshal.SizeOf<DevMode>() };
            if (!EnumDisplaySettingsW(mi.szDevice, -1 /* ENUM_CURRENT_SETTINGS */, ref dm)) return 0;
            return dm.dmDisplayFrequency > 1 ? (int)dm.dmDisplayFrequency : 0;
        }
        catch { return 0; }
    }

    public void Dispose()
    {
        _shutdown = true;
        _worldThread?.Join(1000);   // let the background world loop observe _shutdown and exit
        _modCatalog.Flush(); // persist any mods seen since the last debounced write
        _replanner.Dispose();
        _api.Dispose();
        _tools?.Dispose();
        _renderer.Dispose();
        _window.Dispose();
    }
}
