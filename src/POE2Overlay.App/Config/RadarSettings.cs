using POE2Overlay.Core.Game;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace POE2Overlay.App.Config;

/// <summary>
/// User-tweakable overlay settings, persisted as JSON next to the executable
/// (<c>config/radar_settings.json</c>). Defaults reproduce the original hardcoded behavior exactly,
/// so a missing/partial file changes nothing. Calibration is saved live as hotkeys adjust it.
/// </summary>
public sealed class RadarSettings
{
    /// <summary>Install a newer version when the program opens (<see cref="Updater"/>). Off = only tell about it.</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>The graphics card draws and shows the overlay by itself (Overlay/OverlaySurface.cs). Off = the older way, slower, for a PC where nothing shows. Read at the start.</summary>
    public bool GpuDrawing { get; set; } = true;
    /// <summary>Leave out what a game patch broke until the next version, instead of showing it wrong (RadarApp.Patch.cs).</summary>
    public bool HideWrongReadings { get; set; } = true;
    /// <summary>The key that saves a problem report (Diagnostics/BugReport.cs). F4; 0 = off.</summary>
    public int ReportHotkey { get; set; } = 0x73;

    // ── Feature flags. Every on/off feature is listed in Config/FeatureToggles.cs (dashboard Hotkeys tab +
    //    toggle hotkeys) — register any new bool there. (ShowPath / DrawAllLandmarkPaths: legacy, unwired.) ──
    public bool HideJunk { get; set; } = false;
    public bool ShowPath { get; set; } = false;
    public bool UseCuratedLandmarks { get; set; } = true;
    public bool MapBossLandmarks { get; set; } = true;
    public bool DrawAllLandmarkPaths { get; set; } = false;

    // ── Landmark clustering. A reusable tile (e.g. a "stairs up" wall piece) recurs in several
    //    disjoint spots — a multi-level dungeon has several stair-up/stair-down sections — so the
    //    scanner groups a tile path's cells into spatial clusters and emits one marker per cluster.
    //    This is the MAX GAP (in TILES; 1 tile ≈ 23 grid units) between cells still considered the
    //    same cluster: larger = merges nearby spots (fewer markers, less map spam), smaller = splits
    //    them (more markers). 0 disables bridging (only directly-touching tiles group). ──
    public int LandmarkClusterGap { get; set; } = 2;

    // ── Radar display toggles. ──
    public bool ShowMonsters { get; set; } = true;
    public bool ShowTerrain { get; set; } = true;
    // The player position blip at map-center. Default on (prior behavior); some prefer it off.
    public bool ShowPlayerBlip { get; set; } = true;
    // Map markers use the game's own icons (Overlay/GameIcons.cs); off = the drawn shapes of the display rules.
    public bool GameIcons { get; set; } = true;
    public float GameIconScale { get; set; } = 1f;
    /// <summary>Strength of everything drawn on the map (0.2 to 1): terrain, icons, dots, routes.</summary>
    public float MapOpacity { get; set; } = 0.85f;
    /// <summary>The terrain fades out around the player, where the fight is.</summary>
    public bool MapClearCenter { get; set; } = true;
    /// <summary>No map while a screen of the game is open (inventory, vendor, exchange, pause menu).</summary>
    public bool HideMapOnScreens { get; set; } = true;
    // One-time guards: the lighter map colors, and the Abyss coffer rule.
    public bool MapLookV1 { get; set; }
    public bool MapLookV3 { get; set; }   // the outline in the game's own color, thin and see-through
    public bool CofferRuleV1 { get; set; }
    // Text of a display rule next to a game icon (the drawn shapes always keep theirs).
    public bool ShowIconLabels { get; set; } = true;
    // Always mark alive hostile RARE and UNIQUE (boss) monsters on the map: one with no enabled display rule
    // still draws with the Monster·Rare / Monster·Unique icon style, and one restyled by a non-rarity rule
    // (e.g. a mechanic rule) gets a rarity-coloured ring (double ring for uniques) so it stays distinct.
    // An explicit Hide rule still wins. On by default.
    public bool AlwaysMarkRareUnique { get; set; } = true;
    // Remember hostile RARE / UNIQUE monsters seen this area: monsters only exist in the entity list inside
    // the network bubble, so their markers used to vanish once you walked away. With this on, each alive
    // rare/unique keeps a dimmed, outlined marker at its last-known position until it is seen dead, comes
    // back in range and is gone, or you change area. Same display rules as the live marker (Hide wins;
    // with no rule it needs AlwaysMarkRareUnique). On by default.
    public bool RememberRareUnique { get; set; } = true;
    // The same for the fixed mechanics (breach, Abyss, supply chest), strongboxes, shrines and rare/unique chests, which also show up
    // before the game switches them on (Core SeenMemory). On by default.
    public bool RememberFinds { get; set; } = true;

    // ── Overlay render/present rate (Hz). The overlay redraws + UpdateLayeredWindow-blits at this
    //    rate; lower = less CPU/GPU tax on the game (the blit cost is proportional to resolution).
    //    0 = AUTO: match the refresh rate of the monitor the game is on (re-detected ~1/s) — recommended,
    //    so fast screen-anchored elements (loot-value chips) track smoothly. Set a fixed number to cap it.
    //    The heavier entity/terrain walk stays fixed at ~30 Hz regardless. ──
    public int FpsCap { get; set; } = 0;

    // ── Navigation-menu widget: which screen corner it is pinned to.
    //    One of "TopLeft", "TopRight", "BottomLeft", "BottomRight". ──
    public string NavMenuCorner { get; set; } = "TopLeft";

    // ── Persistent auto-nav: substrings matched (case-insensitive Contains) against a navigation
    //    target's MatchKey (tile path / entity metadata). On every zone change, every target whose
    //    MatchKey matches ANY pattern is auto-selected (up to the 8-color cap), so entering a new
    //    zone auto-draws a path to e.g. the expedition encounter. Seeded with one example so the
    //    feature is visible out of the box; clear the list to disable. ──
    // Dir-qualified so it matches the real marker ("Expedition2/Expedition2Encounter") and not the
    // transient ".../Objects/Expedition2EncounterCrack" effects. (Plain "ExpeditionEncounter" matched
    // nothing — the live path is "Expedition2Encounter" with a digit.)
    public List<string> AutoNavPatterns { get; set; } = new(); // remnants are NOT auto-pathed: pick one with F6 (nearest)

    // ── Monster HP bars (world-space nameplates) by rarity.
    //    Defaults preserve prior behavior: Magic/Rare/Unique shown, Normal hidden. ──
    public bool HpBarNormal { get; set; } = false;
    public bool HpBarMagic { get; set; } = true;
    public bool HpBarRare { get; set; } = true;
    public bool HpBarUnique { get; set; } = true;

    // ── Projection calibration (PageUp/Down = scale, arrows = offset, Home = reset). ──
    public float ScaleMul { get; set; } = 1.0f;
    public float OffX { get; set; } = 0f;
    public float OffY { get; set; } = 0f;

    // Draw the overlay even when PoE2 isn't the foreground window (e.g. while tweaking the dashboard).
    // Default off (overlay hides when unfocused).
    public bool AlwaysShowOverlay { get; set; } = false;

