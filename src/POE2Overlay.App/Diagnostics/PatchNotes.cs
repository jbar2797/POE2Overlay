using POE2Overlay.Core.Game;

namespace POE2Overlay.App.Diagnostics;

/// <summary>What a reading is for, in the player's words: a short name for a list, and what is off or odd while it can't be trusted.</summary>
internal static class PatchNotes
{
    public readonly record struct Text(string Name, string Without);

    private static readonly Dictionary<Reading, Text> All = new()
    {
        [Reading.Character] = new("Your character", "Nothing works without it."),
        [Reading.AreaName] = new("Area name", "Landmark names and tips for the area may be missing."),
        [Reading.AreaLevel] = new("Area level", "Rewards of expeditions and monoliths are off."),
        [Reading.Terrain] = new("Ground of the map", "The outline of the map and the routes are off."),
        [Reading.Entities] = new("Things around you", "Monsters, chests and mechanics are off."),
        [Reading.Position] = new("Your position", "The map and everything on it is off."),
        [Reading.Camera] = new("Camera", "Health bars, prices on the ground and lines on the ground are off."),
        [Reading.Map] = new("Map window", "Nothing is drawn on the game's map."),
        [Reading.Life] = new("Life", "Health bars and the automatic life flask are off."),
        [Reading.Mana] = new("Mana", "The automatic mana flask is off."),
        [Reading.Side] = new("Friend or foe", "Your allies are shown as enemies."),
        [Reading.Monsters] = new("Living monsters", "Things that are not enemies may have a dot."),
        [Reading.Rarity] = new("Monster rarity", "Rare monsters and bosses may look like normal ones."),
        [Reading.Icons] = new("Map icons", "Some markers have a plain icon."),
        [Reading.Items] = new("Items", "Item prices are off."),
        [Reading.League] = new("League", "Prices may be from another league. You can choose yours under Prices."),
        [Reading.Interface] = new("Game windows", "Everything on the Atlas and in the game's windows is off."),
        [Reading.Expedition] = new("Expedition remnants", "Expedition rewards are off."),
        [Reading.Atlas] = new("Atlas", "Atlas markers and routes are off."),
        [Reading.Ritual] = new("Ritual rewards", "The Ritual guide is off."),
        [Reading.Runeforge] = new("Runeshape combinations", "Prices in that window are off."),
        [Reading.Exchange] = new("Currency Exchange", "The order list is off."),
        [Reading.Temple] = new("Temple", "The Temple guide is off."),
    };

    public static Text Of(Reading reading) => All[reading];

    /// <summary>One line for the game screen: what stopped, the first three by name.</summary>
    public static string Toast(IReadOnlyList<Reading> wrong, bool newVersion)
    {
        var names = wrong.Take(3).Select(r => Of(r).Name.ToLowerInvariant()).ToArray();
        var list = wrong.Count > 3 ? $"{string.Join(", ", names)} and {wrong.Count - 3} more" : names.Length > 1 ? $"{string.Join(", ", names[..^1])} and {names[^1]}" : names[0];
        return $"{(newVersion ? "The game was updated. The overlay" : "The overlay")} can't read: {list}. Press F3 to see what is off.";
    }
}
