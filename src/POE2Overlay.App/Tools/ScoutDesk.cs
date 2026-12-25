using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using POE2Overlay.App.Config;
using POE2Overlay.App.Native;

namespace POE2Overlay.App.Tools;

/// <summary>
/// Ties the market scout (<see cref="MarketScout"/>) to the radar: the trade site, the list on disk (<c>scout.json</c>), the box over the game, the sound,
/// the Windows notice while the game is not in front, and what its screens ask (<c>/tools-api/scout/…</c>).
/// </summary>
public sealed class ScoutDesk : IDisposable
{
    private readonly RadarSettings _settings;
    private readonly TradeSite _trade;
    private readonly ToolWindows _windows;
    private readonly Func<string> _league;
    private readonly Func<nint> _game;
    private readonly string _file;
    private readonly Dictionary<string, IReadOnlyDictionary<string, double>> _rates = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly MarketScout _scout;
    private volatile IReadOnlySet<string>? _leagues; private DateTime _leaguesAt;
    private long _priceAt; private volatile string _aside = ""; private DateTime _asideAt;

    /// <summary>A Windows notice, while the game is not in front: (title, text).</summary>
    public Action<string, string>? Notice { get; set; }
    /// <summary>Open the panel at a page.</summary>
    public Action<string>? OpenPanel { get; set; }

    public ScoutDesk(RadarSettings settings, TradeSite trade, ToolWindows windows, Func<string> league, Func<nint> game, string directory)
    {
        _settings = settings; _trade = trade; _windows = windows; _league = league; _game = game; _file = Path.Combine(directory, "scout.json");
        _scout = new MarketScout(new ScoutWorld
        {
            Search = trade.ScoutSearchAsync, Listings = trade.ScoutListingsAsync, Rates = RatesAsync, Slack = trade.Slack, League = league, Leagues = () => _leagues,
            GameOpen = () => game() is var h && h != 0 && IsWindow(h), Enabled = () => settings.MarketScout.Enabled, StandAside = () => _aside, LastPriceCheck = () => Interlocked.Read(ref _priceAt),
            Changed = Changed, Found = Found, Save = Save, Log = m => Console.WriteLine($"\nMarket scout: {m}"),
        });
        windows.ScoutBox = new() { Wanted = () => settings.MarketScout.ShowBox, Game = game, Moved = (x, y) => { _place = (x, y); Save(_scout.Export()); }, OpenPanel = () => OpenPanel?.Invoke("market") };
        Load(); windows.PlaceScout(_place); Changed(_scout.Summary());
        _ = Task.Run(LoopAsync);
    }

    public void Dispose() => _stop.Cancel();