    // Master "Overlay visible" switch: false hides every overlay drawing (radar, atlas, price chips, panels) —
    // only the on-screen toast still shows, so a toggle hotkey can confirm "Overlay visible: OFF". Default on.
    public bool OverlayEnabled { get; set; } = true;

    // Draw the A* guidance routes to the selected nav targets (on the map and on the ground). Default on —
    // the prior behavior (routes were always drawn once a target was selected). Replaces the never-wired ShowPath.
    public bool ShowNavPaths { get; set; } = true;

    // User-bound toggle hotkeys: each flips one FeatureToggles feature (by id) while PoE2 is focused. Edited in
    // the dashboard Hotkeys tab (POST /api/features). Empty by default; built-in F-keys can't be bound here.
    // Replaced wholesale on edit (never mutated in place) so the render thread can iterate it lock-free.
    public List<ToggleHotkey> ToggleHotkeys { get; set; } = new();

    // NOTE: the atlas canvas→screen projection has NO stored settings — it's derived live from the game
    // window height (UIscale = winH/1600 × live zoom) in RadarApp.AtlasProjection, so it's resolution-
    // correct everywhere with no calibration. (The old F10/F11 homography calibration + its AtlasScale/
    // Off/Shear/Pers/CalibZoom settings were removed; F10 now inspects the tile under the cursor.)

