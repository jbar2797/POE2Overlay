using System.Reflection;

namespace POE2Overlay.App.Config;

/// <summary>
/// The single registry of every on/off feature in <see cref="RadarSettings"/>. Drives the dashboard
/// "Hotkeys" tab, <c>GET/POST /api/features</c>, and the user-bound toggle hotkeys
/// (<see cref="RadarSettings.ToggleHotkeys"/>) polled in <c>RadarApp.HandleHotkeys</c>.
/// <para><b>Adding a new boolean feature to RadarSettings? Register it in <see cref="All"/></b> (or, for an
/// internal one-shot/migration/debug flag, list it in <see cref="NotFeatures"/>). <see cref="Unregistered"/>
/// is logged at startup so a forgotten flag shows up in the log.</para>
/// Side effects need no extra wiring: the overlay re-reads settings every tick and live-applies changes
/// (landmark invalidation, atlas re-solve signature, terrain rebuild, …), exactly as for a dashboard edit.
/// </summary>
public static class FeatureToggles
{
    /// <summary>One toggleable feature. <see cref="Id"/> is the camelCase JSON path in radar_settings.json
    /// (e.g. <c>groundItems.enabled</c>). <see cref="ApiWritable"/> = false ⇒ the dashboard/API can read it but
    /// not change it. <see cref="IsAction"/> = a
    /// one-shot ACTION rather than an on/off flag (Get is always false; its hotkey / an API "enabled: true" fires
    /// <c>Set(true)</c>, nothing is persisted, the toast shows just the name) — e.g. "Expedition planner: replan now".
    /// <see cref="IsHold"/> = a momentary HOLD key: <c>Set(pressed)</c> every hotkey poll (no toast, nothing persisted,
    /// released when PoE2 loses focus) — e.g. "Expedition planner: hold for details". Hold features are keyboard-only.</summary>
    public sealed record Feature(string Id, string Name, string Group, Func<RadarSettings, bool> Get,
                                 Action<RadarSettings, bool> Set, string Description = "", bool ApiWritable = true,
                                 bool IsAction = false, bool IsHold = false);

    /// <summary>Feature id of the Grand Expedition "replan now" action (<see cref="Feature.IsAction"/>).</summary>
    public const string ExpeditionReplanId = "expeditionPlanner.replan";

    /// <summary>Feature id of the Grand Expedition "hold for remnant details" key (<see cref="Feature.IsHold"/>).</summary>
    public const string ExpeditionDetailId = "expeditionPlanner.detailHold";

