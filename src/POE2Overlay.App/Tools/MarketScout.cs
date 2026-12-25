using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace POE2Overlay.App.Tools;

public sealed record ScoutPrice([property: JsonPropertyName("valor")] double Value, [property: JsonPropertyName("moeda")] string Currency);
public sealed record ScoutLowest([property: JsonPropertyName("div")] double Div, [property: JsonPropertyName("valor")] double Value, [property: JsonPropertyName("moeda")] string Currency);

/// <summary>What is known about one listing: its price in divine, when it was last on the list, last opened, and the price it was announced at.</summary>
public sealed class ScoutSeen
{
    [JsonPropertyName("div")] public double? Div { get; set; }
    [JsonPropertyName("valor")] public double Value { get; set; }
    [JsonPropertyName("moeda")] public string Currency { get; set; } = "";
    [JsonPropertyName("em")] public long At { get; set; }
    [JsonPropertyName("ver")] public long Opened { get; set; }
    [JsonPropertyName("avisado")] public double? Told { get; set; }
}

/// <summary>One search of the list. The JSON names are the ones of PoE2 Round Radar: its screens and its saved list use them.</summary>
public sealed class ScoutSearch
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("nome")] public string Name { get; set; } = "Search";
    [JsonPropertyName("slot")] public string Slot { get; set; } = "";
    [JsonPropertyName("porque")] public string Why { get; set; } = "";
    [JsonPropertyName("liga")] public string League { get; set; } = "";
    [JsonPropertyName("teto")] public ScoutPrice Max { get; set; } = new(0, "divine");
    [JsonPropertyName("alta")] public bool High { get; set; }
    [JsonPropertyName("ativa")] public bool Active { get; set; } = true;
    [JsonPropertyName("consulta")] public JsonNode? Query { get; set; }
    [JsonPropertyName("ultima")] public long Last { get; set; }
    [JsonPropertyName("total")] public int? Total { get; set; }
    [JsonPropertyName("menor")] public ScoutLowest? Lowest { get; set; }
    [JsonPropertyName("dentro")] public int InRange { get; set; }
    [JsonPropertyName("problema")] public string Problem { get; set; } = "";
    [JsonPropertyName("primeira")] public bool First { get; set; } = true;
    [JsonPropertyName("sondadoEm")] public long ProbedAt { get; set; }
    /// <summary>The listing ids of the last round, in the site's order.</summary>
    [JsonPropertyName("ordem")] public List<string> Order { get; set; } = [];
    [JsonPropertyName("visto")] public Dictionary<string, ScoutSeen> Seen { get; set; } = [];

    internal ScoutSearch Copy() { var c = (ScoutSearch)MemberwiseClone(); c.Order = [.. Order]; c.Seen = new(Seen); return c; }
    /// <summary>Same search, checked from scratch.</summary>
    internal ScoutSearch Restart() { Last = 0; Total = null; Lowest = null; InRange = 0; Problem = ""; First = true; ProbedAt = 0; Order = []; Seen = []; return this; }
}

public sealed record ScoutFind
{
    [JsonPropertyName("chave")] public string Key { get; init; } = "";
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("buscaId")] public string SearchId { get; init; } = "";
    [JsonPropertyName("buscaNome")] public string SearchName { get; init; } = "";
    [JsonPropertyName("liga")] public string League { get; init; } = "";
    [JsonPropertyName("em")] public long At { get; init; }
    /// <summary>When it left the search (sold, removed or much pricier); 0 = still there.</summary>
    [JsonPropertyName("saiuEm")] public long GoneAt { get; init; }
    /// <summary>The seller raised the price over the maximum after the alert.</summary>
    [JsonPropertyName("encareceu")] public bool Raised { get; init; }
    /// <summary>False = it was already for sale when the search started.</summary>
    [JsonPropertyName("novo")] public bool New { get; init; }
    [JsonPropertyName("baixou")] public bool Dropped { get; init; }
    [JsonPropertyName("nome")] public string Name { get; init; } = "";
    [JsonPropertyName("base")] public string TypeLine { get; init; } = "";
    [JsonPropertyName("tipo")] public string BaseType { get; init; } = "";
    [JsonPropertyName("raridade")] public string Rarity { get; init; } = "";
    [JsonPropertyName("icone")] public string Icon { get; init; } = "";
    [JsonPropertyName("ilvl")] public int ItemLevel { get; init; }
    [JsonPropertyName("corrompido")] public bool Corrupted { get; init; }
    [JsonPropertyName("defesa")] public List<string> Defences { get; init; } = [];
    [JsonPropertyName("mods")] public List<string> Mods { get; init; } = [];
    [JsonPropertyName("preco")] public ScoutPrice Price { get; init; } = new(0, "");
    [JsonPropertyName("div")] public double Div { get; init; }
    [JsonPropertyName("vendedor")] public string Seller { get; init; } = "";
    [JsonPropertyName("desde")] public string Listed { get; init; } = "";
    [JsonPropertyName("imediata")] public bool Instant { get; init; }
    [JsonPropertyName("exemplo")] public bool Example { get; init; }
}