    /// <summary>The player is using the price check: nothing of the scout goes out in the next seconds.</summary>
    public void PriceChecked() => Interlocked.Exchange(ref _priceAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                try
                {
                    if (DateTime.UtcNow - _asideAt > TimeSpan.FromSeconds(10)) { _asideAt = DateTime.UtcNow; _aside = OtherScout(OtherFile); }
                    if (_scout.State == MarketScout.Scanning) await LoadLeaguesAsync().ConfigureAwait(false);
                    await _scout.BeatAsync().ConfigureAwait(false);
                }
                catch (Exception ex) { Console.Error.WriteLine($"Market scout: {ex.Message}"); }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The site's list of leagues (an answer already kept by the price check): a search imported in a league that ended follows the character's.</summary>
    private async Task LoadLeaguesAsync()
    {
        if (DateTime.UtcNow - _leaguesAt < TimeSpan.FromMinutes(30)) return;
        _leaguesAt = DateTime.UtcNow;
        try { _leagues = (await _trade.LeaguesAsync(_league()).ConfigureAwait(false))["list"]!.AsArray().Select(l => l!["id"]!.ToString()).ToHashSet(); }
        catch (TradeException) { _leaguesAt = DateTime.UtcNow.AddMinutes(-29); }   // ask again in a minute
    }

    /// <summary>poe.ninja's rates; without an answer, the last good ones. A failure there is never "the trade site refused this search".</summary>
    private async Task<IReadOnlyDictionary<string, double>> RatesAsync(string league)
    {
        try
        {
            var lines = (await _trade.PricesAsync(league, "Currency").ConfigureAwait(false))?["lines"] as JsonObject ?? []; var rates = new Dictionary<string, double> { ["divine"] = 1 };
            foreach (var (id, l) in lines) if (MarketScout.Num(l?["value"]) is > 0 and var v) rates[id] = v;
            lock (_rates) _rates[league] = rates; return rates;
        }
        catch (TradeException ex) { lock (_rates) return _rates.GetValueOrDefault(league) ?? throw new TradeException(ex.Message); }
    }

    /// <summary>PoE2 Round Radar scanning on this computer: the site counts both as one visitor, so only one of them may scan.</summary>
    private static string OtherScout(string file)
    {
        var running = Process.GetProcessesByName("PoE2 Round Radar"); foreach (var p in running) p.Dispose();
        if (running.Length == 0) return "";
        try { return ReadJson(file) is { } o && o["ligado"]?.ToString() != "false" && (o["buscas"] as JsonArray ?? []).Any(b => b?["ativa"]?.ToString() != "false") ? "PoE2 Round Radar is scanning. Close it to scan here" : ""; }
        catch (IOException) { return ""; }
    }

    // ── Disk ──

    private static string OtherFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PoE2 Round Radar", "monitor.json");
    private (double X, double Y)? _place;
    private static JsonObject? ReadJson(string file) { try { return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null; } catch (JsonException) { return null; } }

    private void Load()
    {
        try
        {
            // First time: bring the searches of a PoE2 Round Radar installed on this computer, with what they had already seen.
            var mine = File.Exists(_file); var data = mine ? ReadJson(_file) ?? ReadJson(_file + ".bak") : ReadJson(OtherFile); if (!mine) data?.Remove("achados");
            _scout.Load(data); if (!mine && _scout.Searches().Count is > 0 and var n) Console.WriteLine($"Market scout: {n} searches brought from PoE2 Round Radar.");
            if (mine && data?["lugar"] is JsonObject p) _place = (MarketScout.Num(p["x"]), MarketScout.Num(p["y"]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"scout.json not read: {ex.Message}"); }
    }

    private void Save(JsonObject data)
    {
        if (_place is { } p) data["lugar"] = new JsonObject { ["x"] = p.X, ["y"] = p.Y };
        try
        {
            lock (_stop) { Directory.CreateDirectory(Path.GetDirectoryName(_file)!); File.WriteAllText(_file + ".tmp", data.ToJsonString()); if (File.Exists(_file)) File.Replace(_file + ".tmp", _file, _file + ".bak"); else File.Move(_file + ".tmp", _file); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"scout.json not saved: {ex.Message}"); }
    }

    // ── What the player sees and hears ──

    private void Changed(JsonObject summary) => _windows.ScoutChanged(summary, summary["estado"]!.ToString() is not (MarketScout.Empty or MarketScout.Paused));

    private void Found(ScoutAlert a)
    {
        var items = a.Items.OrderBy(i => i.Div).ToList(); Alert(a.Search, items.Take(3).ToList(), items.Count, a.AlreadyListed);
        // With the game in front the box is enough, and with the panel in front the list is on the screen.
        var f = OverlayNative.GetForegroundWindow(); OverlayNative.GetWindowThreadProcessId(f, out var pid); if (f == _game() || pid == Environment.ProcessId) return;
        var first = items[0]; var currency = first.Price.Currency switch { "divine" => "div", "exalted" => "ex", var c => c };
        Notice?.Invoke($"{(items.Count > 1 ? $"{items.Count} finds" : "Found one")}: {a.Search.Name}", $"{(first.Name.Length > 0 ? first.Name : first.TypeLine)}, {first.Price.Value:0.##} {currency}");
    }

    private void Alert(ScoutSearch s, List<ScoutFind> items, int total, bool already)
    {
        // The sound is the radar's own, so it plays even with the box hidden: the page is told not to.
        _windows.ScoutFound(new JsonObject { ["busca"] = new JsonObject { ["id"] = s.Id, ["nome"] = s.Name, ["porque"] = s.Why }, ["itens"] = JsonSerializer.SerializeToNode(items), ["total"] = total, ["jaEstavam"] = already, ["som"] = new JsonObject { ["ligado"] = false, ["volume"] = 0 } });
        if (_settings.MarketScout.Sound) ScoutSound.Play(_settings.MarketScout.Volume / 100.0);
    }

    // ── /tools-api/scout/ ──

    public async Task<JsonNode?> AnswerAsync(string route, JsonNode? b)
    {
        string S(string k) => b?[k]?.ToString() ?? "";
        ScoutSearch Search() => _scout.Find(S("id")) ?? throw new TradeException("That search is no longer on the list.");
        switch (route)
        {
            case "state": break;
            case "read":
                var read = ScoutCode.Read(S("text"));
                return new JsonObject
                {
                    ["tipo"] = read.FromLink ? "link" : "codigo", ["nome"] = read.Name, ["feitoEm"] = read.MadeAt, ["liga"] = read.League, ["ligaAtual"] = _league(),
                    ["buscas"] = new JsonArray(read.Searches.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["nome"] = s.Name, ["slot"] = s.Slot, ["porque"] = s.Why, ["liga"] = s.League, ["teto"] = s.Max.Value > 0 ? JsonSerializer.SerializeToNode(s.Max) : null, ["alta"] = s.High }).ToArray()),
                };
            case "import":
                var pasted = ScoutCode.Read(S("text")); var replace = b?["options"]?["trocar"]?.ToString() == "true";
                foreach (var s in pasted.Searches)
                {
                    if (b?["options"]?["nomes"]?[s.Id]?.ToString() is { Length: > 0 } name) s.Name = name[..Math.Min(80, name.Length)];
                    if (s.Max.Value <= 0) s.Max = ScoutCode.Max(b?["options"]?["tetos"]?[s.Id]) ?? throw new TradeException($"Set a maximum price for \"{s.Name}\".");
                }
                Fits(replace ? pasted.Searches.Count : _scout.Searches().Select(s => s.Id).Union(pasted.Searches.Select(s => s.Id)).Count());
                _scout.Import(pasted.Searches, replace, replace ? pasted.Name : ""); break;
            case "add":
                var added = ScoutCode.Manual(b); Fits(_scout.Searches().Select(s => s.Id).Append(added.Id).Distinct().Count()); _scout.Import([added], false); break;
            case "queries": return new JsonObject(_scout.Searches().Select(s => KeyValuePair.Create(s.Id, s.Query?.DeepClone())));
            case "search": var one = Search(); return new JsonObject { ["id"] = one.Id, ["nome"] = one.Name, ["slot"] = one.Slot, ["teto"] = JsonSerializer.SerializeToNode(one.Max), ["consulta"] = one.Query?.DeepClone() };
            case "edit": if (!_scout.Replace(S("id"), ScoutCode.Manual(b?["entry"]))) Search(); break;
            case "remove": _scout.Remove(S("id")); break;
            case "change": _scout.Change(S("id"), Flag(b?["patch"]?["ativa"]), Flag(b?["patch"]?["alta"]), ScoutCode.Max(b?["patch"]?["teto"])); break;
            case "enable": _settings.MarketScout.Enabled = S("on") == "true"; _settings.Save(); _scout.Resume(); break;
            case "clear": _scout.ClearFinds(); break;
            case "dismiss": _scout.Dismiss(S("key")); break;
            case "open-find": Open(FindLink(_scout.FindOf(S("key")) ?? throw new TradeException("That find is no longer on the list."))); return true;
            case "open-search": var opened = Search(); Open(Link(_leagues is { } alive && !alive.Contains(opened.League) || opened.League.Length == 0 ? _league() : opened.League, opened.Query!)); return true;
            case "code": var all = _scout.Searches(); return ScoutCode.Write(_scout.ListName, all.Find(s => s.League.Length > 0)?.League ?? _league(), all);
            case "test":
                Alert(new() { Id = "teste", Name = "Alert test" }, [new() { Key = "teste", Id = "teste", SearchId = "teste", SearchName = "Alert test", Name = "Gloom Medallion", TypeLine = "Solar Amulet", Rarity = "Rare", Mods = ["+3 to Level of all Minion Skills", "+15 to Spirit"],
                    ItemLevel = 76, Price = new(20, "chaos"), Div = 0.63, Listed = DateTime.UtcNow.ToString("O"), New = true, At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Example = true }], 1, false);
                return true;
            case "move": _windows.MoveScout(S("on") == "true"); return true;
            case "moving": return _windows.ScoutMoving;
            case "reset-place": _place = null; _windows.PlaceScout(null); Save(_scout.Export()); return true;
            default: throw new KeyNotFoundException("scout/" + route);
        }
        await Task.CompletedTask; return _scout.Summary();
    }