    public static readonly IReadOnlyList<Feature> All = new Feature[]
    {
        // ── Overlay ──
        new("overlayEnabled", "Overlay visible", "Overlay", s => s.OverlayEnabled, (s, v) => s.OverlayEnabled = v,
            "Master switch: hides every overlay drawing (radar, atlas, price chips, panels)"),
        new("alwaysShowOverlay", "Always show overlay", "Overlay", s => s.AlwaysShowOverlay, (s, v) => s.AlwaysShowOverlay = v,
            "Draw even when PoE2 is not focused"),

        new("autoUpdate", "Update when it opens", "Overlay", s => s.AutoUpdate, (s, v) => s.AutoUpdate = v, "Installs a newer version from GitHub when the program opens"),

        new("gpuDrawing", "Draw with the graphics card", "Overlay", s => s.GpuDrawing, (s, v) => s.GpuDrawing = v, "Off, the overlay is drawn the older, slower way. After changing it, open the radar again"),

        new("hideWrongReadings", "Hide what a game update broke", "Overlay", s => s.HideWrongReadings, (s, v) => s.HideWrongReadings = v, "Off, it shows everything it reads, even when it looks wrong"),

        // ── Radar ──
        new("showTerrain", "Terrain", "Radar", s => s.ShowTerrain, (s, v) => s.ShowTerrain = v, "Walkable-terrain bitmap"),
        new("showPlayerBlip", "Player blip", "Radar", s => s.ShowPlayerBlip, (s, v) => s.ShowPlayerBlip = v, "Dot marking your own position"),
        new("gameIcons", "Game icons", "Radar", s => s.GameIcons, (s, v) => s.GameIcons = v, "Use the game's own map icons instead of drawn shapes"),
        new("showIconLabels", "Icon names", "Radar", s => s.ShowIconLabels, (s, v) => s.ShowIconLabels = v, "Text next to the game icons"),
        new("hideJunk", "Hide junk entities", "Radar", s => s.HideJunk, (s, v) => s.HideJunk = v, "Suppress cosmetic / FX / daemon dots"),
        new("hideMapOnScreens", "Close the map under game screens", "Radar", s => s.HideMapOnScreens, (s, v) => s.HideMapOnScreens = v),
        new("mapClearCenter", "See-through map around me", "Radar", s => s.MapClearCenter, (s, v) => s.MapClearCenter = v),
        new("rememberFinds", "Mechanics from farther away", "Radar", s => s.RememberFinds, (s, v) => s.RememberFinds = v),
        new("showNavPaths", "Navigation paths", "Radar", s => s.ShowNavPaths, (s, v) => s.ShowNavPaths = v,
            "Draw the A* routes to selected nav targets (map + ground)"),

        // ── Map / landmarks ──
        new("useCuratedLandmarks", "Curated landmark names", "Map", s => s.UseCuratedLandmarks, (s, v) => s.UseCuratedLandmarks = v),
        new("mapBossLandmarks", "Map boss marker", "Map", s => s.MapBossLandmarks, (s, v) => s.MapBossLandmarks = v),
        new("styles.landmark.enabled", "Landmarks without a rule", "Map", s => s.Styles.Landmark.Enabled, (s, v) => s.Styles.Landmark.Enabled = v,
            "Default landmark layer (tile rules still draw when off)"),

        // ── Monsters ──
        new("showMonsters", "Monster markers", "Monsters", s => s.ShowMonsters, (s, v) => s.ShowMonsters = v, "All monster dots on the radar"),
        new("alwaysMarkRareUnique", "Always mark rares & bosses", "Monsters", s => s.AlwaysMarkRareUnique, (s, v) => s.AlwaysMarkRareUnique = v),
        new("rememberRareUnique", "Remember rares & bosses", "Monsters", s => s.RememberRareUnique, (s, v) => s.RememberRareUnique = v),
        new("hpBarNormal", "HP bars: normal", "Monsters", s => s.HpBarNormal, (s, v) => s.HpBarNormal = v),
        new("hpBarMagic", "HP bars: magic", "Monsters", s => s.HpBarMagic, (s, v) => s.HpBarMagic = v),
        new("hpBarRare", "HP bars: rare", "Monsters", s => s.HpBarRare, (s, v) => s.HpBarRare = v),
        new("hpBarUnique", "HP bars: unique", "Monsters", s => s.HpBarUnique, (s, v) => s.HpBarUnique = v),

        // ── Prices ──
        new("priceCheck.enabled", "Price check", "Prices", s => s.PriceCheck.Enabled, (s, v) => s.PriceCheck.Enabled = v, "Price of the item under the mouse, from the trade site"),
        new("regexMenu.enabled", "Regex menu", "Prices", s => s.RegexMenu.Enabled, (s, v) => s.RegexMenu.Enabled = v, "Copies one of your saved stash searches"),
        new("marketScout.enabled", "Market scout", "Prices", s => s.MarketScout.Enabled, (s, v) => s.MarketScout.Enabled = v, "Repeats your searches on the trade site and tells what shows up at your price"),
        new("marketScout.showBox", "Market scout box", "Prices", s => s.MarketScout.ShowBox, (s, v) => s.MarketScout.ShowBox = v, "The small box on the left of the game"),
        new("marketScout.sound", "Market scout sound", "Prices", s => s.MarketScout.Sound, (s, v) => s.MarketScout.Sound = v),
        new("groundItems.enabled", "Ground loot values", "Prices", s => s.GroundItems.Enabled, (s, v) => s.GroundItems.Enabled = v,
            "Value labels on dropped items (also gates runeforge/ritual chips)"),
        new("groundItems.anchorValuesToTags", "Anchor values to loot tags", "Prices", s => s.GroundItems.AnchorValuesToTags, (s, v) => s.GroundItems.AnchorValuesToTags = v),
        new("groundItems.onlyOnHover", "Ground price only on hover", "Prices", s => s.GroundItems.OnlyOnHover, (s, v) => s.GroundItems.OnlyOnHover = v, "The price of a drop shows only with the mouse on it"),
        new("groundItems.showRuneforge", "Runeforge reward values", "Prices", s => s.GroundItems.ShowRuneforge, (s, v) => s.GroundItems.ShowRuneforge = v),
        new("groundItems.ritualGuide", "Ritual guide", "Prices", s => s.GroundItems.RitualGuide, (s, v) => s.GroundItems.RitualGuide = v, "What to take, defer or reroll in the Favours window"),
        new("groundItems.showRitual", "Ritual tribute values", "Prices", s => s.GroundItems.ShowRitual, (s, v) => s.GroundItems.ShowRitual = v),
        new("hoverPrice.enabled", "Hover price chip", "Prices", s => s.HoverPrice.Enabled, (s, v) => s.HoverPrice.Enabled = v),
        new("hoverPrice.suppressOnRitualTiles", "Hide hover chip on Ritual tiles", "Prices", s => s.HoverPrice.SuppressOnRitualTiles, (s, v) => s.HoverPrice.SuppressOnRitualTiles = v),
        new("currencyExchange.enabled", "Currency Exchange panel", "Prices", s => s.CurrencyExchange.Enabled, (s, v) => s.CurrencyExchange.Enabled = v),
        new("currencyExchange.collapsed", "Currency Exchange panel collapsed", "Prices", s => s.CurrencyExchange.Collapsed, (s, v) => s.CurrencyExchange.Collapsed = v),

        // ── Flask (the only features that press a key in the game) ──
        new("autoFlask.enabled", "Automatic life flask", "Flask", s => s.AutoFlask.Enabled, (s, v) => s.AutoFlask.Enabled = v, "Presses your life flask key when your life is low"),
        new("autoFlask.withController", "Life flask with a controller", "Flask", s => s.AutoFlask.WithController, (s, v) => s.AutoFlask.WithController = v, "An experiment: the game shows its keyboard screens for a moment each time"),

        new("autoManaFlask.enabled", "Automatic mana flask", "Flask", s => s.AutoManaFlask.Enabled, (s, v) => s.AutoManaFlask.Enabled = v, "Presses your mana flask key when your mana is low"),
        new("autoManaFlask.withController", "Mana flask with a controller", "Flask", s => s.AutoManaFlask.WithController, (s, v) => s.AutoManaFlask.WithController = v, "An experiment: the game shows its keyboard screens for a moment each time"),

        // ── Temple ──
        new("temple.enabled", "Temple guide", "Temple", s => s.Temple.Enabled, (s, v) => s.Temple.Enabled = v, "Where each room card goes, while the Temple Console is open"),
        new("temple.showPanel", "Temple guide panel", "Temple", s => s.Temple.ShowPanel, (s, v) => s.Temple.ShowPanel = v),
        new("temple.fullTree", "All Temple Atlas points taken", "Temple", s => s.Temple.FullTree, (s, v) => s.Temple.FullTree = v),

        // ── Expeditions (monoliths) ──
        new("essences.enabled", "Essence crystal labels", "Expeditions", s => s.Essences.Enabled, (s, v) => s.Essences.Enabled = v),
        new("essences.highlightRare", "Ring imprisoned essence rare", "Expeditions", s => s.Essences.HighlightRare, (s, v) => s.Essences.HighlightRare = v),
        new("monoliths.enabled", "Monolith rewards", "Expeditions", s => s.Monoliths.Enabled, (s, v) => s.Monoliths.Enabled = v),
        new("monoliths.hideCollected", "Hide collected monoliths", "Expeditions", s => s.Monoliths.HideCollected, (s, v) => s.Monoliths.HideCollected = v),
        new("monoliths.showPanel", "Monolith reward panel", "Expeditions", s => s.Monoliths.ShowPanel, (s, v) => s.Monoliths.ShowPanel = v),
        new("monoliths.panelCollapsed", "Monolith panel collapsed", "Expeditions", s => s.Monoliths.PanelCollapsed, (s, v) => s.Monoliths.PanelCollapsed = v),
        new("monoliths.showMapLabel", "Monolith map labels", "Expeditions", s => s.Monoliths.ShowMapLabel, (s, v) => s.Monoliths.ShowMapLabel = v),
        new("monoliths.tradeGemPrices", "Lv20 gem prices (trade)", "Expeditions", s => s.Monoliths.TradeGemPrices, (s, v) => s.Monoliths.TradeGemPrices = v, "Official trade API, throttled + cached 60 min"),
        new("expeditionPlanner.enabled", "Expedition planner", "Expeditions", s => s.ExpeditionPlanner.Enabled, (s, v) => s.ExpeditionPlanner.Enabled = v,
            "Grand Expedition explosive-chain plan on the map (remnant order by rune tier + marker coverage)"),
        new("expeditionPlanner.showPanel", "Expedition planner panel", "Expeditions", s => s.ExpeditionPlanner.ShowPanel, (s, v) => s.ExpeditionPlanner.ShowPanel = v),
        new("expeditionPlanner.autoMapMods", "Expedition planner: read map mods", "Expeditions", s => s.ExpeditionPlanner.AutoMapMods, (s, v) => s.ExpeditionPlanner.AutoMapMods = v,
            "Parse '% increased Explosive Placement Range / Radius' from the map-mod UI"),
        new("expeditionPlanner.showChests", "Expedition planner: chests by type", "Expeditions", s => s.ExpeditionPlanner.ShowChests, (s, v) => s.ExpeditionPlanner.ShowChests = v,
            "Reward chests as type-coloured dots on the map (rare currency = bigger icon; legend in the full panel)"),
        new("expeditionPlanner.panelFullList", "Expedition planner: full list", "Expeditions", s => s.ExpeditionPlanner.PanelFullList, (s, v) => s.ExpeditionPlanner.PanelFullList = v,
            "Overlay panel shows the full plan list (off = top line + remnants needing action; also toggled by clicking the panel header)"),
        new("expeditionPlanner.showOnGround", "Expedition planner: ground guide", "Expeditions", s => s.ExpeditionPlanner.ShowOnGround, (s, v) => s.ExpeditionPlanner.ShowOnGround = v,
            "Large map closed: faint route line, next explosive and rare-currency chests drawn on the ground"),
        new("expeditionPlanner.hideAfterDetonation", "Expedition planner: hide after detonation", "Expeditions", s => s.ExpeditionPlanner.HideAfterDetonation, (s, v) => s.ExpeditionPlanner.HideAfterDetonation = v,
            "Auto-detected 'detonated' phase hides everything planner-related (the replan action un-latches it)"),
        new("expeditionPlanner.freezeRoute", "Expedition planner: freeze route", "Expeditions", s => s.ExpeditionPlanner.FreezeRoute, (s, v) => s.ExpeditionPlanner.FreezeRoute = v,
            "Keep the plan stable while placing explosives; re-plan only on a deviation, a material change or on request"),
        new("expeditionPlanner.rerollInMaps", "Expedition: spend Liquid Verisium in maps", "Expeditions", s => s.ExpeditionPlanner.RerollInMaps, (s, v) => s.ExpeditionPlanner.RerollInMaps = v,
            "Suggest rerolls in the expedition inside a map"),
        new("expeditionPlanner.rerollInGrand", "Expedition: spend Liquid Verisium in a Grand Expedition", "Expeditions", s => s.ExpeditionPlanner.RerollInGrand, (s, v) => s.ExpeditionPlanner.RerollInGrand = v,
            "Suggest rerolls in a Grand Expedition"),
        new("expeditionPlanner.useTerrain", "Expedition planner: terrain rules", "Expeditions", s => s.ExpeditionPlanner.UseTerrain, (s, v) => s.ExpeditionPlanner.UseTerrain = v,
            "Explosives on walkable cells only; a fuse needs a walkable path within range"),
        new(ExpeditionReplanId, "Expedition planner: replan now", "Expeditions", _ => false, (_, v) => { if (v) ExpeditionPlannerSettings.RequestReplan(); },
            "Action: drop the frozen plan and re-plan (placed explosives stay as the fixed prefix)", IsAction: true),
        new(ExpeditionDetailId, "Expedition planner: hold for details", "Expeditions", _ => ExpeditionPlannerSettings.DetailHeld, (_, v) => ExpeditionPlannerSettings.DetailHeld = v,
            "Hold: every remnant shows its full details (runes, propagation, tier, values) instead of only the nearest one", ApiWritable: false, IsHold: true),
        new("atlasShowRumours", "Island rumours", "Expeditions", s => s.AtlasShowRumours, (s, v) => s.AtlasShowRumours = v),
        new("atlasShowBoatLinks", "Boat → islands", "Expeditions", s => s.AtlasShowBoatLinks, (s, v) => s.AtlasShowBoatLinks = v),

        // ── Atlas ──
        new("atlasShowRoute", "Atlas routes", "Atlas", s => s.AtlasShowRoute, (s, v) => s.AtlasShowRoute = v, "F10 route + auto-routes"),
        new("atlasAutoRoute", "Atlas auto-route", "Atlas", s => s.AtlasAutoRoute, (s, v) => s.AtlasAutoRoute = v, "Routes to every tracked (Nav) map"),
        new("atlasNavNearestOnly", "Nearest only", "Atlas", s => s.AtlasNavNearestOnly, (s, v) => s.AtlasNavNearestOnly = v),
        new("atlasShowBiomeBorder", "Biome border", "Atlas", s => s.AtlasShowBiomeBorder, (s, v) => s.AtlasShowBiomeBorder = v),
        new("atlasHideCompleted", "Hide completed maps", "Atlas", s => s.AtlasHideCompleted, (s, v) => s.AtlasHideCompleted = v),
        new("atlasHideAccessible", "Hide accessible maps", "Atlas", s => s.AtlasHideAccessible, (s, v) => s.AtlasHideAccessible = v),
        new("atlasShowContentIcons", "Content icons", "Atlas", s => s.AtlasShowContentIcons, (s, v) => s.AtlasShowContentIcons = v),
        new("atlasShowFogLabels", "Fog labels", "Atlas", s => s.AtlasShowFogLabels, (s, v) => s.AtlasShowFogLabels = v),

        // ── Hideouts ──
        new("atlasShowPlayerHideouts", "Player hideouts", "Hideouts", s => s.AtlasShowPlayerHideouts, (s, v) => s.AtlasShowPlayerHideouts = v),
        new("atlasHideoutOthers", "Other hideout rewards", "Hideouts", s => s.AtlasHideoutOthers, (s, v) => s.AtlasHideoutOthers = v),
    };

