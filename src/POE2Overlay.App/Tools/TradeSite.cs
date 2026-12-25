using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace POE2Overlay.App.Tools;

/// <summary>An answer the screens can show: <c>retry</c> seconds to wait, <c>status</c> HTTP status, <c>code</c> "penalty" while the site blocks us.</summary>
public sealed class TradeException(string message, int? retry = null, int status = 0, string code = "") : Exception(message)
{
    public int? Retry => retry; public int Status => status; public string Code => code;
}

/// <summary>Request windows of one rate-limit policy, each with its own list of hits. The site corrects them on every answer.</summary>
public sealed class RateGate(params (int Max, int Seconds)[] rules)
{
    private sealed class Rule(string key, int max, int seconds) { public string Key => key; public int Max => max; public int Seconds => seconds; public List<DateTime> Hits = []; }
    private List<Rule> _rules = rules.Select(r => new Rule($"{r.Max}:{r.Seconds}", r.Max, r.Seconds)).ToList();
    private DateTime _blockedUntil;

    public TimeSpan Wait(DateTime now)
    {
        var until = _blockedUntil;
        foreach (var r in _rules)
        {
            r.Hits.RemoveAll(t => now - t >= TimeSpan.FromSeconds(r.Seconds));
            if (r.Hits.Count >= r.Max && r.Hits[^r.Max].AddSeconds(r.Seconds) is var free && free > until) until = free;
        }
        return until > now ? until - now : TimeSpan.Zero;
    }

    public void Record(DateTime now) { foreach (var r in _rules) r.Hits.Add(now); }

    /// <summary>For the market scout: is there room for one more request within a share of each window, and how much of the longest window is used.
    /// What the player asked counts in the same windows, so the rest is always theirs.</summary>
    public (bool Free, double LongUse) Slack(DateTime now, double share)
    {
        var free = true; var longUse = 0.0;
        foreach (var r in _rules)
        {
            var used = r.Hits.Count(t => now - t < TimeSpan.FromSeconds(r.Seconds)); var isLong = r.Seconds > 3600;
            if (used + 1 > Math.Max(1, (int)(r.Max * (isLong ? 0.7 : share)))) free = false;
            if (isLong) longUse = Math.Max(longUse, (double)used / r.Max);
        }
        return (free, longUse);
    }

    /// <summary>Rules "5:10:60,15:60:300" and state "1:10:0,1:60:0" (requests, seconds, seconds of penalty).</summary>
    public void Sync(Func<string, string> header, DateTime now)
    {
        var next = new List<Rule>();
        foreach (var name in header("x-rate-limit-rules").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var limits = header($"x-rate-limit-{name}").Split(','); var states = header($"x-rate-limit-{name}-state").Split(',');
            for (var i = 0; i < limits.Length; i++)
            {
                var l = limits[i].Split(':'); if (l.Length < 2 || !int.TryParse(l[0], out var max) || !int.TryParse(l[1], out var sec) || max <= 0 || sec <= 0) continue;
                var key = $"{name}|{max}:{sec + 1}"; var r = _rules.Find(x => x.Key == key) ?? new Rule(key, max, sec + 1);   // 1 s of slack for the clocks
                next.Add(r); r.Hits.RemoveAll(t => now - t >= TimeSpan.FromSeconds(r.Seconds));
                var st = i < states.Length ? states[i].Split(':') : []; if (st.Length < 3) continue;
                // The site also counts other programs on this connection: add what we didn't send.
                if (int.TryParse(st[0], out var hits)) while (r.Hits.Count < hits) r.Hits.Add(now);
                if (int.TryParse(st[2], out var penalty) && penalty > 0 && now.AddSeconds(penalty) is var b && b > _blockedUntil) _blockedUntil = b;
            }
        }
        if (next.Count > 0) _rules = next;
    }
}

