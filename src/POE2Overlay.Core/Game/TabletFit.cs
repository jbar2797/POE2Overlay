namespace POE2Overlay.Core.Game;

/// <summary>How well a tablet fits one recipe of a farm. Pure logic.</summary>
public sealed class TabletFit
{
    public MapFarm Farm { get; }
    public TabletRecipe Recipe { get; }
    /// <summary>What it has to have and doesn't, or has with a roll that is too low.</summary>
    public IReadOnlyList<KeyValuePair<string, int>> Missing { get; }
    public int Extras { get; }
    /// <summary>The extras it needs: never more than fit next to what it must have. Without the Atlas passives a tablet holds only two affixes.</summary>
    public int Need { get; }
    public bool Good => Missing.Count == 0 && Extras >= Need;
    public bool Great => Good && Extras >= Recipe.Great;
    /// <summary>Not finished, and worth more orbs.</summary>
    public bool Promising { get; }
    /// <summary>What it still needs to be good.</summary>
    public int Short => Missing.Count + Math.Max(0, Need - Extras);

    private readonly IReadOnlyList<ItemModFact> _mods; private readonly int _full;

    public TabletFit(MapFarm farm, TabletRecipe recipe, IReadOnlyList<ItemModFact> mods, int full, bool open)
    {
        (Farm, Recipe, _mods, _full, Need) = (farm, recipe, mods, full, Math.Min(recipe.Good, Math.Max(0, full - recipe.Must.Count)));
        Missing = recipe.Must.Where(m => !Has(m)).ToList();
        Extras = recipe.Extras.Count(Has);
        Promising = open && WorthFinishing();
    }

    private static int Roll(ItemModFact m) => m.Values.Count > 0 ? Math.Abs(m.Values[0]) : 0;
    private bool Has(KeyValuePair<string, int> wanted) => _mods.Any(m => m.Id == wanted.Key && Roll(m) >= wanted.Value);

    /// <summary>What an affix does here. On a tablet that doesn't fit they only help a little.</summary>
    public AffixTier Tier(ItemModFact m)
    {
        if (Recipe.Must.Any(x => x.Key == m.Id && Roll(m) >= x.Value)) return Good || Promising ? AffixTier.S : AffixTier.B;
        return Recipe.Extras.Any(x => x.Key == m.Id && Roll(m) >= x.Value) ? Good || Promising ? AffixTier.A : AffixTier.B : AffixTier.None;
    }

    /// <summary>It must have the affix the recipe is built around, room for what is missing on the right side (two prefixes and two suffixes at
    /// most), and one try to spare unless a single affix is missing.</summary>
    private bool WorthFinishing()
    {
        int open = _full - _mods.Count, side = _full > 2 ? 2 : 1;
        if (Missing.Any(m => m.Key == Recipe.Must[0].Key) || Short > Math.Max(1, open - 1) || open < Short) return false;
        int Left(char gen) => side - _mods.Count(m => Gen(m.Id) == gen);
        int pre = Left('p') - Missing.Count(m => Gen(m.Key) == 'p'), suf = Left('s') - Missing.Count(m => Gen(m.Key) == 's');
        // A low roll of a missing affix still sits on the tablet: it can't roll again.
        if (pre < 0 || suf < 0 || Missing.Any(m => _mods.Any(x => x.Id == m.Key))) return false;
        int Rolls(char gen) => Recipe.Extras.Count(e => Gen(e.Key) == gen && _mods.All(m => m.Id != e.Key));
        return Extras + Math.Min(pre, Rolls('p')) + Math.Min(suf, Rolls('s')) >= Need;
    }

    private static char Gen(string mod) => ItemTables.Shared.Mods.TryGetValue(mod, out var m) ? m.Gen : ' ';

    /// <summary>What is missing, in words: "no Abyssal Depths", "only 15% Abyssal Depths (needs 16)", "1 of 2 extras".</summary>
    public string Lacks(MapItemGuide guide)
    {
        if (Missing.Count > 0)
        {
            var (id, min) = Missing[0]; var name = Bare(guide.Name(id));
            return _mods.Any(m => m.Id == id) ? $"only {Roll(_mods.First(m => m.Id == id))} on {name}, needs {min}" : $"no {name}";
        }
        return $"{Extras} of {Need} extras";
    }

    /// <summary>The extras it could still use: "more rares from Abysses, monster rarity or item rarity".</summary>
    public string Wants(MapItemGuide guide)
    {
        var names = Recipe.Extras.Where(e => !Has(e)).Select(e => guide.Name(e.Key)).ToList();
        return names.Count < 2 ? string.Concat(names) : string.Join(", ", names.SkipLast(1)) + " or " + names[^1];
    }
    private static string Bare(string name) => name.StartsWith("an ", StringComparison.Ordinal) ? name[3..] : name.StartsWith("a ", StringComparison.Ordinal) ? name[2..] : name;
}