    // Atlas highlight rules: only nodes whose content tags include one of these are drawn in-game (the
    // point is to surface content the game hides by default). Set live from the dashboard Atlas tab.
    // Matched case-insensitively against each node's resolved content tags (e.g. "Breach", "Powerful Map Boss").
    public List<string> AtlasHighlightTags { get; set; } = new();
    // Tags with the off-screen ARROW enabled: when a matching map is outside render distance, an edge
    // arrow points toward it (for hunting high-value maps you can't zoom out to). Independent of tracking.
    public List<string> AtlasArrowTags { get; set; } = new();
    // Tags with NAV-TO enabled: a shortest-hop route line is drawn from the accessible frontier to each
    // matching map. Independent of Highlight (ring) and Arrow — you can route to a map without ringing it,
    // or ring without routing. This is the set the auto-router targets.
    public List<string> AtlasNavTags { get; set; } = new();
    // Per-rule ring colour (tag → "#RRGGBB"), so each highlighted map draws in its filter's category
    // colour in-game (Citadel gold, Boss red, …). Set from the dashboard alongside AtlasHighlightTags.
    public Dictionary<string, string> AtlasHighlightColors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Seeded-defaults guard: false until the atlas rules have been initialized once (either by seeding
    // the Citadel defaults when nodes are first read, or by any dashboard edit). Stops re-seeding.
    public bool AtlasRulesInitialized { get; set; }
    // Separate guard for the built-in "Map Targets" preset (#6). Distinct from AtlasRulesInitialized so the
    // preset seeds ONCE even on a config from before the preset existed (where RulesInitialized was already
    // true). The seed is ADDITIVE — it only adds the built-in target names/colours, never clears user rules.
    public bool AtlasTargetsSeeded { get; set; }
    // DEBUG: draw EVERY atlas node (overriding the highlight-only rule) — for offset/coverage diagnostics.
    // Off by default: normally only nodes matching AtlasHighlightTags (or manually selected) are drawn.
    public bool AtlasDrawAll { get; set; } = false;
    // Atlas routing: F10 over a tile sets it as the route destination; the overlay draws the shortest path
    // (through the node connection graph) from the player's current node to it. On by default.
    public bool AtlasShowRoute { get; set; } = true;
    // Auto-routing: draw a shortest-hop route from the player's CURRENT atlas node (or the accessible-now
    // frontier when the current node isn't known) to every tracked tile, with a hop-count chip per target.
    // This is the "auto-navigate to the key tiles I'm tracking" feature. On by default.
    public bool AtlasAutoRoute { get; set; } = true;
    // Suppress auto-routes longer than this many map hops (0 = no limit). Keeps the view readable when a
    // common content type (e.g. Breach) is tracked across the whole atlas.
    public int AtlasAutoRouteMaxHops { get; set; } = 0;
    // Draw a biome-coloured border around tracked map labels on the open Atlas (richer in-game info). On by default.
    public bool AtlasShowBiomeBorder { get; set; } = true;
    // Declutter filters (#3): suppress drawing rings/icons/routes on maps in these states. Completed maps
    // are hidden by default (you've run them); accessible-now maps stay visible. F10 route endpoints are
    // always drawn regardless. We already skip routing to completed maps.
    public bool AtlasHideCompleted { get; set; } = true;
    public bool AtlasHideAccessible { get; set; } = false;
    // On-node content icons (#5): draw the in-game content art (Breach/Boss/Essence/…) above tracked maps
    // and above FOGGED/off-screen maps the game isn't drawing icons for (never on already-visible nodes —
    // the game draws those itself). On by default. Size is the icon height in px before any scaling.
    public bool AtlasShowContentIcons { get; set; } = true;
    public float AtlasContentIconSize { get; set; } = 26f;
    // Fog labels: on every FOGGED atlas node (element local-visible bit off) draw a small text label with the
    // map display name (+ the content headline, if any) so un-revealed maps can be read. On by default.
    public bool AtlasShowFogLabels { get; set; } = true;
    // Island rumours: fogged atlas nodes whose EndgameMaps row carries an Expedition rumour (ocean islands) get
    // "Map · rumour" in teal. Off → those nodes fall back to the plain fog label. On by default.
    public bool AtlasShowRumours { get; set; } = true;
    // Boat -> islands: from each VISIBLE Expedition logbook boat on the atlas, draw a line to every UNREVEALED
    // island of its 16x16 grid block, labelled with the island's rumour. On by default.
    public bool AtlasShowBoatLinks { get; set; } = true;
    // Public PLAYER hideouts (0.5.5 supporter-pack beacon, content tag "Player Hideout"): ring + "Owner · Reward"
    // label (also on fogged nodes) + an off-screen arrow on every player hideout matching the reward filter.
    public bool AtlasShowPlayerHideouts { get; set; } = true;
    // Reward table: which rewards get marked, from what amount, and which are highlighted (gold, arrow, route).
    public List<POE2Overlay.Core.Game.HideoutRewardRule> AtlasHideoutRewards { get; set; } = POE2Overlay.Core.Game.HideoutRewards.Defaults();
    // A reward without a line in the table: marked (true, as before the table existed) or not.
    public bool AtlasHideoutOthers { get; set; } = true;
    // Older text filter, applied on top of the table while it is not blank (the panel only shows it then).
    // Comma-separated, case-insensitive substrings matched against the reward display text + reward id + owner
    // (e.g. "divine, exalted"). Empty = every player hideout.
    public string AtlasHideoutRewardFilter { get; set; } = "";
    // Player hideouts the user UNCHECKED in the dashboard table (key = owner "Name#1234", or "@x,y" when the
    // owner is unknown). Unchecked hideouts get no ring/label/arrow/route. A newly seen hideout is not in the
    // list ⇒ selected (when it matches the reward filter), so the checkboxes only narrow the filter.
    public List<string> AtlasHideoutUnselected { get; set; } = new();
    // Expedition island rumours the user UNCHECKED in the dashboard (exact text, case-insensitive): no island
    // rumour label and no boat -> island line/label for those islands.
    public List<string> AtlasRumourHidden { get; set; } = new();
    // Expedition island rumours the user ticked "arrow" for (exact text, case-insensitive): every UNREVEALED island
    // carrying one gets an on-screen ring + off-screen edge arrow labelled with the rumour. Empty by default (all
    // would be noise). A hidden rumour (AtlasRumourHidden) never gets an arrow.
    public List<string> AtlasRumourArrows { get; set; } = new();
    // One-time migration guard: plain map-name rules / colour-group entries that only exist as Expedition-area
    // islands were rewritten to "Island:<name>" (plain names now match normal maps only — see AtlasNav.Match).
    public bool AtlasIslandRulesMigrated { get; set; }
    // Atlas auto-routing: draw only the route to the NEAREST target (fewest hops) of each Nav rule instead of
    // one route per matching target. Off by default (route to every target, capped at 30).
    public bool AtlasNavNearestOnly { get; set; } = false;
    // Fog-label radius (map hops): fog labels / island rumours / fogged content-icon marks are only built for
    // fogged nodes within this many graph hops of an accessible node. 0 = unlimited (every fogged map).
    public int AtlasFogLabelRadius { get; set; } = 0;
    // Route chevron spacing (#4): gap between the directional arrowheads drawn along a route, as a multiple
    // of the chevron size (higher = more spread out). Mirrors the GameHelper2 Atlas plugin's RouteArrowSpacing.
    public float AtlasRouteArrowSpacing { get; set; } = 8f;
    // Map colour groups (#7): named sets of map display names → one ring/label colour, so a whole category
    // (Citadels, Halls, Uniques, Expedition) recolours together. Seeded with sensible defaults once
    // (AtlasGroupsSeeded). A node in a group draws in the group colour when it has no per-rule colour.
    public List<AtlasMapGroup> AtlasGroups { get; set; } = new();
    public bool AtlasGroupsSeeded { get; set; }

    // One-time guard: false until the default "Abyss Lightless (Void)" monster display rule has been
    // seeded into display_rules.json. Set true after seeding so a user who deletes the rule keeps it gone.
    public bool AbyssRuleSeeded { get; set; }

    // One-time guard: false until the curated icon glyphs have been applied to the stock display rules
    // (Skull/Crown/Chest/MapPin/…). The migration only retouches rules still on their OLD default shape,
    // so user customizations are preserved; set true afterward so it runs at most once.
    public bool IconDefaultsApplied { get; set; }
    // v2 guard: re-runs the icon migration with separator-insensitive name matching (the v1 pass missed the
    // rules whose names contain "·" due to a code-point mismatch) and the monster Magic/Rare glyphs.
    public bool IconDefaultsApplied2 { get; set; }
    // One-time guard: removes the stale legacy "watched" Diamond rules that duplicated (and shadowed) the
    // mechanic rules, gates Ritual/Breach/Essence to Object/Other so they can't tag league monsters, and
    // reskins the remaining navigation-POI diamonds. Set true afterward so it runs at most once.
    public bool RuleCleanupV1 { get; set; }
    // One-time guard: gives the non-monster mechanic/special rules a default in-game LABEL where they had
    // none (Strongbox/Essence/Shrine/Transition/chest rarities), so the marker shows text, not just an icon.
    public bool MechanicLabelsV1 { get; set; }
    // One-time guard: broadens the ground-item category set from the old {Uniques,Runes,Essences,Currency}
    // to the full high-value set, now that non-uniques actually price + draw.
    public bool GroundDefaultsV2 { get; set; }
    // One-time guard: bumps the monster Magic/Rare/Unique rule sizes — the detailed Fang/Claw/Skull glyphs
    // need ~1.5× the size the old flat shapes used to be legible at radar scale.
    public bool IconSizesV1 { get; set; }
    // One-time guard: folds the built-in tracked-tile rules (DisplayRules.BuiltInTileRules — currently the
    // WaygateDevice waygate) into existing display_rules.json configs. Additive; set true after seeding so a
    // user who deletes the rule keeps it gone. Fresh configs get them via DisplayRules.BuildDefault.
    public bool BuiltInTileRulesSeeded { get; set; }
    // One-time guard: turns off the automatic route of the stock waygate rule and names it "Temple entrance".
    public bool WaygateRuleV2 { get; set; }
    // One-time guard: the stock Shrine / Ritual / Breach / Essence rules match the mechanic's own path, not any name with that word.
    public bool ExactMechanicRulesV1 { get; set; }

    // ── HTTP API. ──
    public int ApiPort { get; set; } = 7777;

    // ── Per-item icon styling (shape / color / opacity / size) + metadata-matched "mechanic"
    //    overrides. Defaults reproduce the original hardcoded look exactly. ──
    public RadarStyles Styles { get; set; } = new();

    // ── Monster HP-bar geometry (the per-rarity ENABLE flags above stay the source of truth;
    //    this adds per-rarity sizing, border thickness, and border color). ──
    public HpBarSettings HpBars { get; set; } = new();

    // ── Walkable-terrain bitmap colors/transparency. Defaults reproduce the old hardcoded wash. ──
    public TerrainSettings Terrain { get; set; } = new();

    // ── Ground-item value overlay (unique drops): name + price over the loot icon, border if above value. ──
    public GroundItemSettings GroundItems { get; set; } = new();

    // ── Hover price: chip beside the game's item tooltip (inventory/stash/vendor); stacks show per-unit + total. ──
    public HoverPriceSettings HoverPrice { get; set; } = new();
    /// <summary>Price check of the item under the mouse, and the menu of saved searches (Tools/ToolsHub.cs).</summary>
    public PriceCheckSettings PriceCheck { get; set; } = new();
    public RegexMenuSettings RegexMenu { get; set; } = new();
    public MarketScoutSettings MarketScout { get; set; } = new();

    /// <summary>The automatic life flask and mana flask (RadarApp.Flask.cs). The only settings that let the program press a key in the game.</summary>
    public AutoFlaskSettings AutoFlask { get; set; } = new();
    public AutoManaFlaskSettings AutoManaFlask { get; set; } = new();

    // ── Runeshape-monolith reward overlay: value-coloured map icon + N badge + nearby reward panel. ──
    public MonolithSettings Monoliths { get; set; } = new();

    // ── Essence crystals (imprisoned rare + held essences): map label + rare highlight. ──
    public EssenceSettings Essences { get; set; } = new();

    // ── Grand Expedition route planner (explosive chain + rune propagation order). ──
    public ExpeditionPlannerSettings ExpeditionPlanner { get; set; } = new();
    // One-time guard: adds the 1.0 essence-crystal path ("MiscellaneousObjects/Monolith") to the Essence rule's Match.
    public bool EssenceRuleV1 { get; set; }
    /// <summary>One-time guard of <see cref="Migrate"/>: one blast circle instead of two.</summary>
    public bool OneBlastV1 { get; set; }
    // One-time guard: adds the breach's own path ("Brequel/BrequelInitiator") to the Breach rule's Match.
    public bool BreachRuleV1 { get; set; }
    // One-time guard: adds the "Breach Defence" rule ("Brequel/BrequelStabiliser") after the Breach one.
    public bool BreachDefenceRuleV1 { get; set; }
    // One-time guard: adds the Abyss pit rule ("Abyss/AbyssFinalNode") after the Breach one.
    public bool AbyssRuleV1 { get; set; }
    // One-time guard: inserts the 1.0 league "Supplies" chest rule (Metadata/Chests/Conquerors/SuppliesChest*, unopened) at the top.
    public bool SuppliesRuleV1 { get; set; }

    // ── Currency Exchange (Kalguur market) order-book depth overlay: top-right panel with the best
    //    offered/wanted ratios + depth. Mirrors the GroundItems/Monoliths settings pattern. ──
    public CurrencyExchangeSettings CurrencyExchange { get; set; } = new();

    // ── Temple Console guide (Incursion 2): where each room card goes, drawn while the console is open. ──
    public TempleSettings Temple { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Config file path: a "config" directory next to the executable.</summary>
    internal static string ConfigDirectory { get; } =
        Environment.GetEnvironmentVariable("POE2OVERLAY_CONFIG_DIR") is { Length: > 0 } path && Path.IsPathFullyQualified(path)
            ? path
            : Path.Combine(AppContext.BaseDirectory, "config");
    public static string FilePath { get; } = Path.Combine(ConfigDirectory, "radar_settings.json");

    /// <summary>
    /// Load settings from disk. Returns defaults if the file is missing (and writes a default file),
    /// and is tolerant of partial/missing keys. Never throws on IO/parse errors — logs and falls back.
    /// </summary>
    public static RadarSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                var fresh = new RadarSettings();
                fresh.Save();
                return fresh;
            }

            var json = File.ReadAllText(FilePath);
            var loaded = JsonSerializer.Deserialize<RadarSettings>(json, Json) ?? new RadarSettings();
            loaded.ToggleHotkeys ??= new();  loaded.AutoFlask ??= new();  loaded.AutoManaFlask ??= new();
            loaded.ToggleHotkeys.RemoveAll(h => h is null || FeatureToggles.TryGet(h.FeatureId) is null || h.Vk <= 0);
            // Existing configs are loaded verbatim (never re-seeded from defaults), so repair stale
            // patterns shipped by older builds in place, then persist the upgrade.
            if (loaded.Migrate())
            {
                loaded.Save();
                Console.WriteLine("Settings: migrated stale mechanic rules (Expedition/Strongbox category gating).");
            }
            return loaded;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Settings load failed ({ex.Message}); using defaults.");
            return new RadarSettings();
        }
    }

    /// <summary>
    /// One-time, idempotent repair of mechanic rules from older builds (loaded verbatim, so they'd
    /// otherwise keep the bug forever). Both fixes address ungated rules that tagged a mechanic's
    /// spawned monsters, not just the object:
    /// <list type="bullet">
    /// <item>Expedition: bare "Expedition" / dead "ExpeditionEncounter" → precise, Other-gated
    ///   "Expedition2/Expedition2Encounter".</item>
    /// <item>Strongbox: add a Chest category gate (the box's Vaal guards carry "...Strongbox").</item>
    /// </list>
    /// Returns true if anything changed.
    /// </summary>
    public bool Migrate()
    {
        const string precise = "Expedition2/Expedition2Encounter";
        static bool IsStaleExp(string p) =>
            string.Equals(p, "Expedition", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p, "ExpeditionEncounter", StringComparison.OrdinalIgnoreCase);

        var changed = false;

        // One-time: the blast of the next explosive only. Two overlapping circles (the old default) hid which one to do.
        if (!OneBlastV1) { if (ExpeditionPlanner?.NextCircles == 2) ExpeditionPlanner.NextCircles = 1; OneBlastV1 = changed = true; }

        static bool IsBroadStrongbox(string p) => string.Equals(p, "Strongbox", StringComparison.OrdinalIgnoreCase);

        if (Styles?.Mechanics is { } mechanics)
            foreach (var m in mechanics)
            {
                if (m.Match is null) continue;
                // Expedition: drop the stale/over-broad keys → the precise key + an Other category gate
                // (so it can't hijack the Monster-category expedition mobs).
                if (m.Match.RemoveAll(IsStaleExp) > 0)
                {
                    if (!m.Match.Exists(p => string.Equals(p, precise, StringComparison.OrdinalIgnoreCase)))
                        m.Match.Add(precise);
                    m.Categories ??= new List<string>();
                    if (m.Categories.Count == 0) m.Categories.Add("Other");
                    changed = true;
                }
                // Strongbox: the default's bare "Strongbox" term over-matched twice — the box's spawned
                // Vaal guards (…Strongbox monsters) and ordinary area chests named "...Strongbox". Drop
                // it down to the "StrongBoxes" directory term and gate to Chest (the box is a /Chests/
                // entity). Triggers whenever the broad term is still present, regardless of category.
                else if (m.Match.Exists(IsBroadStrongbox))
                {
                    m.Match.RemoveAll(IsBroadStrongbox);
                    if (!m.Match.Exists(p => string.Equals(p, "StrongBoxes", StringComparison.OrdinalIgnoreCase)))
                        m.Match.Add("StrongBoxes");
                    m.Categories ??= new List<string>();
                    if (m.Categories.Count == 0) m.Categories.Add("Chest");
                    changed = true;
                }
            }

        // Auto-nav: the seeded "ExpeditionEncounter" matched nothing (digit in the real path).
        if (AutoNavPatterns is not null)
            for (var i = 0; i < AutoNavPatterns.Count; i++)
                if (IsStaleExp(AutoNavPatterns[i])) { AutoNavPatterns[i] = precise; changed = true; }

        if (Temple.Atziri is { } atziri)
        {
            if (atziri) Temple.Goal = nameof(TempleGoal.Atziri);
            Temple.Atziri = null; changed = true;
        }
        return changed;
    }

    /// <summary>Persist current settings to disk. Never throws on IO error — logs and continues.</summary>
    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Settings save failed: {ex.Message}");
        }
    }
}

