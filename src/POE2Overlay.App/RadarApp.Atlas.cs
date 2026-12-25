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

/// <summary>The Atlas screen: marks, routes and what the panel shows of it. World thread, and the API's for the JSON.</summary>
public sealed partial class RadarApp
{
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

    /// <summary>The maps of the Atlas are each on their own spot of the grid, in one of a few biomes, all at the same zoom.</summary>
    private void CheckAtlas(List<Poe2Atlas.AtlasNodeLive> nodes)
    {
        if (nodes.Count < 30 || _watch[Reading.Atlas] == ReadingState.Good) return;
        var places = nodes.Select(n => (n.GridX, n.GridY)).Distinct().Count(); var zoom = nodes.Count(n => n.Scale is > 0.05f and < 8f); var near = nodes.Count(n => Math.Abs(n.GridX) < 4096 && Math.Abs(n.GridY) < 4096 && n.Biome < 64);
        _watch.Observe(Reading.Atlas, places > nodes.Count * 0.9 && zoom > nodes.Count * 0.9 && near > nodes.Count * 0.9, Environment.TickCount64, $"{nodes.Count} maps, {places} places, {zoom} with a zoom, {near} in reach");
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
            if (atlasOpen) _watch.Observe(Reading.Atlas, false, Environment.TickCount64, "open, and no maps in it");
            var grace = !worldOpen && (DateTime.UtcNow - _atlasGoodAt).TotalSeconds < 0.4;
            if (_atlasRender.Open && (atlasOpen || grace)) return;
            _builtAtlasOnce = false; _lastAtlasSig = 0;      // force a rebuild on reopen
            _atlasRender = worldOpen ? AtlasRender.OpenWithoutNodes : AtlasRender.Closed;
            return;                                          // (manual START/END grids persist)
        }
        _atlasGoodAt = DateTime.UtcNow;
        CheckAtlas(nodes);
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
}
