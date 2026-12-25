using Vector2 = System.Numerics.Vector2;
using POE2Overlay.Core.Game;
using Xunit;

namespace POE2Overlay.Tests;

public class MonsterPartsTests
{
    private const string Strider = "Metadata/Monsters/LeagueAbyss/Pit/CorpseStrider/CorpseStriderAbyss@80";
    private static Poe2Live.EntityDot Mob(uint id, float x, int hp, string path = Strider, Poe2Live.EntityCategory kind = Poe2Live.EntityCategory.Monster)
        => new(id, (nint)id, new Vector2(x, 599.5f), default, kind, path, hp, hp == 0 && kind != Poe2Live.EntityCategory.Monster ? 0 : 169491, false, 0, Poe2Live.Rarity.Magic, false);

    [Fact]
    public void TheFivePartsOfAStriderAreOneMonster()
    {
        List<Poe2Live.EntityDot> dots = [Mob(456, 993.5f, 139393), Mob(455, 993.5f, 139393), Mob(458, 993.5f, 139393), Mob(457, 993.5f, 139393), Mob(459, 993.5f, 139393)];
        MonsterParts.Merge(dots);
        Assert.Equal(455u, Assert.Single(dots).Id);
    }

    [Fact]
    public void TwoOfAKindStayTwo()
    {
        List<Poe2Live.EntityDot> dots = [Mob(1, 993.5f, 139393), Mob(2, 994.5f, 139393), Mob(3, 993.5f, 100), Mob(4, 993.5f, 139393, "Metadata/Monsters/Other")];
        MonsterParts.Merge(dots);
        Assert.Equal(4, dots.Count);
    }

    [Fact]
    public void OnlyMonstersAreMerged()
    {
        List<Poe2Live.EntityDot> dots = [Mob(1, 5f, 0, "Metadata/Chests/A", Poe2Live.EntityCategory.Chest), Mob(2, 5f, 0, "Metadata/Chests/A", Poe2Live.EntityCategory.Chest)];
        MonsterParts.Merge(dots);
        Assert.Equal(2, dots.Count);
    }
}