    private static bool? Flag(JsonNode? n) => n?.ToString() switch { "true" => true, "false" => false, _ => null };
    private static void Fits(int count) { if (count > MarketScout.MaxSearches) throw new TradeException($"The list fits {MarketScout.MaxSearches} searches. Remove one before adding another."); }
    private static void Open(string url) => PanelWindow.OpenInBrowser(url);
    private static string Link(string league, JsonNode query) => $"https://www.pathofexile.com/trade2/search/poe2/{Uri.EscapeDataString(league)}?q={Uri.EscapeDataString(query.ToJsonString())}";

    /// <summary>The site with only that listing: the search's own query plus the seller's account and the item's base.</summary>
    private string FindLink(ScoutFind f)
    {
        var q = _scout.Find(f.SearchId)?.Query?["query"]?.DeepClone() as JsonObject ?? []; q["status"] = new JsonObject { ["option"] = "securable" };
        JsonObject Part(JsonObject o, string k) { if (o[k] is not JsonObject p) o[k] = p = []; return p; }
        Part(Part(Part(q, "filters"), "trade_filters"), "filters")["account"] = new JsonObject { ["input"] = f.Seller };
        if (f.BaseType.Length > 0 && q["type"] == null) q["type"] = f.BaseType;
        return Link(f.League.Length > 0 ? f.League : _league(), new JsonObject { ["query"] = q, ["sort"] = new JsonObject { ["price"] = "asc" } });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
}
