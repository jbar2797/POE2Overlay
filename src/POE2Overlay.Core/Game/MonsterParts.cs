namespace POE2Overlay.Core.Game;

/// <summary>Some monsters are several in the game's data, all on the same spot and with the same health: the Strider of the Pit is five
/// (✓ live 2026-12-24: consecutive ids, equal life while it was being hit). One dot and one health bar for all of them. Pure logic.</summary>
public static class MonsterParts
{
    /// <summary>Keeps the part with the lowest id, so it is the same one on every pass. Two monsters that are not one would have to stand on the very
    /// same point with the same life, and then their dots cover each other anyway.</summary>
    public static void Merge(List<Poe2Live.EntityDot> dots)
    {
        var first = new Dictionary<(string, System.Numerics.Vector2, int, int), uint>();
        foreach (var e in dots)
            if (IsPart(e) && (!first.TryGetValue(Key(e), out var id) || e.Id < id)) first[Key(e)] = e.Id;
        dots.RemoveAll(e => IsPart(e) && first[Key(e)] != e.Id);
    }

    private static bool IsPart(in Poe2Live.EntityDot e) => e is { Category: Poe2Live.EntityCategory.Monster, HpCur: > 0 };
    private static (string, System.Numerics.Vector2, int, int) Key(in Poe2Live.EntityDot e) => (e.Metadata, e.Grid, e.HpCur, e.HpMax);
}
