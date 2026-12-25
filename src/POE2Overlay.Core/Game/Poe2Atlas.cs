namespace POE2Overlay.Core.Game;

/// <summary>
/// Read-only reader for the PoE2 Atlas. Exposes (a) the map-archetype CATALOG + current-region map set
/// (for the dashboard's Atlas tab), and (b) the LIVE NODE GRAPH — atlas nodes are UiElements (one
/// vtable subclass) carrying per-node id/biome/content/flags/completion + a live screen-space position
/// (see <see cref="ReadNodes"/>). Node offsets validated live 2026-06-07 (resources/additional offsets.txt
/// + atlas-research-notes.md).
///
/// <para><b>Catalog</b> — an array of 0x18-byte entries <c>{int32 id; IntPtr parsedObj (stride 0x300);
/// IntPtr idStr → UTF-16 "MapXxx"}</c>. The display name follows the code inline in the dat row.
/// 139 entries seen live (all biomes, towers, uniques, Citadel/uber-boss maps).</para>
///
/// <para><b>Region set</b> — a 0x18-byte array <c>{IntPtr record; IntPtr archetype (a catalog parsedObj);
/// IntPtr sharedConst}</c>: one entry per map type present in the current atlas view.</para>
///
/// <para>Addresses are session-specific, so both structures are LOCATED by signature scan over the
/// game-data arena and cached (re-validated cheaply on each read; re-scanned only if the cache goes
/// stale). The catalog signature — a run of entries whose idStr reads "Map…" — is unambiguous.</para>
/// </summary>
public sealed class Poe2Atlas
{
    private readonly MemoryReader _reader;
    private readonly object _lock = new();

    private volatile int _catalogBaseLo, _catalogBaseHi; // first catalog entry split into two ints for volatile access (0 = not located)
    private int _catalogCount;
    private volatile bool _scanning;     // a background locate is in flight
    private nint _scanLo, _scanHi;       // game-heap slab to scan (derived from the live chain anchor)

    private nint CatalogBase
    {
        get => (nint)(((long)(uint)_catalogBaseHi << 32) | (uint)_catalogBaseLo);
        set { _catalogBaseLo = (int)(long)value; _catalogBaseHi = (int)((long)value >> 32); }
    }

    private const int Stride = 0x18;
    private static readonly byte[] MapPrefix = { 0x4D, 0x00, 0x61, 0x00, 0x70, 0x00 }; // "Map" UTF-16LE

    private readonly GameUi _ui;

    /// <param name="ui">The UI tree to share with the other readers of the same thread; null = its own.</param>
    public Poe2Atlas(MemoryReader reader, GameUi? ui = null) { _reader = reader; _ui = ui ?? new GameUi(reader); }

    /// <summary>One map archetype: its internal code ("MapSteppe"), display name ("Steppe"), an id
    /// (tracks roughly with tier/level), and the address of its parsed runtime object.</summary>
    public readonly record struct MapType(int Id, string Code, string Name, string Kind, long ParsedObj, long IdStr);

    /// <summary>Archetype class derived from the code — drives "valuable map" filtering. (Per-node rolled
    /// content like a boss modifier isn't reachable; this is the map TYPE's inherent class.)</summary>
    public static string Classify(string code)
    {
        // "Citadel" in the id is not enough (✓ live 2026-12-24): The Jade Isles, an Expedition island, is MapUberBoss_JadeCitadel, and the
        // Western / Eastern Enigma Chamber of the quest are the Iron / Stone ones with _Quest. None of the three is a Citadel.
        if (code is "MapUberBoss_JadeCitadel" or "MapUberBoss_IronCitadel_Quest" or "MapUberBoss_StoneCitadel_Quest") return "Boss";
        if (code.Contains("Citadel", StringComparison.Ordinal)) return "Citadel";
        if (code.Contains("UberBoss", StringComparison.Ordinal)) return "Boss";
        if (code.Contains("HildaCampsite", StringComparison.Ordinal) || code.Contains("Wildwood", StringComparison.Ordinal)) return "Unique";
        if (code.Contains("Merchant", StringComparison.Ordinal)) return "Merchant";
        if (code.Contains("Unique", StringComparison.Ordinal)) return "Unique";
        if (code.Contains("Tower", StringComparison.Ordinal)) return "Tower";
        return "Normal";
    }

    /// <summary>One map type present in the current atlas region (resolved to its archetype code/name).</summary>
    public readonly record struct RegionMap(string Code, string Name, string Kind, long Record);

    /// <summary>The full read result. <see cref="Located"/> is false when the catalog can't be found
    /// (not in/near the atlas, or the layout drifted) — the dashboard shows that state rather than guessing.</summary>
    public sealed record AtlasData(
        bool Located, long CatalogAddr, int CatalogCount,
        IReadOnlyList<MapType> Catalog, IReadOnlyList<RegionMap> Region, string Note);

