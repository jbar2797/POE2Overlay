using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace POE2Overlay.Core.Game;

/// <summary>Where a modifier came from (byte <see cref="Poe2.ModsComponent.ModOrigin"/> of its record).</summary>
public enum ModOrigin { None = 0, Desecrated = 1, Crafted = 2, Fractured = 8 }

/// <summary>One modifier as it is in memory. <see cref="Kind"/>: i implicit, e enchant (anoint, corruption), x prefix, suffix or unique.</summary>
public readonly record struct ItemModFact(char Kind, string Id, IReadOnlyList<int> Values, ModOrigin Origin = ModOrigin.None);

/// <summary>Everything the price check needs from one item, read from memory by <see cref="Poe2Live.ReadItemFacts"/>.</summary>
public sealed record ItemFacts(string Metadata, string BaseName, Poe2Live.Rarity Rarity, string? Art, bool Identified, int ItemLevel, int RequiredLevel, int Quality, bool Corrupted,
    int Sockets, IReadOnlyList<string> Runes, IReadOnlyList<ItemModFact> Mods, int Stack = 1, int GemLevel = 0, bool TwiceCorrupted = false);

/// <summary>Bases, modifiers, runes and uniques (<c>poe2_items.json</c>, rebuilt after a patch by <c>tools/item-data/regenerate.py</c>).</summary>
public sealed class ItemTables
{
    public sealed record Base(string Name, string Class, string[] Tags, IReadOnlyDictionary<string, double> Props, int[] Attributes);
    public sealed record Mod(char Gen, string Name, int Level, int Family, int Spawn, (int Min, int Max)[] Ranges);

    public IReadOnlyDictionary<string, Base> Bases { get; }
    public IReadOnlyDictionary<string, Mod> Mods { get; }
    public IReadOnlyDictionary<string, string[]> Uniques { get; }
    /// <summary>Finished text of the modifiers the stat descriptions don't cover, with the ranges in it.</summary>
    public IReadOnlyDictionary<string, string> Texts { get; }
    private readonly Dictionary<string, Dictionary<string, string[]>> _runes;
    private readonly (string Tag, bool Can)[][] _spawns;
    private readonly ILookup<int, Mod> _families;

    public static ItemTables Shared => Lazy.Value;
    private static readonly Lazy<ItemTables> Lazy = new(() => new ItemTables());