/// <summary>
/// A named Atlas colour group (#7): a set of map display names that all draw in one ring/label colour,
/// so a whole category (Citadels, Halls, Uniques, Expedition) recolours together. Adopted from the
/// GameHelper2 Atlas plugin's Map Styles. <see cref="Color"/> is <c>#RRGGBB</c>.
/// </summary>
public sealed class AtlasMapGroup
{
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#e0b341";
    public List<string> Maps { get; set; } = new();
}

/// <summary>
/// A single drawable radar icon: shape, RGB color, opacity, pixel size, and an enable toggle.
/// <see cref="Shape"/> is one of Circle/Triangle/Star/Diamond/Plus/Square (anything else falls back
/// to Circle when rendered); <see cref="Color"/> is <c>#RRGGBB</c>; <see cref="Opacity"/> is 0..1.
/// </summary>
public sealed class IconStyle
{
    public bool Enabled { get; set; } = true;
    public string Shape { get; set; } = "Circle";
    public string Color { get; set; } = "#FFFFFF";
    public float Opacity { get; set; } = 1.0f;
    public float Size { get; set; } = 3.0f;

    public IconStyle() { }
    public IconStyle(string shape, string color, float opacity, float size)
    {
        Shape = shape; Color = color; Opacity = opacity; Size = size;
    }
}

