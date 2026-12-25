using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;
using POE2Overlay.App.Config;
using POE2Overlay.App.Native;

namespace POE2Overlay.App.Tools;

/// <summary>
/// Price check (F2), regex menu (F6) and market scout (<see cref="ScoutDesk"/>). Ties the item under the mouse (memory), the trade site, the screens of PoE2 Round Radar (Web/Tools) and
/// their windows. The game never gets a key: a price check reads the item from memory, and a picked regex only goes to the clipboard.
/// </summary>
public sealed class ToolsHub : IDisposable
{
    private static readonly HashSet<string> OpenHosts = ["www.pathofexile.com", "poe.ninja", "poe2db.tw"];
    private readonly RadarSettings _settings;
    private readonly string _configPath;
    private readonly Func<string> _league;
    private readonly Action<string> _toast;
    private readonly Poe2Live _live;                    // own reader: its caches are not shared with the radar's threads
    private readonly ToolWindows _windows;
    private readonly object _configLock = new();
    private int _reading;

    public TradeSite Trade { get; }
    public ScoutDesk Scout { get; }

    public ToolsHub(RadarSettings settings, MemoryReader reader, nint gameStateSlot, GameLayout? layout, Func<string> league, Action<string> toast, string? directory = null, Func<nint>? game = null, TradeSite? trade = null)
    {
        _settings = settings; _league = league; _toast = toast; _live = new Poe2Live(reader, gameStateSlot, layout);
        var dir = directory ?? RadarSettings.ConfigDirectory;
        _configPath = Path.Combine(dir, "tools.json");
        Trade = trade ?? new TradeSite(dir);
        _windows = new ToolWindows { BaseUrl = $"http://localhost:{settings.ApiPort}/", Scale = () => settings.PriceCheck.Scale, RegexPicked = PickRegex };
        Scout = new ScoutDesk(settings, Trade, _windows, league, game ?? (() => 0), dir);
    }

    public void Dispose() { Scout.Dispose(); _windows.Dispose(); Trade.Dispose(); }

    /// <summary>A key of ours still answers while one of our windows has the keyboard.</summary>
    public bool HasFocus => _windows.HasFocus;
    public bool PriceOpen => _windows.PriceOpen;
    public bool RegexOpen => _windows.RegexOpen;

    // ── Keys (render thread: nothing here may wait) ──

    internal void PriceKey(nint game, float width, float height, Func<OverlayNative.POINT, (int X, int Y)> toClient)
    {
        if (_windows.PriceOpen) { _windows.Close(); return; }
        if (!OverlayNative.GetCursorPos(out var p) || Interlocked.Exchange(ref _reading, 1) == 1) return;
        var (x, y) = toClient(p); Scout.PriceChecked();
        _ = Task.Run(async () =>
        {
            try
            {
                await OpenPriceAsync(game, ReadItem(width, height, x, y)).ConfigureAwait(false);
            }
            catch (Exception ex) { Console.Error.WriteLine($"Price check: {ex.Message}"); }
            finally { Volatile.Write(ref _reading, 0); }
        });
    }

    /// <summary>Open the price check with an item's text; null = the "no item there" notice.</summary>
    public async Task OpenPriceAsync(nint game, string? text) => _windows.ShowPrice(game, text == null ? null : await Trade.NameNumbersAsync(text).ConfigureAwait(false));

    public void Close() => _windows.Close();

    public void RegexKey(nint game)
    {
        if (_windows.RegexOpen) { _windows.Close(); return; }
        var c = Config(); _windows.ShowRegex(game, new JsonObject { ["items"] = RegexItems(c), ["last"] = c["regex"]?["quick"]?["lastId"]?.DeepClone() });
    }

    /// <summary>The item under the mouse as the game's own text: first any item slot of the interface, then an item on the ground.</summary>
    private string? ReadItem(float width, float height, float x, float y)
    {
        if (!_live.TryResolve(out var inGame, out _, out _)) return null;
        if (_live.TryControllerFocus(inGame, width, height, out var fx, out var fy)) (x, y) = (fx, fy);
        var item = _live.ReadHoveredItem(inGame, width, height, x, y)?.Item ?? _live.GroundItem(_live.MouseOverEntity(inGame));
        if (item == 0 || _live.ReadItemFacts(item) is not { } facts) return null;
        var text = ItemText.Write(facts, out var unread);
        if (text == null) Console.WriteLine($"\nPrice check: unknown base {facts.Metadata} (item tables older than the game?)");
        foreach (var u in unread.Where(u => !facts.Metadata.Contains("/Maps/", StringComparison.Ordinal))) Console.WriteLine($"\nPrice check: modifier without text, left out: {u}");
        return text;
    }