/// <summary>
/// The official trade site and poe.ninja: one search per key press or click of the price check, and the rounds of the market scout, which only use the
/// room left over (<see cref="Slack"/>). No account, no login; only the search filters are sent. Ported from PoE2 Round Radar, with the limits measured there: the site also blocks everything for 10 minutes at around
/// 30 requests of any kind in a few minutes, which its headers never announce, so every request passes <see cref="_all"/> too.
/// </summary>
public sealed partial class TradeSite : IDisposable
{
    private const string Ggg = "https://www.pathofexile.com", Ninja = "https://poe.ninja";
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(1.5), CacheFor = TimeSpan.FromMinutes(5), DataFor = TimeSpan.FromHours(12), PricesFor = TimeSpan.FromMinutes(31);
    private static readonly HashSet<string> NinjaTypes = ["Currency", "Fragments", "Abyss", "UncutGems", "LineageSupportGems", "Essences", "SoulCores", "Idols", "Runes", "Ritual", "Expedition", "Delirium", "Breach", "Verisium"];

    private readonly HttpClient _http;
    private readonly string _dir;
    private readonly object _gate = new();
    private readonly RateGate _search = new((5, 10), (15, 60)), _fetch = new((12, 4), (16, 12)), _exchange = new((5, 15), (10, 90)), _all = new((36, 300));
    private readonly Dictionary<string, (DateTime At, JsonNode Value)> _cache = [];
    private readonly SemaphoreSlim _dataLock = new(1, 1);
    private DateTime _blockedUntil;
    private JsonNode? _data;
    private DateTime _dataAt;
    private Dictionary<string, string>? _byNumber;

    public TradeSite(string directory, HttpMessageHandler? handler = null)
    {
        _dir = directory;
        // The cookie matters: without one the site treats every request as a new visitor, with a lower limit.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { CookieContainer = new CookieContainer(), AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"POE2Overlay/{Updater.Current} (price check)");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        try { if (DateTime.TryParse(File.ReadAllText(BlockFile), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) && t < DateTime.UtcNow.AddHours(6)) _blockedUntil = t; } catch (IOException) { }
    }

    private string BlockFile => Path.Combine(_dir, "trade_block.txt");   // a penalty outlives the radar: reopening must not knock again
    public void Dispose() => _http.Dispose();

    /// <summary>A request to the same site made elsewhere in the radar (level-20 gem prices): it spends the same allowance.</summary>
    public void CountOther() { lock (_gate) _all.Record(DateTime.UtcNow); }
    public bool Blocked { get { lock (_gate) return _blockedUntil > DateTime.UtcNow; } }