/// <summary>
/// A user-defined "mechanic" highlight: when an entity's metadata contains ANY of <see cref="Match"/>
/// (case-insensitive) AND its category is in <see cref="Categories"/> (if any are listed), it draws
/// this icon instead of its generic category dot — so e.g. an Expedition marker or a Strongbox stands
/// out. The first enabled matching rule wins.
/// </summary>
public sealed class MechanicStyle
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    public List<string> Match { get; set; } = new();
    /// <summary>Entity-category gate by <c>Poe2Live.EntityCategory</c> name (e.g. "Monster", "Chest",
    /// "Other"). A rule applies only to these categories; empty = all categories. This stops a broad
    /// match term (e.g. "Expedition") from hijacking the wrong entities — the league POI marker
    /// (category Other) vs. the monsters that spawn during the event (category Monster).</summary>
    public List<string> Categories { get; set; } = new();
    public string Shape { get; set; } = "Star";
    public string Color { get; set; } = "#FFFFFF";
    public float Opacity { get; set; } = 1.0f;
    public float Size { get; set; } = 6.0f;
}

/// <summary>
/// Monster HP-bar geometry. Width, border thickness, and border color are per-rarity; height + X/Y
/// offset are shared. The per-rarity enable flags live on <see cref="RadarSettings"/>
/// (HpBarNormal/Magic/Rare/Unique). The bar *fill* color is taken from the matching monster icon
/// color (so "rare = gold" stays one setting); the border is configured independently below. Border
/// defaults reproduce the old weight-by-rarity cue (Normal undecorated, Magic 1px, Rare/Unique 2px)
/// with borders tinted to match each rarity's icon color.
/// </summary>
public sealed class HpBarSettings
{
    public float Height { get; set; } = 5f;
    public float OffsetX { get; set; } = 0f;
    public float OffsetY { get; set; } = -30f; // px relative to the mob's screen position (neg = up)
    public float WidthNormal { get; set; } = 30f;
    public float WidthMagic { get; set; } = 38f;
    public float WidthRare { get; set; } = 50f;
    public float WidthUnique { get; set; } = 64f;
    // Border thickness in px (0 = no border).
    public float BorderNormal { get; set; } = 0f;
    public float BorderMagic { get; set; } = 1f;
    public float BorderRare { get; set; } = 2f;
    public float BorderUnique { get; set; } = 2f;
    // Border color (#RRGGBB); defaults mirror the per-rarity monster icon colors.
    public string BorderColorNormal { get; set; } = "#FF3333";
    public string BorderColorMagic { get; set; } = "#73A6FF";
    public string BorderColorRare { get; set; } = "#FFD926";
    public string BorderColorUnique { get; set; } = "#FF7300";
}

/// <summary>
/// Walkable-terrain bitmap styling: the interior "wash" over walkable cells and the brighter
/// outline drawn on walkable cells bordering a wall/edge. Color is <c>#RRGGBB</c>; opacity is 0..1
/// (baked into the per-pixel alpha). The defaults are light on
/// purpose: the game has to be seen through the map. The per-area terrain bitmap
/// is rebuilt when any of these change.
/// </summary>
public sealed class TerrainSettings
{
    public string InteriorColor { get; set; } = "#506482";
    public float InteriorOpacity { get; set; } = 0.03f;
    public string EdgeColor { get; set; } = "#9898CC";      // the game's own outline, measured on screen
    public float EdgeOpacity { get; set; } = 0.55f;

    /// <summary>One-time: whoever never touched the old look (0.118 / #3CDCFF at 0.706, too heavy to see the game through) gets the new one.</summary>
    public void LightenIfStock()
    {
        var light = new TerrainSettings();
        if (InteriorColor.Equals("#506482", StringComparison.OrdinalIgnoreCase) && MathF.Abs(InteriorOpacity - 0.118f) < 0.002f) InteriorOpacity = light.InteriorOpacity;
        if (EdgeColor.Equals("#3CDCFF", StringComparison.OrdinalIgnoreCase) && MathF.Abs(EdgeOpacity - 0.706f) < 0.002f) (EdgeColor, EdgeOpacity) = (light.EdgeColor, light.EdgeOpacity);
    }

    /// <summary>One-time: an untouched outline (light blue at 0.62, or 0.95 for a short while) takes the look of the game's own.</summary>
    public void LikeTheGameIfStock()
    {
        var now = new TerrainSettings();
        if (EdgeColor.Equals("#BEE6F5", StringComparison.OrdinalIgnoreCase) && (MathF.Abs(EdgeOpacity - 0.62f) < 0.002f || MathF.Abs(EdgeOpacity - 0.95f) < 0.002f)) (EdgeColor, EdgeOpacity) = (now.EdgeColor, now.EdgeOpacity);
    }
}

/// <summary>
/// Ground-item value overlay: draws a dropped UNIQUE's resolved name + Exalted price over its in-world
/// loot icon (so unidentified uniques reveal what they are), with a border when the value clears
/// <see cref="HighlightMinEx"/>. Prices come from the PriceBook (poe.ninja). <see cref="League"/> blank =
/// auto-detect the current league; set it to override. <see cref="MinQuantity"/> filters low-volume
/// mislistings out of the overlay.
/// </summary>
public sealed class MonolithSettings
{
    public bool Enabled { get; set; } = true;
    // Value tiers (best offered reward, Exalted): green ≥ HighlightMinEx, yellow from 0.6×, neutral below.
    public double HighlightMinEx { get; set; } = 30.0;
    public double MinRewardEx { get; set; } = 1.0;       // hide reward rows below this (panel + dashboard)
    // Whole-structure value gate (Exalted): hide the monolith ENTIRELY — map icon, reward panel/label, AND
    // auto-navigation — when its best offered reward is below this. 0 = show & auto-path every monolith
    // (default; preserves prior behavior). Set e.g. 10 to only surface/auto-route to high-value ones.
    public double MinValueEx { get; set; } = 0.0;
    public bool HideCollected { get; set; } = true;      // hide monoliths whose reward was already claimed
    public bool ShowPanel { get; set; } = true;          // the in-overlay nearby-monolith reward panel
    public bool PanelCollapsed { get; set; } = false;    // panel shrunk to its title bar (click the header to toggle)
    public bool ShowMapLabel { get; set; } = true;       // draw the value + top-reward label at the icon
    public float PanelMaxDistance { get; set; } = 0f;    // 0 = every monolith in the area; else only within N grid
    // Price LEVEL-20 Kalguran gem rewards (no poe.ninja market) via the official trade API — a throttled,
    // cached background lookup (TradeGemPricer), only for gems offered by monoliths in the current area.
    public bool TradeGemPrices { get; set; } = true;
}

