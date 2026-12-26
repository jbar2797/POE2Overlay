using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using POE2Overlay.App.Config;
using POE2Overlay.App.Diagnostics;
using POE2Overlay.App.Native;
using POE2Overlay.App.Web;
using POE2Overlay.Core.Game;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Overlay.App;

/// <summary>The problem report (F4, or the panel's Diagnostics page): the moment is caught by each loop on its own data, then written on a worker.
/// The render loop gives the picture and what the map does with each thing, the world loop what the game says about them.</summary>
public sealed partial class RadarApp
{
    private sealed class ReportJob(string note, bool fromPanel)
    {
        public readonly string Note = note;
        public readonly bool FromPanel = fromPanel;
        public readonly DateTime At = DateTime.Now;
        public readonly TaskCompletionSource<string> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BugReport.Picture? Picture;
        public IReadOnlyList<OverlayRenderer.MapTrace> Map = [];
        public object? Frame;                                       // what the render loop saw
        public IReadOnlyList<ReportThing> Things = [];
        public object? World = "The world loop did not answer within 3 seconds: it is stuck, or very slow.";
        public int Written;
    }

    /// <summary>One entity of the report. <see cref="Map"/> is what the large map does with it.</summary>
    private sealed record ReportThing(string From, uint Id, string Path, string Name, string Category, string Rarity, int Dist, float X, float Y, int Hp, int HpMax, byte Reaction, bool Targetable,
        bool Opened, bool IconComplete, bool Done, bool Poi, string IconFirst, string IconNow, IReadOnlyList<long> States, bool? TargetableRaw, IReadOnlyList<string> Components,
        IReadOnlyList<string> Mods, string? Item, string Map, string? Rule, string? Icon, float ScreenX, float ScreenY);

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Timings _worldTimes = new(), _frameTimes = new();      // since the area was entered
    private readonly Lock _reportLock = new();
    private ReportJob? _report, _reportForRender, _reportForWorld;
    private bool _reportKeyDown;
    private DateTime _areaSince = DateTime.Now;

    /// <summary>Asks for a report. While one is being written, that one is the answer.</summary>
    private Task<string> SaveReport(string note, bool fromPanel)
    {
        lock (_reportLock)
        {
            if (_report is { Done.Task.IsCompleted: false } running) return running.Done.Task;
            var job = _report = new ReportJob(note, fromPanel);
            if (note.Length > 0) RadarLog.Note(note);
            Volatile.Write(ref _reportForRender, job);
            return job.Done.Task;
        }
    }

    /// <summary>The report key, once per press. Not with Alt: Alt+F4 closes the game.</summary>
    private void HandleReportKey()
    {
        var key = _settings.ReportHotkey;
        var down = key > 0 && Down(key) && !Down(0x12);
        if (down && !_reportKeyDown && _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd && !_settings.ToggleHotkeys.Any(h => h.Vk == key))
            _ = SaveReport("", fromPanel: false).ContinueWith(t => ShowToast(t.IsCompletedSuccessfully ? "Problem report saved." : "The problem report could not be saved.", 3000), TaskScheduler.Default);
        _reportKeyDown = down;
    }

    /// <summary>Render loop, after a frame: the picture and the map's decisions.</summary>
    private void FillReport(RenderContext ctx, bool gameInFront)
    {
        if (Interlocked.Exchange(ref _reportForRender, null) is not { } job) return;
        try
        {
            if (OverlayNative.CaptureScreen(_window.OriginX, _window.OriginY, _window.Width, _window.Height) is { } pixels) job.Picture = new(pixels, _window.Width, _window.Height);
            job.Map = ctx.InGame ? _renderer.Explain(ctx) : [];
            job.Frame = new
            {
                gameInFront, window = new { ctx.WindowWidth, ctx.WindowHeight, ctx.UiMargin }, ctx.InGame, mapOpen = ctx.Map.IsVisible, map = new { ctx.Map.ShiftX, ctx.Map.ShiftY, ctx.Map.Zoom },
                screen = ctx.Screen.ToString(), ctx.AtlasOpen, temple = ctx.Temple != null, exchange = ctx.ExchangeOpen, controller = _controllerMode, gameWindows = ctx.GameWindows, areaHash = _areaHash,
                player = new { x = ctx.PlayerGrid.X, y = ctx.PlayerGrid.Y }, terrain = ctx.Terrain is { } t ? new { t.Width, t.Height, outlines = t.Outline.Count, heights = t.Height16 != null } : null,
                healthBars = ctx.HpBarTargets?.Count ?? 0, groundPrices = ctx.ItemLabels?.Count ?? 0, lootPrices = ctx.LootTags?.Count ?? 0, routes = ctx.SelectedPaths.Count, monoliths = ctx.Monoliths?.Count ?? 0,
            };
        }
        catch (Exception ex) { job.Frame = new { error = ex.ToString() }; }
        Volatile.Write(ref _reportForWorld, job);
        _ = Task.Delay(3000).ContinueWith(_ => { if (Interlocked.CompareExchange(ref _reportForWorld, null, job) == job) WriteReport(job); }, TaskScheduler.Default);
    }

