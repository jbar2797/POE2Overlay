using POE2Overlay.Core.Game;
using Xunit;

namespace POE2Overlay.Tests;

public class TerrainReadTests
{
    /// <summary>A room of 20 x 20 cells in a grid of 46 x 46. The value of a walkable cell means nothing to us.</summary>
    private static Poe2Live.TerrainBytes Room(byte value, int size = 20, bool filler = false)
    {
        var packed = new byte[23 * 46];
        for (var y = 10; y < 10 + size; y++) for (var x = 5; x < 5 + size / 2; x++) packed[y * 23 + x] = (byte)(value | value << 4);
        return new(packed, 23, filler, null, 0, []);
    }

    [Fact]
    public void TwoCellsShareAByte()
    {
        var bytes = Room(0); bytes.Packed[0] = 0x05; bytes.Packed[1] = 0x50;
        var t = Poe2Live.BuildTerrain(bytes);
        Assert.Equal((46, 46), (t.Width, t.Height));
        Assert.Equal([1, 0, 0, 1], t.Walkable[..4]);
    }

    [Fact]
    public void AChangeThatDoesNotShowKeepsTheOutline()
    {
        var first = Poe2Live.BuildTerrain(Room(5)); var second = Poe2Live.BuildTerrain(Room(3), first);
        Assert.NotEmpty(first.Outline);
        Assert.NotEqual(first.Signature, second.Signature);          // or it would be read again every two seconds
        Assert.Same(first.Outline, second.Outline); Assert.Same(first.Walkable, second.Walkable);
    }

    [Fact]
    public void ALargerRoomGetsANewOutline()
    {
        var first = Poe2Live.BuildTerrain(Room(5)); var second = Poe2Live.BuildTerrain(Room(5, 24), first);
        Assert.NotSame(first.Outline, second.Outline); Assert.NotEqual(first.Shape, second.Shape);
    }

    [Fact]
    public void TheFillerColumnIsNotGround()
    {
        var bytes = Room(0, filler: true);
        for (var y = 0; y < 46; y++) bytes.Packed[y * 23 + 22] = 0x50;
        Assert.Empty(Poe2Live.BuildTerrain(bytes).Outline);
    }
}
