using System.Runtime.InteropServices;

namespace POE2Overlay.Core.Game;

/// <summary>The walkable ground of the area. Reading it is quick and happens on the reader's thread (<see cref="ReadTerrain"/>); working out the heights
/// and the outline takes 60 to 110 ms and needs no reader, so it can run on any thread (<see cref="BuildTerrain"/>).</summary>
public sealed partial class Poe2Live
{
    /// <summary>The unpacked walkable grid. <see cref="Signature"/> is a hash of the packed bytes it was read
    /// from (see <see cref="TerrainSignature"/>), so a caller can cheaply detect the grid
    /// changing after load and read it again.</summary>
    public sealed record TerrainData(byte[] Walkable, int Width, int Height)
    {
        public ulong Signature { get; init; }

        /// <summary>Changes only with the walkable cells: the game rewrites the packed bytes many times without touching those.</summary>
        public ulong Shape { get; init; }

        /// <summary>Changes when a tile is swapped for another: the landmarks have to be looked for again.</summary>
        public ulong TileKinds { get; init; }

        /// <summary>Height of the ground per cell, in <see cref="GroundHeight.Unit"/>s; null when it can't be read (the map is then drawn flat).</summary>
        public short[]? Height16 { get; init; }

        /// <summary>The outline of the walkable ground (<see cref="Pathfinding.MapOutline"/>), worked out by whoever read the terrain.</summary>
        public IReadOnlyList<System.Numerics.Vector2[]> Outline { get; init; } = [];