    private ItemTables()
    {
        var asm = typeof(ItemTables).Assembly;
        using var s = asm.GetManifestResourceStream(asm.GetManifestResourceNames().First(n => n.EndsWith("poe2_items.json", StringComparison.Ordinal)))!;
        using var doc = JsonDocument.Parse(s); var root = doc.RootElement;
        static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        Bases = root.GetProperty("bases").EnumerateObject().ToDictionary(p => p.Name, p => new Base(p.Value[0].GetString()!, p.Value[1].GetString()!, Strings(p.Value[2]),
            p.Value[3].EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetDouble()), p.Value[4].EnumerateArray().Select(x => x.GetInt32()).ToArray()), StringComparer.Ordinal);
        Mods = root.GetProperty("mods").EnumerateObject().ToDictionary(p => p.Name, p => new Mod(p.Value[0].GetString()![0], p.Value[1].GetString()!, p.Value[2].GetInt32(), p.Value[3].GetInt32(), p.Value[4].GetInt32(),
            p.Value[5].EnumerateArray().Select(x => ((int)x[0].GetDouble(), (int)x[1].GetDouble())).ToArray()), StringComparer.Ordinal);
        Uniques = root.GetProperty("uniques").EnumerateObject().ToDictionary(p => p.Name, p => Strings(p.Value), StringComparer.OrdinalIgnoreCase);
        Texts = root.GetProperty("texts").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        _runes = root.GetProperty("runes").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateObject().ToDictionary(x => x.Name, x => Strings(x.Value)), StringComparer.Ordinal);
        _spawns = root.GetProperty("spawns").EnumerateArray().Select(l => l.EnumerateArray().Select(w => (w[0].GetString()!, w[1].GetInt32() > 0)).ToArray()).ToArray();
        _families = Mods.Values.ToLookup(m => m.Family);
    }

    private bool Fits(Mod m, HashSet<string> tags)
    {
        foreach (var (tag, can) in _spawns[m.Spawn]) if (tags.Contains(tag)) return can;
        return false;
    }

    /// <summary>Whether a modifier can be on this base.</summary>
    public bool CanRoll(Mod m, Base b) => Fits(m, b.Tags.ToHashSet());

    /// <summary>The tier the game shows: 1 + how many stronger modifiers of the same family this base can roll.
    /// Checked on 2026-12-24 against the trade site: 11,174 of 11,174.</summary>
    public int Tier(Mod m, Base b) { var tags = b.Tags.ToHashSet(); return 1 + _families[m.Family].Count(o => o.Level > m.Level && Fits(o, tags)); }

    /// <summary>What a socketed rune writes on this class of item. Runes list several kinds of item: the narrowest one that fits counts.</summary>
    public IReadOnlyList<string> RuneLines(string runeMetadata, Base b)
    {
        if (!_runes.TryGetValue(runeMetadata, out var by)) return [];
        foreach (var kind in RuneKinds(b)) if (by.TryGetValue(kind, out var lines)) return lines;
        return [];
    }

    private static IEnumerable<string> RuneKinds(Base b)
    {
        bool T(string tag) => Array.IndexOf(b.Tags, tag) >= 0;
        var c = b.Class;
        yield return c switch { "Body Armours" => "Body Armour", "Helmets" => "Helmet", "Bucklers" => "Buckler", "Foci" => "Focus", "Staves" => "Staff", "Quarterstaves" => "Quarterstaff", "Gloves" or "Boots" => c, _ => c.TrimEnd('s') };
        if (c is "Bucklers" or "Targes") yield return "Buckler or Targe";
        if (c is "Tower Shields" or "Crest Shields") yield return "Non-parrying Shields";
        if (T("shield")) yield return "Shield";
        if (c.EndsWith("Swords", StringComparison.Ordinal)) yield return "Sword";
        if (c is "One Hand Maces" or "Quarterstaves") yield return "One Hand Mace or Quarterstaff";
        if (c is "Crossbows" or "Bows" or "Spears") yield return "Crossbow Bow or Spear";
        if (c is "One Hand Maces" or "Two Hand Maces" or "Talismans") yield return "Maces or Talisman";
        if (c is "Quarterstaves" or "Spears") yield return "Quarterstaff or Spear";
        var caster = c is "Wands" or "Staves";
        if (caster) { yield return "Wand or Staff"; yield return "Caster Weapon"; }
        if (T("weapon")) yield return "Martial Weapon";
        if (caster || T("weapon")) { yield return "Martial Weapon Wand or Staff"; yield return "Martial Or Caster Weapon"; }
        if (T("armour")) yield return "Armour";
        yield return "All";
    }
}

/// <summary>Writes an item the way the game does with Ctrl+Alt+C, which is what the price check reads. Pure logic: no memory, no key sent to the
/// game. Properties (defences, damage, critical...) are computed from the base, the quality and the modifiers; checked on 2026-12-24 against the
/// trade site: 900 of 900 weapon numbers and 1,215 of 1,218 defences.</summary>
public static partial class ItemText
{
    private const string Line = "--------";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // A stat without a line in the game's text comes back from the translator as "some_stat_id (12)".
    [GeneratedRegex(@"^(Monsters have )?\d+% more (Waystones found in Area|Pack size|Rarity of Items found in this Area|Effectiveness)$")] private static partial Regex Summed();
    [GeneratedRegex(@"^([A-Za-z0-9_+%]+) \((-?[\d.,-]*)\)$")] private static partial Regex Raw();
    [GeneratedRegex(@"[+-]?\d+(?:\.\d+)?")] private static partial Regex Number();
    [GeneratedRegex(@"\((-?\d+(?:\.\d+)?)-(-?\d+(?:\.\d+)?)\)")] private static partial Regex Range();

    // The waystone numbers the game sums on top of the item; matched by the start of the stat id.
    private static readonly (string Stat, string Label)[] MapStats =
    [
        ("map_item_drop_rarity_+%", "Item Rarity"), ("map_pack_size_+%", "Pack Size"), ("map_number_of_magic_and_rare_packs_+%", "Monster Rarity"),
        ("map_monster_potency_+%", "Monster Effectiveness"), ("map_map_item_drop_chance_+%", "Waystone Drop Chance"),
    ];