/// <summary>Grand Expedition route planner (v2): plans where to put the remaining explosives so the chain activates the
/// remnants in a good rune-propagation order and unearths as much WEIGHTED target value (chests by type, relics, markers)
/// as possible, with little blast overlap, on walkable ground. Distances are GRID units.
/// Base range/radius of a Grand Expedition were measured live (1.0): ≈107 between consecutive explosives, ≈33 blast radius (it may include Atlas
/// passives). The expedition inside a map has its own, smaller ones (<see cref="MapRange"/>, <see cref="MapRadius"/>).
/// Effective range = <see cref="BaseRange"/> × (1 + (map-mod % + <see cref="ExtraRangePct"/>)/100); same for the radius.
/// Once explosives are being placed the plan is FROZEN (<see cref="FreezeRoute"/>): each new explosive is matched to the
/// nearest planned point within <see cref="MatchTolerance"/>; it re-plans only on a deviation, a material input change
/// (remnants, chests/relics, range/radius/budget, these settings, terrain), an area change, or on request
/// (<see cref="RequestReplan"/>, the "Expedition planner: replan now" action hotkey).</summary>
public sealed class ExpeditionPlannerSettings
{
    public bool Enabled { get; set; } = true;            // only does work in an area with an ExpeditionDetonator
    public bool ShowPanel { get; set; } = true;          // screen-space order/totals panel
    public bool ShowChests { get; set; } = true;         // reward chests as type-coloured dots on the map (rare currency = bigger icon)
    public bool PanelFullList { get; set; } = false;     // overlay panel shows the full list (off = top line + remnants needing action)
    public bool ShowOnGround { get; set; } = true;       // large map closed: route line + next point + rare chests on the ground
    // Whether the player wants to spend Liquid Verisium (it costs a few chaos each): off = no reroll is ever suggested there.
    public bool RerollInGrand { get; set; } = true;
    public bool RerollInMaps { get; set; } = true;
    public bool SpendsVerisium(bool grand) => grand ? RerollInGrand : RerollInMaps;
    public bool HideAfterDetonation { get; set; } = true; // auto "Detonated" phase hides everything planner-related
    public int NextCircles { get; set; } = 1;            // blast circles drawn on the next N planned explosives
    public float DetailMaxDist { get; set; } = 80f;      // grid: the nearest remnant within this shows its full details
    // Remnant decision tag (see RadarApp.ExpReadRemnant): ⚠ "choose" when the best offered reward is worth ≥ this % more
    // than the current one; ↻ "reroll" (expected-value rule) when not fixed, ≥ RerollMinHoles holes, no
    // propagated/anchor/recipe rune of tier ≥ RerollKeepTier (4 = S, 5 = SS) and the best reward < RerollCostMultiple ×
    // the Liquid Verisium price (live poe.ninja, else FallbackVerisiumEx) — 2 × 20 ex = 40 ex; on a map with the
    // "Remnants have at least N Rune slots" mod (Fubgun: reroll aggressively there) RerollAggressiveCostMultiple. Soft
    // sanity cap per map: RerollMaxPerMap (aggressive: RerollMaxPerMapAggressive; 99 = unlimited), counting remnants
    // already rerolled (fixed); the cheapest candidates in the plan get it first.
    public float ChangeMinGainPct { get; set; } = 15f;
    public float RerollCostMultiple { get; set; } = 2f;
    public float RerollAggressiveCostMultiple { get; set; } = 8f;
    public int RerollMaxPerMap { get; set; } = 4;
    public int RerollMaxPerMapAggressive { get; set; } = 99;
    public float FallbackVerisiumEx { get; set; } = 20f;   // Liquid Verisium price when poe.ninja doesn't list it
    public float FallbackExPerDiv { get; set; } = 355f;    // Exalted per Divine when the price book isn't loaded
    public int RerollMinHoles { get; set; } = 5;
    public int RerollKeepTier { get; set; } = 4;
    // Remnant value in the planner objective: weight units per divine of the remnant's best offered reward (target
    // weights: marker 1, rare-currency chest 10) — 20 = a 1-div remnant outweighs two rare-currency chests.
    public float RemnantWeightPerDiv { get; set; } = 20f;
    // A remnant whose best reward is worth ≥ this many divines is a PRIORITY: never dropped for budget while a cheaper
    // remnant can go, never traded for chests, and flagged "⚠ off route" when the plan doesn't cover it.
    public float HighValueDiv { get; set; } = 1f;
    // While placing (route frozen) a NEW chest appearing re-plans only when its weight is ≥ this (6 = Unique, 10 = rare currency).
    public float ReplanChestMinWeight { get; set; } = 6f;
    public bool AutoMapMods { get; set; } = true;        // parse "% increased Explosive Placement Range / Radius" from the map-mod UI
    public bool FreezeRoute { get; set; } = true;        // keep the plan stable while placing (off = v1: re-plan on every input change)
    public bool UseTerrain { get; set; } = true;         // walkable placement + fuse-path rules from the terrain grid
    public float BaseRange { get; set; } = 107f;
    public float BaseRadius { get; set; } = 33f;
    // The expedition inside a map, without Atlas passives (live 2026-12-24: the game's own blast ring measured on a screenshot, and accepted steps).
    public float MapRange { get; set; } = 90f;           // grows when the game accepts a longer step
    public float MapRadius { get; set; } = 26f;
    public float ExtraRangePct { get; set; } = 0f;       // added on top of the parsed map mods (logbook/atlas sources)
    public float ExtraRadiusPct { get; set; } = 0f;
    public int DefaultExplosives { get; set; } = 15;     // Grand Expedition: assumed until the game shows the count
    public int MapExplosives { get; set; } = 5;          // the expedition inside a map: same, and replaced by the last count seen in one
    public float TierWeight { get; set; } = 0.15f;       // explosives-equivalent penalty per (tier × chain position)
    public float MatchTolerance { get; set; } = 30f;     // grid units: a placed explosive this close to a planned point "follows the plan"
    public float OverlapPenalty { get; set; } = 1f;      // weight units lost per fully-overlapped blast circle (0 = ignore overlap)
    public ExpeditionTargetWeights Weights { get; set; } = new();

    private static int _replanRequests;
    /// <summary>Monotonic count of user re-plan requests (action hotkey / dashboard). Static + not serialized, so a
    /// settings replace from the dashboard never fakes a request.</summary>
    public static int ReplanRequests => Volatile.Read(ref _replanRequests);
    public static void RequestReplan() => Interlocked.Increment(ref _replanRequests);

    private static volatile bool _detailHeld;
    /// <summary>The "show remnant details" HOLD key is down (set every poll by RadarApp.HandleToggleHotkeys; static, not
    /// serialized). While held every remnant shows its full details instead of only the nearest one.</summary>
    public static bool DetailHeld { get => _detailHeld; set => _detailHeld = value; }
}