    // ── Regex menu ──

    private static JsonArray RegexItems(JsonObject config)
    {
        static JsonArray Cut(IEnumerable<JsonNode?> v) => new(v.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).Take(10).Select(x => (JsonNode)(x.Length > 500 ? x[..500] : x)).ToArray());
        var saved = (config["regex"]?["saved"] as JsonArray ?? []).OfType<JsonObject>().Where(s => s["variants"] is JsonArray v && Cut(v).Count > 0).ToList();
        if (config["regex"]?["quick"]?["onlyFavorites"]?.GetValue<bool>() != false && saved.Where(s => s["fav"]?.GetValue<bool>() == true).ToList() is { Count: > 0 } favs) saved = favs;
        var items = saved.Take(9).Select(s => new JsonObject { ["id"] = s["id"]?.ToString() ?? "", ["name"] = s["name"]?.ToString() ?? "", ["variants"] = Cut((JsonArray)s["variants"]!) }).ToList();
        // One ready search per map preset, written by the Regex page; the first is the preset in use.
        items.AddRange((config["mapInfo"]?["prontas"] as JsonArray ?? []).OfType<JsonObject>().Where(p => p["texto"]?.ToString() is { Length: > 0 }).Take(6)
            .Select((p, i) => new JsonObject { ["id"] = "mapa:" + p["nome"], ["name"] = p["nome"]?.ToString() ?? "", ["variants"] = Cut([p["texto"]]), ["mapa"] = true, ["ativo"] = i == 0 }));
        return new JsonArray(items.ToArray());
    }

    private void PickRegex(string id, int variant)
    {
        var c = Config();
        if (RegexItems(c).OfType<JsonObject>().FirstOrDefault(i => i["id"]!.ToString() == id) is not { } item) return;
        var v = (JsonArray)item["variants"]!; if (!Copy(v[Math.Clamp(variant, 0, v.Count - 1)]!.ToString())) { _toast("Could not copy. Try again"); return; }
        _toast($"{item["name"]} copied: Ctrl+F, then Ctrl+V");
        if (c["regex"]?["quick"] is JsonObject q && q["remember"]?.GetValue<bool>() != false && q["lastId"]?.ToString() != id) { q["lastId"] = id; Save(c); }
    }

    // ── Configuration of the screens: PoE2 Round Radar's own format, minus what already is a radar setting ──

    private JsonObject Config()
    {
        lock (_configLock)
        {
            JsonObject c = [];
            try { if (File.Exists(_configPath)) c = JsonNode.Parse(File.ReadAllText(_configPath)) as JsonObject ?? []; else c = FromRoundRadar(); }
            catch (Exception ex) when (ex is JsonException or IOException) { Console.Error.WriteLine($"tools.json not read: {ex.Message}"); }
            JsonObject Part(string n) { if (c[n] is not JsonObject o) c[n] = o = []; return o; }
            var p = _settings.PriceCheck; var keys = Part("hotkeys"); keys["priceCheck"] = FeatureToggles.VkName(p.Hotkey); keys["regexMenu"] = FeatureToggles.VkName(_settings.RegexMenu.Hotkey);
            var price = Part("price"); price["league"] = _league(); price["listing"] = p.Listing; price["accountName"] = p.AccountName; price["restoreClipboard"] = false;
            return c;
        }
    }

    /// <summary>First time: bring the saved searches and map presets of a PoE2 Round Radar installed on this computer.</summary>
    private static JsonObject FromRoundRadar()
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PoE2 Round Radar", "config.json");
        if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonObject old) return [];
        var c = new JsonObject(); foreach (var part in new[] { "version", "regex", "mapInfo" }) if (old[part] is { } v) c[part] = v.DeepClone();
        Console.WriteLine("Regex: searches and map presets brought from PoE2 Round Radar.");
        return c;
    }

    private void Save(JsonObject c)
    {
        lock (_configLock) { Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!); var tmp = _configPath + ".tmp"; File.WriteAllText(tmp, c.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); File.Move(tmp, _configPath, true); }
    }

    // ── /tools-api/ (Web/ApiServer.cs hands it over; loopback only) ──

    /// <summary>Answer off the server's thread: a search takes seconds, and the panel must keep answering meanwhile.</summary>
    public void Handle(HttpListenerContext ctx, string route) => _ = Task.Run(async () =>
    {
        string answer; var status = 200;
        try
        {
            JsonNode? body = null;
            if (ctx.Request.HttpMethod == "POST") using (var r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = JsonNode.Parse(await r.ReadToEndAsync().ConfigureAwait(false));
            answer = await AnswerAsync(route, body).ConfigureAwait(false);
        }
        catch (TradeException ex) { answer = new JsonObject { ["ok"] = false, ["error"] = ex.Message, ["retry"] = ex.Retry, ["status"] = ex.Status, ["code"] = ex.Code }.ToJsonString(); }
        catch (Exception ex) { status = ex is JsonException or KeyNotFoundException or InvalidOperationException ? 400 : 500; Console.Error.WriteLine($"tools-api/{route}: {ex.Message}"); answer = new JsonObject { ["ok"] = false, ["error"] = "Unexpected error in the radar." }.ToJsonString(); }
        try
        {
            var bytes = Encoding.UTF8.GetBytes(answer); ctx.Response.StatusCode = status; ctx.Response.ContentType = "application/json; charset=utf-8"; ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false); ctx.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
    });

    private async Task<string> AnswerAsync(string route, JsonNode? b)
    {
        static string Ok(JsonNode? data) => $"{{\"ok\":true,\"data\":{data?.ToJsonString() ?? "null"}}}";
        string S(string k) => b?[k]?.ToString() ?? "";
        if (route is "trade/search" or "trade/fetch" or "trade/exchange") Scout.PriceChecked();
        if (route.StartsWith("scout/", StringComparison.Ordinal))
        {
            var answer = await Scout.AnswerAsync(route[6..], b).ConfigureAwait(false);
            // The clipboard is the hub's: the scout only writes the code.
            return route == "scout/code" ? Copy(answer!.ToString()) ? Ok(true) : throw new TradeException("Could not copy. Try again.") : Ok(answer);
        }
        switch (route)
        {
            case "config" when b is JsonObject c: Save(c); return "{\"ok\":true}";
            case "config": return Config().ToJsonString();
            case "clipboard": return Copy(S("text")) ? "{\"ok\":true}" : "{\"ok\":false}";
            case "open":
                if (!Uri.TryCreate(S("url"), UriKind.Absolute, out var u) || u.Scheme != "https" || !OpenHosts.Contains(u.Host)) return "{\"ok\":false}";
                PanelWindow.OpenInBrowser(u.AbsoluteUri); return "{\"ok\":true}";
            case "log": foreach (var l in b?["list"] as JsonArray ?? []) Console.WriteLine($"\nPrice check: not in the site search: {l?["text"]} ({l?["id"]})"); return "{\"ok\":true}";
            case "trade/leagues": return Ok(await Trade.LeaguesAsync(_league()).ConfigureAwait(false));
            case "trade/data": return Ok(await Trade.DataAsync().ConfigureAwait(false));
            case "trade/search": return Ok(await Trade.SearchAsync(S("league"), b!["query"]!.DeepClone()).ConfigureAwait(false));
            case "trade/fetch": return Ok(await Trade.ListingsAsync((b!["ids"] as JsonArray ?? []).Select(i => i!.ToString()).ToArray(), S("queryId")).ConfigureAwait(false));
            case "trade/exchange": return Ok(await Trade.ExchangeAsync(S("league"), b!["query"]!.DeepClone()).ConfigureAwait(false));
            case "trade/ninja": return Ok(await Trade.PricesAsync(S("league"), S("type")).ConfigureAwait(false));
            default: throw new KeyNotFoundException(route);
        }
    }

    // ── Clipboard ──

    /// <summary>Put text in the clipboard. Another program may hold it for a moment, so it is tried a few times.</summary>
    private static bool Copy(string text)
    {
        for (var i = 0; i < 8; i++, Thread.Sleep(15))
        {
            if (!OpenClipboard(0)) continue;
            try
            {
                EmptyClipboard(); var chars = text + "\0"; var mem = GlobalAlloc(2 /* MOVEABLE */, (nuint)(chars.Length * 2)); var p = GlobalLock(mem);
                Marshal.Copy(chars.ToCharArray(), 0, p, chars.Length); GlobalUnlock(mem);
                return SetClipboardData(13 /* CF_UNICODETEXT */, mem) != 0;
            }
            finally { CloseClipboard(); }
        }
        return false;
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint mem);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint mem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint mem);
}
