using System.Buffers.Text;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace POE2Overlay.App.Tools;

/// <summary>What a pasted text brings, before the player confirms. A search from a link may come without a maximum (<c>Max.Value</c> 0): the screen asks for it.</summary>
public sealed record ScoutImport(bool FromLink, string Name, string MadeAt, string League, List<ScoutSearch> Searches);

/// <summary>
/// The import code of a list of searches: <c>CDR1.</c> + base64url of the gzip of a JSON, the same one PoE2 Round Radar reads and writes. A search link of
/// the trade site works too: it carries the whole query. Everything here comes from outside, so sizes are limited, only known keys go through, and
/// nothing in it becomes a command, a path or an address. An error is a <see cref="TradeException"/>, which the screens show as is.
/// </summary>
public static partial class ScoutCode
{
    private const string Prefix = "CDR1.";
    private const int MaxJson = 512 * 1024, MaxQuery = 24 * 1024, MaxText = 400_000;
    private static readonly HashSet<string> Currencies = ["exalted", "chaos", "divine"];

    private static string Text(JsonNode? v, int max) { var s = Spaces().Replace(v is JsonValue ? v.ToString() : "", " ").Trim(); return s.Length > max ? s[..max] : s; }

    private static JsonNode? Open(string pack)
    {
        string json;
        try
        {
            using var gzip = new GZipStream(new MemoryStream(Base64Url.DecodeFromChars(pack.TrimEnd('='))), CompressionMode.Decompress);
            var buffer = new byte[MaxJson + 1]; var n = gzip.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (n is 0 or > MaxJson) throw new InvalidDataException();
            json = Encoding.UTF8.GetString(buffer, 0, n);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException) { throw new TradeException("The code arrived cut or changed. Copy the whole thing again."); }
        try { return JsonNode.Parse(json); } catch (JsonException) { throw new TradeException("The code could not be opened. Ask for a new one."); }
    }

