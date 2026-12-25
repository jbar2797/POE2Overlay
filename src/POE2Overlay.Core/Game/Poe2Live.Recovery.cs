namespace POE2Overlay.Core.Game;

public sealed partial class Poe2Live
{
    private nint _terrainLayoutArea;
    private nint _awakeLayoutArea;
    private nint _awakeLayoutPlayer;
    private long _retryTerrainAt;
    private long _retryAwakeAt;
    private long _retryMapRootsAt;
    public int TerrainOffset => _layout[Field.Terrain];
    public int AwakeOffset => _layout[Field.Entities];
    public int MapRootOffset { get; private set; } = Poe2.InGameState.UiRoot;

    private int ResolveTerrainOffset(nint area)
    {
        if (_terrainLayoutArea != area)
        {
            _terrainLayoutArea = area;
            _retryTerrainAt = 0;
        }
        var now = Environment.TickCount64;
        if (now < _retryTerrainAt) return TerrainOffset;

        _retryTerrainAt = now + 2000;
        if (MatchesTerrain(area + TerrainOffset)) return TerrainOffset;
        var found = 0;
        for (var offset = 0x700; offset <= 0x1400; offset += 8)
        {
            if (!MatchesTerrain(area + offset)) continue;
            if (found != 0) return TerrainOffset;
            found = offset;
        }
        if (found != 0)
        {
            _layout.Set(Field.Terrain, found);
            _tilePathsKey = _landmarksKey = -1;
        }
        return TerrainOffset;
    }

    private bool MatchesTerrain(nint address)
    {
        if (!_reader.TryReadStruct<long>(address + Poe2.Terrain.TotalTiles, out var tilesX) ||
            tilesX is < 1 or > 4096 ||
            !_reader.TryReadStruct<long>(address + Poe2.Terrain.TotalTiles + 8, out var tilesY) ||
            tilesY is < 1 or > 4096 ||
            !_reader.TryReadStruct<int>(address + Poe2.Terrain.BytesPerRow, out var stride) ||
            stride != (tilesX * Poe2.Terrain.TileGridCells + 1) / 2)
            return false;

        var grid = address + Poe2.Terrain.GridWalkableData;
        var start = Ptr(grid);
        var end = Ptr(grid + 8);
        var capacity = Ptr(grid + 16);
        return start != 0 && capacity >= end && end - start == stride * tilesY * Poe2.Terrain.TileGridCells;
    }

    private int ResolveAwakeOffset(nint area, nint player)
    {
        if (_awakeLayoutArea != area || _awakeLayoutPlayer != player)
        {
            _awakeLayoutArea = area;
            _awakeLayoutPlayer = player;
            _retryAwakeAt = 0;
        }
        var now = Environment.TickCount64;
        if (player == 0 || now < _retryAwakeAt) return AwakeOffset;

        _retryAwakeAt = now + 2000;
        if (!_reader.TryReadStruct<uint>(player + Poe2.Entity.Id, out var id) ||
            id == 0 || id >= Poe2.EntityList.VisualIdThreshold || MapContainsPlayer(area + AwakeOffset, id, player))
            return AwakeOffset;

        var found = 0;
        for (var offset = 0x400; offset <= 0x1200; offset += 8)
        {
            if (!MapContainsPlayer(area + offset, id, player)) continue;
            if (found != 0) return AwakeOffset;
            found = offset;
        }
        if (found != 0) _layout.Set(Field.Entities, found);
        return AwakeOffset;
    }

    private bool MapContainsPlayer(nint map, uint playerId, nint player) => MapHas(_reader, map, playerId, player);

    /// <summary>Whether this is a list of entities with the player in it.</summary>
    internal static bool MapHas(MemoryReader reader, nint map, nint player)
        => reader.TryReadStruct<uint>(player + Poe2.Entity.Id, out var id) && id != 0 && id < Poe2.EntityList.VisualIdThreshold && MapHas(reader, map, id, player);

    private static bool MapHas(MemoryReader reader, nint map, uint playerId, nint player)
    {
        nint Ptr(nint at) => reader.TryReadStruct<nint>(at, out var p) && p >= 0x10000 && p <= 0x7FFFFFFFFFFF ? p : 0;
        var head = Ptr(map);
        if (head == 0 || !reader.TryReadStruct<int>(map + 8, out var size) || size is < 1 or > 100000 ||
            !reader.TryReadStruct<byte>(head + Poe2.StdMapNode.IsNil, out var sentinel) || sentinel != 1)
            return false;

        var node = Ptr(head + Poe2.StdMapNode.Parent);
        Span<byte> row = stackalloc byte[0x30];
        for (var depth = 0; depth < 64 && node != 0 && node != head; depth++)
        {
            if (reader.TryReadBytes(node, row) != row.Length || row[Poe2.StdMapNode.IsNil] != 0) return false;
            var id = BitConverter.ToUInt32(row[Poe2.StdMapNode.KeyId..]);
            if (id == playerId)
                return (nint)BitConverter.ToInt64(row[Poe2.StdMapNode.ValueEntityPtr..]) == player;
            var child = id > playerId ? Poe2.StdMapNode.Left : Poe2.StdMapNode.Right;
            node = (nint)BitConverter.ToInt64(row[child..]);
        }
        return false;
    }
}