    /// <summary>Room left for the market scout. On its first round (<paramref name="first"/>) the player is watching the screen, so it may use more.</summary>
    public ScoutSlack Slack(bool first)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow; var free = _blockedUntil <= now; var longUse = 0.0;
            foreach (var g in new[] { _search, _fetch, _all }) { var (f, l) = g.Slack(now, first ? 0.8 : 0.5); free &= f; longUse = Math.Max(longUse, l); }
            return new(free, longUse, _blockedUntil == default ? 0 : new DateTimeOffset(_blockedUntil.ToUniversalTime()).ToUnixTimeMilliseconds());
        }
    }

    private async Task<JsonNode> SendAsync(HttpMethod method, string url, JsonNode? body = null, RateGate? gate = null, TimeSpan? maxWait = null)
    {
        var ggg = url.StartsWith(Ggg, StringComparison.Ordinal); var waited = TimeSpan.Zero;
        while (true)
        {
            TimeSpan wait;
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                if (ggg && _blockedUntil > now) throw Wait(_blockedUntil - now, true);
                wait = gate == null ? TimeSpan.Zero : Max(gate.Wait(now), _all.Wait(now));
                if (wait == TimeSpan.Zero) { if (gate != null) { gate.Record(now); _all.Record(now); } break; }
            }
            if (waited + wait > (maxWait ?? MaxWait)) throw Wait(wait);
            await Task.Delay(wait + TimeSpan.FromMilliseconds(20)).ConfigureAwait(false); waited += wait;
        }
        HttpResponseMessage res; string text;
        try
        {
            using var req = new HttpRequestMessage(method, url) { Content = body == null ? null : JsonContent.Create(body) };
            res = await _http.SendAsync(req).ConfigureAwait(false); text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw new TradeException(ggg ? "No connection to the trade site." : "No connection to poe.ninja."); }
        using (res)
        {
            string Header(string n) => res.Headers.TryGetValues(n, out var v) ? string.Join(",", v) : "";
            lock (_gate)
            {
                gate?.Sync(Header, DateTime.UtcNow);
                if (ggg && res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var s = int.TryParse(Header("retry-after"), out var r) ? r : 60;
                    _blockedUntil = DateTime.UtcNow.AddSeconds(s + 10);   // asking again at the exact second sometimes earns another block
                    try { Directory.CreateDirectory(_dir); File.WriteAllText(BlockFile, _blockedUntil.ToString("O", CultureInfo.InvariantCulture)); } catch (IOException) { }
                    Console.WriteLine($"\nTrade site: blocked for {s} s.");
                    throw Wait(_blockedUntil - DateTime.UtcNow, true);
                }
            }
            JsonNode? json = null; try { json = JsonNode.Parse(text); } catch (JsonException) { }
            if (json?["error"]?["message"] is { } m) throw new TradeException(m.GetValue<string>(), status: (int)res.StatusCode);
            if (!res.IsSuccessStatusCode || json == null)
                throw new TradeException(res.StatusCode == HttpStatusCode.Forbidden ? "The site refused the search (403). Try again in a few minutes." : $"Unexpected answer from the site ({(int)res.StatusCode}).", status: (int)res.StatusCode);
            return json;
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    /// <summary><paramref name="site"/>: the site itself blocked us (429); otherwise it is our own allowance that is full.</summary>
    private static TradeException Wait(TimeSpan t, bool site = false)
    {
        var s = (int)Math.Ceiling(t.TotalSeconds);
        return s > 90 ? new($"{(site ? "The trade site blocked searches until" : "Too many searches in a row. The next one can go at")} {DateTime.Now.Add(t):HH:mm}.", s, site ? 429 : 0, "penalty") : new($"Wait {s} s before searching again.", s, site ? 429 : 0);
    }

    private async Task<JsonNode> CachedAsync(string key, TimeSpan life, Func<Task<JsonNode>> load)
    {
        lock (_gate) if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < life) return hit.Value;
        var v = await load().ConfigureAwait(false);
        lock (_gate) { _cache[key] = (DateTime.UtcNow, v); if (_cache.Count > 200) _cache.Remove(_cache.MinBy(c => c.Value.At).Key); }
        return v;
    }

    // ── What the screens ask (bridge.plus.ts) ──

    /// <summary>Modifiers, bases and currency the site can search, kept on disk for 12 hours.</summary>
    public async Task<JsonNode> DataAsync()
    {
        await _dataLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_data != null && DateTime.UtcNow - _dataAt < DataFor) return _data;
            var file = Path.Combine(_dir, "trade_data.json");
            if (_data == null && File.Exists(file)) try { _data = JsonNode.Parse(await File.ReadAllTextAsync(file).ConfigureAwait(false)); _dataAt = File.GetLastWriteTimeUtc(file); } catch (Exception ex) when (ex is JsonException or IOException) { }
            if (_data != null && DateTime.UtcNow - _dataAt < DataFor) return _data;
            try
            {
                var parts = await Task.WhenAll(new[] { "stats", "items", "static" }.Select(p => SendAsync(HttpMethod.Get, $"{Ggg}/api/trade2/data/{p}"))).ConfigureAwait(false);
                _data = new JsonObject { ["stats"] = parts[0]["result"]!.DeepClone(), ["items"] = parts[1]["result"]!.DeepClone(), ["static"] = parts[2]["result"]!.DeepClone(), ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                _dataAt = DateTime.UtcNow; _byNumber = null;
                try { Directory.CreateDirectory(_dir); await File.WriteAllTextAsync(file, _data.ToJsonString()).ConfigureAwait(false); } catch (IOException) { }
            }
            catch (TradeException) when (_data != null) { _dataAt = DateTime.UtcNow - DataFor + TimeSpan.FromMinutes(3); }   // the old lists still work; ask again in 3 minutes
            return _data!;
        }
        finally { _dataLock.Release(); }
    }

    public async Task<JsonNode> SearchAsync(string league, JsonNode query) => await CachedAsync("s:" + league + query.ToJsonString(), CacheFor, async () =>
    {
        lock (_gate) if (Max(_fetch.Wait(DateTime.UtcNow), TimeSpan.Zero) is var w && w > MaxWait) throw Wait(w);   // a search whose listings would have to wait isn't sent
        var j = await PostSearchAsync(league, query).ConfigureAwait(false);
        return new JsonObject { ["id"] = j["id"]?.DeepClone(), ["result"] = j["result"]?.DeepClone() ?? new JsonArray(), ["total"] = j["total"]?.DeepClone() ?? 0, ["inexact"] = j["inexact"]?.DeepClone() ?? false };
    }).ConfigureAwait(false);

    private Task<JsonNode> PostSearchAsync(string league, JsonNode query, TimeSpan? maxWait = null) => SendAsync(HttpMethod.Post, $"{Ggg}/api/trade2/search/poe2/{Uri.EscapeDataString(league)}", query, _search, maxWait);

    public async Task<JsonNode> ListingsAsync(string[] ids, string queryId) => await CachedAsync("f:" + string.Join(",", ids), CacheFor, async () => await GetListingsAsync(ids, queryId).ConfigureAwait(false)).ConfigureAwait(false);

    private async Task<JsonArray> GetListingsAsync(string[] ids, string queryId, TimeSpan? maxWait = null)
    {
        if (ids.Length is 0 or > 10 || !SafeId().IsMatch(queryId) || ids.Any(i => !SafeId().IsMatch(i))) throw new TradeException("Invalid query.");
        var j = await SendAsync(HttpMethod.Get, $"{Ggg}/api/trade2/fetch/{string.Join(",", ids)}?query={queryId}&realm=poe2", null, _fetch, maxWait).ConfigureAwait(false);
        return new JsonArray((j["result"] as JsonArray ?? []).Where(x => x != null).Select(x => x!.DeepClone()).ToArray());
    }

    /// <summary>The scout's search: always asked again (a five-minute-old answer would look like "nothing new") and never queued.</summary>
    public async Task<(string Id, List<string> Ids, int Total)> ScoutSearchAsync(string league, JsonNode query)
    {
        var j = await PostSearchAsync(league, query, TimeSpan.Zero).ConfigureAwait(false);
        return (j["id"]?.ToString() ?? "", (j["result"] as JsonArray ?? []).Select(x => x!.ToString()).ToList(), (int)MarketScout.Num(j["total"]));
    }

    public Task<JsonArray> ScoutListingsAsync(List<string> ids, string queryId) => GetListingsAsync([.. ids], queryId, TimeSpan.FromSeconds(4));

    public async Task<JsonNode> ExchangeAsync(string league, JsonNode query) => await CachedAsync("e:" + league + query.ToJsonString(), CacheFor, async () =>
    {
        var j = await SendAsync(HttpMethod.Post, $"{Ggg}/api/trade2/exchange/poe2/{Uri.EscapeDataString(league)}", query, _exchange).ConfigureAwait(false);
        var list = j["result"] switch { JsonArray a => a.Select(x => x?.DeepClone()), JsonObject o => o.Select(p => p.Value?.DeepClone()), _ => [] };
        return new JsonObject { ["id"] = j["id"]?.DeepClone(), ["total"] = j["total"]?.DeepClone() ?? 0, ["result"] = new JsonArray(list.ToArray()) };
    }).ConfigureAwait(false);

    /// <summary>poe.ninja prices of one kind of currency, in divine.</summary>
    public async Task<JsonNode?> PricesAsync(string league, string type)
    {
        if (!NinjaTypes.Contains(type)) return null;
        return await CachedAsync($"n:{league}:{type}", PricesFor, async () =>
        {
            var j = await SendAsync(HttpMethod.Get, $"{Ninja}/poe2/api/economy/exchange/current/overview?league={Uri.EscapeDataString(league)}&type={type}").ConfigureAwait(false);
            var names = (j["items"] as JsonArray ?? []).Where(i => i?["id"] != null).ToDictionary(i => i!["id"]!.ToString(), i => i!); var lines = new JsonObject();
            foreach (var l in j["lines"] as JsonArray ?? [])
            {
                if (l?["id"]?.ToString() is not { } id) continue; var it = names.GetValueOrDefault(id);
                lines[id] = new JsonObject { ["name"] = it?["name"]?.ToString() ?? id, ["value"] = l["primaryValue"]?.DeepClone(), ["change"] = l["sparkline"]?["totalChange"]?.DeepClone(), ["volume"] = l["volumePrimaryValue"]?.DeepClone(),
                    ["detailsId"] = it?["detailsId"]?.ToString() ?? "", ["image"] = it?["image"]?.ToString() ?? "", ["spark"] = l["sparkline"]?["data"]?.DeepClone() ?? new JsonArray() };
            }
            if (lines.Count == 0) throw new TradeException("poe.ninja has no prices right now.");
            var primary = j["core"]?["primary"]?.ToString() ?? "divine";
            if (!lines.ContainsKey(primary) && names.TryGetValue(primary, out var p)) lines[primary] = new JsonObject { ["name"] = p["name"]?.ToString(), ["value"] = 1, ["change"] = null, ["volume"] = null, ["detailsId"] = p["detailsId"]?.ToString() ?? "", ["image"] = p["image"]?.ToString() ?? "", ["spark"] = new JsonArray() };
            var unpriced = new JsonObject(); foreach (var (id, it) in names) if (!lines.ContainsKey(id)) unpriced[id] = new JsonObject { ["name"] = it["name"]?.ToString() ?? id, ["image"] = it["image"]?.ToString() ?? "" };
            return new JsonObject { ["rates"] = j["core"]?["rates"]?.DeepClone() ?? new JsonObject(), ["primary"] = primary, ["lines"] = lines, ["unpriced"] = unpriced, ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        }).ConfigureAwait(false);
    }

    /// <summary>The leagues the site has; <paramref name="current"/> is the character's own, read from the game.</summary>
    public async Task<JsonNode> LeaguesAsync(string current)
    {
        var j = await CachedAsync("leagues", TimeSpan.FromHours(1), () => SendAsync(HttpMethod.Get, $"{Ggg}/api/trade2/data/leagues")).ConfigureAwait(false);
        var list = (j["result"] as JsonArray ?? []).Select(l => l!["id"]!.ToString()).Distinct().ToList();
        var suggested = list.Find(l => l.Equals(current, StringComparison.OrdinalIgnoreCase)) ?? list.Find(l => !Permanent().IsMatch(l)) ?? list.FirstOrDefault() ?? "Standard";
        return new JsonObject { ["list"] = new JsonArray(list.Select(l => (JsonNode)new JsonObject { ["id"] = l, ["text"] = l }).ToArray()), ["suggested"] = suggested };
    }

    /// <summary>Some modifiers keep a number in memory where the game writes a name (an anointed passive, one skill). The site uses the same numbers
    /// in its ids ("enchant.stat_2954116742|14761" is "Allocates Warlord Leader"), so its list gives the name back.</summary>
    public async Task<string> NameNumbersAsync(string text)
    {
        if (!Numbered().IsMatch(text)) return text;
        JsonNode data; try { data = await DataAsync().ConfigureAwait(false); } catch (TradeException) { return text; }
        _byNumber ??= (data["stats"] as JsonArray ?? []).SelectMany(g => g!["entries"] as JsonArray ?? []).Select(e => (Id: e!["id"]!.ToString().Split('|'), Text: e["text"]!.ToString())).Where(e => e.Id.Length == 2)
            .Select(e => (Key: (e.Text.StartsWith("Allocates ", StringComparison.Ordinal) ? "a" : e.Text.Contains("Level of all ", StringComparison.Ordinal) ? "s" : "") + e.Id[1], e.Text)).Where(e => char.IsLetter(e.Key[0])).DistinctBy(e => e.Key).ToDictionary(e => e.Key, e => e.Text);
        return Numbered().Replace(text, m => m.Groups["a"].Success
            ? _byNumber.GetValueOrDefault("a" + m.Groups["a"].Value, m.Value)
            : _byNumber.TryGetValue("s" + m.Groups["s"].Value, out var t) ? "Level of all " + t[(t.IndexOf("Level of all ", StringComparison.Ordinal) + 13)..] : m.Value);
    }

    [GeneratedRegex(@"Allocates (?<a>\d+)|Level of all (?<s>\d+) Skills")] private static partial Regex Numbered();
    [GeneratedRegex("^[A-Za-z0-9_-]+$")] private static partial Regex SafeId();
    [GeneratedRegex("^(HC |Hardcore|Standard|SSF)", RegexOptions.IgnoreCase)] private static partial Regex Permanent();
}