/// <summary>Planner weights of the unearth targets. Chest types come from the chest marker's MinimapIcons.dat id
/// (RewardChest*, ✓ live 2026-12-19); an unknown RewardChest* id uses <see cref="Generic"/>.</summary>
public sealed class ExpeditionTargetWeights
{
    public float CurrencyRare { get; set; } = 10f;   // RewardChestCurrencyRare
    public float Unique { get; set; } = 6f;          // RewardChestUnique
    public float Runes { get; set; } = 4f;           // RewardChestRunes
    public float Maps { get; set; } = 4f;            // RewardChestMaps
    public float Currency { get; set; } = 2f;        // RewardChestCurrency
    public float Generic { get; set; } = 1.5f;       // RewardChestGeneric (+ unknown RewardChest*)
    public float Marker { get; set; } = 1f;          // ordinary ExpeditionMarker (no icon row)
    public float Relic { get; set; } = 2f;           // ExpeditionRelic
}

/// <summary>Essence crystals (rare monster imprisoned in an essence monolith): map label with the held essences +
/// value, and a ring on the imprisoned rare.</summary>
public sealed class EssenceSettings
{
    public bool Enabled { get; set; } = true;
    public bool HighlightRare { get; set; } = true;      // ring the imprisoned rare next to the crystal
    public double HighlightMinEx { get; set; } = 10.0;   // total value (Exalted) at/above which the marker turns green
}

/// <summary>
/// Currency Exchange (Kalguur market) order-book overlay: when the exchange panel is open, draws a
/// top-right depth panel listing the best offered + wanted ratios and stock. <see cref="MaxRows"/> caps
/// how many ladder rows each side shows. Mirrors <see cref="GroundItemSettings"/>/<see cref="MonolithSettings"/>.
/// </summary>
public sealed class CurrencyExchangeSettings
{
    public bool Enabled { get; set; } = true;
    public int MaxRows { get; set; } = 8;        // how many ladder rows to draw per side
    public bool Collapsed { get; set; } = false; // card shrunk to a small "expand" tab (click to toggle)
}

/// <summary>Guide for Atziri's Temple, shown while the Temple Console is open (<c>TemplePlanner</c>).</summary>
public sealed class TempleSettings
{
    public bool Enabled { get; set; } = true;
    public bool ShowPanel { get; set; } = true;   // the text panel; off = only the arrows
    public string Goal { get; set; } = nameof(TempleGoal.Currency);   // a TempleGoal name
    /// <summary>Before the goal had three choices (2026-12-23): read once by Migrate, never written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Atziri { get; set; }
    [JsonIgnore] public TempleGoal Aim => Enum.TryParse<TempleGoal>(Goal, out var g) && Enum.IsDefined(g) ? g : TempleGoal.Currency;
    public bool FullTree { get; set; } = false;   // every Temple point of the Atlas tree taken: rooms reach IV and fall less
}

public sealed class GroundItemSettings
{
    public bool Enabled { get; set; } = true;
    public double HighlightMinEx { get; set; } = 10.0;   // border/emphasis when value ≥ this many Exalted
    // Per-bucket value FLOORS (Exalted): a drop is labelled only if its value clears the floor for its
    // bucket. Uniques / Currency / everything-else are tuned separately because their value scales differ.
    public double UniqueMinEx { get; set; } = 5.0;       // uniques floor
    public double CurrencyMinEx { get; set; } = 1.0;     // currency floor
    public double OtherMinEx { get; set; } = 1.0;        // floor for everything else (runes/essences/fragments/…)
    // SHARED pricing-confidence threshold (ground overlay + hover): a price backed by a positive-but-lower
    // listing count is FLAGGED with a "?" suffix rather than hidden, so a possible mislisting still shows but
    // reads as uncertain. A reported volume of 0 = "no volume data" (many legit fungibles), never flagged.
    public int MinQuantity { get; set; } = 2;
    public string League { get; set; } = "";             // SHARED price league (ground + hover); blank = auto-detect current league
    // Draw the value chip ON the game's own loot tag (game-computed rect → no projection, no jitter) for
    // everything the game already names (currency/runes/essences/fragments/identified uniques), matched by
    // the tag's text. UNIDENTIFIED uniques (name hidden by the game) always use the world-projected reveal.
    // When false, every priced drop uses the older world-projected chip (the pre-tag behavior).
    public bool AnchorValuesToTags { get; set; } = true;
    // The other way round: nothing next to a drop until the mouse is on it. Hovering is explicit intent (like HoverPriceSettings), so the
    // value floors and the category list don't apply then: whatever has a price shows it.
    public bool OnlyOnHover { get; set; } = false;
    // Value chips on the rune-crafting (runeforge) reward rows / the Ritual tribute-shop tiles. Both also need
    // Enabled (the shared pricing switch). On by default (prior behavior).
    public bool ShowRuneforge { get; set; } = true;
    public bool ShowRitual { get; set; } = true;
    public bool RitualGuide { get; set; } = true;   // take, defer, reroll or give to the king, while the Favours window is open
    // Which item-value category GROUPS get a ground label (see RadarApp.CategoryGroup). Default: uniques +
    // the high-value stackables. Empty list ⇒ nothing shows.
    public List<string> Categories { get; set; } = new()
    {
        "Uniques", "Currency", "Runes", "SoulCores", "Essences", "Fragments",
        "UncutGems", "Delirium", "Tablets", "Idols", "Abyss", "Ritual",
    };
}

/// <summary>The price check window (<c>Tools/ToolsHub.cs</c>): the key reads the item under the mouse from memory and searches the trade site.</summary>
public sealed class PriceCheckSettings
{
    public bool Enabled { get; set; } = true;
    public int Hotkey { get; set; } = 0x71;                  // F2; 0 = off
    public string Listing { get; set; } = "available";       // which listings count: a status of the trade site
    public string AccountName { get; set; } = "";            // "Account#1234": the player's own listings are left out
    public double Scale { get; set; } = 1.0;                 // size of the price and regex windows (1 = made for the game's height)
}

/// <summary>The market scout (<c>Tools/MarketScout.cs</c>): repeats the player's searches on the trade site and tells what shows up under the maximum price.
/// Without searches it does nothing. The list itself lives in <c>scout.json</c>.</summary>
public sealed class MarketScoutSettings
{
    public bool Enabled { get; set; } = true;
    public bool ShowBox { get; set; } = true;                // the box on the left of the game
    public bool Sound { get; set; } = true;
    public int Volume { get; set; } = 50;                    // percent
}

/// <summary>The automatic life flask: presses the game's own key for it below <see cref="LifeBelow"/> percent of life. Off until the player turns it on.</summary>
public sealed class AutoFlaskSettings
{
    public bool Enabled { get; set; }
    public float LifeBelow { get; set; } = 65f;              // percent of the life that is not reserved
    /// <summary>Not a setting: the key found in the game's own file (RadarApp.UpdateFlaskKey), here so that the overlay's keys stay off it.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int Key { get; set; } = 0x31;
    public bool WithController { get; set; }                 // the game shows its keyboard screens for a moment with each press, so the player decides
}

/// <summary>The automatic mana flask: the same for mana, below <see cref="ManaBelow"/> percent. Off until the player turns it on.</summary>
public sealed class AutoManaFlaskSettings
{
    public bool Enabled { get; set; }
    public float ManaBelow { get; set; } = 35f;              // percent of the mana that is not reserved
    /// <summary>Not a setting, as in <see cref="AutoFlaskSettings.Key"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int Key { get; set; } = 0x32;
    public bool WithController { get; set; }
}

