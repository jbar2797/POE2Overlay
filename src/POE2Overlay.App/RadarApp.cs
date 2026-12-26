using System.Linq;
using System.Runtime.InteropServices;
using NumVec2 = System.Numerics.Vector2;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;
using POE2Overlay.App.Config;
using POE2Overlay.App.Diagnostics;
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
    private static readonly TimeSpan UpdateEvery = TimeSpan.FromMinutes(30), UpdateEverySoon = TimeSpan.FromMinutes(5), UpdateStep = TimeSpan.FromSeconds(30);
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

    public RadarApp(ProcessHandle process, MemoryReader reader, GameFinder finder, PanelWindow? panel = null, Updater? updater = null, bool justUpdated = false)
    {
        _steps = new(part => ShowToast($"{part} stopped working. The rest of the radar goes on.", 8000), timings: _worldTimes);
        _panel = panel; _updater = updater ?? Updater.ForThisProgram(); _justUpdated = justUpdated;
        _ = Task.Run(GameIcons.Preload);
        _process = process;
        _reader = reader;
        _finder = finder; _gameBuild = process.Build;
        var layout = _layout = finder.Layout; var gameStateSlot = finder.Slot;
        _settings = RadarSettings.Load();
        Console.WriteLine($"Settings: {RadarSettings.FilePath}");
        Console.WriteLine($"Entity names: {EntityNameResolver.Shared.Count} mappings; zones: {ZoneGuide.Shared.Count}");
        _live = new Poe2Live(reader, gameStateSlot, layout);
        // Independent reader stacks for the render + API threads (see the field declarations): each owns
        // its own MemoryReader/Poe2Live so the world walk, the render-frame reads, and the API tile scan
        // never share the non-thread-safe per-instance buffers/caches. All read the one shared handle.
        _readerRender = new MemoryReader(process);
        _liveRender = new Poe2Live(_readerRender, gameStateSlot, layout);
        _readerApi = new MemoryReader(process);
        _liveApi = new Poe2Live(_readerApi, gameStateSlot, layout);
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
            _tools = new Tools.ToolsHub(_settings, new MemoryReader(process), gameStateSlot, layout, () => _priceBook.League, ShowToast, game: () => _gameHwnd);
            _tools.Scout.Notice = _window.Notify; _tools.Scout.OpenPanel = OpenPanelAt; _window.OnNoticeClick = () => OpenPanelAt("market");
            _tradeGems.Sent = _tools.Trade.CountOther; _tradeGems.SiteBlocked = () => _tools.Trade.Blocked;
            _api.Tools = _tools;
        }
        catch (Exception ex) { Console.Error.WriteLine($"Price check and regex menu disabled: {ex.Message}"); }
        _api.Report = note => SaveReport(note, fromPanel: true); _api.Patch = PatchJson;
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
            // After a patch the fix may be out any minute, and that something is wrong is only found out while waiting here.
            for (var waited = TimeSpan.Zero; waited < (_watch.AnyWrong ? UpdateEverySoon : UpdateEvery) && !_shutdown; waited += UpdateStep) await Task.Delay(UpdateStep);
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
                WatchGame();
                SafeTick();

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
                WatchCharacter(inGame);
                _worldFailures = 0;
            }
            catch (Exception ex)
            {
                // The map on screen is the last one that worked: a moment of it is fine, more is a map that stands still and looks right.
                if (++_worldFailures is 1 or StepGuard.BrokenAfter || _worldFailures % 2000 == 0) Console.Error.WriteLine($"World pass failed ({_worldFailures} in a row): {ex}");
                if (_worldFailures >= StepGuard.BrokenAfter) PublishEmptyWorld();
                if (_worldFailures == StepGuard.BrokenAfter) ShowToast("The map stopped working. Press F4 to save a problem report.", 10_000);
            }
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

    private int _worldFailures, _frameFailures;

    /// <summary>A frame that can't fail the program: whatever the game's memory holds, the worst that may happen is a frame that isn't drawn.</summary>
    private void SafeTick()
    {
        try { Tick(); _frameFailures = 0; }
        catch (Exception ex)
        {
            if (++_frameFailures is 1 or 60 || _frameFailures % 2000 == 0) Console.Error.WriteLine($"A frame failed ({_frameFailures} in a row): {ex}");
            if (_frameFailures >= 60) Thread.Sleep(100);     // it is not going to work: don't spend the processor on it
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
        Poe2Live.Vitals? life = null;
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
            _cameraMatrix = Off(Reading.Camera) || Off(Reading.Position) ? null : _liveRender.CameraMatrix(inGameState);
            life = ReadVitals(localPlayer);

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
        TickFlasks(inGame, inGameState, areaInstance, localPlayer, life);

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
            _expPlanRender is { View: { } epState } eprState && eprState.AreaHash == snap.AreaHash ? epState : null,
            FlaskStatus, ManaFlaskStatus);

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
            Map: screen == GameScreen.None && !Off(Reading.Position) ? map : map with { IsVisible = false },   // the game leaves its map "visible" under a screen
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
        _steps.Run("Patch check", () => CheckReadings(inGameState, areaInstance, localPlayer));
        if (Off(Reading.Entities) || Off(Reading.Position)) _entities.Clear();
        MonsterParts.Merge(_entities);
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
        else if (nowTicks >= _asleepAt) { var asleep = _worldTimes.Run("Entities asleep", () => _live.SleepingFinds(areaInstance)); MonsterParts.Merge(asleep); _asleep = asleep; _asleepAt = nowTicks + System.Diagnostics.Stopwatch.Frequency / 3; }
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
        if (!Off(Reading.Life)) _steps.Run("Health bars", () => hpSpecs = BuildHpSpecs());

        if (_live.ControllerMode(inGameState) is var controller && controller != _controllerMode)
        {
            _controllerMode = controller;
            Console.WriteLine($"\n[ui] the game switched to {(controller ? "controller" : "mouse and keyboard")} mode");
        }
        _steps.Run("Flask keys", UpdateFlaskKeys);

        // Resolve + price unique ground drops (art basename → name + ex value) for the loot overlay.
        _steps.Run("Price list", _priceBook.RefreshIfDue);
        _priceBook.Unit = Pricing.PriceBook.NormalizeUnit(_settings.HoverPrice.PriceUnit);   // display unit for every chip
        _tradeGems.Enabled = _settings.Monoliths.TradeGemPrices;   // off → queue drains, nothing new is requested
        var itemLabels = new List<ItemLabelSpec>();
        if (!Off(Reading.Items)) _steps.Run("Ground prices", () => itemLabels = BuildItemLabels());

        // Atlas F10 route — ReadNodes is cheap when the atlas is closed (it gates on the atlas
        // panel's visible bit before any whole-tree scan), so this is safe each world tick. Publishes
        // its own _atlasRender bundle.
        RunWindow("Atlas", Reading.Atlas, () => UpdateAtlas(inGameState), () => { _atlasRender = AtlasRender.Closed; _builtAtlasOnce = false; _lastAtlasSig = 0; });

        // Rune-crafting reward prices — cheap when the panel is closed (the fingerprint walk bails at the
        // visible-gate step). Publishes its own _runeRender bundle.
        RunWindow("Runeforge prices", Reading.Runeforge, () => UpdateRuneforge(inGameState), () => _runeRender = RuneRender.Closed);
        RunWindow("Ritual guide", Reading.Ritual, () => UpdateRitualRewards(inGameState), () => _ritualRender = RitualRender.Closed);

        // Currency Exchange (Kalguur market) order book — cheap when the panel is closed (the reader returns
        // Book.Closed without resolving). Publishes its own _exchangeRender bundle.
        RunWindow("Currency Exchange", Reading.Exchange, () => UpdateCurrencyExchange(inGameState), () => _exchangeRender = ExchangeRender.Closed);
        RunWindow("Temple guide", Reading.Temple, () => UpdateTemple(inGameState), () => _templeView = null);

        // Loot-tag value chips — throttled, invisible-subtree-pruned UI scan; matches tag text → price.
        // Publishes its own _lootTags bundle (render thread re-reads each tag's live rect).
        RunWindow("Loot prices", Reading.Interface, () => UpdateLootTags(inGameState), () => _lootTags = LootTagRender.Empty);

        // Hover price — the item under the cursor in an item UI (inventory/stash/vendor), priced + published
        // as a spec the render thread anchors beside the game tooltip (its rect re-read live).
        RunWindow("Item prices", Reading.Items, () => UpdateHoverPrice(inGameState), () => { _hoverPrice = null; _hoveredItem = null; });
        RunWindow("Game windows", Reading.Interface, () => UpdateGameWindows(inGameState), () => _gameWindows = []);

        // Runeshape monolith rewards — resolve each in-world monolith device + price its offered rewards
        // (area-wide, before the panel is opened). Publishes its own _monoRender bundle.
        // What they offer depends on the level of the area: without it there would be wrong rewards on the map.
        if (Off(Reading.AreaLevel)) _monoRender = MonolithRender.Empty;
        else RunWindow("Monoliths", Reading.Expedition, () => UpdateMonoliths(areaInstance, areaLevel, areaHash), () => _monoRender = MonolithRender.Empty);
        _steps.Run("Essences", () => UpdateEssences(areaInstance, areaHash), () => _essRender = EssenceRender.Empty);
        // Grand Expedition route planner — only does work in an area with an ExpeditionDetonator; recomputes the
        // plan only when its inputs change. Publishes its own _expPlanRender bundle.
        if (Off(Reading.AreaLevel) || Off(Reading.Expedition)) { _expPlanRender = ExpPlanRender.Empty; _expPlanInputs = null; }
        else _steps.Run("Expedition planner", () => UpdateExpeditionPlanner(inGameState, areaHash, areaCode, player, areaLevel), () => { _expPlanRender = ExpPlanRender.Empty; _expPlanInputs = null; });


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

    /// <summary>Life, mana and Energy Shield for the API and the panel; an unreadable tick keeps the last values and returns null.</summary>
    private Poe2Live.Vitals? ReadVitals(nint localPlayer)
    {
        if (_liveRender.PlayerVitals(localPlayer) is not { } v) return null;
        _hpPct = v.HpPct; _manaPct = v.ManaPct; _esPct = v.EsPct;
        return v;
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