public sealed record ScoutAlert(ScoutSearch Search, List<ScoutFind> Items, bool AlreadyListed);
public sealed record ScoutSlack(bool Free, double LongUse, long BlockedUntil);

/// <summary>Everything the scout needs from outside: the clock, the site, the rates and the disk. The test runs it without network and without waiting.</summary>
public sealed class ScoutWorld
{
    /// <summary>One search, never from the cache: (query id, listing ids from the cheapest, total).</summary>
    public required Func<string, JsonNode, Task<(string Id, List<string> Ids, int Total)>> Search { get; init; }
    public required Func<List<string>, string, Task<JsonArray>> Listings { get; init; }
    /// <summary>What 1 of each currency is worth in divine, in that league.</summary>
    public required Func<string, Task<IReadOnlyDictionary<string, double>>> Rates { get; init; }
    public required Func<bool, ScoutSlack> Slack { get; init; }
    /// <summary>The character's league; empty while unknown.</summary>
    public required Func<string> League { get; init; }
    /// <summary>The leagues the site still has; null while not loaded.</summary>
    public Func<IReadOnlySet<string>?> Leagues { get; init; } = () => null;
    public required Func<bool> GameOpen { get; init; }
    public required Func<bool> Enabled { get; init; }
    /// <summary>Why it should stand aside even with room to spare (another program scanning); empty = nothing.</summary>
    public Func<string> StandAside { get; init; } = () => "";
    /// <summary>When the player last used the price check (Unix ms).</summary>
    public Func<long> LastPriceCheck { get; init; } = () => 0;
    public Action<JsonObject> Changed { get; init; } = _ => { };
    public Action<ScoutAlert> Found { get; init; } = _ => { };
    public Action<JsonObject> Save { get; init; } = _ => { };
    public Action<string> Log { get; init; } = _ => { };
    public Func<long> Now { get; init; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

/// <summary>
/// The market scout: repeats the player's searches on the trade site, one at a time, and tells about what shows up under the maximum price.
/// Ported from PoE2 Round Radar (main/src/monitor/motor.cjs), whose tests run here too: keep the numbers of both equal. Three rules never change:
/// <list type="number">
/// <item>The price check comes first: it only asks with room to spare, and waits if the player has just pressed the key.</item>
/// <item>A 429 is never tried again: everything stops for at least 10 minutes, and closing the radar doesn't shorten it.</item>
/// <item>"Found nothing" and "could not look" are different states, and the screen shows each as what it is.</item>
/// </list>
/// It has no account, never buys and never sends anything to the game.
/// </summary>
public sealed partial class MarketScout(ScoutWorld world)
{
    private const long Sec = 1000, Min = 60 * Sec;
    // 45 s between searches, slower as the site's 6-hour allowance is used (simulated over 14 h: the worst 6 hours use 48% of it).
    private const long PaceBase = 45 * Sec, PaceExtra = 130 * Sec, PaceFirst = 12 * Sec, PriceTurn = 8 * Sec;
    public const long MinBlock = 10 * Min;
    private static readonly long[] ErrorWaits = [1 * Min, 2 * Min, 5 * Min, 10 * Min];
    private const int Batch = 10, FullList = 100;
    public const int MaxSearches = 24, MaxFinds = 60;
    private const double FilterSlack = 1.4;      // the site converts currencies at its own rates, so its price filter gets some room
    private const double OrderSlack = 1.25;      // from here on, everything on the list is over the maximum even so
    private const double OrderDrift = 0.12, SamePrice = 0.01, DropThatTells = 0.1;
    private const long ReviewAfter = 20 * Min, ProbeEvery = 180 * Min, ForgetAfter = 24 * 60 * Min, RefusedWait = 60 * Min;

    public const string Empty = "vazio", Paused = "pausado", NoGame = "sem-jogo", Scanning = "procurando", Yielding = "cedendo", Blocked = "bloqueado", Error = "erro";

    private readonly Lock _gate = new(), _saving = new();
    private List<ScoutSearch> _searches = [];
    private List<ScoutFind> _finds = [];
    private string _listName = "", _currentId = "", _lastState = "";
    private long _blockedUntil, _errorUntil, _nextAt;
    private int _errors; private bool _busy;

    // ── The list ──

    /// <summary>What has to survive closing the radar.</summary>
    public JsonObject Export()
    {
        lock (_gate) return new JsonObject { ["versao"] = 1, ["codigoNome"] = _listName, ["bloqueadoAte"] = _blockedUntil, ["buscas"] = JsonSerializer.SerializeToNode(_searches), ["achados"] = JsonSerializer.SerializeToNode(_finds) };
    }

    public void Load(JsonObject? data)
    {
        if (data == null) return;
        static T[] Each<T>(JsonNode? list) => (list as JsonArray ?? []).Select(n => { try { return n.Deserialize<T>(); } catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return default; } }).OfType<T>().ToArray();
        lock (_gate)
        {
            _listName = data["codigoNome"]?.ToString() ?? "";
            _blockedUntil = Math.Min((long)Num(data["bloqueadoAte"]), world.Now() + 6 * 60 * Min);   // a clock that was ahead must not stop it for days
            _searches = Each<ScoutSearch>(data["buscas"]).Where(s => s.Id.Length > 0 && s.Query != null && s.Max.Value > 0).Take(MaxSearches).ToList();
            _finds = Each<ScoutFind>(data["achados"]).Where(f => f.Key.Length > 0).Take(MaxFinds).ToList();
        }
    }

    /// <summary>Replace the list, or add to it. A search with the same id, query and maximum goes on from where it was.</summary>
    public void Import(IEnumerable<ScoutSearch> list, bool replace, string name = "")
    {
        lock (_gate)
        {
            var added = list.Select(s =>
            {
                var old = _searches.Find(o => o.Id == s.Id);
                if (old == null || !JsonNode.DeepEquals(old.Query, s.Query) || old.Max != s.Max || old.League != s.League) return s.Restart();
                var kept = old.Copy(); kept.Name = s.Name; kept.Slot = s.Slot; kept.Why = s.Why; kept.High = s.High; return kept;
            }).ToList();
            _searches = (replace ? added : [.. _searches.Where(o => !added.Exists(a => a.Id == o.Id)), .. added]).Take(MaxSearches).ToList();
            if (replace || name.Length > 0) _listName = name;
            _nextAt = 0;
        }
        Persist();
    }

    public void Remove(string id) { lock (_gate) _searches.RemoveAll(s => s.Id == id); Persist(); }

    public void Change(string id, bool? active = null, bool? high = null, ScoutPrice? max = null)
    {
        lock (_gate)
        {
            if (_searches.Find(s => s.Id == id) is not { } s) return;
            s.Active = active ?? s.Active; s.High = high ?? s.High;
            // A new maximum shows listings that already existed: the next round counts as the first ("already listed"), not as news.
            if (max is { Value: > 0 }) { s.Max = max; s.Last = 0; s.First = true; }
            SoonAgain();
        }
        Persist();
    }

    /// <summary>Put the edited search in the same place. Another query starts from scratch (and the code's "why" no longer holds); another maximum shows
    /// what exists again; another name touches nothing.</summary>
    public bool Replace(string id, ScoutSearch edited)
    {
        lock (_gate)
        {
            var i = _searches.FindIndex(s => s.Id == id); if (i < 0) return false;
            var s = _searches[i]; s.Name = edited.Name; if (edited.Slot.Length > 0) s.Slot = edited.Slot;
            if (!JsonNode.DeepEquals(s.Query, edited.Query)) { s.Query = edited.Query; s.Why = ""; s.Max = edited.Max; s.Restart(); }
            else if (s.Max != edited.Max) { s.Max = edited.Max; s.Last = 0; s.First = true; }
            SoonAgain();
        }
        Persist(); return true;
    }

    private void SoonAgain() => _nextAt = Math.Min(_nextAt, world.Now() + 2 * Sec);
    public void ClearFinds() { lock (_gate) _finds = []; Persist(); }
    public void Dismiss(string key) { lock (_gate) _finds.RemoveAll(f => f.Key == key); Persist(); }
    public void Resume() { lock (_gate) _nextAt = 0; Notify(); }

    public ScoutSearch? Find(string id) { lock (_gate) return _searches.Find(s => s.Id == id)?.Copy(); }
    public ScoutFind? FindOf(string key) { lock (_gate) return _finds.Find(f => f.Key == key); }
    public List<ScoutSearch> Searches() { lock (_gate) return _searches.ConvertAll(s => s.Copy()); }
    public string ListName { get { lock (_gate) return _listName; } }

    // ── State ──

    public string State { get { lock (_gate) return StateNow(); } }

    private string StateNow()
    {
        var t = world.Now(); var active = _searches.FindAll(s => s.Active);
        if (active.Count == 0) return _searches.Count > 0 ? Paused : Empty;
        if (!world.Enabled()) return Paused;
        if (BlockedUntil() > t) return Blocked;
        if (!world.GameOpen()) return NoGame;
        if (_errorUntil > t) return Error;
        // The site refused all of them: nothing is being looked at, and "scanning" would be a lie.
        if (active.TrueForAll(s => s.Problem.Length > 0)) return Error;
        if (world.StandAside().Length > 0 || (!_busy && _nextAt <= t && !MayAsk())) return Yielding;
        return Scanning;
    }

    private long BlockedUntil() => Math.Max(_blockedUntil, world.Slack(false).BlockedUntil);
    private bool FirstSweep() => _searches.Exists(s => s.Active && s.Last == 0);
    private bool MayAsk() => world.StandAside().Length == 0 && world.Slack(FirstSweep()).Free && world.Now() - world.LastPriceCheck() >= PriceTurn;
    private long Pace() => FirstSweep() ? PaceFirst : PaceBase + (long)(PaceExtra * Math.Clamp(world.Slack(false).LongUse, 0, 1));

    /// <summary>What the screens get: everything but the queries and the listings already seen.</summary>
    public JsonObject Summary()
    {
        lock (_gate)
        {
            var t = world.Now(); var state = StateNow(); var league = world.League();
            var list = new JsonArray(); foreach (var s in _searches)
            {
                var c = s.Copy(); c.Query = null; c.Order = []; c.Seen = []; var o = JsonSerializer.SerializeToNode(c)!.AsObject();
                foreach (var hidden in new[] { "consulta", "ordem", "visto", "sondadoEm" }) o.Remove(hidden);
                if (s.League.Length == 0) o["liga"] = league; list.Add((JsonNode)o);
            }
            return new JsonObject
            {
                ["estado"] = state, ["ligado"] = world.Enabled(), ["codigoNome"] = _listName, ["volta"] = state == Blocked ? BlockedUntil() : state == Error && _errorUntil > t ? _errorUntil : 0,
                ["proximaEm"] = _nextAt > t ? _nextAt : 0, ["ultima"] = _searches.Count == 0 ? 0 : _searches.Max(s => s.Last), ["atualId"] = _currentId, ["checando"] = _busy,
                ["motivo"] = state == Yielding ? world.StandAside() : "", ["buscas"] = list, ["achados"] = JsonSerializer.SerializeToNode(_finds),
            };
        }
    }

    private void Notify() => world.Changed(Summary());
    private void Persist() { lock (_saving) world.Save(Export()); Notify(); }

    // ── The round ──

    /// <summary>The most overdue one; high priority gets overdue twice as fast.</summary>
    private ScoutSearch? Pick()
    {
        var t = world.Now();
        return _searches.Where(s => s.Active && (s.Problem.Length == 0 || t - s.Last >= RefusedWait)).MaxBy(s => (s.Last > 0 ? t - s.Last : long.MaxValue / 8) * (s.High ? 2 : 1));
    }

    /// <summary>Called every second. True when it asked the site something.</summary>
    public async Task<bool> BeatAsync()
    {
        ScoutSearch? search = null; bool changed;
        lock (_gate)
        {
            var t = world.Now(); var state = StateNow(); changed = state != _lastState;
            if (changed) { _lastState = state; world.Log($"state {state}"); }
            // Refused searches are tried again too, with the same care as any other.
            var refused = state == Error && _errorUntil <= t;
            if (!_busy && t >= _nextAt && (state == Scanning || (refused && MayAsk()))) search = Pick();
            if (search != null) { _busy = true; _currentId = search.Id; search = search.Copy(); }
        }
        if (search == null) { if (changed) Notify(); return false; }
        Notify();
        try { await RoundAsync(search).ConfigureAwait(false); lock (_gate) { _errors = 0; _errorUntil = 0; } }
        catch (Exception ex) { Failed(search, ex as TradeException ?? new TradeException(ex.Message)); }
        finally { lock (_gate) { _busy = false; _nextAt = Math.Max(_nextAt, world.Now() + Pace()); _lastState = StateNow(); } Persist(); }
        return true;
    }

    private void Failed(ScoutSearch search, TradeException ex)
    {
        world.Log($"\"{search.Name}\" failed ({ex.Status}): {ex.Message}");
        lock (_gate)
        {
            var t = world.Now();
            if (ex.Status == 429) _blockedUntil = t + Math.Max(MinBlock, (ex.Retry ?? 0) * Sec);
            else if (ex.Retry > 0) _nextAt = t + Math.Max(5, ex.Retry.Value) * Sec;   // our own allowance is full: not an error, someone else's turn
            else if (ex.Status == 400)   // the site refused this search: the fault is its own, and the others go on
            {
                if (_searches.Find(s => s.Id == search.Id) is not { } s) return;
                s.Problem = ex.Message.Contains("too complex", StringComparison.OrdinalIgnoreCase) ? "too big for the site without a login. Click the pencil and remove a stat." : ex.Message[..Math.Min(200, ex.Message.Length)];
                s.Last = t;
            }
            else { _errors = Math.Min(_errors + 1, ErrorWaits.Length); _errorUntil = t + ErrorWaits[_errors - 1]; }
        }
    }

    private static double? InDiv(ScoutPrice p, IReadOnlyDictionary<string, double> rates) => p.Value > 0 && rates.TryGetValue(p.Currency, out var r) && r > 0 ? p.Value * r : null;

    /// <summary>The query with the maximum on the site's side, in "exalted equivalent", which covers listings in any currency.</summary>
    private static JsonNode WithMax(JsonNode query, double max, double exalted)
    {
        var c = query.DeepClone(); if (!(exalted > 0)) return c;
        JsonObject Part(JsonObject o, string k) { if (o[k] is not JsonObject p) o[k] = p = []; return p; }
        Part(Part(Part(c["query"]!.AsObject(), "filters"), "trade_filters"), "filters")["price"] = new JsonObject { ["max"] = Math.Max(1, Math.Ceiling(max / exalted * FilterSlack)) };
        return c;
    }

    /// <summary>Which listings are worth opening this round. The site sorts by its own conversion, which isn't the market's (150 exalted lands between 22
    /// and 23 chaos): that is what the slacks are for.</summary>
    private static (List<string> Open, bool More) ToOpen(List<string> ids, Dictionary<string, ScoutSeen> seen, double max, long t, List<string> order)
    {
        var news = new List<string>();
        foreach (var id in ids) { if (!seen.TryGetValue(id, out var v)) news.Add(id); else if (v.Div > max * OrderSlack) break; }
        // A listing that went past a cheaper one since the last round: one of the two changed its price.
        var before = new Dictionary<string, int>(); for (var i = 0; i < order.Count; i++) before[order[i]] = i;
        var known = ids.FindAll(id => seen.TryGetValue(id, out var v) && v.Div != null); var moved = new List<string>();
        for (var i = 0; i < known.Count; i++)
            for (var j = i + 1; j < known.Count; j++)
            {
                ScoutSeen a = seen[known[i]], b = seen[known[j]]; double da = a.Div!.Value, db = b.Div!.Value;
                if (db >= da * (1 - SamePrice)) continue;
                var swapped = before.TryGetValue(known[i], out var pa) && before.TryGetValue(known[j], out var pb) && pb < pa;
                // Also when the order denies the known price by a lot: the swap may have come in a round whose batch was full.
                if (!swapped && !(db < da * (1 - OrderDrift) && t - a.Opened > ReviewAfter / 4)) continue;
                if (!moved.Contains(known[i])) moved.Add(known[i]);
                if (db <= max && b.Told != null && !moved.Contains(known[j])) moved.Add(known[j]);
            }
        // The price of what is in range, or close to it, must not grow old even if nothing moved.
        var old = known.FindAll(id => seen[id].Div <= max * FilterSlack && t - seen[id].Opened > ReviewAfter && !moved.Contains(id));
        return (news.Concat(moved).Concat(old).Take(Batch).ToList(), news.Count > Batch);
    }

    /// <summary>One search: one request for the list and, only if something is worth opening, one for the listings.</summary>
    private async Task RoundAsync(ScoutSearch b)
    {
        // The search's own league (from the import code) only while the site still has it; after that, the character's.
        var alive = world.Leagues(); var league = b.League.Length > 0 && (alive == null || alive.Contains(b.League)) ? b.League : world.League();
        if (league.Length == 0) throw new TradeException("league not loaded yet", 5);
        var rates = await world.Rates(league).ConfigureAwait(false); var exalted = rates.GetValueOrDefault("exalted");
        var max = InDiv(b.Max, rates) ?? throw new TradeException("exchange rates unavailable");
        var r = await world.Search(league, WithMax(b.Query!, max, exalted)).ConfigureAwait(false);
        var t = world.Now(); var seen = b.Seen.ToDictionary(p => p.Key, p => p.Value); var news = new List<ScoutFind>(); var updates = new Dictionary<string, (ScoutPrice Price, double Div)>();
        var (open, more) = ToOpen(r.Ids, seen, max, t, b.Order);
        if (open.Count > 0)
        {
            var items = new Dictionary<string, JsonNode>(); foreach (var x in await world.Listings(open, r.Id).ConfigureAwait(false)) if (x?["id"] != null) items[x["id"]!.ToString()] = x;
            foreach (var id in open)
            {
                var item = items.GetValueOrDefault(id); var price = new ScoutPrice(Num(item?["listing"]?["price"]?["amount"]), item?["listing"]?["price"]?["currency"]?.ToString() ?? "");
                var div = InDiv(price, rates); var before = seen.GetValueOrDefault(id); var told = before?.Told;
                var now = new ScoutSeen { Div = div, Value = price.Value, Currency = price.Currency, At = t, Opened = t, Told = told }; seen[id] = now;
                if (div == null) continue;   // sold on the way, without a price or in a currency without a rate: says nothing about the maximum
                if (told != null && before!.Div != div) updates[id] = (price, div.Value);
                if (div > max || (told != null && div > told * (1 - DropThatTells))) continue;
                now.Told = div; news.Add(Card(b, item!, league, price, div.Value, t, b.First, told != null));
            }
        }
        var present = r.Ids.ToHashSet();
        foreach (var (id, v) in seen.ToArray())
            if (present.Contains(id)) { if (v.At != t) seen[id] = new ScoutSeen { Div = v.Div, Value = v.Value, Currency = v.Currency, At = t, Opened = v.Opened, Told = v.Told }; }
            else if (t - v.At > ForgetAfter) seen.Remove(id);
        var known = r.Ids.Select(id => seen.GetValueOrDefault(id)).Where(v => v?.Div != null).Select(v => v!).ToList();
        var lowest = known.MinBy(v => v.Div) is { } l ? new ScoutLowest(l.Div!.Value, l.Value, l.Currency) : null; var probed = b.ProbedAt;
        if (r.Ids.Count == 0 && exalted > 0)
        {
            // Nobody near the maximum: what the cheapest one costs, so the player can tell if the maximum makes sense.
            lowest = b.Lowest;
            if (t - probed > ProbeEvery) { probed = t; lowest = await ProbeAsync(league, b.Query!, rates).ConfigureAwait(false); }
        }
        var inRange = known.Count(v => v.Div <= max);
        lock (_gate)
        {
            // The search may have been removed or changed while the site answered.
            if (_searches.Find(s => s.Id == b.Id) is not { } s || s.Max != b.Max || s.League != b.League || !ReferenceEquals(s.Query, b.Query)) return;
            s.Seen = seen; s.Order = r.Ids; s.Last = t; s.Total = r.Total; s.Lowest = lowest; s.InRange = inRange; s.First = b.First && more; s.ProbedAt = probed; s.Problem = "";
            // Gone from the site = sold or removed. Only certain when the whole list fit, or goes past its price.
            var reach = r.Ids.Count < FullList ? double.PositiveInfinity : known.Select(v => v.Div!.Value).DefaultIfEmpty(0).Max();
            _finds = _finds.ConvertAll(f =>
            {
                if (f.SearchId != b.Id) return f;
                if (updates.TryGetValue(f.Id, out var u)) f = f with { Div = u.Div, Price = u.Price, Raised = u.Div > max };
                return f.GoneAt == 0 && f.Div < reach && !present.Contains(f.Id) ? f with { GoneAt = t } : f;
            });
            if (news.Count > 0) _finds = news.Concat(_finds.Where(f => !news.Exists(n => n.Key == f.Key))).Take(MaxFinds).ToList();
        }
        if (news.Count == 0) return;
        world.Log($"\"{b.Name}\" found {news.Count}{(b.First ? " already listed" : "")}");
        world.Found(new ScoutAlert(b, news, b.First));
    }

    private async Task<ScoutLowest?> ProbeAsync(string league, JsonNode query, IReadOnlyDictionary<string, double> rates)
    {
        var r = await world.Search(league, query.DeepClone()).ConfigureAwait(false); if (r.Ids.Count == 0) return null;
        var x = (await world.Listings([r.Ids[0]], r.Id).ConfigureAwait(false)).FirstOrDefault();
        var p = new ScoutPrice(Num(x?["listing"]?["price"]?["amount"]), x?["listing"]?["price"]?["currency"]?.ToString() ?? "");
        return InDiv(p, rates) is { } d ? new ScoutLowest(d, p.Value, p.Currency) : null;
    }

    private static ScoutFind Card(ScoutSearch b, JsonNode r, string league, ScoutPrice price, double div, long t, bool first, bool dropped)
    {
        var it = r["item"]; var listing = r["listing"]; string S(string k, int max = 80) { var v = it?[k]?.ToString() ?? ""; return v.Length > max ? v[..max] : v; }
        static string Or(string a, string b) => a.Length > 0 ? a : b;
        // The mods the search asked for come first: the card only fits four.
        var asked = StatNumber().Matches(b.Query?.ToJsonString() ?? "").Select(m => m.Value).ToHashSet();
        var mods = new[] { "implicitMods", "explicitMods" }.SelectMany(k => it?[k] as JsonArray ?? []).Where(m => m != null)
            .Select(m => m is JsonObject o ? (Text: Clean(o["description"]?.ToString()), Asked: asked.Contains(StatNumber().Match(o["hash"]?.ToString() ?? "").Value)) : (Text: Clean(m!.ToString()), Asked: false))
            .Where(m => m.Text.Length > 0).OrderByDescending(m => m.Asked).Select(m => m.Text).Take(12).ToList();
        string? Prop(string name) => (it?["properties"] as JsonArray)?.FirstOrDefault(p => Clean(p?["name"]?.ToString()) == name)?["values"]?[0]?[0]?.ToString();
        var icon = S("icon", 2000);
        return new ScoutFind
        {
            Key = $"{b.Id}:{r["id"]}", Id = r["id"]!.ToString(), SearchId = b.Id, SearchName = b.Name, League = league, At = t, New = !first, Dropped = dropped,
            Name = S("name"), TypeLine = Or(S("typeLine"), S("baseType")), BaseType = Or(S("baseType"), S("typeLine")), Rarity = S("rarity"), Icon = icon.StartsWith("https://web.poecdn.com/", StringComparison.Ordinal) ? icon : "",
            ItemLevel = (int)Num(it?["ilvl"]), Corrupted = it?["corrupted"]?.ToString() == "true",
            Defences = new[] { "Energy Shield", "Armour", "Evasion Rating" }.Select(n => (n, v: Prop(n))).Where(p => p.v != null).Select(p => $"{p.n} {p.v}").ToList(),
            Mods = mods, Price = price, Div = div, Seller = listing?["account"]?["name"]?.ToString() ?? "", Listed = listing?["indexed"]?.ToString() ?? "", Instant = listing?["fee"] != null,
        };
    }

    internal static double Num(JsonNode? n) => double.TryParse(n?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : 0;

    /// <summary>"[Resistances|Fire Resistance]" becomes "Fire Resistance".</summary>
    private static string Clean(string? s) { var t = Tagged().Replace(s ?? "", "$2"); return t.Length > 160 ? t[..160] : t; }
    [GeneratedRegex(@"\[([^\]|]*\|)?([^\]]*)\]")] private static partial Regex Tagged();
    [GeneratedRegex(@"stat_\d+")] private static partial Regex StatNumber();
}