    /// <summary>The item's text, or null when the base is unknown (a table older than the game). <paramref name="unread"/> = modifiers without text.</summary>
    public static string? Write(ItemFacts f, out List<string> unread)
    {
        unread = []; var t = ItemTables.Shared;
        if (!t.Bases.TryGetValue(f.Metadata, out var b)) return null;
        var name = (f.BaseName.Length > 0 ? f.BaseName : b.Name).Replace(": {0}", ""); var gem = b.Class.EndsWith("Gems", StringComparison.Ordinal);
        var rarity = gem ? "Gem" : f.Rarity switch { Poe2Live.Rarity.Normal => "Normal", Poe2Live.Rarity.Magic => "Magic", Poe2Live.Rarity.Rare => "Rare", Poe2Live.Rarity.Unique => "Unique", _ => "Currency" };

        // Modifiers first: the properties are computed from their lines.
        List<(string Header, List<string> Shown)> implicits = [], explicits = []; var plain = new List<string>(); var map = new Dictionary<string, int>(); string prefix = "", suffix = "";
        if (f.Identified) foreach (var m in f.Mods)
        {
            var known = t.Mods.GetValueOrDefault(m.Id) ?? t.Mods.GetValueOrDefault(m.Id.TrimEnd('_'));
            var (lines, shown) = Lines(m, known, map, unread);
            if (lines.Count == 0) continue;
            plain.AddRange(lines);
            var from = m.Origin switch { ModOrigin.Desecrated => "Desecrated ", ModOrigin.Crafted => "Crafted ", ModOrigin.Fractured => "Fractured ", _ => "" };
            if (m.Kind == 'i') { implicits.Add(("{ Implicit Modifier }", shown)); continue; }
            if (m.Kind == 'e') { implicits.Insert(0, (known?.Gen == 'c' ? "{ Corruption Enhancement }" : "{ Enhancement }", shown)); continue; }
            if (rarity == "Unique") { explicits.Add(("{ Unique Modifier }", shown)); continue; }
            var gen = known?.Gen == 's' ? "Suffix" : "Prefix"; if (known?.Gen == 's') suffix = known.Name; else prefix = known?.Name ?? "";
            var tier = known?.Gen is 'p' or 's' ? $" (Tier: {t.Tier(known, b)})" : "";
            explicits.Add(($"{{ {from}{gen} Modifier \"{(known?.Name is { Length: > 0 } n ? n : "unknown")}\"{tier} }}", shown));
        }
        var runes = f.Runes.SelectMany(r => t.RuneLines(r, b)).SelectMany(l => l.Split('\n')).ToList(); plain.AddRange(runes);

        var o = new StringBuilder(); void Add(string s) => o.Append(s).Append('\n'); void Section(IEnumerable<string> ls) { var l = ls.ToList(); if (l.Count == 0) return; Add(Line); foreach (var x in l) Add(x); }
        Add("Item Class: " + b.Class); Add("Rarity: " + rarity);
        var unique = rarity == "Unique" && f.Identified && f.Art != null && t.Uniques.TryGetValue(f.Art, out var us) ? us[0] : null;
        if (unique != null) Add(unique);
        else if (rarity == "Rare" && f.Identified) Add(name);      // the game's random name isn't read: the base stands for it
        Add(rarity == "Magic" && f.Identified ? string.Join(' ', new[] { prefix, name, suffix }.Where(x => x.Length > 0)) : name);

        if (gem) { Section([$"Level: {f.GemLevel}", .. Quality(f)]); if (f.Sockets > 0) Section(["Sockets: " + string.Join(' ', Enumerable.Repeat("G", f.Sockets))]); }
        else
        {
            Section([.. Quality(f), .. Properties(b, f, plain), .. MapStats.Where(s => map.ContainsKey(s.Label)).Select(s => $"{s.Label}: +{map[s.Label]}% (augmented)")]);
            if (f.Stack > 1 || rarity == "Currency") Section([$"Stack Size: {f.Stack}/{Math.Max(f.Stack, 1)}"]);
            if (f.RequiredLevel > 1) Section([$"Requires: Level {f.RequiredLevel}"]);
            if (f.Sockets > 0) Section(["Sockets: " + string.Join(' ', Enumerable.Repeat("S", f.Sockets))]);
            if (f.ItemLevel > 0) Section([$"Item Level: {f.ItemLevel}"]);
            Section(runes.SelectMany(l => new[] { "{ Rune Modifier }", l }));
            Section(implicits.SelectMany(m => m.Shown.Prepend(m.Header)));
            Section(explicits.SelectMany(m => m.Shown.Prepend(m.Header)));
            if (!f.Identified) Section(["Unidentified"]);
        }
        if (f.Corrupted) Section([f.TwiceCorrupted ? "Twice Corrupted" : "Corrupted"]);
        return o.ToString().TrimEnd('\n');
    }