    /// <summary>Locate (cached) + read the catalog and current-region map set. Thread-safe; safe to call
    /// from the API thread concurrently with the tick loop (independent reads on the same handle).
    /// <para><paramref name="anchor"/> is any live in-arena address (e.g. the current AreaInstance): the
    /// catalog lives in the same heap slab, so we scan the 1 TB-aligned slab containing the anchor —
    /// robust to ASLR across sessions. Pass 0 only as a last resort (scans every readable region).</para></summary>
    public AtlasData Read(nint anchor = 0)
    {
        var baseAddr = CatalogBase;
        // Cache hit: re-validate cheaply, then walk (fast). No scan.
        if (baseAddr != 0 && IsCatalogEntry(baseAddr) && IsCatalogEntry(baseAddr + Stride))
        {
            var catalog = WalkCatalog(baseAddr, _catalogCount);
            if (catalog.Count == 0) { CatalogBase = 0; return NotLocated("Catalog cache stale; refresh to re-scan."); }
            var byParsed = new Dictionary<nint, MapType>(catalog.Count);
            foreach (var m in catalog) byParsed[(nint)m.ParsedObj] = m;
            var region = ReadRegion(byParsed, baseAddr);
            var note = region.Count == 0 ? "Current-region map set not located (catalog still valid)." : "";
            return new AtlasData(true, (long)baseAddr, catalog.Count, catalog, region, note);
        }

        // Not located yet — kick off (or report) a one-time BACKGROUND scan. The slab scan is seconds-
        // long, so it must not block the API thread; the dashboard polls/refreshes until it's ready.
        if (_scanning) return NotLocated("Scanning game memory for the atlas catalog… (one-time, ~1–2 min) — refresh shortly.");
        if (anchor == 0) return NotLocated("Not in game / no anchor yet — open the Atlas, then refresh.");

        var lo = (nint)((long)anchor & ~0xFF_FFFF_FFFFL);          // 1 TB-aligned slab containing the anchor
        var hi = (nint)((long)lo + 0x100_0000_0000L);
        lock (_lock)
        {
            if (_scanning || CatalogBase != 0) return Read(anchor); // another thread won the race
            _scanning = true;
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                _scanLo = lo; _scanHi = hi;
                // The catalog (loaded at startup) is typically BELOW the live AreaInstance — scan there
                // first (roughly halves the work), then above only if needed.
                if (!ScanForCatalog(lo, anchor)) ScanForCatalog(anchor, hi);
            }
            finally { _scanning = false; }
        });
        return NotLocated("Scanning game memory for the atlas catalog… (one-time, ~1–2 min) — refresh shortly.");
    }

    private static AtlasData NotLocated(string note)
        => new(false, 0, 0, Array.Empty<MapType>(), Array.Empty<RegionMap>(), note);

    /// <summary>An address is a catalog entry iff +0x08 and +0x10 are canonical heap pointers and the
    /// +0x10 target begins "Map" in UTF-16.</summary>
    private bool IsCatalogEntry(nint e)
    {
        var obj = Ptr(e + 0x08);
        var idStr = Ptr(e + 0x10);
        if (obj == 0 || idStr == 0) return false;
        Span<byte> b = stackalloc byte[6];
        return _reader.TryReadBytes(idStr, b) == 6 && b.SequenceEqual(MapPrefix);
    }

    /// <summary>Scan [lo,hi) for a run of ≥8 consecutive catalog entries; on a hit, walk to the run's
    /// bounds and cache base + count. Cheap-prunes candidates on the in-buffer pointer shape before
    /// the (syscall) idStr deref.</summary>
    private bool ScanForCatalog(nint lo, nint hi)
    {
        var chunk = new byte[1 << 20];
        var overlap = Stride * 9;
        foreach (var (regionBase, regionSize) in _reader.Process.EnumerateReadableRegions(privateOnly: false))
        {
            if ((long)regionBase + regionSize <= (long)lo || (long)regionBase >= (long)hi) continue;
            long off = 0;
            while (off < regionSize)
            {
                var toRead = (int)Math.Min(chunk.Length, regionSize - off);
                var read = _reader.TryReadBytes(regionBase + (nint)off, chunk.AsSpan(0, toRead));
                if (read <= 0) break;
                for (var i = 0; i + Stride * 8 <= read; i += 8)
                {
                    // Cheap prune (no syscall — all from the buffer): a catalog entry starts with a small
                    // int32 id, then two canonical heap pointers. Random data rarely matches all three.
                    var id = BitConverter.ToInt32(chunk, i);
                    if (id is < 0 or > 4096) continue;
                    if (!IsCanon((nint)BitConverter.ToInt64(chunk, i + 0x08))) continue;
                    if (!IsCanon((nint)BitConverter.ToInt64(chunk, i + 0x10))) continue;
                    var baseAddr = regionBase + (nint)(off + i);
                    if (!IsCatalogEntry(baseAddr)) continue;
                    // Confirm a run (≥6 more) before committing.
                    var ok = true;
                    for (var k = 1; k <= 6 && ok; k++) ok = IsCatalogEntry(baseAddr + (nint)(k * Stride));
                    if (!ok) continue;
                    // Walk to the true start + count.
                    var start = baseAddr;
                    while (IsCatalogEntry(start - Stride)) start -= Stride;
                    var count = 0;
                    for (var e = start; count < 20000 && IsCatalogEntry(e); e += Stride) count++;
                    _catalogCount = count; CatalogBase = start;
                    return true;
                }
                if (read != toRead) break;
                if (toRead < chunk.Length) break;
                off += chunk.Length - overlap;
            }
        }
        return false;
    }

    private List<MapType> WalkCatalog(nint start, int count)
    {
        var list = new List<MapType>(count);
        for (var i = 0; i < count; i++)
        {
            var e = start + (nint)(i * Stride);
            if (!IsCatalogEntry(e)) break;
            _reader.TryReadStruct<int>(e, out var id);
            var obj = Ptr(e + 0x08);
            var idStr = Ptr(e + 0x10);
            var code = _reader.ReadStringUtf16(idStr, 64);
            list.Add(new MapType(id, code, Prettify(code), Classify(code), (long)obj, (long)idStr));
        }
        return list;
    }

    // ── current region ────────────────────────────────────────────────────────

    /// <summary>Read the current-region map array: a 0x18-stride run of {record, archetype∈catalog,
    /// sharedConst}. Returns the longest such run. Bounded to a window around the catalog (the array +
    /// records live near it), so this stays fast enough to run on every read.</summary>
    private List<RegionMap> ReadRegion(Dictionary<nint, MapType> byParsed, nint catalogBase)
    {
        var winLo = (long)catalogBase - 0x1000_0000L; // ±256 MB around the catalog
        var winHi = (long)catalogBase + 0x1000_0000L;
        var best = new List<RegionMap>();
        var chunk = new byte[1 << 20];
        var overlap = Stride * 32;
        foreach (var (regionBase, regionSize) in _reader.Process.EnumerateReadableRegions(privateOnly: false))
        {
            if ((long)regionBase + regionSize <= winLo || (long)regionBase >= winHi) continue;
            long off = 0;
            while (off < regionSize)
            {
                var toRead = (int)Math.Min(chunk.Length, regionSize - off);
                var read = _reader.TryReadBytes(regionBase + (nint)off, chunk.AsSpan(0, toRead));
                if (read <= 0) break;
                for (var i = 0; i + Stride <= read; i += 8)
                {
                    var rec = (nint)BitConverter.ToInt64(chunk, i);
                    var arch = (nint)BitConverter.ToInt64(chunk, i + 0x08);
                    var shared = (nint)BitConverter.ToInt64(chunk, i + 0x10);
                    if (!IsCanon(rec) || !IsCanon(shared) || !byParsed.ContainsKey(arch)) continue;
                    // Found a candidate entry — measure the run from here (entries share `shared`).
                    var run = new List<RegionMap>();
                    for (var e = regionBase + (nint)(off + i); run.Count < 20000; e += Stride)
                    {
                        var r = Ptr(e); var a = Ptr(e + 0x08); var s = Ptr(e + 0x10);
                        if (!IsCanon(r) || s != shared || !byParsed.TryGetValue(a, out var mt)) break;
                        run.Add(new RegionMap(mt.Code, mt.Name, mt.Kind, (long)r));
                    }
                    if (run.Count > best.Count) best = run;
                    // Skip past this run to avoid re-measuring its interior.
                    if (run.Count > 1) i += (run.Count - 1) * Stride;
                }
                if (read != toRead) break;
                if (toRead < chunk.Length) break;
                off += chunk.Length - overlap;
            }
        }
        return best.Count >= 8 ? best : new List<RegionMap>(); // require a real run, not a coincidence
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    /// <summary>Derive a readable display name from the internal code: strip the "Map" prefix and common
    /// qualifiers, then space out CamelCase / underscores. "MapRustbowl"→"Rustbowl";
    /// "MapUberBoss_StoneCitadel"→"Stone Citadel"; "MapUniqueMerchant01_Oasis"→"Merchant Oasis". This is
    /// clearly DERIVED (the real localized display name isn't reliably adjacent in memory across builds).</summary>
    public static string Prettify(string code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        var s = code;
        if (s.StartsWith("Map", StringComparison.Ordinal)) s = s[3..];
        s = s.Replace("UberBoss_", "").Replace("PrecursorTower", "Tower ").Replace("Unique", "");
        // Drop a leading "MerchantNN_" style numeric qualifier inside merchant codes.
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<=\D)\d{1,2}(?=_|$)", "");
        s = s.Replace("_", " ");
        // Space out CamelCase boundaries.
        var sb = new System.Text.StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(s[i - 1]) || (i + 1 < s.Length && char.IsLower(s[i + 1]))) && sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
            sb.Append(c);
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static bool IsCanon(nint p) => (ulong)p >= 0x10000 && (ulong)p <= 0x7FFFFFFFFFFF;

    private nint Ptr(nint addr)
    {
        if (!_reader.TryReadStruct<nint>(addr, out var p)) return 0;
        return IsCanon(p) ? p : 0;
    }

    // ── Live node graph (atlas nodes are UiElements) ─────────────────────────────────────────────

    /// <summary>One live atlas node. <see cref="X"/>/<see cref="Y"/> are the element's RelativePos
    /// (canvas/screen-space units that the game updates live as you pan; project ×scale + origin to draw).</summary>
    public readonly record struct AtlasNodeLive(
        nint Element, uint Id, uint Content, byte State, byte Biome, byte Flags, byte Completion,
        float X, float Y, float W, float H, float Scale, bool Visible, int IconType,
        int GridX, int GridY, string MapName, string MapCode, IReadOnlyList<string> Tags,
        bool Accessible, bool Completed, string Kind,
        string MapType, string MapGroup, IReadOnlyList<string> MapDataTags, byte Status = 0, string Rumour = "", ushort RevealId = Poe2.AtlasNode.RevealIdNone,
        string? HideoutOwner = null, string? HideoutRewardId = null, string? HideoutReward = null, string EndgameRowId = "", byte RevealedFlag = 0)
    {
        /// <summary>An Expedition OCEAN ISLAND node (not a normal map that merely shares its display name). Signal: the
        /// node's EndgameMaps row (el+<see cref="Poe2Offsets.AtlasNode.EndgameMapRow"/>) carries an island rumour
        /// (row+<see cref="Poe2Offsets.AtlasMapRow.Rumour"/>) — ✓ live 2026-11-27 (--atlas-islands): 646/646 rumour
        /// nodes, every "Expedition…" area id among them, fogged AND revealed; 0 of 3896 other nodes. Islands also
        /// include ocean-only uniques (MapUniqueCastaway, MapUberBoss_JadeCitadel, …), so the area id alone isn't
        /// enough; "Expedition…" ids are kept as a fallback in case a rumour string fails to read.</summary>
        public bool IsExpeditionIsland => Rumour.Length > 0 || EndgameRowId.StartsWith("Expedition", StringComparison.OrdinalIgnoreCase);
        /// <summary>An Expedition island whose area is an Expedition area ("ExpeditionLogBook_*"/"ExpeditionSubArea_*"),
        /// i.e. NOT one of the ocean-only unique maps ("MapUnique…", "MapUberBoss_JadeCitadel"). These are the nodes a
        /// plain map-name rule does NOT match — they need an "Island:" rule (<see cref="RuleName"/>) or the
        /// "Expedition Island" tag (see AtlasNav.Match).</summary>
        public bool IsExpeditionArea => IsExpeditionIsland
            && !EndgameRowId.StartsWith("Map", StringComparison.Ordinal) && !MapCode.StartsWith("Map", StringComparison.Ordinal);
        /// <summary>The map-name rule key that targets this node: "Island:&lt;MapName&gt;" for an Expedition-area island,
        /// else the plain <see cref="MapName"/>.</summary>
        public string RuleName => IsExpeditionArea && MapName.Length > 0 ? AtlasIslandPrefix + MapName : MapName;
        public const string AtlasIslandPrefix = "Island:";
        /// <summary>Virtual tag matching every Expedition island (Highlight/Nav/Arrow rule "Expedition Island").</summary>
        public const string ExpeditionIslandTag = "Expedition Island";
        /// <summary>A public PLAYER hideout node (content tag "Player Hideout") — <see cref="HideoutOwner"/>/
        /// <see cref="HideoutReward"/> are set (null on every other node, incl. plain "Hideout" nodes).</summary>
        public bool IsPlayerHideout => HideoutOwner != null;
        /// <summary>Revealed (fog dissipated) — 1.0 byte flag at <see cref="Poe2Offsets.AtlasNode.RevealedFlag"/> (✓ 2026-12-17 tower
        /// reveal diff). The pre-1.0 u16 <see cref="RevealId"/> is still read for the Research probes but no longer drives this.
        /// An unrevealed node can still be loaded (fog-border band) with full content; an unrevealed island is a boat target.</summary>
        public bool Revealed => RevealedFlag != 0;
        /// <summary>The 16x16 atlas grid block this node belongs to (see <see cref="Poe2Offsets.AtlasRegionButton"/>).</summary>
        public (int X, int Y) Block => (GridX >> Poe2.AtlasRegionButton.BlockShift, GridY >> Poe2.AtlasRegionButton.BlockShift);
        /// <summary>The node's atlas grid coordinate (<see cref="Poe2Offsets.AtlasNode.GridPos"/>) — the
        /// key into the connection graph for routing (unique per node; stable while the atlas is open).</summary>
        public (int X, int Y) Grid => (GridX, GridY);
        // 1.0: Accessible/Completed come from the node's state byte (AtlasNode.State, low nibble: 1/2 accessible,
        // 3 completed — upstream-verified, on bits 0-1 only). Status = that full byte; the fork's extra bits (bit2 corrupted, bit4 has
        // content) were validated on the pre-1.0 nodeData status byte (same byte, moved +0x28).
        public bool Unlocked => Accessible || Completed;
        public bool Visited => Completed;
        public bool HasContent => Content != 0 || Tags.Count > 0 || (Status & Poe2.AtlasNode.DataStatusHasContentBit) != 0;
        /// <summary>Status bit2 — the map is corrupted.</summary>
        public bool Corrupted => (Status & Poe2.AtlasNode.DataStatusCorruptedBit) != 0;
        /// <summary>Fogged = element local visible bit off.</summary>
        public bool Fogged => !Visible;
    }

    private readonly object _nodeLock = new(); // ReadNodes is called from both the tick + API threads
    private nint _nodeVtable;    // cached atlas-node element class vtable
    private nint _nodeCanvas;    // cached parent container holding the node elements
    private int _nodeRetry;      // throttle re-detection when not located
    private int _hiddenTicks;    // counts ticks the cached canvas read as hidden (self-heal a stale cache)
    // Map names and content tags are cached per (element, node grid pos) and resolved in batches. 1.0 POOLS the
    // node UiElements (only a window near the camera exists; elements are re-bound to other nodes as you pan),
    // so an element-only key served stale tags — e.g. every element that ever hosted a Player Hideout kept
    // reporting it (and its stale owner/reward fields). Grid pos is unique per node → a re-bound element re-resolves.
    private readonly Dictionary<(nint el, int gx, int gy), (string code, string map, string[] content, AtlasMapData.MapMeta meta)> _tagCache = new();
    private static readonly string[] NoTags = Array.Empty<string>();

    // Expedition "island rumour" per EndgameMaps row (el+AtlasNode.EndgameMapRow → row; row+AtlasMapRow.Rumour →
    // UTF-16). Rows are static dat data, so keyed by ROW pointer (not element) and never re-read; survives
    // Invalidate. Only ~174 rows exist; the size guard is a safety net against a garbage pointer flood.
    private readonly Dictionary<nint, (string Rumour, string RowId)> _rumourCache = new();

    // Atlas adjacency is cached until the canvas's edge vector changes bounds (the game streams the atlas in).
    private readonly Dictionary<(int, int), List<(int, int)>> _graph = new();
    private nint _graphBegin;
    private nint _graphEnd;
    /// <summary>Bumped every time the connection graph is (re)built — feeds the overlay's freeze signature so
    /// routes re-solve when the graph grows.</summary>
    public int GraphVersion { get; private set; }
    private (int X, int Y)? _currentNodeGrid;

    /// <summary>Whether the Endgame canvas is visible, as opposed to another World tab.</summary>
    public bool IsAtlasOpen(nint inGameState)
    {
        var canvas = EndgameCanvas(inGameState);
        return canvas != 0 && HierarchicallyVisible(canvas);
    }

    public bool IsWorldOpen(nint inGameState)
    {
        var panel = WorldPanel(inGameState);
        return panel != 0 && HierarchicallyVisible(panel);
    }

    /// <summary>Read the live atlas node list. Atlas nodes are all children of one canvas container; we
    /// detect the node element-class + canvas once (BFS, vtable-grouped) and cache them, then each call
    /// just reads the canvas's children (cheap). Re-detects (throttled) if the cache goes stale or the
    /// atlas hasn't been opened yet. Returns empty when not in/near the Atlas.</summary>
    public List<AtlasNodeLive> ReadNodes(nint inGameState)
    {
        var nodes = new List<AtlasNodeLive>();
        if (_ui.Root(inGameState) == 0) return nodes;

        lock (_nodeLock) // called from both the tick thread (BuildAtlasMarks) and the API thread (AtlasJson)
        {
            // Fast path: cached canvas. Cheap gate first — when the Atlas is CLOSED the canvas isn't
            // hierarchically visible, so we skip reading ~1100 nodes (this runs on the tick loop).
            if (_nodeCanvas != 0 && _nodeVtable != 0)
            {
                if (HierarchicallyVisible(_nodeCanvas))
                {
                    _hiddenTicks = 0;
                    if (ReadCanvasNodes(_nodeCanvas, nodes)) return nodes;
                    // read failed → ReadCanvasNodes already Invalidated; fall through to re-detect.
                }
                else
                {
                    _currentNodeGrid = null;
                    // Canvas hidden = atlas closed → normally a cheap return (no node read). BUT the game
                    // RECREATES the atlas panel on close/reopen, so the cached pointer can go stale and
                    // never recover (the old "restart the overlay to fix detection" bug). Guard against
                    // that: drop a cache that's no longer a live element immediately, and force a periodic
                    // re-detect as a self-heal. Otherwise cheap-return.
                    var liveSelf = Ptr(_nodeCanvas + Poe2.UiElement.Self) == _nodeCanvas;
                    if (liveSelf && ++_hiddenTicks % 150 != 0) return nodes;
                    Invalidate();
                }
            }

            var canvas = EndgameCanvas(inGameState);
            if (canvas == 0 || !HierarchicallyVisible(canvas)) return nodes;

            // Limit discovery retries while the panel is loading.
            if (_nodeRetry++ % 30 != 0) return nodes;
            if (!DetectNodeClass(canvas)) return nodes;
            if (HierarchicallyVisible(_nodeCanvas)) ReadCanvasNodes(_nodeCanvas, nodes);
            return nodes;
        }
    }

    /// <summary>Read the cached canvas's children, keeping those of the node class. Returns false (and
    /// invalidates the cache) if the canvas no longer looks right, forcing a re-detect.</summary>
    private bool ReadCanvasNodes(nint canvas, List<AtlasNodeLive> outNodes)
    {
        var first = Ptr(canvas + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(canvas + Poe2.UiElement.ChildrenEnd, out var last)) { Invalidate(); return false; }
        var count = ((long)last - (long)first) / 8;
        if (count is <= 0 or > 20000) { Invalidate(); return false; }

        var matched = 0;
        _currentNodeGrid = null;
        _buttons.Clear();
        if (count != _buttonChildCount || canvas != _buttonCanvas) { _buttonCache.Clear(); _buttonChildCount = count; _buttonCanvas = canvas; }
        var resolveBudget = 80;  // cap new content resolves per call → spread the first-read cost
        var allCached = true;    // false if any node was left unresolved this pass (budget spent)
        for (long i = 0; i < count; i++)
        {
            var el = Ptr(first + (nint)(i * 8));
            if (el == 0) continue;
            var vt = Ptr(el);
            if (vt != _nodeVtable) { if (vt != 0) TryCollectButton(el, vt); continue; }   // boats ride on the same walk
            matched++;
            _reader.TryReadStruct<uint>(el + Poe2.AtlasNode.MapNodeId, out var id);
            var content = Ptr(el + Poe2.AtlasNode.Content) != 0 ? 1u : 0u;
            _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.State, out var flags);
            var state = (byte)(flags & 0x0F);
            _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.Biome, out var biome);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var x);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var y);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out var w);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var h);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.LocalScaleMul, out var scale);
            if (!_reader.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos, out var gridX) ||
                !_reader.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos + 4, out var gridY)) continue;
            if (_reader.TryReadStruct<byte>(el + Poe2.AtlasNode.Current, out var current) && current == 1)
                _currentNodeGrid = (gridX, gridY);
            _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var uiFlags);
            var visible = ((uiFlags >> Poe2.UiElement.FlagVisibleBit) & 1) != 0;
            var (accessible, completed) = Progress(flags);
            var status = flags;   // full state byte (fork bits: 0x04 corrupted, 0x10 has content)
            // Resolved (cached): map names and rolled content tags.
            // Budget-limited per call so the first read doesn't hitch the tick; fills in over a few calls.
            if (!_tagCache.TryGetValue((el, gridX, gridY), out var resolved))
            {
                if (_tagCache.Count > 8192) _tagCache.Clear();   // pooled elements × visited nodes — keep bounded
                if (resolveBudget > 0) { resolved = ResolveTags(el); _tagCache[(el, gridX, gridY)] = resolved; resolveBudget--; }
                else { resolved = ("", "", NoTags, default); allCached = false; } // budget spent — retried next call (not cached)
            }
            var kind = Classify(resolved.code);   // map-archetype class (Citadel/Boss/Tower/Unique/Merchant/Normal) — first-class track target
            var meta = resolved.meta;             // offline maps.json classification (type/group/tags); default when unmapped
            var rumourRow = ReadRumour(el);
            outNodes.Add(new AtlasNodeLive(el, id, content, state, biome, flags, 0, x, y, w, h, scale, visible, 0, gridX, gridY, resolved.map, resolved.code, resolved.content, accessible, completed, kind,
                meta.Type ?? "", meta.Group ?? "", meta.Tags ?? NoTags, status, rumourRow.Rumour,
                _reader.TryReadStruct<ushort>(el + Poe2.AtlasNode.RevealId, out var rid) ? rid : Poe2.AtlasNode.RevealIdNone,
                EndgameRowId: rumourRow.RowId,
                RevealedFlag: _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.RevealedFlag, out var rvf) ? rvf : (byte)0));
            // Public PLAYER hideout (supporter-pack beacon): owner + reward, read ONLY for nodes tagged
            // "Player Hideout" (a handful) — plain claimable "Hideout" nodes don't carry these fields.
            if (Array.IndexOf(resolved.content, Poe2.AtlasNode.PlayerHideoutTag) >= 0)
            {
                var (owner, rewardId, reward) = ReadPlayerHideout(el);
                outNodes[^1] = outNodes[^1] with { HideoutOwner = owner, HideoutRewardId = rewardId, HideoutReward = reward };
            }
        }
        if (matched < 8) { Invalidate(); return false; }          // canvas no longer the node container
        AllTagsResolved = allCached;   // true once every node's tags are cached (seed defaults only then)
        EnsureGraph();                 // (re)read the connection-edge vector once per canvas (cached)
        EnsureLinks(outNodes);
        return true;
    }

    /// <summary>What the state byte says about a map. Corrupted maps carry extra bits (5 = available, 7 = completed), so only the
    /// two progress bits count.</summary>
    public static (bool Accessible, bool Completed) Progress(byte state)
    {
        var p = state & Poe2.AtlasNode.StateProgressMask;
        return (p is 1 or 2, p == 3);
    }

    /// <summary>A beam from <paramref name="From"/> to the locked map <paramref name="To"/> it helps open. Kind = the game's effect
    /// folder ("Sandstorm", "BloodSphereBarrier", "WaterMaelstrom").</summary>
    public readonly record struct AtlasLink((int X, int Y) From, (int X, int Y) To, string Kind);

    private IReadOnlyList<AtlasLink> _links = Array.Empty<AtlasLink>();
    private long _linksNextMs;
    private readonly Dictionary<nint, string> _beamKinds = new();   // model details → kind, "" = not a beam
    /// <summary>The beams on the last read (<see cref="Poe2Offsets.AtlasPin"/>). Replaced, never changed in place.</summary>
    public IReadOnlyList<AtlasLink> Links { get { lock (_nodeLock) return _links; } }

    /// <summary>Re-read the beams now and then: about 5 ms for 600 nodes, so at most once a second and never over 1% of the time.
    /// Nothing readable = no links, and routes are the plain shortest ones. Caller holds <see cref="_nodeLock"/>.</summary>
    private void EnsureLinks(List<AtlasNodeLive> nodes)
    {
        var now = Environment.TickCount64;
        if (now < _linksNextMs) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _links = ReadLinks(nodes);
        _linksNextMs = now + Math.Max(1000, sw.ElapsedMilliseconds * 100);
    }

    private List<AtlasLink> ReadLinks(List<AtlasNodeLive> nodes)
    {
        var links = new List<AtlasLink>();
        var begin = Ptr(_nodeCanvas + Poe2.AtlasPin.NodeTable);
        if (begin == 0 || !_reader.TryReadStruct<nint>(_nodeCanvas + Poe2.AtlasPin.NodeTable + 8, out var end)) return links;
        var bytes = (long)end - (long)begin;
        if (bytes <= 0 || bytes % Poe2.AtlasPin.EntryStride != 0 || bytes > 20000 * Poe2.AtlasPin.EntryStride) return links;
        var table = new byte[bytes];
        if (_reader.TryReadBytes(begin, table) < table.Length) return links;
        var gridOf = new Dictionary<nint, (int X, int Y)>(nodes.Count);
        var grids = new HashSet<(int X, int Y)>(nodes.Count);
        foreach (var n in nodes) { gridOf[n.Element] = n.Grid; grids.Add(n.Grid); }
        for (var o = 0; o < table.Length; o += Poe2.AtlasPin.EntryStride)
        {
            if (!gridOf.TryGetValue((nint)BitConverter.ToInt64(table, o + Poe2.AtlasPin.EntryElement), out var from)) continue;
            var pin = (nint)BitConverter.ToInt64(table, o + Poe2.AtlasPin.EntryPin);
            var entity = pin == 0 ? 0 : Ptr(pin + Poe2.AtlasPin.PinEntity);
            var comps = entity == 0 ? 0 : Ptr(entity + Poe2.Entity.ComponentList);
            var first = comps == 0 ? 0 : Ptr(comps);
            var att = first == 0 ? 0 : Ptr(first + Poe2.AtlasPin.Attachments);
            if (att == 0 || !_reader.TryReadStruct<nint>(first + Poe2.AtlasPin.Attachments + 8, out var attEnd)) continue;
            var len = (long)attEnd - (long)att;
            if (len <= 0 || len % Poe2.AtlasPin.AttachmentStride != 0 || len > 32 * Poe2.AtlasPin.AttachmentStride) continue;
            for (long a = 0; a < len; a += Poe2.AtlasPin.AttachmentStride)
            {
                var child = Ptr(att + (nint)a);
                var kind = child == 0 ? "" : BeamKind(Ptr(child + Poe2.Entity.EntityDetailsPtr));
                if (kind.Length > 0 && BeamTarget(child, Ptr(pin), from) is { } to && to != from && grids.Contains(to)) links.Add(new AtlasLink(from, to, kind));
            }
        }
        return links;
    }

    private string BeamKind(nint details)
    {
        if (details == 0) return "";
        if (_beamKinds.TryGetValue(details, out var known)) return known;
        var path = _reader.ReadStringUtf16(Ptr(details + 8), 200);
        if (path.Length == 0) return "";   // unreadable this time: ask again
        if (_beamKinds.Count > 1024) _beamKinds.Clear();
        return _beamKinds[details] = ParseBeamKind(path);
    }

    /// <summary>".../EndGame_World_Map/Sandstorm/direction_beam.ao" → "Sandstorm"; any other model → "".</summary>
    public static string ParseBeamKind(string path)
    {
        var i = path.IndexOf(Poe2.AtlasPin.BeamFolder, StringComparison.Ordinal);
        if (i < 0 || !path.EndsWith(Poe2.AtlasPin.BeamFile, StringComparison.Ordinal)) return "";
        i += Poe2.AtlasPin.BeamFolder.Length;
        var end = path.Length - Poe2.AtlasPin.BeamFile.Length;
        return end > i ? path[i..end] : "";
    }

    private (int X, int Y)? BeamTarget(nint child, nint transformVtable, (int X, int Y) from)
    {
        var begin = Ptr(child + Poe2.Entity.ComponentList);
        if (begin == 0 || transformVtable == 0 || !_reader.TryReadStruct<nint>(child + Poe2.Entity.ComponentList + 8, out var end)) return null;
        for (var c = begin; (long)c < (long)end && (long)c - (long)begin < 64 * 8; c += 8)
        {
            var comp = Ptr(c);
            if (comp == 0 || Ptr(comp) != transformVtable) continue;
            if (!_reader.TryReadStruct<float>(comp + Poe2.AtlasPin.DirectionX, out var x) || !_reader.TryReadStruct<float>(comp + Poe2.AtlasPin.DirectionY, out var y)) return null;
            float rx = MathF.Round(-x), ry = MathF.Round(-y);
            return MathF.Abs(rx) <= 64 && MathF.Abs(ry) <= 64 && MathF.Abs(rx + x) < 0.05f && MathF.Abs(ry + y) < 0.05f ? (from.X + (int)rx, from.Y + (int)ry) : null;
        }
        return null;
    }

    /// <summary>The node's Expedition "island rumour" ("Warm but risky...") or "" — el+0x2F0 → EndgameMaps row,
    /// row+0xE3 → UTF-16 (✓ live 2026-11-25). One pointer read per node per call; the string itself is read
    /// once per row and cached (rows are static). Caller holds <c>_nodeLock</c>.</summary>
    private (string Rumour, string RowId) ReadRumour(nint el)
    {
        var row = Ptr(el + Poe2.AtlasNode.EndgameMapRow);
        if (row == 0) return ("", "");
        if (_rumourCache.TryGetValue(row, out var cached)) return cached;
        var rumour = "";
        var sp = Ptr(row + Poe2.AtlasMapRow.Rumour);          // packed/unaligned row field — RPM doesn't care
        if (sp != 0)
        {
            var s = _reader.ReadStringUtf16(sp, 121);
            if (s.Length is >= 2 and <= 120 && IsPrintable(s)) rumour = s.Trim();
        }
        // Row's first field → WorldAreas row → UTF-16 area Id (✓ live 2026-11-27, --atlas-islands: "ExpeditionLogBook_Prairie",
        // "MapUniqueCastaway", "MapVaalFactory" — the same id as el+0x300; islands are NOT all "Expedition…").
        var waRow = Ptr(row);
        var idP = waRow != 0 ? Ptr(waRow) : 0;
        var rowId = idP != 0 ? _reader.ReadStringUtf16(idP, 64) : "";
        if (!LooksLikeName(rowId) || !IsPrintable(rowId)) rowId = "";
        if (_rumourCache.Count > 4096) _rumourCache.Clear();
        return _rumourCache[row] = (rumour, rowId);
    }

    // Hideout reward rows (static .dat data) keyed by ROW pointer → (id, display). Never re-read; survives Invalidate.
    private readonly Dictionary<nint, (string id, string text)> _hideoutRewardCache = new();

    /// <summary>A "Player Hideout" node's owner ("Name#1234", inline MSVC std::wstring at
    /// <see cref="Poe2Offsets.AtlasNode.PlayerHideoutOwner"/>) and reward (row ptr at
    /// <see cref="Poe2Offsets.AtlasNode.PlayerHideoutReward"/> → id +0x00 / display +0x1E). ✓ live 2026-11-27.
    /// Owner is "" (never null) when unreadable so the node still counts as a player hideout; reward text falls
    /// back to the id. Caller holds <c>_nodeLock</c>.</summary>
    private (string owner, string? rewardId, string? reward) ReadPlayerHideout(nint el)
    {
        var owner = ReadStdWString(el + Poe2.AtlasNode.PlayerHideoutOwner, 48);
        if (!IsPrintable(owner)) owner = "";
        string? rid = null, txt = null;
        var row = Ptr(el + Poe2.AtlasNode.PlayerHideoutReward);   // unaligned row pointer — RPM doesn't care
        if (row != 0)
        {
            if (!_hideoutRewardCache.TryGetValue(row, out var rw))
            {
                rw = (RowStr(row, Poe2.AtlasNode.HideoutRewardRowId), RowStr(row, Poe2.AtlasNode.HideoutRewardRowText));
                if (_hideoutRewardCache.Count > 1024) _hideoutRewardCache.Clear();
                if (rw.id.Length > 0 || rw.text.Length > 0) _hideoutRewardCache[row] = rw;   // don't cache a failed read
            }
            rid = rw.id.Length > 0 ? rw.id : null;
            txt = rw.text.Length > 0 ? rw.text : rid;
        }
        return (owner, rid, txt);
    }

    private string RowStr(nint row, int off)
    {
        var sp = Ptr(row + off);
        var v = sp != 0 ? _reader.ReadStringUtf16(sp, 96) : "";
        return v.Length is >= 2 and <= 95 && IsPrintable(v) ? v.Trim() : "";
    }

    /// <summary>Read an inline MSVC <c>std::wstring</c> at <paramref name="addr"/>: 16-byte SSO buffer / heap ptr,
    /// +0x10 size, +0x18 capacity (capacity ≥ 8 ⇒ heap). Reads <c>size</c> chars and cuts at the first NUL.</summary>
    private string ReadStdWString(nint addr, int maxChars)
    {
        Span<byte> b = stackalloc byte[0x20];
        if (_reader.TryReadBytes(addr, b) < 0x20) return "";
        var size = BitConverter.ToInt64(b[0x10..]);
        var cap = BitConverter.ToInt64(b[0x18..]);
        if (size <= 0 || size > maxChars || cap < size - 1 || cap > 0x10000) return "";
        string s;
        if (cap >= 8)
        {
            var p = (nint)BitConverter.ToInt64(b);
            if (!IsCanon(p)) return "";
            s = _reader.ReadStringUtf16(p, (int)size);   // cuts at the first NUL
        }
        else
        {
            s = System.Text.Encoding.Unicode.GetString(b[..((int)Math.Min(size, 8) * 2)]);
            var z = s.IndexOf('\0'); if (z >= 0) s = s[..z];
        }
        return s.Trim();
    }

    private static bool IsPrintable(string s)
    {
        foreach (var c in s)
            if (c < ' ' || c is >= (char)0x7F and < (char)0xA0 || char.IsSurrogate(c) || c == '￿') return false;
        return true;
    }

    /// <summary>True once every visible node's tags have been resolved + cached (tag resolution is
    /// budget-limited per read, so it takes a few reads after opening the atlas). Lets callers seed
    /// defaults only when the full map/content set is available.</summary>
    public bool AllTagsResolved { get; private set; }

    // -- Expedition boats (atlas "region action buttons", Poe2.AtlasRegionButton) --
    /// <summary>One region action button as read off the canvas (kind 2 = Ocean = Expedition logbook boat).</summary>
    public readonly record struct AtlasBoatButton(nint Element, int GridX, int GridY, int Kind, string KindName, bool Visible)
    {
        public (int X, int Y) Grid => (GridX, GridY);
        public (int X, int Y) Block => (GridX >> Poe2.AtlasRegionButton.BlockShift, GridY >> Poe2.AtlasRegionButton.BlockShift);
        public bool IsBoat => Kind == Poe2.AtlasRegionButton.KindOcean;
    }

    /// <summary>A boat linked to its block: <see cref="Anchor"/> = index (into the node list passed to
    /// <see cref="LinkBoats"/>) of the node at the boat's grid, -1 when that block isn't streamed in;
    /// <see cref="Islands"/> = indices of every node in the boat's 16x16 block (filter on Revealed).</summary>
    public sealed record AtlasBoatLive(AtlasBoatButton Button, int Anchor, IReadOnlyList<int> Islands)
    {
        public (int X, int Y) Grid => Button.Grid;
        public (int X, int Y) Block => Button.Block;
        public bool Visible => Button.Visible;
    }

    private readonly List<AtlasBoatButton> _buttons = new();   // filled by ReadCanvasNodes (caller holds _nodeLock)
    // Grid/kind are static per element; cleared whenever the canvas child count changes (a sailed block destroys its buttons).
    private readonly Dictionary<nint, (int gx, int gy, int kind, string name)> _buttonCache = new();
    private readonly HashSet<nint> _nonButtonVt = new();       // vtables already rejected by the structural check
    private nint _buttonVtable;                                // detected region-button class (0 = not yet)
    private long _buttonChildCount; private nint _buttonCanvas;
    private static readonly string[] ButtonKinds = { "Breach", "Forest", "Ocean", "Tower" };

    /// <summary>Region-action-button class detection is STRUCTURAL (vtables drift per patch): +0x308 -> a dat row
    /// whose +0x00 is a UTF-16 kind name in {Breach, Forest, Ocean, Tower} matching the +0x320 enum. Each foreign
    /// vtable is tested once; afterwards it's one vtable compare per child. Grid/kind are cached per element;
    /// only Flags (visibility) is re-read each call.</summary>
    private void TryCollectButton(nint el, nint vt)
    {
        if (_buttonVtable == 0)
        {
            if (_nonButtonVt.Contains(vt)) return;
            if (ReadButtonKind(el) is null) { if (_nonButtonVt.Count < 4096) _nonButtonVt.Add(vt); return; }
            _buttonVtable = vt;
        }
        else if (vt != _buttonVtable) return;
        if (!_buttonCache.TryGetValue(el, out var c))
        {
            var k = ReadButtonKind(el);
            if (k is null) return;
            _reader.TryReadStruct<int>(el + Poe2.AtlasRegionButton.GridPos, out var gx);
            _reader.TryReadStruct<int>(el + Poe2.AtlasRegionButton.GridPos + 4, out var gy);
            c = (gx, gy, k.Value.kind, k.Value.name);
            _buttonCache[el] = c;
        }
        _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var fl);
        _buttons.Add(new AtlasBoatButton(el, c.gx, c.gy, c.kind, c.name, ((fl >> Poe2.UiElement.FlagVisibleBit) & 1) != 0));
    }

    private (int kind, string name)? ReadButtonKind(nint el)
    {
        if (!_reader.TryReadStruct<int>(el + Poe2.AtlasRegionButton.Kind, out var kind) || kind is < 0 or > 3) return null;
        var row = Ptr(el + Poe2.AtlasRegionButton.KindRow);
        if (row == 0) return null;
        var sp = Ptr(row);
        if (sp == 0) return null;
        var name = _reader.ReadStringUtf16(sp, 16);
        return name == ButtonKinds[kind] ? (kind, name) : null;
    }

    /// <summary>Read the live atlas nodes AND the region action buttons (boats) found on the same canvas walk,
    /// as one consistent snapshot. <paramref name="buttonsOut"/> is cleared + filled (all kinds, visible or not).</summary>
    public List<AtlasNodeLive> ReadNodes(nint inGameState, List<AtlasBoatButton> buttonsOut)
    {
        lock (_nodeLock)
        {
            var nodes = ReadNodes(inGameState);
            buttonsOut.Clear();
            if (nodes.Count > 0) buttonsOut.AddRange(_buttons);
            return nodes;
        }
    }

    /// <summary>Link each Ocean button (Expedition boat) to its 16x16 grid block: anchor = node whose grid ==
    /// the boat's grid (-1 = block not streamed in; callers skip it), islands = every node of the block.
    /// Pure (no memory reads), O(nodes + boats).</summary>
    public static List<AtlasBoatLive> LinkBoats(IReadOnlyList<AtlasBoatButton> buttons, IReadOnlyList<AtlasNodeLive> nodes, bool visibleOnly)
    {
        var res = new List<AtlasBoatLive>();
        if (buttons.Count == 0 || nodes.Count == 0) return res;
        Dictionary<(int, int), List<int>>? byBlock = null;
        Dictionary<(int, int), int>? byGrid = null;
        foreach (var b in buttons)
        {
            if (!b.IsBoat || (visibleOnly && !b.Visible)) continue;
            if (byBlock == null)
            {
                byBlock = new(); byGrid = new(nodes.Count);
                for (var i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    byGrid[n.Grid] = i;
                    if (!byBlock.TryGetValue(n.Block, out var l)) byBlock[n.Block] = l = new List<int>(16);
                    l.Add(i);
                }
            }
            var anchor = byGrid!.TryGetValue(b.Grid, out var ai) ? ai : -1;
            IReadOnlyList<int> isl = byBlock.TryGetValue(b.Block, out var bl) ? bl : Array.Empty<int>();
            res.Add(new AtlasBoatLive(b, anchor, isl));
        }
        return res;
    }

    private void Invalidate()
    {
        _buttons.Clear();
        _buttonCache.Clear();
        _buttonVtable = 0;
        _nonButtonVt.Clear();
        _nodeCanvas = 0;
        _nodeVtable = 0;
        _hiddenTicks = 0;
        _tagCache.Clear();
        ClearGraph();
        _currentNodeGrid = null;
    }

    private void ClearGraph()
    {
        _graph.Clear();
        _graphBegin = 0;
        _graphEnd = 0;
        _links = Array.Empty<AtlasLink>();
        _linksNextMs = 0;
    }

    /// <summary>The connection graph for a route search. The lists are shared (a rebuild makes new ones), so don't change them.</summary>
    public IReadOnlyDictionary<(int X, int Y), List<(int, int)>> GraphView()
    {
        lock (_nodeLock) return new Dictionary<(int X, int Y), List<(int, int)>>(_graph);
    }

    /// <summary>Grid coordinate of the Atlas node with the player marker on the last read.</summary>
    public (int X, int Y)? CurrentNodeGrid()
    {
        lock (_nodeLock) return _currentNodeGrid;
    }

    /// <summary>Read the canvas's connection-edge <see cref="StdVector"/> (<see cref="Poe2Offsets.AtlasGraph"/>)
    /// when its bounds change and build the bidirectional adjacency by grid coord. Each 20-byte edge is
    /// <c>{ int unknown; StdTuple2D&lt;int&gt; source@+0x04; StdTuple2D&lt;int&gt; target@+0x0C }</c>. Bulk-reads
    /// the whole vector in one pass. Caller holds <see cref="_nodeLock"/>.
    /// <para>Rebuilt whenever the vector's begin/end CHANGE, not just once per canvas: the game streams the
    /// atlas in, so the edge vector grows (and reallocates) after the canvas is first found. Caching it once
    /// per canvas froze a partial graph (live 2026-11-25: running overlay had 759 graph vertices vs 5139 on a
    /// fresh read), so every far/fogged Nav goal was "not in graph" and no auto-route was drawn. Costs two
    /// pointer reads per call when unchanged.</para></summary>
    private void EnsureGraph()
    {
        if (_nodeCanvas == 0) return;
        var begin = Ptr(_nodeCanvas + Poe2.AtlasGraph.ConnectionsVec);
        if (begin == 0 || !_reader.TryReadStruct<nint>(_nodeCanvas + Poe2.AtlasGraph.ConnectionsVec + 8, out var end)
            || !_reader.TryReadStruct<nint>(_nodeCanvas + Poe2.AtlasGraph.ConnectionsVec + 16, out var cap)
            || (long)begin > (long)end || (long)end > (long)cap || ((long)begin & 0xF) != 0)
        {
            ClearGraph();
            return;
        }
        if (begin == _graphBegin && end == _graphEnd && _graph.Count > 0) return;
        var bytes = (long)end - (long)begin;
        if (bytes <= 0 || bytes % Poe2.AtlasGraph.EdgeStride != 0) return;
        var count = (int)(bytes / Poe2.AtlasGraph.EdgeStride);
        if (count is <= 0 or > 200000) return;
        var buf = new byte[count * Poe2.AtlasGraph.EdgeStride];
        if (_reader.TryReadBytes(begin, buf) < buf.Length) return;   // keep the previous graph; retry next call
        // Garbage guard: every endpoint must be a plausible grid coord (a misaligned read yields huge ints).
        var bad = 0;
        for (var i = 0; i < count; i++)
        {
            var o = i * Poe2.AtlasGraph.EdgeStride;
            for (var k = 0; k < 4; k++)
                if (Math.Abs(BitConverter.ToInt32(buf, o + 4 + k * 4)) > 1000) { bad++; break; }
        }
        if (bad * 20 > count) return;   // >5% implausible edges: reject, keep previous graph
        ClearGraph();
        _graphBegin = begin;
        _graphEnd = end;
        GraphVersion++;
        for (var i = 0; i < count; i++)
        {
            var o = i * Poe2.AtlasGraph.EdgeStride;
            var sx = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeSourceOff);
            var sy = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeSourceOff + 4);
            var dx = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeTargetOff);
            var dy = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeTargetOff + 4);
            if (sx == dx && sy == dy) continue;
            AddEdge((sx, sy), (dx, dy));
            AddEdge((dx, dy), (sx, sy));
        }
    }

    private void AddEdge((int, int) a, (int, int) b)
    {
        if (!_graph.TryGetValue(a, out var list)) { list = new List<(int, int)>(4); _graph[a] = list; }
        if (!list.Contains(b)) list.Add(b);
    }

    /// <summary>A* over the atlas connection graph from <paramref name="start"/> to <paramref name="goal"/>
    /// (both grid coords). Returns the ordered grid-coord path (start … goal inclusive), or null when either
    /// endpoint is absent or the two aren't connected. Cost + heuristic are Euclidean grid distance, so the
    /// result is the fewest-hops / shortest route through the unlocked node mesh. Thread-safe (snapshots the
    /// graph under <see cref="_nodeLock"/>); safe to call from the tick thread alongside ReadNodes.</summary>
    /// <summary>Number of nodes in the cached connection graph (0 ⇒ not built / atlas closed). Diagnostic.</summary>
    public int GraphNodeCount { get { lock (_nodeLock) return _graph.Count; } }

    /// <summary>True if the given grid coord is a vertex in the connection graph (has ≥1 edge). Diagnostic —
    /// a node with no edges can't be a route endpoint.</summary>
    public bool GraphHas((int, int) grid) { lock (_nodeLock) return _graph.ContainsKey(grid); }

    /// <summary>Copy of the cached connection graph (grid → neighbours). Diagnostic (Research probes).</summary>
    public Dictionary<(int, int), List<(int, int)>> GraphSnapshot()
    {
        lock (_nodeLock)
        {
            var copy = new Dictionary<(int, int), List<(int, int)>>(_graph.Count);
            foreach (var kv in _graph) copy[kv.Key] = new List<(int, int)>(kv.Value);
            return copy;
        }
    }

    public List<(int X, int Y)>? FindPath((int X, int Y) start, (int X, int Y) goal)
    {
        Dictionary<(int, int), List<(int, int)>> g;
        lock (_nodeLock)
        {
            if (!_graph.ContainsKey(start) || !_graph.ContainsKey(goal)) return null;
            // Snapshot so the search doesn't race a concurrent EnsureGraph rebuild.
            g = new Dictionary<(int, int), List<(int, int)>>(_graph);
        }
        if (start == goal) return new List<(int X, int Y)> { start };

        static float Dist((int X, int Y) a, (int X, int Y) b)
        { float dx = a.X - b.X, dy = a.Y - b.Y; return MathF.Sqrt(dx * dx + dy * dy); }

        var cameFrom = new Dictionary<(int, int), (int, int)>();
        var gScore = new Dictionary<(int, int), float> { [start] = 0f };
        var open = new PriorityQueue<(int, int), float>();   // lazy PQ: stale entries are filtered via gScore
        open.Enqueue(start, Dist(start, goal));

        while (open.Count > 0)
        {
            var cur = open.Dequeue();
            if (cur == goal)
            {
                var path = new List<(int X, int Y)> { cur };
                while (cameFrom.TryGetValue(cur, out var prev)) { cur = prev; path.Add(cur); }
                path.Reverse();
                return path;
            }
            if (!g.TryGetValue(cur, out var neighbours)) continue;
            var baseG = gScore[cur];
            foreach (var nb in neighbours)
            {
                var tentative = baseG + Dist(cur, nb);
                if (gScore.TryGetValue(nb, out var old) && tentative >= old) continue;
                cameFrom[nb] = cur;
                gScore[nb] = tentative;
                open.Enqueue(nb, tentative + Dist(nb, goal));
            }
        }
        return null;
    }

    // Per-node content BADGES: node[0][0] children, each child's +0x300 → "[Code|Display]" UTF-16 string.
    // The GameHelper Atlas-main reference reads this at child+0x290; on OUR build it's child+0x300 (validated
    // live 2026-06-20 via the F10 discovery dump: n00[0]+0x300='[DeadlyMapBoss|Deadly Map Boss]'). This badge
    // list carries the boss TIER ("Deadly Map Boss") that the +0x310 headline row collapses to the generic
    // "Powerful Map Boss" — so it's what makes Deadly/Twinned/etc. trackable + navigable.
    // 2026-11-18 patch (✓ live 2026-11-25, --atlas-fogdump n.0.0.i+2E8='Powerful Map Boss'): the badge child now
    // holds the plain DISPLAY name at +0x2E8 and a "[Code|Display]"-tagged DESCRIPTION at +0x308
    // ("Area contains a [PowerfulMapBoss|Powerful Map Boss]"). Was a single "[Code|Display]" string at +0x300.
    // PoE2 1.0 (✓ 2026-12-13, --atlas-node-strings): the badge block moved -0x20 (display +0x2C8, description +0x308→+0x2E8,
    // content row +0x308) and the stack is no longer always node[0][0] — see Poe2.AtlasBadge.

    /// <summary>Read + parse a node's content-badge display names (no lock — caller holds <see cref="_nodeLock"/>,
    /// e.g. ResolveTags via ReadCanvasNodes). Scans node[i][0] for every node child i (the badge stack sits at node[1]
    /// when node[0] is a waystone/progress widget); a child counts as a badge only if its content row (+ContentRow →
    /// +0) is a printable identifier, which rejects unrelated widgets.</summary>
    private List<string> BadgeContentsNoLock(nint el)
    {
        var result = new List<string>();
        var nb = Ptr(el + Poe2.UiElement.Children);
        if (nb == 0 || !_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var ne)) return result;
        var nCount = Math.Min(((long)ne - (long)nb) / 8, Poe2.AtlasBadge.MaxStackChildren);
        for (long k = 0; k < nCount; k++)
        {
            var nk = Ptr(nb + (nint)(k * 8));                       // node[k]
            var stack = nk == 0 ? 0 : Ptr(Ptr(nk + Poe2.UiElement.Children)); // node[k][0] = candidate badge container
            if (stack == 0) continue;
            var begin = Ptr(stack + Poe2.UiElement.Children);
            if (begin == 0 || !_reader.TryReadStruct<nint>(stack + Poe2.UiElement.ChildrenEnd, out var end)) continue;
            var count = ((long)end - (long)begin) / 8;
            if (count is <= 0 or > 64) continue;
            for (long i = 0; i < count; i++)
            {
                var child = Ptr(begin + (nint)(i * 8));
                if (child == 0 || !IsBadgeId(_reader.ReadStringUtf16(Ptr(Ptr(child + Poe2.AtlasBadge.ContentRow)), 64))) continue;
                var sp = Ptr(child + Poe2.AtlasBadge.DisplayStr);
                var name = sp != 0 ? ParseBadgeName(_reader.ReadStringUtf16(sp, 96)) : "";
                if (name.Length == 0)
                {
                    // Fallback: the description's first "[Code|Display]" token.
                    var dp = Ptr(child + Poe2.AtlasBadge.DescStr);
                    if (dp != 0)
                    {
                        var d = _reader.ReadStringUtf16(dp, 128);
                        int lb = d.IndexOf('['), rb = lb >= 0 ? d.IndexOf(']', lb) : -1;
                        if (rb > lb) name = ParseBadgeName(d.Substring(lb, rb - lb + 1));
                    }
                }
                if (name.Length > 0 && !result.Contains(name)) result.Add(name);
            }
        }
        return result;
    }

    /// <summary>Content-row id sanity check ("HildaHuntBoss", "DeadlyMapBoss"): 3..64 chars of [A-Za-z0-9_].</summary>
    private static bool IsBadgeId(string s) => s.Length is >= 3 and <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>Public, lock-guarded variant of <see cref="BadgeContentsNoLock"/> for external callers (F10).</summary>
    public List<string> ReadContentBadges(nint el)
    {
        if (el == 0) return new List<string>();
        lock (_nodeLock) return BadgeContentsNoLock(el);
    }

    /// <summary>"[DeadlyMapBoss|Deadly Map Boss]" → "Deadly Map Boss" (display part after '|'); a bare
    /// "[Code]" → "Code". Returns "" for anything that doesn't look like a real name.</summary>
    private static string ParseBadgeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        int lb = s.IndexOf('['), rb = s.LastIndexOf(']');
        if (lb >= 0 && rb > lb) s = s.Substring(lb + 1, rb - lb - 1);
        int pipe = s.IndexOf('|');
        if (pipe >= 0) s = s[(pipe + 1)..];
        s = s.Trim();
        // Multi-token markup ("Map Boss] drops a [SanctumKey|Djinn Barya") is a description, not a badge name.
        if (s.IndexOfAny(['[', ']', '|', '\n', '\r']) >= 0) return "";
        return LooksLikeName(s) ? s : "";
    }

    /// <summary>DIAGNOSTIC: describe a node's child-tree + scan each content-badge child's offset window
    /// (0x280..0x300) for UTF-16 strings, so we can LOCATE where per-node content (incl. the boss-tier
    /// "Deadly Map Boss" badge) lives on our build — the GameHelper Atlas-main path (node[0][0] children,
    /// +0x290) returned nothing here, so this finds the real layout instead of guessing. Printed by F10.</summary>
    public string DescribeNodeContent(nint el)
    {
        if (el == 0) return "(null element)";
        var sb = new System.Text.StringBuilder();
        lock (_nodeLock)
        {
            int Count(nint e)
            {
                var b = Ptr(e + Poe2.UiElement.Children);
                if (b == 0 || !_reader.TryReadStruct<nint>(e + Poe2.UiElement.ChildrenEnd, out var en)) return -1;
                var c = ((long)en - (long)b) / 8;
                return c is >= 0 and <= 100000 ? (int)c : -1;
            }
            nint Child(nint e, int i)
            {
                var b = Ptr(e + Poe2.UiElement.Children);
                return b == 0 ? 0 : Ptr(b + (nint)(i * 8));
            }
            void ScanStrings(nint e, string lbl)
            {
                for (var off = 0x280; off <= 0x310; off += 8)
                {
                    var p = Ptr(e + off);
                    if (p == 0) continue;
                    var s = _reader.ReadStringUtf16(p, 48);
                    if (LooksLikeName(s)) sb.Append($" {lbl}+0x{off:X}='{s}'");
                }
            }

            var n0 = Child(el, 0);
            var n00 = n0 != 0 ? Child(n0, 0) : 0;
            sb.Append($"tree: node.ch={Count(el)} n0.ch={(n0 != 0 ? Count(n0) : -1)} n00.ch={(n00 != 0 ? Count(n00) : -1)}");
            // Scan the node itself + the two child levels we navigate.
            ScanStrings(el, "node");
            if (n0 != 0) ScanStrings(n0, "n0");
            if (n00 != 0)
            {
                var cnt = Count(n00);
                for (var i = 0; i < cnt && i < 8; i++)
                {
                    var ch = Child(n00, i);
                    if (ch == 0) continue;
                    sb.Append($"\n   n00[{i}]:");
                    ScanStrings(ch, "");
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>Multi-source BFS hop distance from <paramref name="sources"/> to every graph vertex within
    /// <paramref name="maxHops"/> (sources = 0). Vertices farther away (or not in the graph) are absent. Used to
    /// limit per-node work (fog labels) to the neighbourhood of the accessible frontier. Thread-safe (snapshots
    /// the graph under <see cref="_nodeLock"/>).</summary>
    public Dictionary<(int X, int Y), int> HopDistances(IReadOnlyCollection<(int, int)> sources, int maxHops)
    {
        var dist = new Dictionary<(int X, int Y), int>();
        if (sources.Count == 0 || maxHops < 0) return dist;
        Dictionary<(int, int), List<(int, int)>> g;
        lock (_nodeLock)
        {
            if (_graph.Count == 0) return dist;
            g = new Dictionary<(int, int), List<(int, int)>>(_graph);
        }
        var queue = new Queue<(int, int)>();
        foreach (var s in sources)
            if (g.ContainsKey(s) && dist.TryAdd(s, 0)) queue.Enqueue(s);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            var d = dist[cur];
            if (d >= maxHops || !g.TryGetValue(cur, out var nbrs)) continue;
            foreach (var nb in nbrs)
                if (dist.TryAdd(nb, d + 1)) queue.Enqueue(nb);
        }
        return dist;
    }

    /// <summary>Multi-source shortest-hop routing over the connection graph: one BFS seeded from every
    /// <paramref name="sources"/> node, then the fewest-hops path from the nearest source reconstructed for
    /// each goal. Returns goal→path (source…goal inclusive) for the REACHABLE goals only. This is the
    /// "route from where I am (or the accessible frontier) to each tracked tile" primitive — far cheaper
    /// than one A* per goal, and it naturally picks the closest entry point. Thread-safe (snapshots the
    /// graph under <see cref="_nodeLock"/>); safe to call from the world thread alongside ReadNodes.</summary>
    public Dictionary<(int X, int Y), List<(int X, int Y)>> RoutesFromSources(
        IReadOnlyCollection<(int, int)> sources, IReadOnlyCollection<(int, int)> goals)
        => AtlasNav.ShortestRoutes(GraphView(), sources, goals);

    /// <summary>Resolve a node's content TAGS (display names) via its EndgameMapAtlas row (+0x310):
    /// the headline content (row+0x38 → content row +0x30 name, e.g. "Powerful Map Boss") plus the league
    /// mechanics harvested from the stats sub-struct (row+0x50): stat ids "map_atlas_node_has_&lt;x&gt;"
    /// → "X" (Breach, Delirium, …). Validated live 2026-06-07; re-confirm offsets via Research --atlas-resolve.</summary>
    private (string code, string map, string[] content, AtlasMapData.MapMeta meta) ResolveTags(nint el)
    {
        string code = "", name = "";
        var worldArea = Ptr(el + Poe2.AtlasNode.WorldArea);
        if (worldArea != 0)
        {
            var id = Ptr(worldArea + Poe2.AtlasMapRow.WorldAreaId);
            var label = Ptr(worldArea + Poe2.AtlasMapRow.WorldAreaName);
            if (id != 0) code = _reader.ReadStringUtf16(id, 64);
            if (label != 0) name = _reader.ReadStringUtf16(label, 64);
        }
        // Offline classification layer (atlas_maps.json): type/group/tags keyed by the internal MapId. Adds
        // unique/lineage/arbiter signal Classify() can't derive, and a curated display name as a fallback.
        var meta = AtlasMapData.Shared.Get(code) ?? default;

        var map = (LooksLikeName(name) && name.Length <= 48) ? name.Trim()
                : (!string.IsNullOrEmpty(meta.Name) ? meta.Name
                : (code.StartsWith("Map", StringComparison.Ordinal) ? Prettify(code) : ""));

        var tags = new List<string>(4);

        // A null EndgameMapAtlas row means no headline/mechanic content,
        // but the node may still carry CONTENT BADGES — read below regardless).
        var row = Ptr(el + Poe2.AtlasNode.Content);
        if (row != 0)
        {
            // Headline content: row+0x38 → content row; +0x30 is a pointer to the (NUL-terminated UTF-16)
            // display name, e.g. "Powerful Map Boss" / "Trialmaster's Trainee".
            var contentRow = Ptr(row + 0x38);
            if (contentRow != 0)
            {
                var np = Ptr(contentRow + 0x30);
                var nm = np != 0 ? _reader.ReadStringUtf16(np, 64) : "";
                if (LooksLikeName(nm)) tags.Add(nm.Trim());
            }

            // League mechanics: row+0x50 → stats sub-struct; harvest "map_atlas_node_has_<mechanic>" stat ids.
            var stats = Ptr(row + 0x50);
            if (stats != 0)
            {
                Span<byte> sb = stackalloc byte[0x100];
                var n = _reader.TryReadBytes(stats, sb);
                for (var o = 0; o + 8 <= n; o += 8)
                {
                    var p = (nint)System.BitConverter.ToInt64(sb[o..]);
                    if (!IsCanon(p)) continue;
                    const string pre = "map_atlas_node_has_";
                    // The stat id (ASCII) lives at the pointer, or one deref in.
                    var s = ReadAscii(p, 64);
                    if (!s.StartsWith(pre, StringComparison.Ordinal)) { var pp = Ptr(p); s = pp == 0 ? "" : ReadAscii(pp, 64); }
                    if (s.StartsWith(pre, StringComparison.Ordinal))
                    {
                        var mech = TitleCase(s[pre.Length..].Replace('_', ' '));
                        if (mech.Length > 0 && !tags.Contains(mech)) tags.Add(mech);
                    }
                }
            }
        }

        // CONTENT BADGES (node[k][0] children, Poe2.AtlasBadge: +0x2C8 display / +0x2E8 description): the boss-TIER badge "Deadly Map
        // Boss" and any other per-node content the headline collapses. Always read (a node can have a badge
        // with a null +0x310 row), de-duped against the headline/mechanic tags above.
        foreach (var bc in BadgeContentsNoLock(el))
            if (!tags.Contains(bc)) tags.Add(bc);

        return (code, map, tags.Count == 0 ? NoTags : tags.ToArray(), meta);
    }

    /// <summary>Read a NUL/garbage-terminated ASCII run at <paramref name="addr"/> (stat ids are ASCII).</summary>
    private string ReadAscii(nint addr, int max)
    {
        Span<byte> b = stackalloc byte[max];
        var n = _reader.TryReadBytes(addr, b);
        var sb = new System.Text.StringBuilder(n);
        for (var i = 0; i < n; i++) { var c = b[i]; if (c is >= 0x20 and < 0x7f) sb.Append((char)c); else break; }
        return sb.ToString();
    }

    private static bool LooksLikeName(string s) => s.Length is >= 3 and <= 64 && s[0] is >= ' ' and < (char)0x7f;

    /// <summary>Title-case each space-separated word ("breach" → "Breach", "boss unique" → "Boss Unique").</summary>
    private static string TitleCase(string s)
    {
        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++) parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..];
        return string.Join(' ', parts);
    }

    // UiRoot child index of the World panel. Drifts between builds (1.0 launch: 23; 2026-12-13 hotfix: 22), so
    // it is resolved structurally: the child whose [MapView][EndgameCanvas] path exists. Cached; re-searched
    // around the committed index when the cached one stops matching.
    private int _worldPanelIndex = Poe2.AtlasPanel.UiRootChildIndex;

    private nint WorldPanel(nint inGameState)
    {
        var ui = _ui.Resolve(inGameState);
        var uiRoot = ui.Root;
        if (uiRoot == 0) return 0;
        // Same nesting as with mouse and keyboard: [World panel][MapView][canvas].
        if (ui.Controller) return Ptr(Ptr(ControllerCanvas(inGameState) + Poe2.UiElement.Parent) + Poe2.UiElement.Parent);
        var p = ChildAt(uiRoot, _worldPanelIndex);
        if (p != 0 && HasEndgamePath(p)) return p;
        for (var d = 0; d <= Poe2.AtlasPanel.UiRootChildSearch; d++)
            foreach (var i in d == 0 ? new[] { Poe2.AtlasPanel.UiRootChildIndex } : new[] { Poe2.AtlasPanel.UiRootChildIndex - d, Poe2.AtlasPanel.UiRootChildIndex + d })
            {
                if (i < 0 || i == _worldPanelIndex) continue;
                var c = ChildAt(uiRoot, i);
                if (c != 0 && HasEndgamePath(c)) { _worldPanelIndex = i; return c; }
            }
        return 0;
    }

    private bool HasEndgamePath(nint panel) =>
        ChildAt(ChildAt(panel, Poe2.AtlasPanel.MapViewChildIndex), Poe2.AtlasPanel.EndgameCanvasChildIndex) != 0;

    private nint EndgameCanvas(nint inGameState)
    {
        if (_ui.Resolve(inGameState).Controller) return ControllerCanvas(inGameState);
        var world = WorldPanel(inGameState);
        var mapView = ChildAt(world, Poe2.AtlasPanel.MapViewChildIndex);
        return ChildAt(mapView, Poe2.AtlasPanel.EndgameCanvasChildIndex);
    }

    private nint _controllerCanvas;

    /// <summary>The Endgame canvas of the controller's UI, found by what it holds: neither its depth nor its child index is known to be
    /// stable. It keeps the last one found while that is still alive, so a closed Atlas reads as closed and not as missing.</summary>
    private nint ControllerCanvas(nint inGameState)
    {
        var known = Volatile.Read(ref _controllerCanvas);
        if (known != 0 && Ptr(known + Poe2.UiElement.Self) != known) known = 0;
        if (known == 0 || !HierarchicallyVisible(known))
            if (_ui.FindPanel("atlas", inGameState, HoldsAtlasNodes) is var found && found != 0) known = found;
        Volatile.Write(ref _controllerCanvas, known);
        return known;
    }

    /// <summary>Whether the element's children are atlas nodes: dozens of them, each with a map coordinate of its own.</summary>
    private bool HoldsAtlasNodes(nint el)
    {
        var first = Ptr(el + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return false;
        var n = ((long)last - (long)first) / 8;
        if (n is < 50 or > 20000) return false;
        const int samples = 64;
        var coords = new HashSet<(int, int)>();
        for (var i = 0; i < samples; i++)
        {
            var node = Ptr(first + (nint)(i * n / samples * 8));
            if (node == 0 || Ptr(node + Poe2.AtlasNode.WorldArea) == 0
                || !_reader.TryReadStruct<int>(node + Poe2.AtlasNode.GridPos, out var x) || !_reader.TryReadStruct<int>(node + Poe2.AtlasNode.GridPos + 4, out var y)
                || x is < -512 or > 512 || y is < -512 or > 512) continue;
            coords.Add((x, y));
        }
        return coords.Count >= samples / 4;
    }

    private nint ChildAt(nint element, int index)
    {
        if (element == 0) return 0;
        var first = Ptr(element + Poe2.UiElement.Children);
        if (first == 0) return 0;
        var slot = first + index * IntPtr.Size;
        if (!_reader.TryReadStruct<nint>(element + Poe2.UiElement.ChildrenEnd, out var end) || slot >= end)
            return 0;
        var panel = Ptr(slot);
        return panel != 0 && Ptr(panel + Poe2.UiElement.Self) == panel ? panel : 0;
    }

    /// <summary>True iff the element and all ancestors (via Parent +0xB8) have the local visible bit set
    /// — i.e. actually shown. Cheap (~6 reads); used to detect "the Atlas screen is open".</summary>
    private bool HierarchicallyVisible(nint el)
    {
        var cur = el; var guard = 0;
        while (cur != 0 && guard++ < 16)
        {
            if (!_reader.TryReadStruct<uint>(cur + Poe2.UiElement.Flags, out var fl)) return false;
            if (((fl >> Poe2.UiElement.FlagVisibleBit) & 1) == 0) return false;
            var par = Ptr(cur + Poe2.UiElement.Parent);
            if (par == cur) break;
            cur = par;
        }
        return true;
    }

    /// <summary>Find the Atlas node class in the Endgame canvas by its distinct signed grid coordinates.</summary>
    private bool DetectNodeClass(nint atlasCanvas)
    {
        var queue = new Queue<nint>(); queue.Enqueue(atlasCanvas);
        var visited = new HashSet<nint>();
        var byVtable = new Dictionary<nint, List<nint>>();
        while (queue.Count > 0 && visited.Count < 200000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el) || Ptr(el + Poe2.UiElement.Self) != el) continue;
            var vt = Ptr(el);
            if (vt != 0) (byVtable.TryGetValue(vt, out var l) ? l : byVtable[vt] = new()).Add(el);
            var first = Ptr(el + Poe2.UiElement.Children);
            if (first != 0 && _reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last))
            {
                var n = ((long)last - (long)first) / 8;
                if (n is > 0 and <= 16384) for (long k = 0; k < n; k++) queue.Enqueue(Ptr(first + (nint)(k * 8)));
            }
        }
        // Score each candidate vtable on GRID POSITION, not biome or icon size.
        //
        // The previous scorer keyed on biome spread (0..12) plus a ~40×40 icon size. The 2026-09-05
        // league patch killed both: biome at +0x32E is no longer an enum (bytes scatter 0..255) and the
        // icons are now 103×103. With its primary signal dead the scorer fell through to the
        // "max biome-spread" fallback, which picked a 5315-instance decorative class whose grid values
        // collapse to 53 distinct — so the overlay resolved a canvas that was never visible and drew
        // nothing. A detector must never key on a field that can drift to garbage while still reading.
        //
        // GridPos is the durable signature: every atlas node owns a DISTINCT (int,int) map coordinate in
        // a small range. Real class = 512 instances / 512 distinct coords; the impostor = 4678 in-range
        // but only 53 distinct. Ranking by distinct-coordinate count separates them by ~10x.
        nint bestVt = 0; var bestDistinct = 0;
        foreach (var (vt, list) in byVtable)
        {
            if (list.Count < 50) continue;
            var coords = new HashSet<(int, int)>();
            var inRange = 0;
            foreach (var el in list)
            {
                if (!_reader.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos, out var gx)) continue;
                if (!_reader.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos + 4, out var gy)) continue;
                if (gx is < -512 or > 512 || gy is < -512 or > 512) continue;
                inRange++; coords.Add((gx, gy));
            }
            // Require the coords to be genuinely per-node, not a handful of repeated values.
            if (inRange < list.Count * 0.5 || coords.Count < 20 || coords.Count < inRange * 0.5) continue;
            if (coords.Count > bestDistinct) { bestDistinct = coords.Count; bestVt = vt; }
        }
        if (bestVt == 0) return false;
        _nodeVtable = bestVt;
        // The node-class elements also appear OUTSIDE the atlas (terrain props / minimap), so the
        // first one's parent isn't necessarily the node canvas. The real atlas canvas is the parent
        // that holds the MOST node-class children — pick that (443 nodes vs a few terrain props).
        var parentCount = new Dictionary<nint, int>();
        foreach (var el in byVtable[bestVt])
        {
            var p = Ptr(el + Poe2.UiElement.Parent);
            if (p != 0) parentCount[p] = parentCount.GetValueOrDefault(p) + 1;
        }
        if (parentCount.Count == 0) return false;
        _nodeCanvas = parentCount.OrderByDescending(k => k.Value).First().Key;

        return _nodeCanvas != 0;
    }
}
