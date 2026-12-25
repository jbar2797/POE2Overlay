using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace POE2Overlay.App.Pricing;

/// <summary>
/// Level-20 gem prices from the <b>official PoE2 trade API</b>, for the monolith gem rewards poe.ninja does
/// not carry (the Kalguran skill/support gems — "Bitter Dead", "Fist Of Kalguur", …). One lookup = one
/// trade search (<c>type</c> = gem name, <c>gem_level ≥ 20</c>, online, price ascending) + one fetch of the
/// first ≤10 hashes; the price is the MEDIAN of those cheapest listings converted to Exalted (unknown
/// currencies are skipped).
///
/// <para><b>Rate limiting is deliberately very conservative</b> — tripping the trade limiter bans the IP
/// from trade for up to an hour. A single background worker processes a deduped lazy queue: at most one
/// search every <see cref="MinSearchSpacing"/> (its fetch follows immediately), the X-Rate-Limit-*-State
/// headers of every response are parsed and the whole queue pauses for a full window once any rule is at
/// half its budget (or is already restricted), and a 429 / Retry-After pauses everything until then (+
/// margin). Network/5xx errors back off exponentially. Never blocks the caller: <see cref="TryGet"/> is a
/// dictionary read; queued names that stop being requested (left the area) are dropped, not fetched.</para>
///
/// <para>Results (including "no listings") are cached in memory + on disk for <see cref="Ttl"/>, keyed by
/// (league, gem, level 20). Standalone (no PriceBook dependency) so Research can link it for
/// <c>--trade-gem</c>; league + Ex/Div + Ex/Chaos come in through delegates.</para>
/// </summary>
public sealed class TradeGemPricer
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(60);
    public static readonly TimeSpan MinSearchSpacing = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RequestStale = TimeSpan.FromSeconds(30);   // not re-requested for this long → drop from queue
    private const int GemLevel = 20;
    private const int MaxListings = 10;

    private const string SearchUrl = "https://www.pathofexile.com/api/trade2/search/poe2/";
    private const string FetchUrl = "https://www.pathofexile.com/api/trade2/fetch/";

    /// <summary>A cached result. <see cref="Listings"/> = priced listings the median used (0 = nothing found /
    /// unpriceable); <see cref="Total"/> = the search's total hit count.</summary>
    public readonly record struct GemPrice(string Name, double Exalted, int Listings, int Total, DateTime FetchedUtc)
    {
        public bool Found => Listings > 0 && Exalted > 0;
    }

    private readonly string _cachePath;
    private readonly Func<string> _league;
    private readonly Func<double> _exPerDivine;
    private readonly Func<double> _exPerChaos;
    private readonly HttpClient _http;
    private readonly object _gate = new();

    private readonly Dictionary<string, GemPrice> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _queue = new();                                   // cache keys, FIFO
    private readonly Dictionary<string, DateTime> _lastRequested = new(StringComparer.OrdinalIgnoreCase);
    private bool _workerRunning;

    private DateTime _pauseUntilUtc = DateTime.MinValue;     // global pause (rate-limit / errors)
    private DateTime _lastSearchUtc = DateTime.MinValue;
    private int _errorStreak;

    /// <summary>Master switch (settings); when false, <see cref="Request"/> enqueues nothing (cache still answers).</summary>
    public volatile bool Enabled = true;
    /// <summary>The price check asks the same site from the same address: it counts our requests (<see cref="Sent"/>) and says when the site blocked us.</summary>
    public Action? Sent;
    public Func<bool>? SiteBlocked;
    public string Status { get; private set; } = "idle";
    public DateTime PausedUntilUtc { get { lock (_gate) return _pauseUntilUtc; } }

    public TradeGemPricer(string cachePath, Func<string> league, Func<double> exPerDivine, Func<double> exPerChaos, string version)
    {
        _cachePath = cachePath;
        _league = league;
        _exPerDivine = exPerDivine;
        _exPerChaos = exPerChaos;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"POE2Overlay/{version} (trade gem lookup)");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        TryLoadCache();
    }

    private string Key(string league, string gem) => $"{league}|{gem.Trim()}|{GemLevel}";

    /// <summary>Non-blocking lookup for the current league. Returns a fresh cached price (found or "none"),
    /// or null; <paramref name="pending"/> is true when a lookup is queued/in flight. Also (re)requests the
    /// gem — keeps it alive in the queue — when not cached/stale. Safe from any thread.</summary>
    public GemPrice? TryGet(string gem, out bool pending)
    {
        pending = false;
        var league = _league();
        if (string.IsNullOrWhiteSpace(gem) || string.IsNullOrWhiteSpace(league)) return null;
        var key = Key(league, gem);
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var p) && DateTime.UtcNow - p.FetchedUtc < Ttl) return p;
            if (!Enabled) return null;
            _lastRequested[key] = DateTime.UtcNow;
            if (!_queue.Contains(key, StringComparer.OrdinalIgnoreCase)) _queue.Add(key);
            pending = true;
            if (!_workerRunning) { _workerRunning = true; _ = Task.Run(WorkerAsync); }
            return null;
        }
    }

    // ── background worker ────────────────────────────────────────────────────────────────────────────

    private async Task WorkerAsync()
    {
        try
        {
            while (true)
            {
                string? key = null;
                TimeSpan wait;
                lock (_gate)
                {
                    var now = DateTime.UtcNow;
                    // Drop names nobody asked for recently (left the area / feature off): never fetch them.
                    _queue.RemoveAll(k => !Enabled || !_lastRequested.TryGetValue(k, out var t) || now - t > RequestStale
                                          || (_cache.TryGetValue(k, out var c) && now - c.FetchedUtc < Ttl));
                    if (_queue.Count == 0) { _workerRunning = false; if (Status.StartsWith("queued")) Status = "idle"; return; }
                    var earliest = _lastSearchUtc + MinSearchSpacing;
                    if (_pauseUntilUtc > earliest) earliest = _pauseUntilUtc;
                    wait = earliest - now;
                    if (wait <= TimeSpan.Zero) { key = _queue[0]; _queue.RemoveAt(0); _lastSearchUtc = now; }
                    else if (_pauseUntilUtc > now) Status = $"paused {Math.Ceiling((_pauseUntilUtc - now).TotalSeconds)}s ({_queue.Count} queued)";
                    else Status = $"queued {_queue.Count}";
                }
                if (key is null) { await Task.Delay(wait < TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1)).ConfigureAwait(false); continue; }

                var parts = key.Split('|');
                var result = await LookupAsync(parts[0], parts[1]).ConfigureAwait(false);
                lock (_gate)
                {
                    if (result is { } r) { _cache[key] = r; _errorStreak = 0; }
                    else if (_lastRequested.ContainsKey(key) && !_queue.Contains(key)) _queue.Add(key);   // transient failure → retry later
                }
                if (result is not null) SaveCache();
            }
        }
        catch (Exception ex)
        {
            Status = $"worker failed: {ex.Message}";
            lock (_gate) _workerRunning = false;
        }
    }

    /// <summary>One search + fetch. Returns null on a transient failure (rate limit / network / 5xx — the
    /// global pause is set accordingly); a result with Listings=0 when nothing priceable was found.
    /// Public for the Research <c>--trade-gem</c> probe (callers must respect the spacing themselves).</summary>
    public async Task<GemPrice?> LookupAsync(string league, string gem)
    {
        try
        {
            Status = $"searching '{gem}'";
            var body = JsonSerializer.Serialize(new
            {
                query = new
                {
                    type = gem,
                    status = new { option = "online" },
                    filters = new { misc_filters = new { filters = new { gem_level = new { min = GemLevel } } } },
                },
                sort = new { price = "asc" },
            });
            using var sreq = new HttpRequestMessage(HttpMethod.Post, SearchUrl + Uri.EscapeDataString(league))
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (SiteBlocked?.Invoke() == true) return Fail("the site blocked searches");
            Sent?.Invoke();
            using var sresp = await _http.SendAsync(sreq).ConfigureAwait(false);
            if (!HandleLimits(sresp)) return null;
            var sjson = await sresp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!sresp.IsSuccessStatusCode)
            {
                // 400 = bad query (e.g. unknown type for this league) → cache as "none"; anything else transient.
                if (sresp.StatusCode == HttpStatusCode.BadRequest) return Done(gem, 0, 0, 0, $"'{gem}': bad request");
                return Fail($"search HTTP {(int)sresp.StatusCode}");
            }
            var search = JsonSerializer.Deserialize<SearchResp>(sjson, Json);
            var hashes = search?.Result?.Where(h => !string.IsNullOrEmpty(h)).Take(MaxListings).ToList() ?? new();
            var total = search?.Total ?? 0;
            if (hashes.Count == 0 || string.IsNullOrEmpty(search?.Id)) return Done(gem, 0, 0, total, $"'{gem}': no listings");

            // Fetch immediately after its search (separate, more generous policy) unless the search just paused us.
            lock (_gate) { if (_pauseUntilUtc > DateTime.UtcNow) return null; }
            var furl = FetchUrl + string.Join(",", hashes) + "?query=" + Uri.EscapeDataString(search!.Id!);
            Sent?.Invoke();
            using var fresp = await _http.GetAsync(furl).ConfigureAwait(false);
            if (!HandleLimits(fresp)) return null;
            if (!fresp.IsSuccessStatusCode) return Fail($"fetch HTTP {(int)fresp.StatusCode}");
            var fetch = JsonSerializer.Deserialize<FetchResp>(await fresp.Content.ReadAsStringAsync().ConfigureAwait(false), Json);

            var prices = new List<double>();
            foreach (var r in fetch?.Result ?? new())
            {
                var pr = r?.Listing?.Price;
                if (pr is null || pr.Amount <= 0) continue;
                var rate = RateFor(pr.Currency);
                if (rate <= 0) continue;   // unconvertible currency → skip that listing
                prices.Add(pr.Amount * rate);
            }
            if (prices.Count == 0) return Done(gem, 0, 0, total, $"'{gem}': no convertible prices");
            prices.Sort();
            if (prices.Count > MaxListings) prices.RemoveRange(MaxListings, prices.Count - MaxListings);
            var n = prices.Count;
            var median = n % 2 == 1 ? prices[n / 2] : (prices[n / 2 - 1] + prices[n / 2]) / 2.0;
            return Done(gem, median, n, total, $"'{gem}': {median:0.#} ex (median of {n}, {total} listed)");
        }
        catch (Exception ex) { return Fail($"error: {ex.Message}"); }
    }

    private GemPrice Done(string gem, double ex, int n, int total, string status)
    {
        Status = status;
        return new GemPrice(gem, ex, n, total, DateTime.UtcNow);
    }

    private GemPrice? Fail(string status)
    {
        lock (_gate)
        {
            _errorStreak = Math.Min(_errorStreak + 1, 5);
            var backoff = TimeSpan.FromSeconds(60 * (1 << (_errorStreak - 1)));   // 1, 2, 4, 8, 16 min
            Extend(DateTime.UtcNow + backoff);
            Status = $"{status}; backing off {backoff.TotalMinutes:0} min";
        }
        return null;
    }

    private double RateFor(string? currency) => (currency ?? "").ToLowerInvariant() switch
    {
        "exalted" => 1.0,
        "divine" => _exPerDivine() > 1 ? _exPerDivine() : 0,
        "chaos" => _exPerChaos() > 0 && _exPerDivine() > 1 ? _exPerChaos() : 0,   // ExPerChaos is only real once rates loaded
        _ => 0,
    };

    private void Extend(DateTime until) { if (until > _pauseUntilUtc) _pauseUntilUtc = until; }

    /// <summary>Inspect a response's rate-limit headers. Pauses the whole queue when (a) 429 / Retry-After,
    /// (b) any rule reports a restriction, or (c) any rule's current hits reached HALF its limit (pause for
    /// that rule's full period so it drains). Returns false when the response is a 429 (caller retries later).</summary>
    private bool HandleLimits(HttpResponseMessage resp)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            if (resp.Headers.RetryAfter is { } ra)
            {
                var secs = ra.Delta?.TotalSeconds ?? (ra.Date is { } d ? (d.UtcDateTime - now).TotalSeconds : 60);
                Extend(now.AddSeconds(Math.Max(secs, 10) + 15));
            }
            if ((int)resp.StatusCode == 429)
            {
                Extend(now.AddSeconds(120));
                Status = "429 rate limited — pausing";
                return false;
            }

            // Rules: "Ip" (and possibly "Account"/"Client"). X-Rate-Limit-<Rule> = "hits:period:penalty,…",
            // X-Rate-Limit-<Rule>-State = "hits:period:restrictedSeconds,…" (same order).
            var rules = HeaderValue(resp, "X-Rate-Limit-Rules");
            foreach (var rule in (rules ?? "Ip").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var lim = ParseTriples(HeaderValue(resp, $"X-Rate-Limit-{rule}"));
                var st = ParseTriples(HeaderValue(resp, $"X-Rate-Limit-{rule}-State"));
                for (var i = 0; i < st.Count; i++)
                {
                    var (hits, period, restricted) = st[i];
                    if (restricted > 0) { Extend(now.AddSeconds(restricted + 30)); continue; }
                    var limit = i < lim.Count ? lim[i].A : 0;
                    if (limit > 0 && hits * 2 >= limit) Extend(now.AddSeconds(period + 5));
                }
            }
        }
        return true;
    }

    private static string? HeaderValue(HttpResponseMessage r, string name)
        => r.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : null;

    private static List<(int A, int B, int C)> ParseTriples(string? s)
    {
        var list = new List<(int, int, int)>();
        if (string.IsNullOrWhiteSpace(s)) return list;
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var f = part.Split(':');
            if (f.Length == 3 && int.TryParse(f[0], out var a) && int.TryParse(f[1], out var b) && int.TryParse(f[2], out var c))
                list.Add((a, b, c));
        }
        return list;
    }

    // ── disk cache ─────────────────────────────────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private void TryLoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) return;
            var d = JsonSerializer.Deserialize<Dictionary<string, GemPrice>>(File.ReadAllText(_cachePath), Json);
            if (d is null) return;
            var now = DateTime.UtcNow;
            lock (_gate)
                foreach (var kv in d)
                    if (now - kv.Value.FetchedUtc < Ttl) _cache[kv.Key] = kv.Value;
        }
        catch { }
    }

    private void SaveCache()
    {
        try
        {
            Dictionary<string, GemPrice> copy;
            var now = DateTime.UtcNow;
            lock (_gate) copy = _cache.Where(kv => now - kv.Value.FetchedUtc < Ttl).ToDictionary(kv => kv.Key, kv => kv.Value);
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_cachePath, JsonSerializer.Serialize(copy, Json));
        }
        catch { }
    }

    // ── DTOs ────────────────────────────────────────────────────────────────────────────────────────────

    private sealed class SearchResp
    {
        public string? Id { get; set; }
        public List<string>? Result { get; set; }
        public int Total { get; set; }
    }
    private sealed class FetchResp { public List<FetchRow?>? Result { get; set; } }
    private sealed class FetchRow { public Listing? Listing { get; set; } }
    private sealed class Listing { public Price? Price { get; set; } }
    private sealed class Price
    {
        public double Amount { get; set; }
        public string? Currency { get; set; }
    }
}