    /// <summary>One modifier on its own: its text as on the item, without the ranges, and what it adds to the numbers a waystone sums.</summary>
    public static (IReadOnlyList<string> Lines, IReadOnlyDictionary<string, int> Bonuses) Describe(ItemModFact m)
    {
        var t = ItemTables.Shared; var bonuses = new Dictionary<string, int>();
        var (lines, _) = Lines(m, t.Mods.GetValueOrDefault(m.Id) ?? t.Mods.GetValueOrDefault(m.Id.TrimEnd('_')), bonuses, []);
        return (lines, bonuses);
    }

    private static IEnumerable<string> Quality(ItemFacts f) => f.Quality > 0 ? [$"Quality: +{f.Quality}% (augmented)"] : [];

    /// <summary>The lines of a modifier, plain and with the roll's range next to each number that can vary: "+118(100-119) to maximum Life".</summary>
    private static (List<string> Plain, List<string> Shown) Lines(ItemModFact m, ItemTables.Mod? known, Dictionary<string, int> map, List<string> unread, List<string>? ready = null)
    {
        List<string> Render(IReadOnlyList<int> v) => ItemModTranslator.Shared.RenderMod(m.Id, v).SelectMany(l => l.Replace("\r", "").Split('\n')).Select(l => l.Trim()).ToList();
        var lines = ready ?? Render(m.Values); List<string>? lo = null, hi = null;
        if (known != null && known.Ranges.Length == m.Values.Count && known.Ranges.Any(r => r.Min != r.Max)) { lo = Render(known.Ranges.Select(r => r.Min).ToList()); hi = Render(known.Ranges.Select(r => r.Max).ToList()); }
        List<string> plain = [], shown = [];
        if (known != null && ItemTables.Shared.Texts.TryGetValue(m.Id, out var text) && lines.Any(l => Raw().IsMatch(l)))
        {
            Lines(m, null, map, [], lines);      // the waystone numbers among them still count
            // Some lines repeat what a waystone already sums in its properties ("15% more Waystones found in Area").
            foreach (var l in Fill(text, known, m.Values).Split('\n').Where(l => !Summed().IsMatch(l))) { shown.Add(l); plain.Add(Range().Replace(l, "")); }
            return (plain, shown);
        }
        for (var i = 0; i < lines.Count; i++)
        {
            if (Raw().Match(lines[i]) is { Success: true } raw)
            {
                var id = raw.Groups[1].Value;
                if (MapStats.FirstOrDefault(s => id.StartsWith(s.Stat, StringComparison.Ordinal)) is { Label: not null } s2 && int.TryParse(raw.Groups[2].Value, out var v)) map[s2.Label] = map.GetValueOrDefault(s2.Label) + v;
                else unread.Add($"{m.Id}: {lines[i]}");
                continue;
            }
            if (lines[i].Length == 0) continue;
            plain.Add(lines[i]);
            shown.Add(lo?.Count == lines.Count && hi?.Count == lines.Count ? WithRange(lines[i], lo[i], hi[i]) : lines[i]);
        }
        return (plain, shown);
    }

    /// <summary>Put the item's rolls in a finished text: each "(5-8)" becomes "6(5-8)". A text number can be its stat in another unit (per
    /// second instead of per minute), so the roll is scaled the way the range is.</summary>
    private static string Fill(string text, ItemTables.Mod known, IReadOnlyList<int> values)
    {
        var next = 0;
        return Range().Replace(text, r =>
        {
            double a = double.Parse(r.Groups[1].Value, Inv), b = double.Parse(r.Groups[2].Value, Inv);
            if (Math.Abs(a) > Math.Abs(b)) (a, b) = (b, a);      // some are written backwards: "(30-20)% reduced"
            for (var i = next; i < known.Ranges.Length && i < values.Count; i++)
            {
                double min = known.Ranges[i].Min, max = known.Ranges[i].Max; if (min == max) continue;
                var (lo, hi) = Math.Abs(min) <= Math.Abs(max) ? (min, max) : (max, min);
                if (lo == 0 ? a != 0 : Math.Abs(b / a - hi / lo) > 0.12) continue;
                next = i + 1;
                return (hi == 0 ? 0 : Math.Abs(values[i] / hi) * b).ToString("0.##", Inv) + r.Value;
            }
            return r.Value;
        });
    }