    /// <summary>Boolean settings that are deliberately NOT features: one-shot seed/migration guards, debug
    /// switches, legacy no-op flags, and icon Enabled flags that only seed the display rules once.</summary>
    public static readonly IReadOnlySet<string> NotFeatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "atlasRulesInitialized", "atlasTargetsSeeded", "atlasIslandRulesMigrated", "atlasGroupsSeeded",
        "abyssRuleSeeded", "iconDefaultsApplied", "iconDefaultsApplied2", "ruleCleanupV1", "mechanicLabelsV1",
        "groundDefaultsV2", "iconSizesV1", "builtInTileRulesSeeded", "waygateRuleV2", "oneBlastV1", "essenceRuleV1", "breachRuleV1", "breachDefenceRuleV1", "abyssRuleV1", "suppliesRuleV1", "mapLookV1", "mapLookV3", "cofferRuleV1", "exactMechanicRulesV1",
        "atlasDrawAll",            // debug: draw every atlas node
        "showPath", "drawAllLandmarkPaths", // legacy reserved flags, never wired (showNavPaths is the live one)
        // Per-icon Enabled flags other than the landmark layer only seed the display rules on first run;
        // live on/off for those lives in the Rules tab (each display rule has its own switch).
        "styles.monsterNormal.enabled", "styles.monsterMagic.enabled", "styles.monsterRare.enabled", "styles.monsterUnique.enabled",
        "styles.player.enabled", "styles.npc.enabled", "styles.chestRare.enabled", "styles.chestUnique.enabled",
        "styles.transition.enabled", "styles.poi.enabled",
    };

    private static readonly Dictionary<string, Feature> ById = All.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);

    public static Feature? TryGet(string? id) => id != null && ById.TryGetValue(id, out var f) ? f : null;

    /// <summary>F3 opens the control panel. F12 is the Steam screenshot key and F8 the game's: neither can be ours.</summary>
    public const int PanelVk = 0x72;

    /// <summary>Built-in (hard-wired) overlay hotkeys; a toggle binding on one of these VKs is rejected.
    /// Mirrors RadarApp.HandleHotkeys (F5/F7 paths, F9 quit, F10 atlas route pick,
    /// F3 control panel) plus the configurable price-unit key (HoverPrice.UnitHotkey, default F11).</summary>
    public static IReadOnlyList<(int Vk, string Label)> BuiltInHotkeys(RadarSettings s)
    {
        var list = new List<(int, string)>
        {
            (PanelVk, "F3 · control panel"), (0x74, "F5 · route to nearest"), (0x76, "F7 · clear routes"),
            (0x78, "F9 · quit overlay"), (0x79, "F10 · atlas route pick"),
        };
        var unit = s.HoverPrice?.UnitHotkey ?? 0;
        if (unit > 0) list.Add((unit, $"{VkName(unit)} · price unit"));
        if (s.ReportHotkey > 0) list.Add((s.ReportHotkey, $"{VkName(s.ReportHotkey)} · problem report"));
        if (s.PriceCheck is { Enabled: true, Hotkey: > 0 } pc) list.Add((pc.Hotkey, $"{VkName(pc.Hotkey)} · price check"));
        if (s.RegexMenu is { Enabled: true, Hotkey: > 0 } rx) list.Add((rx.Hotkey, $"{VkName(rx.Hotkey)} · regex menu"));
        if (s.AutoFlask is { Enabled: true, Key: > 0 } fl) list.Add((fl.Key, $"{VkName(fl.Key)} {FlaskLabel}"));       // the overlay would see its own key press
        if (s.AutoManaFlask is { Enabled: true, Key: > 0 } mf) list.Add((mf.Key, $"{VkName(mf.Key)} {ManaFlaskLabel}"));
        return list.OrderBy(k => k.Item1).ToList();
    }

    /// <summary>Validate a binding; null = OK, else the reason it's rejected.</summary>
    public static string? ValidateBinding(RadarSettings s, int vk)
    {
        if (vk is < 0x08 or > 0xFE) return "invalid key";
        if (vk is 0x10 or 0x11 or 0x12 or (>= 0xA0 and <= 0xA5) or 0x5B or 0x5C) return "modifier keys can't be bound alone";
        foreach (var (bvk, label) in BuiltInHotkeys(s))
            if (bvk == vk) return $"already a built-in hotkey ({label})";
        return null;
    }

    /// <summary>Why the automatic flask can't press the key the game has for it; null = it can. The overlay would react to a key of its own.</summary>
    public static string? FlaskKeyProblem(RadarSettings s, int vk, string flask = "life")
        => vk == 0 ? $"in the game, give the {flask} flask one key of the keyboard, without Ctrl, Shift or Alt"
            : BuiltInHotkeys(s).Any(b => b.Vk == vk && !b.Label.EndsWith(FlaskLabel, StringComparison.Ordinal) && !b.Label.EndsWith(ManaFlaskLabel, StringComparison.Ordinal)) || (s.ToggleHotkeys ?? []).Any(h => h.Vk == vk)
                ? $"your {flask} flask key, {VkName(vk)}, also does something in the overlay" : null;
    private const string FlaskLabel = "· life flask", ManaFlaskLabel = "· mana flask";

    /// <summary>Friendly Windows VK name (F1–F24, digits, letters, numpad, common keys).</summary>
    public static string VkName(int vk) => vk switch
    {
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => "Num" + (vk - 0x60),
        0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x1B => "Esc", 0x20 => "Space",
        0x21 => "PageUp", 0x22 => "PageDown", 0x23 => "End", 0x24 => "Home",
        0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down", 0x2D => "Insert", 0x2E => "Delete",
        0xC0 => "`", 0xBD => "-", 0xBB => "=", 0xDB => "[", 0xDD => "]", 0xDC => "\\", 0xBA => ";", 0xDE => "'",
        0xBC => ",", 0xBE => ".", 0xBF => "/", 0x6A => "Num*", 0x6B => "Num+", 0x6D => "Num-", 0x6E => "Num.", 0x6F => "Num/",
        _ => $"VK 0x{vk:X2}",
    };

    public static string ComboName(ToggleHotkey h)
        => (h.Ctrl ? "Ctrl+" : "") + (h.Alt ? "Alt+" : "") + (h.Shift ? "Shift+" : "") + VkName(h.Vk);

    /// <summary>Bool settings (camelCase JSON paths, one level of nesting) that are neither registered nor
    /// listed in <see cref="NotFeatures"/>. Logged at startup as a reminder to register new flags.</summary>
    public static IReadOnlyList<string> Unregistered()
    {
        var missing = new List<string>();
        void Walk(Type t, string prefix, int depth)
        {
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var id = prefix + char.ToLowerInvariant(p.Name[0]) + p.Name[1..];
                if (p.PropertyType == typeof(bool))
                {
                    if (!ById.ContainsKey(id) && !NotFeatures.Contains(id)) missing.Add(id);
                }
                else if (depth < 2 && p.PropertyType.IsClass && p.PropertyType.Namespace == typeof(RadarSettings).Namespace
                         && !typeof(System.Collections.IEnumerable).IsAssignableFrom(p.PropertyType))
                    Walk(p.PropertyType, id + ".", depth + 1);
            }
        }
        Walk(typeof(RadarSettings), "", 0);
        return missing;
    }
}

/// <summary>A user-bound toggle hotkey: pressing <see cref="Vk"/> with exactly these modifiers (while PoE2
/// is focused) flips the feature <see cref="FeatureId"/> (a <see cref="FeatureToggles"/> id).</summary>
public sealed class ToggleHotkey
{
    public string FeatureId { get; set; } = "";
    public int Vk { get; set; }
    public bool Ctrl { get; set; }
    public bool Alt { get; set; }
    public bool Shift { get; set; }
}