        /// <summary>How far, in cells along X and along Y, the ground's height moves a point on the map. Smooth between cells.</summary>
        public float Lift(System.Numerics.Vector2 p)
        {
            if (Height16 is not { } high || !(p.X >= 0f && p.Y >= 0f && p.X < Width && p.Y < Height)) return 0f;
            float x = Math.Clamp(p.X - 0.5f, 0f, Width - 1), y = Math.Clamp(p.Y - 0.5f, 0f, Height - 1);
            int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, Width - 1), y1 = Math.Min(y0 + 1, Height - 1);
            float fx = x - x0, fy = y - y0;
            var top = high[y0 * Width + x0] * (1f - fx) + high[y0 * Width + x1] * fx;
            var low = high[y1 * Width + x0] * (1f - fx) + high[y1 * Width + x1] * fx;
            return (top * (1f - fy) + low * fy) * GroundHeight.UnitInCells * 0.5f;
        }
    }

    /// <summary>The terrain as the game has it in memory. <paramref name="Tiles"/> is null when the tiles don't match the grid: the map is then drawn flat.</summary>
    public sealed record TerrainBytes(byte[] Packed, int BytesPerRow, bool Filler, byte[]? Tiles, long TilesX, Dictionary<long, byte[]> Kinds);

    /// <summary>Where the packed walkable grid is: one nibble per cell, two cells per byte.</summary>
    private bool TryGrid(nint terrain, out nint first, out int bytes, out int bytesPerRow)
    {
        bytes = bytesPerRow = 0;
        first = Ptr(terrain + Poe2.Terrain.GridWalkableData);
        if (first == 0 || !_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.GridWalkableData + 8, out var last) ||
            !_reader.TryReadStruct<int>(terrain + Poe2.Terrain.BytesPerRow, out bytesPerRow) || bytesPerRow is <= 0 or > 65536) return false;
        var length = (long)last - (long)first;
        if (length is <= 0 or > 64 * 1024 * 1024 || length % bytesPerRow != 0 || length / bytesPerRow > 65536) return false;
        bytes = (int)length;
        return true;
    }

    /// <summary>Reads and works out the terrain at once. Slow: for a program without a loop to keep going.</summary>
    public TerrainData? Terrain(nint areaInstance) => ReadTerrain(areaInstance) is { } bytes ? BuildTerrain(bytes) : null;

    /// <summary>Copies the terrain out of the game. Null while the area loads.</summary>
    public TerrainBytes? ReadTerrain(nint areaInstance)
    {
        var terrain = areaInstance + ResolveTerrainOffset(areaInstance);
        if (!TryGrid(terrain, out var from, out var length, out var bytesPerRow)) return null;
        var packed = new byte[length];
        if (_reader.TryReadBytes(from, packed) != length) return null;

        const int side = GroundHeight.Side;
        int width = bytesPerRow * 2, rows = length / bytesPerRow;
        var kinds = new Dictionary<long, byte[]>();
        if (!TryTileTable(terrain, out var tilesX, out var first, out var count)) return new(packed, bytesPerRow, false, null, 0, kinds);
        // Two cells share a byte: with an odd number of columns the last one is filler, marked walkable from top to bottom.
        var filler = width - tilesX * side == 1;
        if (count % tilesX != 0 || width - tilesX * side is < 0 or >= side || rows - count / tilesX * side is < 0 or >= side) return new(packed, bytesPerRow, filler, null, tilesX, kinds);
        var tiles = new byte[count * Poe2.TileStructureSize];
        if (_reader.TryReadBytes(first, tiles) != tiles.Length) return new(packed, bytesPerRow, filler, null, tilesX, kinds);
        for (var at = 0; at < tiles.Length; at += Poe2.TileStructureSize)
        {
            var kind = BitConverter.ToInt64(tiles, at + Poe2.TileStructure.SubTileDetailsPtr);
            if (kinds.ContainsKey(kind)) continue;
            byte[] data = [];
            if (Ptr((nint)kind) is var start && start != 0 && _reader.TryReadStruct<nint>((nint)kind + 8, out var end) && (long)end - start is > 0 and <= 0x1000 and var n)
            {
                data = new byte[n];
                if (_reader.TryReadBytes(start, data) != data.Length) data = [];
            }
            kinds[kind] = data;
        }
        return new(packed, bytesPerRow, filler, tiles, tilesX, kinds);
    }

    /// <summary>The terrain worked out: cells, heights, outline. With the one from <paramref name="before"/> it keeps all of that when the change was none
    /// that shows, so nothing is drawn or planned again. Pure logic, on any thread.</summary>
    public static TerrainData BuildTerrain(TerrainBytes bytes, TerrainData? before = null)
    {
        int width = bytes.BytesPerRow * 2, rows = bytes.Packed.Length / bytes.BytesPerRow;
        var walk = new byte[width * rows];
        for (int i = 0, o = 0; i < bytes.Packed.Length; i++, o += 2)
        {
            var b = bytes.Packed[i];
            if ((b & 0x0F) != 0) walk[o] = 1;
            if ((b & 0xF0) != 0) walk[o + 1] = 1;
        }
        if (bytes.Filler) for (var y = 0; y < rows; y++) walk[y * width + width - 1] = 0;

        ulong signature = Hash(bytes.Packed, bytes.BytesPerRow), shape = Hash(walk, width), kinds = 0;
        for (var at = 0; bytes.Tiles is { } t && at < t.Length; at += Poe2.TileStructureSize) kinds = (kinds ^ BitConverter.ToUInt64(t, at + Poe2.TileStructure.TgtFilePtr)) * 1099511628211UL;
        if (before is not null && before.Width == width && before.Height == rows && before.Shape == shape && before.TileKinds == kinds) return before with { Signature = signature };

        var data = new TerrainData(walk, width, rows) { Signature = signature, Shape = shape, TileKinds = kinds, Height16 = Heights(bytes, width, rows) };
        return data with { Outline = Pathfinding.MapOutline.Trace(data) };
    }

    /// <summary>The height of every cell (<see cref="GroundHeight"/>).</summary>
    private static short[]? Heights(TerrainBytes bytes, int width, int rows)
    {
        if (bytes.Tiles is not { } tiles) return null;
        const int side = GroundHeight.Side;
        var high = new short[width * rows];
        for (var i = 0; i * Poe2.TileStructureSize < tiles.Length; i++)
        {
            var at = i * Poe2.TileStructureSize;
            var data = bytes.Kinds[BitConverter.ToInt64(tiles, at + Poe2.TileStructure.SubTileDetailsPtr)];
            int level = BitConverter.ToInt16(tiles, at + Poe2.TileStructure.TileHeight), turn = tiles[at + Poe2.TileStructure.RotationSelector];
            if (level == 0 && data.Length == 0) continue;
            int left = (int)(i % bytes.TilesX) * side, top = (int)(i / bytes.TilesX) * side;
            for (var y = 0; y < side; y++)
                for (var x = 0; x < side; x++)
                    high[(top + y) * width + left + x] = (short)(level + GroundHeight.Value(data, GroundHeight.Turned(turn, x, y)));
        }
        return high;
    }

    private byte[] _sigBuf = [];

    /// <summary>
    /// Has the terrain changed? A hash of the packed bytes, the same as <see cref="TerrainData.Signature"/>; 0 when they can't be read (area loading). The
    /// grid is not fixed: a Breach grows its arena, doors and bridges open, and a grid read while the area loads may be incomplete.
    /// </summary>
    public ulong TerrainSignature(nint areaInstance)
    {
        if (!TryGrid(areaInstance + ResolveTerrainOffset(areaInstance), out var first, out var length, out var bytesPerRow)) return 0;
        if (_sigBuf.Length < length) _sigBuf = new byte[length];
        var bytes = _sigBuf.AsSpan(0, length);
        return _reader.TryReadBytes(first, bytes) == length ? Hash(bytes, bytesPerRow) : 0;
    }

    /// <summary>FNV-style 64-bit mix, 8 bytes at a time, with the length and the row's; never 0.</summary>
    private static ulong Hash(ReadOnlySpan<byte> data, int perRow)
    {
        ulong h = 1469598103934665603UL ^ (ulong)data.Length ^ ((ulong)perRow << 40);
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (var w in words) h = (h ^ w) * 1099511628211UL;
        for (var i = words.Length * 8; i < data.Length; i++) h = (h ^ data[i]) * 1099511628211UL;
        return h == 0 ? 1 : h;
    }
}