/// <summary>The menu of saved stash searches. Picking one only copies it: the player pastes it in the game.</summary>
public sealed class RegexMenuSettings
{
    public bool Enabled { get; set; } = true;
    public int Hotkey { get; set; } = 0x75;                  // F6; 0 = off
}

/// <summary>Hover price chip: while you hover an item in ANY item UI (inventory / stash / vendor / reward),
/// draw a small price chip beside the game's tooltip. Uniques price by 2D art (works on unidentified ones —
/// the game hides the name); everything else by base name. Stacks show per-unit AND stack total. Unlike the
/// ground overlay this ignores value floors/category toggles — hovering is explicit intent, so any priced
/// item shows.</summary>
public sealed class HoverPriceSettings
{
    public bool Enabled { get; set; } = true;
    public double HighlightMinEx { get; set; } = 10.0;   // emphasize the chip when the (stack) value ≥ this many Exalted
    // Display unit for EVERY price chip (hover, loot tags, ground labels, ritual, runeforge): "Auto" (div when
    // ≥ 1 div, else ex — the original behaviour), "AutoChaos" (same over chaos), "Exalted", "Chaos" or "Divine". Cycled in-game by UnitHotkey.
    public string PriceUnit { get; set; } = "Auto";
    // Virtual-key code that cycles PriceUnit while PoE2 is focused. 0x7A = F11; 0 = off.
    public int UnitHotkey { get; set; } = 0x7A;
    // Hide the hover chip while hovering a Ritual tribute-shop tile that already shows its own value chip.
    public bool SuppressOnRitualTiles { get; set; } = true;
}

/// <summary>
/// The full radar icon style table. Every default mirrors the formerly hardcoded values in
/// <c>OverlayRenderer</c>, so a missing/partial config renders identically to before.
/// </summary>
public sealed class RadarStyles
{
    // Monster dots by rarity.
    public IconStyle MonsterNormal { get; set; } = new("Circle",   "#FF3333", 0.95f, 2.6f);
    public IconStyle MonsterMagic  { get; set; } = new("Fang",     "#73A6FF", 0.97f, 5.5f);
    public IconStyle MonsterRare   { get; set; } = new("Claw",     "#FFD926", 1.00f, 7.5f);
    public IconStyle MonsterUnique { get; set; } = new("Skull",    "#FF7300", 1.00f, 8.0f);

    // Other entity categories.
    public IconStyle Player        { get; set; } = new("Person",  "#4DF2FF", 1.00f, 3.4f);
    public IconStyle Npc           { get; set; } = new("Chat",    "#FFD933", 0.95f, 4.2f);
    public IconStyle ChestRare     { get; set; } = new("Chest",   "#FFD926", 0.95f, 5.0f);
    public IconStyle ChestUnique   { get; set; } = new("Crown",   "#FF7300", 0.95f, 5.5f);
    public IconStyle Transition    { get; set; } = new("Stairs",  "#66FF99", 0.95f, 5.0f);
    public IconStyle Poi           { get; set; } = new("MapPin",  "#8CBFFF", 0.80f, 3.6f);

    // Tile landmarks (shape marker + text label at the group centroid).
    public IconStyle Landmark      { get; set; } = new("Diamond", "#F259F2", 1.00f, 5.0f);

    // Metadata-matched overrides (first enabled match wins). Seeded with common PoE2 mechanics.
    public List<MechanicStyle> Mechanics { get; set; } = new()
    {
        // Match the actual league POI marker ONLY. The old bare "Expedition" substring (with an empty
        // category gate) hijacked EVERY entity carrying "Expedition" in its path — the combat mobs
        // (".../...CrabExpedition", category Monster) and the transient detonation effects
        // (".../Objects/Expedition2EncounterCrack", category Other) all got the marker icon. The
        // dir-qualified key hits only "Expedition2/Expedition2Encounter" (NOT the "/Objects/...Crack"
        // path), and the Other gate keeps it off the monsters. ("ExpeditionEncounter" was also dead —
        // the real path is "Expedition2Encounter" with a digit, so that key matched nothing.)
        new() { Name = "Expedition", Match = new() { "Expedition2/Expedition2Encounter" }, Categories = new() { "Other" }, Shape = "Flag", Color = "#26E6D9", Opacity = 0f, Size = 7f }, // invisible: the monolith ring marks remnants; rule kept so they stay F6-pickable
        // Ritual/Breach/Essence are gated to the mechanic MARKER (Object/Other) so the bare substring can't
        // hijack the league's combat monsters (e.g. "Metadata/Monsters/LeagueRitual/…", "…LeagueBreach/…").
        new() { Name = "Ritual",     Match = new() { "Leagues/Ritual/" }, Categories = new() { "Object", "Other" },  Shape = "Star",     Color = "#FF3355", Opacity = 1f, Size = 7f },
        new() { Name = "Breach",     Match = new() { "Brequel/BrequelInitiator" }, Categories = new() { "Object", "Other" },  Shape = "Portal",   Color = "#A64DFF", Opacity = 1f, Size = 7f },
        new() { Name = "Abyss",      Match = new() { "Abyss/AbyssFinalNode" }, Categories = new() { "Object", "Other" }, Shape = "Diamond", Color = "#9BE22D", Opacity = 1f, Size = 7f },
        new() { Name = "Abyss coffer", Match = new() { "Chests/Abyss/" }, Categories = new() { "Chest" }, Shape = "Chest", Color = "#9BE22D", Opacity = 1f, Size = 7f },
        // Match the league-strongbox DIRECTORY only ("Metadata/Chests/StrongBoxes/…") and gate to
        // Chest. The bare "Strongbox" term was too broad twice over: it tagged the box's spawned Vaal
        // guards (…Strongbox monsters — now excluded by the Chest gate) AND ordinary area chests that
        // merely carry "Strongbox" in their name (e.g. Chests/KedgeBayChests/KedgeBayChestStrongbox).
        // "StrongBoxes" hits the real boxes (BasicStrongboxLow lives under it) but not those.
        new() { Name = "Strongbox",  Match = new() { "StrongBoxes" }, Categories = new() { "Chest" }, Shape = "Chest", Color = "#FFB300", Opacity = 1f, Size = 6f },
        new() { Name = "Essence",    Match = new() { "MiscellaneousObjects/Monolith" }, Categories = new() { "Object", "Other" }, Shape = "Flask",    Color = "#33E0FF", Opacity = 1f, Size = 7f },
        // Match the real shrine namespace ONLY (Metadata/Shrines/Shrine_Trigger). A bare "Shrine" substring
        // false-positives on terrain cosmetics/spawners (GoblinShrineCosmetic, GoblinShrineSpawnerLeap) and
        // the ShrineFireDaemon effect carrier — none of which are the clickable shrine mechanic.
        new() { Name = "Shrine",     Match = new() { "Metadata/Shrines/" },                  Shape = "Star",     Color = "#7DFF7D", Opacity = 1f, Size = 6f },
    };
}
