namespace POE2Overlay.Core.Game;

/// <summary>Room names as the game writes them (Incursion2RoomPerLevel): the board and the cards show the name of the tier
/// ("Workshop"), not the family ("Golem Works").</summary>
public static class TempleNames
{
    private static readonly Dictionary<TempleRoom, (string Family, string?[] Tiers)> Names = new()
    {
        [TempleRoom.Path] = ("Path", ["Path"]),
        [TempleRoom.Garrison] = ("Garrison", ["Guardhouse", "Barracks", "Hall of War", "Warrior Assembly"]),
        [TempleRoom.Commander] = ("Commander", ["Commander's Chamber", "Commander's Hall", "Commander's Headquarters", "Commander's Station"]),
        [TempleRoom.Armoury] = ("Armoury", ["Depot", "Arsenal", "Gallery", "Royal Reserves"]),
        [TempleRoom.Smithy] = ("Smithy", ["Bronzeworks", "Chamber of Iron", "Golden Forge", "Immaculate Forge"]),
        [TempleRoom.Generator] = ("Generator", ["Dynamo", "Shrine of Empowerment", "Solar Nexus", "Infinite Horizon"]),
        [TempleRoom.Spymaster] = ("Spymaster", ["Spymaster's Study", "Hall of Shadows", "Omnipresent Panopticon", "Espionage Core"]),
        [TempleRoom.LegionBarracks] = ("Legion Barracks", [null, "Viper's Loyals", "Elite Legion", "Unmatched Legionnaires"]),
        [TempleRoom.SynthfleshLab] = ("Synthflesh Lab", ["Prosthetic Research", "Synthflesh Sanctum", "Crucible of Transcendence", "Supremacy of Function"]),
        [TempleRoom.FleshSurgeon] = ("Flesh Surgeon", ["Surgeon's Ward", "Surgeon's Theatre", "Surgeon's Symphony", "Surgical Glory"]),
        [TempleRoom.TranscendentBarracks] = ("Transcendent Barracks", [null, "Steelflesh Quarters", "Collective Legion", "Chamber of the Perfected"]),
        [TempleRoom.AlchemyLab] = ("Alchemy Lab", ["Chamber of Souls", "Core Machinarium", "Grand Phylactory", "Decorous Phylactory"]),
        [TempleRoom.Thaumaturge] = ("Thaumaturge", ["Thaumaturge's Laboratory", "Thaumaturge's Cuttery", "Thaumaturge's Cathedral", "Thaumaturge's Culmination"]),
        [TempleRoom.GolemWorks] = ("Golem Works", ["Workshop", "Automaton Lab", "Stone Legion", "Precision of Science"]),
        [TempleRoom.CorruptionChamber] = ("Corruption Chamber", ["Crimson Hall", "Catalyst of Corruption", "Locus of Corruption", "Rapture of Corruption"]),
        [TempleRoom.SacrificialChamber] = ("Sacrificial Chamber", ["Altar of Sacrifice", "Hall of Offerings", "Apex of Oblation", "Empyrean of Blood"]),
        [TempleRoom.TreasureVault] = ("Treasure Vault", ["Sealed Vault"]),
        [TempleRoom.SacrificeRoom] = ("Sacrifice Room", ["Sacrifice Room"]),
        [TempleRoom.Architect] = ("Architect", ["Architect's Chamber"]),
        [TempleRoom.RoyalAccessChamber] = ("Royal Access Chamber", ["Royal Access Chamber"]),
        [TempleRoom.CurrencyVault] = ("Currency Vault", ["Kishara's Vault"]),
        [TempleRoom.LineageGemsVault] = ("Lineage Gems Vault", ["Vault of Reverence"]),
        [TempleRoom.AugmentsVault] = ("Augments Vault", ["Jiquani's Vault"]),
        [TempleRoom.TabletsVault] = ("Tablets Vault", ["Tablet Research Vault"]),
        [TempleRoom.UniquesVault] = ("Uniques Vault", ["Ancient Reliquary Vault"]),
        [TempleRoom.ExtractionChamber] = ("Extraction Chamber", ["Extraction Chamber"]),
        [TempleRoom.TerraformingWater] = ("Water Terraforming", ["Terraforming Research: Water"]),
        [TempleRoom.TerraformingMountain] = ("Mountain Terraforming", ["Terraforming Research: Mountain"]),
        [TempleRoom.TerraformingGrass] = ("Grass Terraforming", ["Terraforming Research: Grass"]),
        [TempleRoom.TerraformingForest] = ("Forest Terraforming", ["Terraforming Research: Forest"]),
        [TempleRoom.TerraformingSwamp] = ("Swamp Terraforming", ["Terraforming Research: Swamp"]),
        [TempleRoom.TerraformingDesert] = ("Desert Terraforming", ["Terraforming Research: Desert"]),
    };
    private static readonly string[] Roman = { "", "I", "II", "III", "IV" };

    public static string Tier(int t) => Roman[Math.Clamp(t, 0, 4)];
    public static string Family(TempleRoom r) => Names.TryGetValue(r, out var n) ? n.Family : r.ToString();
    /// <summary>The name written on the card (tier I).</summary>
    public static string Card(TempleRoom r) => Names.TryGetValue(r, out var n) ? n.Tiers[0] ?? n.Family : r.ToString();

    /// <summary>A placed room as the game's tooltip shows it: "Chamber of Souls (Alchemy Lab I)".</summary>
    public static string Placed(TempleRoom r, int tier)
    {
        if (!Names.TryGetValue(r, out var n)) return r.ToString();
        if (n.Tiers.Length < 4) return n.Family;
        var family = $"{n.Family} {Tier(tier)}";
        return n.Tiers[Math.Clamp(tier, 1, 4) - 1] is { } own ? $"{own} ({family})" : family;
    }

    /// <summary>Does the text on a card name this room (by family or any of its tiers)?</summary>
    public static bool CardIs(TempleRoom r, string text)
        => Names.TryGetValue(r, out var n) && (text.Contains(n.Family, StringComparison.OrdinalIgnoreCase) || n.Tiers.Any(t => t != null && text.Contains(t, StringComparison.OrdinalIgnoreCase)));
}