    /// <summary>Only what the site's search understands: numbers, short texts, booleans, lists and plain objects, up to 8 levels.</summary>
    private static JsonNode? CleanCopy(JsonNode? v, int level = 0)
    {
        if (level > 8) throw new TradeException("One of the searches in the code has an unknown format.");
        switch (v)
        {
            case null: return null;
            case JsonArray a: return new JsonArray(a.Take(120).Select(x => CleanCopy(x, level + 1)).ToArray());
            case JsonObject o:
                var c = new JsonObject(); foreach (var (k, x) in o) if (Key().IsMatch(k) && k is not ("__proto__" or "constructor" or "prototype")) c[k] = CleanCopy(x, level + 1);
                return c;
        }
        switch (v.GetValueKind())
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.String: var s = v.ToString(); return s.Length > 200 ? s[..200] : s;
            default: var d = double.Parse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture); return double.IsFinite(d) ? d : throw new TradeException("One of the searches in the code has an invalid number.");
        }
    }

    /// <summary>Always from the cheapest, and Instant Buyout only. The maximum price is taken out: on the site it would hide listings in another currency.</summary>
    public static JsonObject Query(JsonNode? raw)
    {
        try
        {
            if ((raw is JsonObject r && r["query"] is JsonObject inner ? inner : raw) is not JsonObject body) throw new TradeException("One of the searches in the code is empty.");
            var q = CleanCopy(body)!.AsObject(); q["status"] = new JsonObject { ["option"] = "securable" };
            if (q["stats"] is not JsonArray stats) q["stats"] = stats = [];
            if (q["filters"] is not JsonObject filters) q["filters"] = filters = [];
            if (filters["trade_filters"]?["filters"] is JsonObject sale)
            {
                // Grouped by seller, the second item of the same person would be hidden, and it may be the new one.
                sale.Remove("price"); sale.Remove("collapse"); if (sale.Count == 0) filters.Remove("trade_filters");
            }
            static bool Has(JsonNode? n) => n is JsonValue && n.ToString().Length > 0;
            if (!Has(q["name"]) && !Has(q["type"]) && !Has(q["term"]) && filters.Count == 0 && !stats.Any(g => g is JsonObject o && o["filters"] is JsonArray f && f.Any(x => x is JsonObject y && y["disabled"]?.ToString() != "true")))
                throw new TradeException("One of the searches in the code does not filter anything.");
            var query = new JsonObject { ["query"] = q, ["sort"] = new JsonObject { ["price"] = "asc" } };
            return query.ToJsonString().Length <= MaxQuery ? query : throw new TradeException("One of the searches in the code is too big.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { throw new TradeException("One of the searches in the code has an unknown format."); }   // the same key twice
    }

    public static ScoutPrice? Max(JsonNode? v)
    {
        if (v is not JsonObject o) return null; var value = MarketScout.Num(o["valor"]); var currency = Text(o["moeda"], 20).ToLowerInvariant();
        return value is > 0 and < 1e6 && Currencies.Contains(currency) ? new(value, currency) : null;
    }

    private static ScoutImport ReadPack(JsonNode? data)
    {
        if (data is not JsonObject o || o["buscas"] is not JsonArray { Count: > 0 } list) throw new TradeException("This code has no searches.");
        if (MarketScout.Num(o["v"]) > 1) throw new TradeException("This code comes from a newer version of the app.");
        if (list.Count > MarketScout.MaxSearches) throw new TradeException($"This code has {list.Count} searches; the limit is {MarketScout.MaxSearches}.");
        var league = Text(o["liga"], 80); if (league.Length > 0 && !League().IsMatch(league)) throw new TradeException("The league name in the code is not valid.");
        var ids = new HashSet<string>(); var searches = new List<ScoutSearch>();
        for (var i = 0; i < list.Count; i++)
        {
            var b = list[i] as JsonObject; var name = Text(b?["nome"], 80); if (name.Length == 0) name = $"Search {i + 1}";
            var max = Max(b?["teto"]) ?? throw new TradeException($"The search \"{name}\" came without a maximum price.");
            var id = OddId().Replace(Text(b!["id"], 60), "-"); if (id.Length == 0) id = $"busca-{i + 1}"; while (!ids.Add(id)) id += "-2";
            searches.Add(new() { Id = id, Name = name, Slot = Text(b["slot"], 30), Why = Text(b["porque"], 240), League = league, Max = max, High = b["alta"]?.ToString() == "true", Query = Query(b["consulta"]) });
        }
        return new(false, Text(o["nome"], 80), Text(o["feitoEm"], 40), league, searches);
    }

    private static ScoutImport ReadLink(Match m)
    {
        var league = Text(Uri.UnescapeDataString(m.Groups[1].Value), 80); if (!League().IsMatch(league)) throw new TradeException("The league name in the link is not valid.");
        JsonNode? raw = null;
        if (m.Groups[2].Value.StartsWith("H4sI", StringComparison.Ordinal)) raw = Open(m.Groups[2].Value);
        else if (System.Web.HttpUtility.ParseQueryString(m.Groups[3].Value)["q"] is { } q && q.Length <= MaxQuery * 2) try { raw = JsonNode.Parse(q); } catch (JsonException) { }
        if (raw is not JsonObject o) throw new TradeException("This link does not carry the search inside it. Open the search on the site and copy the address again.");
        var query = Query(o); var body = o["query"] as JsonObject ?? o; var price = body["filters"]?["trade_filters"]?["filters"]?["price"] as JsonObject;
        // The link's own maximum, if any, is the one suggested.
        var currency = price?["option"]?.ToString() ?? "exalted"; if (currency == "exalted_divine") currency = "exalted";
        var max = Max(new JsonObject { ["valor"] = MarketScout.Num(price?["max"]), ["moeda"] = currency }); var name = Text($"{query["query"]!["name"]} {query["query"]!["type"]}", 80);
        return new(true, "", "", league, [new() { Id = "link-" + Hash(query.ToJsonString() + league), Name = name.Length > 0 ? name : "Site search", League = league, Max = max ?? new(0, "divine"), Query = query }]);
    }

    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..10];

    /// <summary>Read what was pasted: the code, even in the middle of a message, or a search link of the site.</summary>
    public static ScoutImport Read(string pasted)
    {
        if (pasted.Length > MaxText) pasted = pasted[..MaxText];
        if (string.IsNullOrWhiteSpace(pasted)) throw new TradeException("Paste the import code.");
        try
        {
            if (Code().Match(pasted) is { Success: true } m)
            {
                try { return ReadPack(Open(m.Groups[1].Value)); }
                catch (TradeException)
                {
                    // A chat that broke the line in the middle of the code: join the pieces and try again.
                    var joined = Code().Match(Regex.Replace(pasted[m.Index..], @"\s+", "")); if (!joined.Success || joined.Groups[1].Value == m.Groups[1].Value) throw;
                    return ReadPack(Open(joined.Groups[1].Value));
                }
            }
            if (Link().Match(pasted) is { Success: true } l) return ReadLink(l);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UriFormatException) { throw new TradeException("The code could not be opened. Ask for a new one."); }
        throw new TradeException("This is not an import code or a trade site search link.");
    }

    /// <summary>A search made on the "Add item" screen. No league, so it follows the character's; the id comes from the query, so the same search twice stays one.</summary>
    public static ScoutSearch Manual(JsonNode? entry)
    {
        if (entry is not JsonObject o) throw new TradeException("Pick the item or a stat.");
        var max = Max(o["teto"]) ?? throw new TradeException("Set the most you would pay."); var query = Query(o["consulta"]); var name = Text(o["nome"], 80);
        return new() { Id = "item-" + Hash(query.ToJsonString()), Name = name.Length > 0 ? name : "Search", Slot = Text(o["slot"], 30), Max = max, Query = query };
    }

    public static string Write(string name, string league, IEnumerable<ScoutSearch> searches)
    {
        var data = new JsonObject
        {
            ["v"] = 1, ["nome"] = name, ["liga"] = league, ["feitoEm"] = DateTime.UtcNow.ToString("O"),
            ["buscas"] = new JsonArray(searches.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["nome"] = s.Name, ["slot"] = s.Slot, ["porque"] = s.Why, ["teto"] = JsonSerializer.SerializeToNode(s.Max), ["alta"] = s.High, ["consulta"] = s.Query!.DeepClone() }).ToArray()),
        };
        var packed = new MemoryStream(); using (var gzip = new GZipStream(packed, CompressionLevel.SmallestSize)) gzip.Write(Encoding.UTF8.GetBytes(data.ToJsonString()));
        return Prefix + Base64Url.EncodeToString(packed.ToArray());
    }

    [GeneratedRegex(@"CDR1\.([A-Za-z0-9_-]+)")] private static partial Regex Code();
    [GeneratedRegex(@"https://(?:www\.|br\.)?pathofexile\.com/trade2/search/poe2/([^/?#\s]{1,120})(?:/([A-Za-z0-9_-]{4,16000}={0,2}))?(?:/live)?/?(?:\?([^#\s]*))?", RegexOptions.IgnoreCase)] private static partial Regex Link();
    [GeneratedRegex(@"^[\p{L}\p{N} .'()&:_-]{1,80}$")] private static partial Regex League();
    [GeneratedRegex("^[A-Za-z0-9_.]{1,60}$")] private static partial Regex Key();
    [GeneratedRegex("[^A-Za-z0-9_-]")] private static partial Regex OddId();
    [GeneratedRegex(@"[\s\u0000-\u001f\u007f]+")] private static partial Regex Spaces();
}
