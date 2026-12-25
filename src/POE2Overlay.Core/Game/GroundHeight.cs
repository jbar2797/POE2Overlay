namespace POE2Overlay.Core.Game;

/// <summary>How high the ground is, as the game's own map draws it: a point on higher ground sits higher on the map. Pure logic; the data is
/// read in <see cref="Poe2Live.Terrain"/>. ✓ live 2026-12-24 (Research <c>--terrain-heights</c>): with it our outline falls on the game's, without it
/// the two are up to 16 px apart. Height of a cell = the tile's <c>TileHeight</c> + the value its height data gives for that cell.</summary>
public static class GroundHeight
{
    /// <summary>One unit in world units. The world's Z grows downwards.</summary>
    public const float Unit = 7.8125f;
    /// <summary>One unit in grid cells: what it adds to X + Y on the map.</summary>
    public const float UnitInCells = Unit / Pathfinding.GridConstants.GridToWorld;
    public const int Side = Poe2.Terrain.TileGridCells, Cells = Side * Side;

    /// <summary>The value for a cell (row * 23 + column, in the tile's own orientation). The data comes in five sizes: one value for the whole tile, a
    /// short list of values with 1, 2 or 4 bits per cell to pick from it, or one byte per cell. Anything else counts as flat.</summary>
    public static int Value(ReadOnlySpan<byte> data, int cell) => data.Length switch
    {
        1 => (sbyte)data[0],
        2 + (Cells + 7) / 8 => (sbyte)data[(data[2 + (cell >> 3)] >> (cell & 7)) & 1],
        4 + (Cells + 3) / 4 => (sbyte)data[(data[4 + (cell >> 2)] >> ((cell & 3) * 2)) & 3],
        16 + (Cells + 1) / 2 => (sbyte)data[(data[16 + (cell >> 1)] >> ((cell & 1) * 4)) & 15],
        >= Cells => (sbyte)data[cell],
        _ => 0,
    };

    /// <summary>Which cell of the tile's own data lands on column <paramref name="x"/>, row <paramref name="y"/> once it is turned (0 to 3) or
    /// mirrored and turned (4 to 7).</summary>
    public static int Turned(int rotation, int x, int y)
    {
        const int n = Side - 1;
        var (row, col) = (rotation & 7) switch
        {
            0 => (y, x), 1 => (n - x, y), 2 => (n - y, n - x), 3 => (x, n - y),
            4 => (y, n - x), 5 => (n - x, n - y), 6 => (n - y, x), _ => (x, y),
        };
        return row * Side + col;
    }
}