    private static string WithRange(string line, string lo, string hi)
    {
        var a = Number().Matches(line); var b = Number().Matches(lo); var c = Number().Matches(hi);
        if (a.Count != b.Count || a.Count != c.Count) return line;
        var o = new StringBuilder(); var at = 0;
        for (var i = 0; i < a.Count; i++)
        {
            double Val(Match m) => double.Parse(m.Value, Inv);
            double x = Math.Min(Val(b[i]), Val(c[i])), y = Math.Max(Val(b[i]), Val(c[i]));
            o.Append(line, at, a[i].Index + a[i].Length - at); at = a[i].Index + a[i].Length;
            if (x < y) o.Append('(').Append(x.ToString("0.##", Inv)).Append('-').Append(y.ToString("0.##", Inv)).Append(')');
        }
        return o.Append(line, at, line.Length - at).ToString();
    }

    private static IEnumerable<string> Properties(ItemTables.Base b, ItemFacts f, List<string> lines)
    {
        double P(string k) => b.Props.TryGetValue(k, out var v) ? v : 0;
        double Sum(string pattern) => lines.Select(l => Regex.Match(l, "^" + pattern + "$")).Where(m => m.Success).Sum(m => double.Parse(m.Groups[1].Value, Inv));
        (double Lo, double Hi) Added(string type) { double lo = 0, hi = 0; foreach (var l in lines) if (Regex.Match(l, $"^Adds (\\d+) to (\\d+) {type} Damage$") is { Success: true } m) { lo += double.Parse(m.Groups[1].Value, Inv); hi += double.Parse(m.Groups[2].Value, Inv); } return (lo, hi); }
        static string N(double v) => Math.Round(v, MidpointRounding.AwayFromZero).ToString("0", Inv);
        var quality = 1 + f.Quality / 100.0;      // multiplies the modifiers, it doesn't add to them

        if (P("block") > 0) yield return $"Block chance: {N(P("block") * (1 + Sum(@"(\d+)% increased Block chance") / 100))}%";
        foreach (var (key, label, flat, inc) in new[]
        {
            ("armour", "Armour", @"\+(\d+) to Armour", @"(\d+)% increased (?:Armour|Armour and Energy Shield|Armour and Evasion|Armour, Evasion and Energy Shield)"),
            ("evasion", "Evasion Rating", @"\+(\d+) to Evasion Rating", @"(\d+)% increased (?:Evasion Rating|Evasion and Energy Shield|Armour and Evasion|Armour, Evasion and Energy Shield)"),
            ("energy_shield", "Energy Shield", @"\+(\d+) to maximum Energy Shield", @"(\d+)% increased (?:Energy Shield|Armour and Energy Shield|Evasion and Energy Shield|Armour, Evasion and Energy Shield)"),
        })
            if (P(key) > 0) yield return $"{label}: {N((P(key) + Sum(flat)) * (1 + Sum(inc) / 100) * quality)}";
        if (P("spirit") > 0) yield return $"Spirit: {N((P("spirit") + Sum(@"\+(\d+) to Spirit")) * (1 + Sum(@"(\d+)% increased Spirit") / 100))}";
        if (P("attack_time") <= 0) yield break;

        if (P("physical_damage_max") > 0)
        {
            var add = Added("Physical"); var k = (1 + Sum(@"(\d+)% increased Physical Damage") / 100) * quality;
            yield return $"Physical Damage: {N((P("physical_damage_min") + add.Lo) * k)}-{N((P("physical_damage_max") + add.Hi) * k)}";
        }
        foreach (var e in new[] { "Fire", "Cold", "Lightning", "Chaos" }) if (Added(e) is { Hi: > 0 } d) yield return $"{e} Damage: {N(d.Lo)}-{N(d.Hi)}";
        yield return $"Critical Hit Chance: {((P("critical_strike_chance") / 100 + Sum(@"\+?(\d+(?:\.\d+)?)% to Critical Hit Chance")) * (1 + Sum(@"(\d+)% increased Critical Hit Chance") / 100)).ToString("0.00", Inv)}%";
        yield return $"Attacks per Second: {(1000 / P("attack_time") * (1 + Sum(@"(\d+)% increased Attack Speed") / 100)).ToString("0.00", Inv)}";
        if (P("reload_time") > 0) yield return $"Reload Time: {(P("reload_time") / 1000 / (1 + Sum(@"(\d+)% increased Reload Speed") / 100)).ToString("0.00", Inv)}";
    }
}
