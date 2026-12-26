using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using POE2Overlay.Core.Game;
using POE2Overlay.App.Config;

namespace POE2Overlay.App.Web;

/// <summary>
/// Tiny read-only HTTP API for live troubleshooting (the PoE2 stand-in for POEMCP). Serves the
/// latest <see cref="RadarState"/> published by <see cref="RadarApp"/> each world tick.
///
/// Endpoints (localhost:7777, read-only — no CORS header, so only the same-origin dashboard can read them):
///   GET /                         — the control panel (files in Web/Panel, see <see cref="PanelAssets"/>)
///   GET /panel/*                  — its scripts, styles and fonts
///   GET /classic                  — the previous dashboard (see <see cref="DashboardHtml"/>)
///   GET /health                   — liveness probe
///   GET /state                    — player, area, map visibility, entity counts by category
///   GET /entities                 — all entities (id, category, metadata, pos, hp, dist)
///       ?category=Monster         — filter by category (case-insensitive)
///       &amp;alive=true               — only entities with HP &gt; 0
///       &amp;radius=80                — only within N grid units of the player
///       &amp;limit=50                 — cap results (default 500)
///   GET  /api/icons               — the icon library (name + viewBox + paths) for the dashboard pickers
///   GET  /api/settings            — current radar/visual settings
///   POST /api/settings            — write whitelisted radar/visual settings only (flags + calibration);
///                                   loopback-Host-gated
///   GET  /api/features            — every FeatureToggles feature: id/name/group/enabled/binding + built-in keys
///   POST /api/features            — {id, enabled?, binding?: {vk,ctrl,alt,shift}|null}; loopback-gated;
///                                   built-in hotkeys can't be bound
///   GET  /api/nav                 — current navigation-target selection (ids + color slots)
///   POST /api/nav                 — toggle/clear a navigation target (draw-only; never sends input to
///                                   the game); loopback-Host-gated like POST /api/settings
///   GET  /api/hidden              — user cull patterns (entities matching these are hidden everywhere)
///   POST /api/hidden              — add/remove/clear a cull pattern ({add|remove|clear}); loopback-Host-gated
///   GET  /api/watched             — user highlight rules (pattern/label/color/shape/size/enabled)
///   POST /api/watched             — add/update/remove a highlight rule; loopback-Host-gated
///   GET  /api/zone                — static zone reference: friendly name, act/level, flags, leveling notes
///   GET  /api/landmark-patterns   — user tile-path patterns surfaced as landmarks (pattern/label/enabled)
///   POST /api/landmark-patterns   — add/update/remove a landmark pattern; loopback-Host-gated
///   GET  /api/diag/status         — current session log path (redacted) + size
///   GET  /api/patch               — what still reads right in this version of the game, what moved and what is off
///   POST /api/diag/note           — {text}: append a "=== NOTE: …" marker to the session log; loopback-gated
///   POST /api/diag/report         — {text}: write a problem report (Diagnostics/BugReport.cs) under reports\; loopback-gated
///   GET  /api/diag/export         — zip of logs + reports + radar_settings/display_rules + system-info
///                                   (all redacted) as a download; also saved under exports\; loopback-gated
/// </summary>
public sealed class ApiServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Func<RadarState> _state;
    private readonly RadarSettings _settings;
    // Navigation selection controller, supplied by RadarApp. These only mutate the draw-only path
    // selection — they NEVER send input to the game.
    private readonly Func<IReadOnlyList<(string Id, int Slot)>> _navGet;
    private readonly Action<string> _navToggle;
    private readonly Action _navClear;
    private readonly HiddenEntities _hidden;
    private readonly DisplayRules _displayRules;
    private readonly LandmarkStore _landmarkStore;
    private readonly Func<IReadOnlyList<string>> _tiles;
    // Persistent catalog of every monster affix-mod id ever seen — the vocabulary the rule editor
    // browses to author a Mods matcher. Read-only provider supplied by RadarApp.
    private readonly Func<IReadOnlyList<string>> _knownMods;
    // PriceBook status provider ({league, count, status, exPerDivine, exPerChaos}) for the dashboard.
    private readonly Func<object>? _prices;
    // Atlas map-data provider (catalog + current-region map set). Read-only, computed on demand (it
    // scans memory + caches), returns a JSON-ready object. Null when atlas reading is unavailable.
    private readonly Func<object>? _atlas;
    // Lightweight public player-hideout list (/api/atlas-hideouts) the dashboard polls while the Atlas tab is open.
    private readonly Func<object>? _atlasHideouts;
    // Every reward a hideout can offer, with today's prices (/api/hideout-rewards), for the panel's reward table.
    private readonly Func<object>? _hideoutRewards;
    // Atlas node selection (element addresses) to highlight in-game; draw-only, loopback-gated.
    private readonly Action<IReadOnlyList<long>>? _atlasSelect;
    // Atlas highlight rules (tag + colour + track/arrow) — only matching nodes draw in-game; loopback-gated.
    private readonly Action<IReadOnlyList<(string tag, string color, bool track, bool nav, bool arrow)>>? _atlasHighlight;
    // Version/update info provider ({current, latest, updateAvailable, url}) for the dashboard banner.
    private readonly Func<object>? _version;
    private readonly Func<string?>? _startUpdate;     // POST /api/update; the answer is why it can't, null = started
    private volatile bool _running;

    /// <summary>Writes a problem report with the player's note and gives its folder.</summary>
    public Func<string, Task<string>>? Report { get; set; }

    /// <summary>What still reads right after a game patch (RadarApp.Patch.cs).</summary>
    public Func<object>? Patch { get; set; }

    /// <summary>Price check and regex (/tools-api/): set once the radar has them.</summary>
    public Tools.ToolsHub? Tools { get; set; }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public ApiServer(
        Func<RadarState> state,
        RadarSettings settings,
        Func<IReadOnlyList<(string Id, int Slot)>> navGet,
        Action<string> navToggle,
        Action navClear,
        HiddenEntities hidden,
        DisplayRules displayRules,
        LandmarkStore landmarkStore,
        Func<IReadOnlyList<string>> tilesProvider,
        Func<IReadOnlyList<string>> knownModsProvider,
        Func<object>? pricesProvider = null,
        Func<object>? atlasProvider = null,
        Action<IReadOnlyList<long>>? atlasSelect = null,
        Action<IReadOnlyList<(string tag, string color, bool track, bool nav, bool arrow)>>? atlasHighlight = null,
        Func<object>? versionProvider = null,
        int port = 7777,
        Func<object>? atlasHideoutsProvider = null,
        Func<object>? hideoutRewardsProvider = null,
        Func<string?>? startUpdate = null)
    {
        _state = state;
        _atlas = atlasProvider;
        _atlasHideouts = atlasHideoutsProvider;
        _hideoutRewards = hideoutRewardsProvider;
        _atlasSelect = atlasSelect;
        _atlasHighlight = atlasHighlight;
        _version = versionProvider;
        _startUpdate = startUpdate;
        _settings = settings;
        _navGet = navGet;
        _navToggle = navToggle;
        _navClear = navClear;
        _hidden = hidden;
        _displayRules = displayRules;
        _landmarkStore = landmarkStore;
        _tiles = tilesProvider;
        _knownMods = knownModsProvider;
        _prices = pricesProvider;
        _listener.Prefixes.Add($"http://localhost:{port}/");
    }

    public void Start()
    {
        _listener.Start();
        _running = true;
        var t = new Thread(Loop) { IsBackground = true, Name = "POE2Overlay.Api" };
        t.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); }
            catch { return; } // listener stopped
            try { Handle(ctx); }
            catch (Exception ex) { TryWrite(ctx, 500, JsonSerializer.Serialize(new { error = ex.Message }, Json)); }
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        var path = ctx.Request.Url?.AbsolutePath ?? "/";
        var q = ctx.Request.QueryString;
        var s = _state();

        switch (path)
        {
            case "/":
                PanelAssets.Serve(ctx, "index.html");
                break;

            case "/classic":
                // The previous single-page dashboard, kept while the new panel (Web/Panel) settles in.
                WriteHtml(ctx, DashboardHtml.Page);
                break;

            case "/health":
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, inGame = s.InGame, pid = Environment.ProcessId }, Json));
                break;

            case "/state":
                Write(ctx, 200, JsonSerializer.Serialize(StatePayload(s), Json));
                break;

            case "/api/diag/status":
                Write(ctx, 200, JsonSerializer.Serialize(DiagStatus(), Json));
                break;

            case "/api/patch":
                Write(ctx, 200, JsonSerializer.Serialize(Patch?.Invoke() ?? new { state = "good" }, Json));
                break;

            case "/api/diag/note":
            {
                if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json)); break; }
                if (!IsLoopbackHost(ctx.Request)) { Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json)); break; }
                string text = "";
                try
                {
                    using var doc = JsonDocument.Parse(ReadBody(ctx));
                    if (doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) text = t.GetString() ?? "";
                }
                catch { Write(ctx, 400, JsonSerializer.Serialize(new { error = "expected JSON {text}" }, Json)); break; }
                if (string.IsNullOrWhiteSpace(text)) { Write(ctx, 400, JsonSerializer.Serialize(new { error = "empty note" }, Json)); break; }
                Diagnostics.RadarLog.Note(text);
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, status = DiagStatus() }, Json));
                break;
            }

            case "/api/diag/report" or "/api/diag/snapshot":     // the second name is what the old panel asks for
            {
                if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json)); break; }
                if (!IsLoopbackHost(ctx.Request)) { Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json)); break; }
                var note = "";
                try { using var doc = JsonDocument.Parse(ReadBody(ctx)); if (doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) note = t.GetString() ?? ""; }
                catch (JsonException) { }
                if (Report?.Invoke(note.Trim()) is not { } job || !job.Wait(TimeSpan.FromSeconds(20))) { Write(ctx, 503, JsonSerializer.Serialize(new { error = "the report was not written in time" }, Json)); break; }
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, file = Diagnostics.RadarLog.Redact(job.Result), status = DiagStatus() }, Json));
                break;
            }

            case "/api/diag/export":
            {
                // GET so a plain <a href> / window.location triggers a browser download. Same loopback-Host
                // gate as the writes (it creates a file under exports\ and bundles the logs).
                if (!IsLoopbackHost(ctx.Request)) { Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json)); break; }
                var (_, name, bytes) = Diagnostics.RadarLog.Export();
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/zip";
                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{name}\"";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
                break;
            }

            case "/api/icons":
            {
                // Read-only icon library for the dashboard's icon picker previews (name + viewBox + paths).
                var icons = IconLibrary.Ordered.Select(d => new { name = d.Name, viewBox = d.ViewBox, paths = d.Paths });
                Write(ctx, 200, JsonSerializer.Serialize(icons, Json));
                break;
            }

            case "/api/game-icons":     // names in sheet order; the art is /api/game-icons.png, a grid of `columns` cells
                Write(ctx, 200, JsonSerializer.Serialize(new { columns = GameIcons.Columns, names = GameIcons.Names }, Json));
                break;

            case "/api/game-icons.png":
            {
                using var sheet = GameIcons.OpenSheet();
                ctx.Response.ContentType = "image/png";
                ctx.Response.ContentLength64 = sheet.Length;
                sheet.CopyTo(ctx.Response.OutputStream);
                ctx.Response.OutputStream.Close();
                break;
            }

            case "/landmarks":
            {
                var list = s.Landmarks
                    .OrderBy(l => Dist(l.Center, s.Player))
                    .Select(l => new
                    {
                        name = l.Name, curatedName = l.CuratedName, path = l.Path, tiles = l.TileCount,
                        x = l.Center.X, y = l.Center.Y, dist = (int)Dist(l.Center, s.Player),
                    });
                Write(ctx, 200, JsonSerializer.Serialize(list, Json));
                break;
            }

            case "/entities":
            {
                var category = q["category"];
                var aliveOnly = string.Equals(q["alive"], "true", StringComparison.OrdinalIgnoreCase);
                _ = float.TryParse(q["radius"], out var radius);
                _ = int.TryParse(q["limit"], out var limit);
                if (limit <= 0) limit = 500;

                IEnumerable<Poe2Live.EntityDot> q2 = s.Entities;
                if (!string.IsNullOrEmpty(category))
                    q2 = q2.Where(e => string.Equals(e.Category.ToString(), category, StringComparison.OrdinalIgnoreCase));
                if (aliveOnly) q2 = q2.Where(e => e.HpCur > 0);
                if (radius > 0) q2 = q2.Where(e => Dist(e.Grid, s.Player) <= radius);

                var list = q2
                    .OrderBy(e => Dist(e.Grid, s.Player))
                    .Take(limit)
                    .Select(e => new
                    {
                        id = e.Id, addr = $"0x{e.Address:X}", category = e.Category.ToString(), metadata = e.Metadata,
                        name = EntityNameResolver.Shared.ResolveOrShorten(e.Metadata),
                        poi = e.Poi, iconComplete = e.IconComplete, done = e.Done, opened = e.Opened, reaction = e.Reaction, friendly = e.IsFriendly, rarity = e.Rarity.ToString(),
                        mods = e.ModList, itemArt = e.ItemArt, itemName = e.ItemName,
                        x = e.Grid.X, y = e.Grid.Y, hpCur = e.HpCur, hpMax = e.HpMax,
                        alive = e.IsAlive, targetable = e.Targetable, aimed = e.Aimed,
                        dist = (int)Dist(e.Grid, s.Player),
                    });
                Write(ctx, 200, JsonSerializer.Serialize(list, Json));
                break;
            }

            case "/api/settings":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(ReadSettings(), Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    // CSRF / DNS-rebinding guard: only honor writes whose Host header is the loopback
                    // name we bind to. A page on another origin that rebinds DNS to 127.0.0.1 still
                    // sends its own hostname in Host, so this rejects drive-by writes. (Reads are
                    // already unreadable cross-origin since we emit no Access-Control-Allow-Origin.)
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    var applied = ApplySettings(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, applied, settings = ReadSettings() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/features":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(ReadFeatures(), Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    var err = ApplyFeature(ReadBody(ctx));
                    if (err != null) Write(ctx, 400, JsonSerializer.Serialize(new { ok = false, error = err, features = ReadFeatures() }, Json));
                    else Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, features = ReadFeatures() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/nav":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(new { selected = NavSelection() }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    // Same CSRF / DNS-rebinding guard as POST /api/settings: only honor writes whose
                    // Host header is our loopback name. (This is draw-only selection — it never sends
                    // input to the game — but we still gate it so a cross-origin page can't drive it.)
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    ApplyNav(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, selected = NavSelection() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/hidden":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(new { patterns = _hidden.All }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    // Same CSRF / DNS-rebinding guard as the other writes: loopback Host only.
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    ApplyHidden(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, patterns = _hidden.All }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/zone":
            {
                // Static zone reference for the current area: friendly name, act/level, flags, and
                // optional leveling notes (zone-specific, else act fallback). Read-only.
                var area = ZoneGuide.Shared.Area(s.AreaCode);
                var notes = ZoneGuide.Shared.Notes(s.AreaCode);
                Write(ctx, 200, JsonSerializer.Serialize(new
                {
                    code = s.AreaCode,
                    name = ZoneGuide.Shared.FriendlyName(s.AreaCode),
                    act = area?.Act ?? 0,
                    level = area?.Level ?? s.AreaLevel,
                    waypoint = area?.Waypoint ?? false,
                    town = area?.Town ?? false,
                    title = notes?.Title ?? "",
                    notes = notes?.Notes ?? "",
                }, Json));
                break;
            }

            case "/api/tiles":
                // Distinct terrain-tile paths in the current area — the add-rule picker browses these
                // so a Tile rule can target any tile. Read-only.
                Write(ctx, 200, JsonSerializer.Serialize(new { tiles = _tiles() }, Json));
                break;

            case "/api/mods":
                // Every monster affix-mod id ever seen (persistent catalog) — the add-rule picker browses
                // these so a Mods matcher can target any known aura/buff. Read-only.
                Write(ctx, 200, JsonSerializer.Serialize(new { mods = _knownMods() }, Json));
                break;

            case "/api/prices":
                // PriceBook status — league, loaded count, rates, last fetch (dashboard ground-item panel).
                Write(ctx, 200, JsonSerializer.Serialize(_prices?.Invoke() ?? new { loaded = false, status = "pricing unavailable" }, Json));
                break;

            case "/api/version":
                // This build's version + latest known on GitHub + download URL (for the update banner).
                Write(ctx, 200, JsonSerializer.Serialize(_version?.Invoke() ?? new { current = "?", latest = (string?)null, updateAvailable = false, url = "" }, Json));
                break;

            case "/api/atlas":
                // Inspection view of the atlas map-data we can read (catalog + current-region map set).
                // Read-only; the provider scans + caches, so the first call after entering the atlas
                // may take a moment. Returns {located:false,...} when the catalog can't be found.
                Write(ctx, 200, JsonSerializer.Serialize(_atlas?.Invoke() ?? new { located = false, note = "atlas reader unavailable" }, Json));
                break;

            case "/api/atlas-hideouts":
                // Public player hideouts on the open Atlas (owner / hideout map / reward / grid / fogged / matches
                // the reward filter). Cheap subset of /api/atlas that the dashboard polls while its Atlas tab is up.
                Write(ctx, 200, JsonSerializer.Serialize(_atlasHideouts?.Invoke() ?? new { open = false, list = Array.Empty<object>() }, Json));
                break;

            case "/api/update":
            {
                if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json)); break; }
                if (!IsLoopbackHost(ctx.Request)) { Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json)); break; }
                var why = _startUpdate == null ? "not available" : _startUpdate();
                Write(ctx, why == null ? 200 : 409, JsonSerializer.Serialize(why == null ? new { ok = true } : (object)new { error = why }, Json));
                break;
            }

            case "/api/hideout-rewards":
                Write(ctx, 200, JsonSerializer.Serialize(_hideoutRewards?.Invoke() ?? new { rewards = Array.Empty<object>() }, Json));
                break;

            case "/api/atlas-select":
            {
                // Set which atlas nodes (by element address) to highlight in-game. Draw-only; loopback-gated.
                if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json)); break; }
                if (!IsLoopbackHost(ctx.Request)) { Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json)); break; }
                var els = new List<long>();
                try
                {
                    using var doc = JsonDocument.Parse(ReadBody(ctx));
                    if (doc.RootElement.TryGetProperty("els", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var e in arr.EnumerateArray())
                            if (e.ValueKind == JsonValueKind.String && long.TryParse(e.GetString(), out var v)) els.Add(v);
                            else if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n)) els.Add(n);
                }
                catch (JsonException) { }
                _atlasSelect?.Invoke(els);
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, count = els.Count }, Json));
                break;
            }

            case "/api/atlas-highlight":
            {
                // Set the active atlas highlight rules (content tags). Only matching nodes draw in-game.
                if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json)); break; }
                if (!IsLoopbackHost(ctx.Request)) { Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json)); break; }
                var rules = new List<(string tag, string color, bool track, bool nav, bool arrow)>();
                try
                {
                    using var doc = JsonDocument.Parse(ReadBody(ctx));
                    // "rules":[{ "tag":"…", "color":"#RRGGBB", "track":true, "nav":false, "arrow":false }].
                    if (doc.RootElement.TryGetProperty("rules", out var rs) && rs.ValueKind == JsonValueKind.Array)
                        foreach (var r in rs.EnumerateArray())
                        {
                            var tg = r.TryGetProperty("tag", out var tv) ? tv.GetString() : null;
                            var col = r.TryGetProperty("color", out var cv) ? cv.GetString() : null;
                            var track = !r.TryGetProperty("track", out var tk) || tk.ValueKind != JsonValueKind.False; // default true
                            var nav = r.TryGetProperty("nav", out var nv) && nv.ValueKind == JsonValueKind.True;
                            var arrow = r.TryGetProperty("arrow", out var aw) && aw.ValueKind == JsonValueKind.True;
                            if (!string.IsNullOrEmpty(tg)) rules.Add((tg!, col ?? "", track, nav, arrow));
                        }
                    else if (doc.RootElement.TryGetProperty("tags", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var t in arr.EnumerateArray())
                            if (t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } tg) rules.Add((tg, "", true, false, false));
                }
                catch (JsonException) { }
                _atlasHighlight?.Invoke(rules);
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, count = rules.Count }, Json));
                break;
            }

            case "/api/landmarks":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    // ?export=1 → the effective merged table as a clean JSON (for download / submission).
                    if (ctx.Request.QueryString["export"] != null)
                        Write(ctx, 200, _landmarkStore.ExportJson());
                    else
                        Write(ctx, 200, JsonSerializer.Serialize(new { entries = _landmarkStore.All() }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    ApplyLandmarks(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, entries = _landmarkStore.All() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/display-rules":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(new { rules = _displayRules.All, auto = _displayRules.All.Select(GameIcons.ForRule) }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    ApplyDisplayRules(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, rules = _displayRules.All, auto = _displayRules.All.Select(GameIcons.ForRule) }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case not null when path.StartsWith(PanelAssets.Prefix, StringComparison.Ordinal)
                               && PanelAssets.Serve(ctx, path[PanelAssets.Prefix.Length..]):
                break;

            case not null when path.StartsWith("/tools-api/", StringComparison.Ordinal) && Tools != null:
                if (!IsLoopbackHost(ctx.Request)) Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                else Tools.Handle(ctx, path["/tools-api/".Length..]);
                break;

            case not null when path.StartsWith("/tools/", StringComparison.Ordinal) && PanelAssets.ServeTool(ctx, path["/tools/".Length..]):
                break;

            default:
                Write(ctx, 404, JsonSerializer.Serialize(new { error = "not found", path }, Json));
                break;
        }
    }

    /// <summary>
    /// The settings the dashboard may read AND write. Covers the radar/visual options.
    /// All writes are loopback-Host-gated (see Handle), so a
    /// cross-origin site can't reach them. The API port is read-only here (changing it needs a
    /// restart). This object also doubles as the GET payload.
    /// </summary>
    internal object ReadSettings() => new
    {
        hideJunk = _settings.HideJunk,
        showPath = _settings.ShowPath,
        alwaysShowOverlay = _settings.AlwaysShowOverlay,
        overlayEnabled = _settings.OverlayEnabled,
        showNavPaths = _settings.ShowNavPaths,
        atlasShowRoute = _settings.AtlasShowRoute,
        atlasAutoRoute = _settings.AtlasAutoRoute,
        atlasShowBiomeBorder = _settings.AtlasShowBiomeBorder,
        useCuratedLandmarks = _settings.UseCuratedLandmarks,
        mapBossLandmarks = _settings.MapBossLandmarks,
        landmarkClusterGap = _settings.LandmarkClusterGap,
        showMonsters = _settings.ShowMonsters,
        showTerrain = _settings.ShowTerrain,
        showPlayerBlip = _settings.ShowPlayerBlip,
        gameIcons = _settings.GameIcons,
        gameIconScale = _settings.GameIconScale,
        mapOpacity = _settings.MapOpacity,
        mapClearCenter = _settings.MapClearCenter,
        hideMapOnScreens = _settings.HideMapOnScreens,
        showIconLabels = _settings.ShowIconLabels,
        alwaysMarkRareUnique = _settings.AlwaysMarkRareUnique,
        rememberRareUnique = _settings.RememberRareUnique,
        rememberFinds = _settings.RememberFinds,
        fpsCap = _settings.FpsCap, reportHotkey = _settings.ReportHotkey,
        hpBarNormal = _settings.HpBarNormal,
        hpBarMagic = _settings.HpBarMagic,
        hpBarRare = _settings.HpBarRare,
        hpBarUnique = _settings.HpBarUnique,
        scaleMul = _settings.ScaleMul,
        offX = _settings.OffX,
        offY = _settings.OffY,
        apiPort = _settings.ApiPort, // display only — changing it needs a restart
        styles = _settings.Styles,   // per-item icon shapes/colors/sizes + mechanic overrides
        hpBars = _settings.HpBars,   // monster HP-bar geometry (width/height/offset)
        terrain = _settings.Terrain, // walkable-terrain bitmap colors/transparency
        groundItems = _settings.GroundItems, // ground-item value overlay (enabled / highlight threshold / league)
        priceCheck = _settings.PriceCheck, regexMenu = _settings.RegexMenu, marketScout = _settings.MarketScout,
        autoFlask = _settings.AutoFlask, // the automatic life flask
        autoManaFlask = _settings.AutoManaFlask,
        hoverPrice = _settings.HoverPrice, // hover-tooltip price chip (enabled / highlight threshold)
        monoliths = _settings.Monoliths, // runeshape-monolith (expedition) reward overlay + value gate
        expeditionPlanner = _settings.ExpeditionPlanner, // Grand Expedition route planner (range/radius/extra %)
        currencyExchange = _settings.CurrencyExchange, // currency-exchange order-book depth panel (enabled / max rows)
        temple = _settings.Temple, // Temple Console guide
        // Atlas declutter / content-icon / route-chevron options + colour groups (#3/#4/#5/#7).
        atlasHideCompleted = _settings.AtlasHideCompleted,
        atlasHideAccessible = _settings.AtlasHideAccessible,
        atlasShowContentIcons = _settings.AtlasShowContentIcons,
        atlasContentIconSize = _settings.AtlasContentIconSize,
        atlasShowFogLabels = _settings.AtlasShowFogLabels,
        atlasShowRumours = _settings.AtlasShowRumours,
        atlasShowBoatLinks = _settings.AtlasShowBoatLinks,
        atlasShowPlayerHideouts = _settings.AtlasShowPlayerHideouts,
        atlasHideoutRewards = _settings.AtlasHideoutRewards ?? new List<HideoutRewardRule>(),
        atlasHideoutOthers = _settings.AtlasHideoutOthers,
        atlasHideoutRewardFilter = _settings.AtlasHideoutRewardFilter,
        atlasHideoutUnselected = _settings.AtlasHideoutUnselected ?? new List<string>(),
        atlasRumourHidden = _settings.AtlasRumourHidden ?? new List<string>(),
        atlasRumourArrows = _settings.AtlasRumourArrows ?? new List<string>(),
        atlasNavNearestOnly = _settings.AtlasNavNearestOnly,
        atlasFogLabelRadius = _settings.AtlasFogLabelRadius,
        atlasRouteArrowSpacing = _settings.AtlasRouteArrowSpacing,
        atlasGroups = _settings.AtlasGroups,
    };

    /// <summary>GET /api/features payload: every <see cref="FeatureToggles"/> feature with its live state and
    /// bound toggle hotkey (if any), plus the built-in hotkeys a binding may not reuse.</summary>
    private object ReadFeatures()
    {
        var binds = _settings.ToggleHotkeys ?? new List<ToggleHotkey>();
        return new
        {
            features = FeatureToggles.All.Select(f =>
            {
                var b = binds.FirstOrDefault(h => string.Equals(h.FeatureId, f.Id, StringComparison.OrdinalIgnoreCase));
                return new
                {
                    id = f.Id, name = f.Name, group = f.Group, description = f.Description,
                    enabled = f.Get(_settings), writable = f.ApiWritable, action = f.IsAction, hold = f.IsHold,
                    binding = b is null ? null : new { vk = b.Vk, ctrl = b.Ctrl, alt = b.Alt, shift = b.Shift, label = FeatureToggles.ComboName(b) },
                };
            }),
            builtins = FeatureToggles.BuiltInHotkeys(_settings).Select(x => new { vk = x.Vk, label = x.Label }),
        };
    }

    /// <summary>POST /api/features: <c>{ id, enabled?: bool, binding?: {vk,ctrl,alt,shift} | null }</c>.
    /// Sets the feature on/off (refused for non-API-writable features) and/or binds/clears its
    /// toggle hotkey (refused when the key is a built-in hotkey or a bare modifier). Persists via the normal
    /// settings save; the overlay live-applies side effects from its per-tick settings diff. Null = OK, else error.</summary>
    private string? ApplyFeature(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "empty body";
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return "expected an object";
        var id = root.TryGetProperty("id", out var idv) && idv.ValueKind == JsonValueKind.String ? idv.GetString() : null;
        if (FeatureToggles.TryGet(id) is not { } f) return "unknown feature id";

        var changed = false;
        if (root.TryGetProperty("enabled", out var en))
        {
            if (!TryBool(en, out var on)) return "enabled must be true/false";
            if (!f.ApiWritable) return $"{f.Name} can only be toggled from the keyboard";
            f.Set(_settings, on);
            changed |= !f.IsAction;   // an action fires on "true" and persists nothing
        }
        if (root.TryGetProperty("binding", out var bv))
        {
            // Copy-on-write: the render thread iterates the current list lock-free.
            var list = (_settings.ToggleHotkeys ?? new List<ToggleHotkey>())
                .Where(h => !string.Equals(h.FeatureId, f.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (bv.ValueKind == JsonValueKind.Object)
            {
                if (!bv.TryGetProperty("vk", out var vkv) || !TryInt(vkv, out var vk)) return "binding.vk missing";
                if (FeatureToggles.ValidateBinding(_settings, vk) is { } why) return why;
                static bool Flag(JsonElement o, string k) => o.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.True;
                list.Add(new ToggleHotkey { FeatureId = f.Id, Vk = vk, Ctrl = Flag(bv, "ctrl"), Alt = Flag(bv, "alt"), Shift = Flag(bv, "shift") });
            }
            else if (bv.ValueKind != JsonValueKind.Null) return "binding must be an object or null";
            _settings.ToggleHotkeys = list;
            changed = true;
        }
        if (changed) _settings.Save();
        return null;
    }

    /// <summary>Apply only whitelisted radar/visual keys from a posted JSON object; persists on change.</summary>
    private string[] ApplySettings(string body)
    {
        var applied = new List<string>();
        if (string.IsNullOrWhiteSpace(body)) return applied.ToArray();

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return applied.ToArray();

        foreach (var p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "hideJunk" when TryBool(p.Value, out var b): _settings.HideJunk = b; applied.Add(p.Name); break;
                case "showPath" when TryBool(p.Value, out var b): _settings.ShowPath = b; applied.Add(p.Name); break;
                case "alwaysShowOverlay" when TryBool(p.Value, out var b): _settings.AlwaysShowOverlay = b; applied.Add(p.Name); break;
                case "mapBossLandmarks" when TryBool(p.Value, out var mb): _settings.MapBossLandmarks = mb; applied.Add(p.Name); break;
                case "useCuratedLandmarks" when TryBool(p.Value, out var b): _settings.UseCuratedLandmarks = b; applied.Add(p.Name); break;
                case "landmarkClusterGap" when TryInt(p.Value, out var n): _settings.LandmarkClusterGap = Math.Clamp(n, 0, 64); applied.Add(p.Name); break;
                case "scaleMul" when TryFloat(p.Value, out var f): _settings.ScaleMul = f; applied.Add(p.Name); break;
                case "offX" when TryFloat(p.Value, out var f): _settings.OffX = f; applied.Add(p.Name); break;
                case "offY" when TryFloat(p.Value, out var f): _settings.OffY = f; applied.Add(p.Name); break;
                case "showMonsters" when TryBool(p.Value, out var b): _settings.ShowMonsters = b; applied.Add(p.Name); break;
                case "showTerrain" when TryBool(p.Value, out var b): _settings.ShowTerrain = b; applied.Add(p.Name); break;
                case "showPlayerBlip" when TryBool(p.Value, out var b): _settings.ShowPlayerBlip = b; applied.Add(p.Name); break;
                case "gameIcons" when TryBool(p.Value, out var b): _settings.GameIcons = b; applied.Add(p.Name); break;
                case "mapOpacity" when TryFloat(p.Value, out var f): _settings.MapOpacity = Math.Clamp(f, 0.2f, 1f); applied.Add(p.Name); break;
                case "mapClearCenter" when TryBool(p.Value, out var b): _settings.MapClearCenter = b; applied.Add(p.Name); break;
                case "hideMapOnScreens" when TryBool(p.Value, out var b): _settings.HideMapOnScreens = b; applied.Add(p.Name); break;
                case "gameIconScale" when TryFloat(p.Value, out var f): _settings.GameIconScale = Math.Clamp(f, 0.5f, 2.5f); applied.Add(p.Name); break;
                case "showIconLabels" when TryBool(p.Value, out var b): _settings.ShowIconLabels = b; applied.Add(p.Name); break;
                case "alwaysMarkRareUnique" when TryBool(p.Value, out var b): _settings.AlwaysMarkRareUnique = b; applied.Add(p.Name); break;
                case "rememberRareUnique" when TryBool(p.Value, out var b): _settings.RememberRareUnique = b; applied.Add(p.Name); break;
                case "rememberFinds" when TryBool(p.Value, out var b): _settings.RememberFinds = b; applied.Add(p.Name); break;
                case "reportHotkey" when TryInt(p.Value, out var rk): _settings.ReportHotkey = rk is < 0 or > 0xFE ? 0x73 : rk; applied.Add(p.Name); break;
                case "fpsCap" when TryInt(p.Value, out var n): _settings.FpsCap = n <= 0 ? 0 : Math.Clamp(n, 15, 360); applied.Add(p.Name); break;
                case "hpBarNormal" when TryBool(p.Value, out var b): _settings.HpBarNormal = b; applied.Add(p.Name); break;
                case "hpBarMagic" when TryBool(p.Value, out var b): _settings.HpBarMagic = b; applied.Add(p.Name); break;
                case "hpBarRare" when TryBool(p.Value, out var b): _settings.HpBarRare = b; applied.Add(p.Name); break;
                case "hpBarUnique" when TryBool(p.Value, out var b): _settings.HpBarUnique = b; applied.Add(p.Name); break;
                // Atlas declutter + content-icon + route-chevron options (#3/#4/#5).
                case "atlasHideCompleted" when TryBool(p.Value, out var b): _settings.AtlasHideCompleted = b; applied.Add(p.Name); break;
                case "atlasHideAccessible" when TryBool(p.Value, out var b): _settings.AtlasHideAccessible = b; applied.Add(p.Name); break;
                case "atlasShowContentIcons" when TryBool(p.Value, out var b): _settings.AtlasShowContentIcons = b; applied.Add(p.Name); break;
                case "atlasContentIconSize" when TryFloat(p.Value, out var f): _settings.AtlasContentIconSize = Math.Clamp(f, 12f, 64f); applied.Add(p.Name); break;
                case "atlasShowFogLabels" when TryBool(p.Value, out var b): _settings.AtlasShowFogLabels = b; applied.Add(p.Name); break;
                case "atlasShowRumours" when TryBool(p.Value, out var b): _settings.AtlasShowRumours = b; applied.Add(p.Name); break;
                case "atlasShowBoatLinks" when TryBool(p.Value, out var b): _settings.AtlasShowBoatLinks = b; applied.Add(p.Name); break;
                case "atlasShowPlayerHideouts" when TryBool(p.Value, out var b): _settings.AtlasShowPlayerHideouts = b; applied.Add(p.Name); break;
                case "atlasHideoutOthers" when TryBool(p.Value, out var b): _settings.AtlasHideoutOthers = b; applied.Add(p.Name); break;
                // The panel re-POSTs the whole reward table.
                case "atlasHideoutRewards" when p.Value.ValueKind == JsonValueKind.Array:
                    _settings.AtlasHideoutRewards = (p.Value.Deserialize<List<HideoutRewardRule>>(Json) ?? new())
                        .Where(r => r is { Name: not null } && r.Name.Trim().Length is > 0 and <= 100)
                        .Select(r => new HideoutRewardRule { Name = r.Name.Trim(), Show = r.Show, Star = r.Star, Min = Math.Clamp(r.Min, 1, 1_000_000) })
                        .DistinctBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Take(300).ToList();
                    applied.Add(p.Name);
                    break;
                case "atlasHideoutRewardFilter" when p.Value.ValueKind == JsonValueKind.String:
                    { var hf = (p.Value.GetString() ?? "").Trim(); _settings.AtlasHideoutRewardFilter = hf.Length > 200 ? hf[..200] : hf; applied.Add(p.Name); }
                    break;
                // Player-hideout table checkboxes: the dashboard re-POSTs the whole list of UNCHECKED keys.
                case "atlasHideoutUnselected" when p.Value.ValueKind == JsonValueKind.Array:
                    _settings.AtlasHideoutUnselected = p.Value.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => (x.GetString() ?? "").Trim()).Where(x => x.Length is > 0 and <= 100)
                        .Distinct(StringComparer.Ordinal).Take(1000).ToList();
                    applied.Add(p.Name);
                    break;
                case "atlasRumourHidden" when p.Value.ValueKind == JsonValueKind.Array:
                    _settings.AtlasRumourHidden = p.Value.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => (x.GetString() ?? "").Trim()).Where(x => x.Length is > 0 and <= 200)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
                    applied.Add(p.Name);
                    break;
                case "atlasRumourArrows" when p.Value.ValueKind == JsonValueKind.Array:
                    _settings.AtlasRumourArrows = p.Value.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => (x.GetString() ?? "").Trim()).Where(x => x.Length is > 0 and <= 200)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
                    applied.Add(p.Name);
                    break;
                case "atlasNavNearestOnly" when TryBool(p.Value, out var b): _settings.AtlasNavNearestOnly = b; applied.Add(p.Name); break;
                case "atlasFogLabelRadius" when TryInt(p.Value, out var n): _settings.AtlasFogLabelRadius = Math.Clamp(n, 0, 100); applied.Add(p.Name); break;
                case "atlasRouteArrowSpacing" when TryFloat(p.Value, out var f): _settings.AtlasRouteArrowSpacing = Math.Clamp(f, 1.5f, 18f); applied.Add(p.Name); break;
                // Whole-object writes (the dashboard re-POSTs the full sub-object on edit). Parsed,
                // sanitized/clamped, then swapped in. A malformed sub-object is skipped, not fatal.
                case "styles" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseStyles(p.Value, out var styles)) { _settings.Styles = styles; applied.Add(p.Name); }
                    break;
                case "hpBars" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseHpBars(p.Value, out var hpBars)) { _settings.HpBars = hpBars; applied.Add(p.Name); }
                    break;
                case "terrain" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseTerrain(p.Value, out var terrain)) { _settings.Terrain = terrain; applied.Add(p.Name); }
                    break;
                case "groundItems" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseGroundItems(p.Value, out var gi)) { _settings.GroundItems = gi; applied.Add(p.Name); }
                    break;
                case "priceCheck" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParse<PriceCheckSettings>(p.Value) is { } pc)
                    {
                        pc.Hotkey = pc.Hotkey is < 0 or > 0xFE ? 0x71 : pc.Hotkey; pc.Scale = Math.Clamp(pc.Scale, 0.7, 1.6); pc.AccountName = (pc.AccountName ?? "").Trim();
                        if (pc.Listing is not ("securable" or "available" or "online" or "any")) pc.Listing = "available";
                        _settings.PriceCheck = pc; applied.Add(p.Name);
                    }
                    break;
                case "regexMenu" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParse<RegexMenuSettings>(p.Value) is { } rx) { rx.Hotkey = rx.Hotkey is < 0 or > 0xFE ? 0x75 : rx.Hotkey; _settings.RegexMenu = rx; applied.Add(p.Name); }
                    break;
                case "marketScout" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParse<MarketScoutSettings>(p.Value) is { } ms) { ms.Volume = Math.Clamp(ms.Volume, 5, 100); _settings.MarketScout = ms; applied.Add(p.Name); }
                    break;
                case "autoFlask" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParse<AutoFlaskSettings>(p.Value) is { } fl)
                    {
                        fl.LifeBelow = Math.Clamp(fl.LifeBelow, 5f, 95f);
                        fl.Key = _settings.AutoFlask.Key; _settings.AutoFlask = fl; applied.Add(p.Name);
                    }
                    break;
                case "autoManaFlask" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParse<AutoManaFlaskSettings>(p.Value) is { } mf)
                    {
                        mf.ManaBelow = Math.Clamp(mf.ManaBelow, 5f, 90f);
                        mf.Key = _settings.AutoManaFlask.Key; _settings.AutoManaFlask = mf; applied.Add(p.Name);
                    }
                    break;
                case "hoverPrice" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseHoverPrice(p.Value, out var hp)) { _settings.HoverPrice = hp; applied.Add(p.Name); }
                    break;
                case "monoliths" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseMonoliths(p.Value, out var mono)) { _settings.Monoliths = mono; applied.Add(p.Name); }
                    break;
                case "expeditionPlanner" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseExpeditionPlanner(p.Value, out var ep)) { _settings.ExpeditionPlanner = ep; applied.Add(p.Name); }
                    break;
                case "currencyExchange" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseCurrencyExchange(p.Value, out var ce)) { _settings.CurrencyExchange = ce; applied.Add(p.Name); }
                    break;
                case "temple" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParse<TempleSettings>(p.Value) is { } temple) { _settings.Temple = temple; applied.Add(p.Name); }
                    break;
                // Atlas colour groups (#7): the dashboard re-POSTs the full array on edit.
                case "atlasGroups" when p.Value.ValueKind == JsonValueKind.Array:
                    if (TryParseAtlasGroups(p.Value, out var grps)) { _settings.AtlasGroups = grps; _settings.AtlasGroupsSeeded = true; applied.Add(p.Name); }
                    break;
                // Any other top-level FeatureToggles bool (overlayEnabled, showNavPaths, atlasShowRoute, …) — the
                // registry is the whitelist; non-API-writable features are refused.
                case var k when FeatureToggles.TryGet(k) is { ApiWritable: true } ft && !k.Contains('.') && TryBool(p.Value, out var fb):
                    ft.Set(_settings, fb); applied.Add(p.Name); break;
                // Anything else (apiPort, unknown keys) is ignored by design.
            }
        }

        if (applied.Count > 0) _settings.Save();
        return applied.ToArray();
    }

    private static readonly Regex HexColor = new("^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    /// <summary>Parse the atlas colour-groups array (#7) the dashboard re-POSTs on edit: each entry is
    /// <c>{ name, color (#RRGGBB), maps[] }</c>. Sanitized + capped; a malformed entry is skipped.</summary>
    private static bool TryParseAtlasGroups(JsonElement el, out List<AtlasMapGroup> groups)
    {
        groups = new List<AtlasMapGroup>();
        try
        {
            foreach (var g in el.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object) continue;
                var name = g.TryGetProperty("name", out var nv) && nv.ValueKind == JsonValueKind.String ? (nv.GetString() ?? "").Trim() : "";
                if (name.Length > 64) name = name[..64];
                var color = g.TryGetProperty("color", out var cv) && cv.ValueKind == JsonValueKind.String ? (cv.GetString() ?? "") : "";
                if (!HexColor.IsMatch(color)) color = "#E0B341";
                var maps = new List<string>();
                if (g.TryGetProperty("maps", out var mv) && mv.ValueKind == JsonValueKind.Array)
                    foreach (var m in mv.EnumerateArray())
                        if (m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } ms && maps.Count < 200)
                            maps.Add(ms.Trim());
                groups.Add(new AtlasMapGroup { Name = name, Color = color.ToUpperInvariant(), Maps = maps });
                if (groups.Count >= 64) break;
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>Deserialize + sanitize a full <see cref="RadarStyles"/> from posted JSON. Returns false
    /// (and leaves settings untouched) if the JSON can't be parsed.</summary>
    private static bool TryParseStyles(JsonElement el, out RadarStyles styles)
    {
        styles = new RadarStyles();
        try
        {
            var parsed = JsonSerializer.Deserialize<RadarStyles>(el.GetRawText(), Json);
            if (parsed == null) return false;
            foreach (var ic in new[] { parsed.MonsterNormal, parsed.MonsterMagic, parsed.MonsterRare, parsed.MonsterUnique,
                                       parsed.Player, parsed.Npc, parsed.ChestRare, parsed.ChestUnique, parsed.Transition, parsed.Poi, parsed.Landmark })
                SanitizeIcon(ic);
            parsed.Mechanics ??= new List<MechanicStyle>();
            if (parsed.Mechanics.Count > 24) parsed.Mechanics = parsed.Mechanics.Take(24).ToList();
            foreach (var m in parsed.Mechanics)
            {
                m.Shape = IconLibrary.Canonical(m.Shape) ?? "Circle";
                m.Color = m.Color != null && HexColor.IsMatch(m.Color) ? m.Color.ToUpperInvariant() : "#FFFFFF";
                m.Opacity = Math.Clamp(m.Opacity, 0f, 1f);
                m.Size = Math.Clamp(m.Size, 0.5f, 40f);
                m.Name = (m.Name ?? "").Trim();
                if (m.Name.Length > 40) m.Name = m.Name[..40];
                m.Match ??= new List<string>();
                m.Match = m.Match.Where(x => !string.IsNullOrWhiteSpace(x))
                                 .Select(x => x.Trim() is var t && t.Length > 64 ? t[..64] : x.Trim())
                                 .Take(8).ToList();
                // Keep only valid EntityCategory names (canonicalized), deduped. Empty = applies to all.
                m.Categories ??= new List<string>();
                m.Categories = m.Categories
                    .Select(x => Enum.TryParse<Poe2Live.EntityCategory>(x, ignoreCase: true, out var c) ? c.ToString() : null)
                    .Where(x => x != null).Distinct().ToList()!;
            }
            styles = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static void SanitizeIcon(IconStyle s)
    {
        s.Shape = IconLibrary.Canonical(s.Shape) ?? "Circle";
        s.Color = s.Color != null && HexColor.IsMatch(s.Color) ? s.Color.ToUpperInvariant() : "#FFFFFF";
        s.Opacity = Math.Clamp(s.Opacity, 0f, 1f);
        s.Size = Math.Clamp(s.Size, 0.5f, 40f);
    }

    /// <summary>Return <paramref name="c"/> upper-cased if it's a valid #RRGGBB, else <paramref name="fallback"/>.</summary>
    private static string ValidHexOr(string? c, string fallback)
        => c != null && HexColor.IsMatch(c) ? c.ToUpperInvariant() : fallback;

    /// <summary>Deserialize + clamp a full <see cref="HpBarSettings"/> from posted JSON.</summary>
    private static bool TryParseHpBars(JsonElement el, out HpBarSettings hp)
    {
        hp = new HpBarSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<HpBarSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.Height = Math.Clamp(parsed.Height, 1f, 30f);
            parsed.OffsetX = Math.Clamp(parsed.OffsetX, -200f, 200f);
            parsed.OffsetY = Math.Clamp(parsed.OffsetY, -200f, 200f);
            parsed.WidthNormal = Math.Clamp(parsed.WidthNormal, 4f, 400f);
            parsed.WidthMagic = Math.Clamp(parsed.WidthMagic, 4f, 400f);
            parsed.WidthRare = Math.Clamp(parsed.WidthRare, 4f, 400f);
            parsed.WidthUnique = Math.Clamp(parsed.WidthUnique, 4f, 400f);
            parsed.BorderNormal = Math.Clamp(parsed.BorderNormal, 0f, 20f);
            parsed.BorderMagic = Math.Clamp(parsed.BorderMagic, 0f, 20f);
            parsed.BorderRare = Math.Clamp(parsed.BorderRare, 0f, 20f);
            parsed.BorderUnique = Math.Clamp(parsed.BorderUnique, 0f, 20f);
            parsed.BorderColorNormal = ValidHexOr(parsed.BorderColorNormal, "#FF3333");
            parsed.BorderColorMagic = ValidHexOr(parsed.BorderColorMagic, "#73A6FF");
            parsed.BorderColorRare = ValidHexOr(parsed.BorderColorRare, "#FFD926");
            parsed.BorderColorUnique = ValidHexOr(parsed.BorderColorUnique, "#FF7300");
            hp = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Deserialize + sanitize a full <see cref="TerrainSettings"/> from posted JSON. Colors are
    /// validated as #RRGGBB (falling back to the defaults) and opacities clamped to 0..1.</summary>
    private static bool TryParseTerrain(JsonElement el, out TerrainSettings t)
    {
        t = new TerrainSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<TerrainSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.InteriorColor = parsed.InteriorColor != null && HexColor.IsMatch(parsed.InteriorColor) ? parsed.InteriorColor.ToUpperInvariant() : "#506482";
            parsed.EdgeColor = parsed.EdgeColor != null && HexColor.IsMatch(parsed.EdgeColor) ? parsed.EdgeColor.ToUpperInvariant() : "#3CDCFF";
            parsed.InteriorOpacity = Math.Clamp(parsed.InteriorOpacity, 0f, 1f);
            parsed.EdgeOpacity = Math.Clamp(parsed.EdgeOpacity, 0f, 1f);
            t = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryParseExpeditionPlanner(JsonElement el, out ExpeditionPlannerSettings s)
    {
        s = new ExpeditionPlannerSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<ExpeditionPlannerSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.BaseRange = Math.Clamp(parsed.BaseRange, 20f, 1000f);
            parsed.BaseRadius = Math.Clamp(parsed.BaseRadius, 5f, 300f);
            parsed.MapRange = Math.Clamp(parsed.MapRange, 20f, 1000f);
            parsed.MapRadius = Math.Clamp(parsed.MapRadius, 5f, 300f);
            parsed.ExtraRangePct = Math.Clamp(parsed.ExtraRangePct, -90f, 500f);
            parsed.ExtraRadiusPct = Math.Clamp(parsed.ExtraRadiusPct, -90f, 500f);
            parsed.DefaultExplosives = Math.Clamp(parsed.DefaultExplosives, 0, 100);
            parsed.MapExplosives = Math.Clamp(parsed.MapExplosives, 0, 100);
            parsed.TierWeight = Math.Clamp(parsed.TierWeight, 0f, 5f);
            parsed.MatchTolerance = Math.Clamp(parsed.MatchTolerance, 5f, 200f);
            parsed.OverlapPenalty = Math.Clamp(parsed.OverlapPenalty, 0f, 20f);
            static float F(float v, float lo, float hi, float def) => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : def;
            parsed.NextCircles = Math.Clamp(parsed.NextCircles, 0, 5);
            parsed.DetailMaxDist = F(parsed.DetailMaxDist, 0f, 1000f, 80f);
            parsed.ChangeMinGainPct = F(parsed.ChangeMinGainPct, 0f, 1000f, 15f);
            parsed.RerollCostMultiple = F(parsed.RerollCostMultiple, 0f, 100f, 2f);
            parsed.RerollAggressiveCostMultiple = F(parsed.RerollAggressiveCostMultiple, 0f, 1000f, 8f);
            parsed.RerollMaxPerMap = Math.Clamp(parsed.RerollMaxPerMap, 0, 99);
            parsed.RerollMaxPerMapAggressive = Math.Clamp(parsed.RerollMaxPerMapAggressive, 0, 99);
            parsed.FallbackVerisiumEx = F(parsed.FallbackVerisiumEx, 0f, 100000f, 20f);
            parsed.FallbackExPerDiv = F(parsed.FallbackExPerDiv, 1f, 100000f, 355f);
            parsed.RemnantWeightPerDiv = F(parsed.RemnantWeightPerDiv, 0f, 1000f, 20f);
            parsed.HighValueDiv = F(parsed.HighValueDiv, 0f, 1000f, 1f);
            parsed.ReplanChestMinWeight = F(parsed.ReplanChestMinWeight, 0f, 1000f, 6f);
            parsed.RerollMinHoles = Math.Clamp(parsed.RerollMinHoles, 0, 12);
            parsed.RerollKeepTier = Math.Clamp(parsed.RerollKeepTier, 1, 6);
            parsed.Weights ??= new ExpeditionTargetWeights();
            var w = parsed.Weights;
            static float W(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 100f) : 1f;
            w.CurrencyRare = W(w.CurrencyRare); w.Unique = W(w.Unique); w.Runes = W(w.Runes); w.Maps = W(w.Maps);
            w.Currency = W(w.Currency); w.Generic = W(w.Generic); w.Marker = W(w.Marker); w.Relic = W(w.Relic);
            s = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryParseMonoliths(JsonElement el, out MonolithSettings m)
    {
        m = new MonolithSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<MonolithSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.HighlightMinEx = Math.Max(0, parsed.HighlightMinEx);
            parsed.MinRewardEx = Math.Max(0, parsed.MinRewardEx);
            parsed.MinValueEx = Math.Max(0, parsed.MinValueEx);
            parsed.PanelMaxDistance = Math.Max(0, parsed.PanelMaxDistance);
            m = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryParseGroundItems(JsonElement el, out GroundItemSettings g)
    {
        g = new GroundItemSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<GroundItemSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.HighlightMinEx = Math.Max(0, parsed.HighlightMinEx);
            parsed.UniqueMinEx = Math.Max(0, parsed.UniqueMinEx);
            parsed.CurrencyMinEx = Math.Max(0, parsed.CurrencyMinEx);
            parsed.OtherMinEx = Math.Max(0, parsed.OtherMinEx);
            parsed.MinQuantity = Math.Clamp(parsed.MinQuantity, 0, 100000);
            parsed.League = (parsed.League ?? "").Trim();
            parsed.Categories = (parsed.Categories ?? new())
                .Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToList();
            g = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Deserialize + sanitize a full <see cref="HoverPriceSettings"/> from posted JSON.
    /// Mirrors <see cref="TryParseGroundItems"/>. Returns false (settings untouched) on a parse failure.</summary>
    private static bool TryParseHoverPrice(JsonElement el, out HoverPriceSettings h)
    {
        h = new HoverPriceSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<HoverPriceSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.HighlightMinEx = Math.Max(0, parsed.HighlightMinEx);
            parsed.PriceUnit = Pricing.PriceBook.NormalizeUnit(parsed.PriceUnit);
            if (parsed.UnitHotkey < 0 || parsed.UnitHotkey > 0xFE) parsed.UnitHotkey = 0x7A;
            h = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>A settings object with nothing to clamp; null (settings untouched) on a parse failure.</summary>
    private static T? TryParse<T>(JsonElement el) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(el.GetRawText(), Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>Deserialize + sanitize a full <see cref="CurrencyExchangeSettings"/> from posted JSON.
    /// Mirrors <see cref="TryParseGroundItems"/>. Returns false (settings untouched) on a parse failure.</summary>
    private static bool TryParseCurrencyExchange(JsonElement el, out CurrencyExchangeSettings c)
    {
        c = new CurrencyExchangeSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<CurrencyExchangeSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.MaxRows = Math.Clamp(parsed.MaxRows, 1, 64);
            c = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>The navigation selection as a list of {id, slot} objects (for the GET/POST payloads).</summary>
    private object[] NavSelection()
        => _navGet().Select(s => (object)new { id = s.Id, slot = s.Slot }).ToArray();

    /// <summary>Apply a posted nav command: {"toggle":"&lt;id&gt;"} toggles that target; {"clear":true}
    /// clears the whole selection. Anything else is ignored. Draw-only — sends nothing to the game.</summary>
    private void ApplyNav(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("clear", out var clear) && clear.ValueKind == JsonValueKind.True)
        {
            _navClear();
            return;
        }
        if (root.TryGetProperty("toggle", out var toggle) && toggle.ValueKind == JsonValueKind.String)
        {
            var id = toggle.GetString();
            if (!string.IsNullOrEmpty(id)) _navToggle(id);
        }
    }

    /// <summary>Apply a posted hidden-list command: {"add":"&lt;pattern&gt;"} adds a cull pattern,
    /// {"remove":"&lt;pattern&gt;"} removes one, {"clear":true} clears all. A pattern may be a literal
    /// substring or a <c>*</c>/<c>?</c> glob. Affects only what the overlay draws/serves — never the game.</summary>
    private void ApplyHidden(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("clear", out var clear) && clear.ValueKind == JsonValueKind.True)
        {
            _hidden.Clear();
            return;
        }
        if (root.TryGetProperty("add", out var add) && add.ValueKind == JsonValueKind.String)
        {
            var p = add.GetString();
            if (!string.IsNullOrWhiteSpace(p)) _hidden.Add(p);
        }
        if (root.TryGetProperty("remove", out var remove) && remove.ValueKind == JsonValueKind.String)
        {
            var p = remove.GetString();
            if (!string.IsNullOrWhiteSpace(p)) _hidden.Remove(p);
        }
    }

    private static string? Str(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string SanitizeColor(string? c)
        => c != null && HexColor.IsMatch(c) ? c.ToUpperInvariant() : "#FFFFFF";

    private static string SanitizeShape(string? s)
        => IconLibrary.Canonical(s ?? "") ?? "Diamond";

    private static float SanitizeSize(JsonElement o, float fallback)
        => o.TryGetProperty("size", out var v) && TryFloat(v, out var f) ? Math.Clamp(f, 0.5f, 40f) : fallback;

    /// <summary>Replace the entire ordered display ruleset from a POST <c>{"rules":[...]}</c> — the
    /// dashboard owns the array and re-posts it on every edit (add / remove / reorder / toggle / field
    /// change), the same whole-object pattern <c>styles</c> uses. Each rule is sanitized. Also accepts
    /// <c>{"clear":true}</c>. Render-only — never touches the game.</summary>
    private void ApplyDisplayRules(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("clear", out var cl) && TryBool(cl, out var c) && c)
        {
            _displayRules.Replace(Array.Empty<DisplayRule>());
            return;
        }
        if (!root.TryGetProperty("rules", out var arr) || arr.ValueKind != JsonValueKind.Array) return;

        var list = JsonSerializer.Deserialize<List<DisplayRule>>(arr.GetRawText(), Json) ?? new();
        if (list.Count > 300) list = list.GetRange(0, 300); // sanity cap
        foreach (var r in list) SanitizeRule(r);
        _displayRules.Replace(list);
    }

    // Valid rule categories: the entity categories plus the pseudo-category "Tile" (matches terrain
    // tiles by path instead of an entity).
    private static readonly string[] CategoryNames = Enum.GetNames<Poe2Live.EntityCategory>().Append("Tile").ToArray();

    /// <summary>Clamp/validate a posted rule in place: known icon shape, #RRGGBB color, 0..1 opacity,
    /// size 0.5..40, valid category names, valid condition enums (else null = "any"), trimmed text.</summary>
    private static void SanitizeRule(DisplayRule r)
    {
        r.Name = (r.Name ?? "").Trim();
        if (r.Name.Length > 60) r.Name = r.Name[..60];
        r.Categories = (r.Categories ?? new())
            .Select(c => CategoryNames.FirstOrDefault(n => string.Equals(n, c, StringComparison.OrdinalIgnoreCase)))
            .Where(c => c != null).Select(c => c!).Distinct().ToList();
        r.Match = (r.Match ?? new()).Select(m => (m ?? "").Trim()).Where(m => m.Length > 0).Take(32).ToList();
        r.Rarity    = OneOf(r.Rarity, "Normal", "Magic", "Rare", "Unique");
        r.Reaction  = OneOf(r.Reaction, "Hostile", "Friendly");
        r.Life      = OneOf(r.Life, "Alive", "Dead");
        r.Chest     = OneOf(r.Chest, "Opened", "Unopened");
        r.Poi       = OneOf(r.Poi, "Yes", "No");
        r.Encounter = OneOf(r.Encounter, "Active", "Complete");
        r.Shape = SanitizeShape(r.Shape);
        r.Icon = r.Icon == GameIcons.None || GameIcons.Has(r.Icon) ? r.Icon : null;
        r.Color = SanitizeColor(r.Color);
        r.Opacity = Math.Clamp(r.Opacity, 0f, 1f);
        r.Size = Math.Clamp(r.Size, 0.5f, 40f);
        r.Label = string.IsNullOrWhiteSpace(r.Label) ? null : r.Label.Trim();
        if (r.Label is { Length: > 60 }) r.Label = r.Label[..60];
    }

    private static string? OneOf(string? v, params string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        foreach (var a in allowed) if (string.Equals(v, a, StringComparison.OrdinalIgnoreCase)) return a;
        return null;
    }

    /// <summary>Apply a Landmarks-tab command to the curated-label overlay:
    /// <list type="bullet">
    /// <item>{"set":{area,pattern,label}} — add / rename (string label) or suppress (null/blank label)</item>
    /// <item>{"remove":{area,pattern}} — delete the user entry (reverts to the baked label, if any)</item>
    /// <item>{"import":{area:{pattern:label|null}}} — replace the whole user overlay</item>
    /// </list>
    /// Edits curated labels only — never the game.</summary>
    private void ApplyLandmarks(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("import", out var imp) && imp.ValueKind == JsonValueKind.Object)
        {
            try { _landmarkStore.Import(JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string?>>>(imp.GetRawText())); }
            catch { /* ignore malformed import */ }
            return;
        }
        if (root.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.Object)
        {
            var area = Str(set, "area"); var pattern = Str(set, "pattern");
            var label = set.TryGetProperty("label", out var lv) && lv.ValueKind == JsonValueKind.String ? lv.GetString() : null;
            label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();   // blank → suppress
            if (!string.IsNullOrWhiteSpace(area) && !string.IsNullOrWhiteSpace(pattern))
                _landmarkStore.Set(area!.Trim(), pattern!.Trim(), label);
        }
        if (root.TryGetProperty("remove", out var rem) && rem.ValueKind == JsonValueKind.Object)
        {
            var area = Str(rem, "area"); var pattern = Str(rem, "pattern");
            if (!string.IsNullOrWhiteSpace(area) && !string.IsNullOrWhiteSpace(pattern))
                _landmarkStore.Remove(area!.Trim(), pattern!.Trim());
        }
    }

    private static bool TryBool(JsonElement e, out bool v)
    {
        if (e.ValueKind == JsonValueKind.True) { v = true; return true; }
        if (e.ValueKind == JsonValueKind.False) { v = false; return true; }
        v = false; return false;
    }

    private static bool TryFloat(JsonElement e, out float v)
    {
        if (e.ValueKind == JsonValueKind.Number && e.TryGetSingle(out v)) return true;
        v = 0f; return false;
    }

    private static bool TryInt(JsonElement e, out int v)
    {
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out v)) return true;
        v = 0; return false;
    }


    /// <summary>The /state payload (also part of the problem reports).</summary>
    internal static object StatePayload(RadarState s)
    {
        var counts = s.Entities.GroupBy(e => e.Category)
            .ToDictionary(g => g.Key.ToString(), g => g.Count());
        return new
        {
            // Character name + level intentionally omitted (privacy: this endpoint is local
            // but unauthenticated, and screenshots/streams shouldn't leak the character).
            s.InGame, areaCode = s.AreaCode, areaHash = s.AreaHash, areaLevel = s.AreaLevel,
            areaName = ZoneGuide.Shared.FriendlyName(s.AreaCode),
            areaAct = ZoneGuide.Shared.Area(s.AreaCode)?.Act ?? 0,
            mapVisible = s.MapVisible, zoom = s.Zoom,
            hpPct = s.HpPct, manaPct = s.ManaPct, esPct = s.EsPct, flask = s.FlaskStatus, manaFlask = s.ManaFlaskStatus,
            player = new { x = s.Player.X, y = s.Player.Y },
            entityCount = s.Entities.Count,
            poiCount = s.Entities.Count(e => e.Poi),
            landmarkCount = s.Landmarks.Count,
            counts,
            worldMs = s.WorldMs, renderMs = s.RenderMs, fps = s.Fps,
            // Runeshape monoliths in the area (slot count + anchor + priced reward set) for the
            // dashboard's Monolith Rewards card. Rewards are pre-sorted by value, server-side.
            monoliths = (s.Monoliths ?? Array.Empty<MonolithMarker>()).Select(m => new
            {
                holes = m.Holes, unique = m.IsUnique, collected = m.Collected, anchor = m.AnchorName,
                bestEx = m.BestEx, bestName = m.BestName, bestTrade = m.BestTrade, color = m.Color,
                rewards = m.Rewards.Select(r => new { name = r.Name, count = r.Count, ex = r.Ex, size = r.Size, runes = r.Runes, trade = r.Trade, pending = r.Pending }),
            }),
            // Currency-exchange live order book (when the exchange panel is open) for the dashboard
            // depth card + autonomous verification. Ratio = Get/Give; cum = running stock total.
            currencyExchange = new
            {
                open = s.ExchangeOpen,
                summary = s.ExchangeSummary,
                haveQty = s.ExchangeHaveQty,
                fillNote = s.ExchangeFillNote,
                offered = (s.ExchangeOffered ?? Array.Empty<ExchangeRow>()).Select(r => new { ratio = r.Ratio, stock = r.Stock, cum = r.CumStock, rec = r.Recommended }),
                wanted = (s.ExchangeWanted ?? Array.Empty<ExchangeRow>()).Select(r => new { ratio = r.Ratio, stock = r.Stock, cum = r.CumStock, rec = r.Recommended }),
            },
            // Grand Expedition planner: phase + compact header + the FULL list (the overlay panel shows only the remnants
            // needing action unless its full-list toggle is on). Null when not in a Grand Expedition area / disabled.
            expeditionPlan = s.ExpeditionPlan is not { } ep ? null : new
            {
                title = ep.Title, phase = ExpeditionPlanView.PhaseName(ep.Phase), header = ep.Header, actions = ep.ActionLines, lines = ep.FullLines,
                remnants = ep.Remnants.OrderBy(r => r.Order == 0 ? int.MaxValue : r.Order).Select(r => new
                {
                    order = r.Order, decision = r.Decision.ToString(), tag = r.Tag, details = r.Details, done = r.Done, missed = r.Missed,
                }),
            },
        };
    }

    /// <summary>Current session log path (redacted) + size, for the dashboard Diagnostics tab.</summary>
    private static object DiagStatus() => new
    {
        logPath = Diagnostics.RadarLog.Redact(Diagnostics.RadarLog.SessionPath),
        logBytes = Diagnostics.RadarLog.SessionBytes,
        logCapBytes = Diagnostics.RadarLog.MaxSessionBytes,
        capped = Diagnostics.RadarLog.Capped,
        exportDir = Diagnostics.RadarLog.Redact(Diagnostics.RadarLog.ExportDir), reportDir = Diagnostics.RadarLog.Redact(Diagnostics.BugReport.Dir),
    };

    private static bool IsLoopbackHost(HttpListenerRequest req)
    {
        var host = req.UserHostName; // includes port, e.g. "localhost:7777"
        if (string.IsNullOrEmpty(host)) return false;
        // Any site can post to localhost with the right Host; the browser then says which site it was in Origin.
        if (req.Headers["Origin"] is { } origin && !origin.Equals("http://" + host, StringComparison.OrdinalIgnoreCase)) return false;
        var name = host.Split(':')[0];
        return name is "localhost" or "127.0.0.1" or "[::1]" or "::1";
    }

    private static string ReadBody(HttpListenerContext ctx)
    {
        using var r = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        return r.ReadToEnd();
    }

    private static float Dist(System.Numerics.Vector2 a, System.Numerics.Vector2 b)
        => (a - b).Length();

    private static void Write(HttpListenerContext ctx, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        // Read-only API: no Access-Control-Allow-Origin header, so a browser on another origin
        // cannot read these responses. The dashboard is served same-origin from "/".
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }

    private static void WriteHtml(HttpListenerContext ctx, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }

    private static void TryWrite(HttpListenerContext ctx, int status, string body)
    {
        try { Write(ctx, status, body); } catch { /* client gone */ }
    }

    public void Dispose()
    {
        _running = false;
        try { _listener.Stop(); } catch { }
        _listener.Close();
    }
}

/// <summary>Immutable snapshot published by the tick loop for the API to serve.</summary>
public sealed record RadarState(
    bool InGame,
    uint AreaHash,
    int AreaLevel,
    bool MapVisible,
    float Zoom,
    System.Numerics.Vector2 Player,
    IReadOnlyList<Poe2Live.EntityDot> Entities,
    IReadOnlyList<Poe2Live.Landmark> Landmarks,
    float HpPct,
    float ManaPct,
    float EsPct,
    string AreaCode,
    string CharName,
    int CharLevel,
    // Threading validation timers: the last world-pass duration (background thread) and the last
    // render-frame duration (render thread), in milliseconds. Surfaced via /state for stress-testing.
    float WorldMs = 0,
    float RenderMs = 0,
    // Runeshape monoliths in the current area (slot count, anchor, best value + full priced reward set) —
    // served to the dashboard's Monolith Rewards card. Empty when none / feature disabled.
    IReadOnlyList<MonolithMarker>? Monoliths = null,
    // Measured effective render FPS (rolling window) — for verifying the overlay actually hits FpsCap.
    float Fps = 0,
    // Currency-exchange live order book (when the exchange panel is open): per-side ladder rows + summary.
    bool ExchangeOpen = false,
    string ExchangeSummary = "",
    IReadOnlyList<ExchangeRow>? ExchangeOffered = null,
    IReadOnlyList<ExchangeRow>? ExchangeWanted = null,
    int ExchangeHaveQty = 0,
    string ExchangeFillNote = "",
    // Grand Expedition plan (phase, top line, remnant decisions, full list) — the dashboard's full-list card. Null = none.
    ExpeditionPlanView? ExpeditionPlan = null,
    string FlaskStatus = "Off",               // what the automatic life flask is doing (LifeFlask.Status)
    string ManaFlaskStatus = "Off")           // and the mana flask
{
    public static readonly RadarState Empty =
        new(false, 0, 0, false, 0, System.Numerics.Vector2.Zero,
            Array.Empty<Poe2Live.EntityDot>(), Array.Empty<Poe2Live.Landmark>(), 100, 100, 100, "", "", 0);
}