    /// <summary>World loop, after a pass: what the game says about everything around.</summary>
    private void FillReport(bool inGame, nint inGameState, nint areaInstance, nint localPlayer)
    {
        if (Interlocked.Exchange(ref _reportForWorld, null) is not { } job) return;
        try
        {
            if (!inGame) job.World = "Not in an area: menu, loading or character screen.";
            else
            {
                var map = job.Map.Where(m => m.Id != 0).GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.Last());
                var things = new List<ReportThing>();
                void Take(string from, IEnumerable<Poe2Live.EntityDot> dots)
                {
                    foreach (var e in dots)
                    {
                        var i = _live.Inspect(e.Address); var m = map.GetValueOrDefault(e.Id);
                        things.Add(new ReportThing(from, e.Id, e.Metadata, EntityNameResolver.Shared.ResolveOrShorten(e.Metadata), e.Category.ToString(), e.Rarity.ToString(), (int)NumVec2.Distance(e.Grid, _worldPlayer),
                            e.Grid.X, e.Grid.Y, e.HpCur, e.HpMax, e.Reaction, e.Targetable, e.Opened, e.IconComplete, e.Done, e.Poi, e.IconId, i.IconNow, i.States, i.Targetable, i.Components, e.ModList,
                            e.ItemName ?? e.ItemArt, m.What ?? (e.Address == localPlayer ? "the player" : _hidden.IsHidden(e.Metadata) ? "no: on the list of hidden things" : from == "awake" ? (e.Category == Poe2Live.EntityCategory.Monster && _entities.Any(o => o.Address != e.Address && o.Metadata == e.Metadata && o.Grid == e.Grid) ? "no: part of the same monster" : "no: just appeared") : "no: out of the map's memory"), m.Rule, m.Icon, m.X, m.Y));
                    }
                }
                // Read again, whole: what the player hid is dropped from _entities.
                Take("awake", _live.Entities(areaInstance, localPlayer));
                Take("asleep", _live.SleepingAll(areaInstance));
                var known = things.Select(t => t.Id).ToHashSet();
                Take("remembered", _remembered.Where(e => !known.Contains(e.Id)));      // gone from the game's lists, still on our map
                job.Things = things.OrderBy(t => t.Dist).ToArray();
                job.World = new
                {
                    monsterReadings = new { _live.MonsterReads.FlagTrusted, _live.MonsterReads.FlagBroken, _live.MonsterReads.HealthBroken },
                    panels = _live.OpenPanels(inGameState, _window.Width, _window.Height), targets = _navTargets, selected = SnapshotSelection(), landmarks = _landmarks,
                    atlas = _atlasRender.Open ? AtlasJson() : null,
                };
            }
        }
        catch (Exception ex) { job.World = new { error = ex.ToString() }; }
        _ = Task.Run(() => WriteReport(job));
    }

    private void WriteReport(ReportJob job)
    {
        if (Interlocked.Exchange(ref job.Written, 1) != 0) return;
        try
        {
            static object? Part(Func<object?> f) { try { return f(); } catch (Exception ex) { return new { error = ex.Message }; } }
            var state = _state; var json = JsonSerializer.Serialize(new
            {
                takenAt = job.At, job.Note, job.FromPanel, version = VersionJson(),
                process = new { name = _process.ProcessName, pid = _process.ProcessId, moduleBase = $"0x{_process.MainModuleBase:X}", moduleSize = $"0x{_process.MainModuleSize:X}" },
                area = new { state.AreaCode, name = _areaName, state.AreaLevel, state.AreaHash, since = _areaSince },
                frame = job.Frame, world = job.World, state = Part(() => ApiServer.StatePayload(state)),
                things = job.Things, landmarksOnMap = job.Map.Where(m => m.Kind == "landmark"),
                patch = Part(PatchJson), performance = PerformanceJson(), settings = Part(() => _api.ReadSettings()), rules = Part(() => _displayRules.All),
            }, ReportJson);
            job.Done.SetResult(BugReport.Write(state.AreaCode, Summary(job, state), json, job.Picture));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[report] {ex}");
            job.Done.SetException(ex);
        }
    }

    private object PerformanceJson() => new
    {
        framesPerSecond = _fps, frame = _frameTimes.Rows(), world = _worldTimes.Rows(),
        memoryMb = GC.GetTotalMemory(false) / 1048576, collections = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) }, pausesMs = GC.GetTotalPauseDuration().TotalMilliseconds,
        upMinutes = (DateTime.Now - RadarLog.StartedAt).TotalMinutes, processorSeconds = Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds,
    };

    /// <summary>The page to read first: where, what the player said, what is near and what the map does with it, and what is slow.</summary>
    private string Summary(ReportJob job, RadarState state)
    {
        var b = new StringBuilder();
        b.AppendLine($"POE2Overlay {Updater.Current}, problem report of {job.At:yyyy-MM-dd HH:mm:ss}{(job.FromPanel ? ", from the panel" : "")}");
        b.AppendLine($"Note: {(job.Note.Length > 0 ? job.Note : "(none)")}");
        b.AppendLine(state.InGame ? $"Area: {_areaName} ({state.AreaCode}), level {state.AreaLevel}, entered {(DateTime.Now - _areaSince).TotalMinutes:0.0} min ago" : "Area: none (menu, loading or character screen)");
        b.AppendLine($"Player: {state.Player.X:0}, {state.Player.Y:0}. Large map {(state.MapVisible ? "open" : "closed")}. {(_controllerMode ? "Controller" : "Mouse and keyboard")}. Window {_window.Width}x{_window.Height}.");
        if (_settings.AutoFlask.Enabled) b.AppendLine($"Automatic life flask: below {_settings.AutoFlask.LifeBelow:0} %. {FlaskStatus}.");
        if (_settings.AutoManaFlask.Enabled) b.AppendLine($"Automatic mana flask: below {_settings.AutoManaFlask.ManaBelow:0} %. {ManaFlaskStatus}.");
        b.AppendLine(PatchSummary());
        if (job.World is string said) b.AppendLine(said);

        b.AppendLine().AppendLine("Speed since the area was entered, in ms (average, worst; last half minute: average, worst)");
        void Rows(string title, Timings times, int most)
        {
            b.AppendLine($"  {title}");
            foreach (var r in times.Rows().Take(most)) b.AppendLine($"    {r.Part,-26} {r.Average,8:0.00} {r.Worst,8:0.0}   {r.RecentAverage,8:0.00} {r.RecentWorst,8:0.0}   {r.Times} times");
        }
        Rows($"Frames ({_fps:0} per second)", _frameTimes, 8); Rows("World loop", _worldTimes, 14);

        b.AppendLine().AppendLine("Nearest things: distance, what the large map does, rule > icon, then what the game says");
        var worth = job.Things.Where(t => t.Map.StartsWith("yes", StringComparison.Ordinal) || t.Poi || t.Category is not ("Other" or "Object")).ToArray();
        foreach (var t in worth.Take(80))
            b.AppendLine($"  {t.Dist,4}  {t.Map}{(t.Rule != null ? $"  [{t.Rule} > {t.Icon ?? "shape"}]" : "")}  {t.Path}  ({t.From}, {t.Category} {t.Rarity}{(t.HpMax > 0 ? $", hp {t.Hp}/{t.HpMax}" : "")}"
                + $"{(t.Targetable ? "" : ", can't be aimed at")}{(t.Opened ? ", opened" : "")}{(t.IconComplete ? ", icon complete" : "")}{(t.Done ? ", finished" : "")}"
                + $"{(t.IconFirst.Length > 0 ? $", icon {t.IconFirst}{(t.IconNow != t.IconFirst ? $" now {(t.IconNow.Length > 0 ? t.IconNow : "none")}" : "")}" : "")}{(t.States.Count > 0 && t.Poi ? $", states {string.Join(' ', t.States)}" : "")})");
        if (worth.Length > 80) b.AppendLine($"  ... {worth.Length - 80} more in report.json");
        foreach (var m in job.Map.Where(m => m.Kind == "landmark").Take(30)) b.AppendLine($"  place  {m.What}{(m.Rule != null ? $"  [{m.Rule} > {m.Icon ?? "shape"}]" : "")}  {m.Path}");

        b.AppendLine().AppendLine("Last lines of the log");
        foreach (var line in RadarLog.Tail(6000).Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(25)) b.AppendLine("  " + line.TrimEnd('\r'));
        return b.ToString();
    }
}
