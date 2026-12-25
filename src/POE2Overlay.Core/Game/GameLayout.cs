namespace POE2Overlay.Core.Game;

/// <summary>The places in the game's memory the overlay can find again by itself after a patch (<see cref="GameFinder"/>, Poe2Live.Health.cs).</summary>
public enum Field { Area, Players, AreaInfo, Entities, Terrain, Camera, CameraMatrix, Position, MapElement }

/// <summary>
/// Where each <see cref="Field"/> is, starting from what <see cref="Poe2"/> says. One instance per game process, shared by every reader: the world
/// loop finds a field that moved and the others use it from then on. Nothing is kept for the next start: looking again takes a moment, and a
/// remembered place could be wrong after the next patch.
/// </summary>
public sealed class GameLayout
{
    public readonly record struct Move(Field Field, int From, int To);

    private static readonly int[] Known = Build();
    private readonly int[] _at = (int[])Known.Clone();

    private static int[] Build()
    {
        var at = new int[Enum.GetValues<Field>().Length];
        at[(int)Field.Area] = Poe2.InGameState.AreaInstanceData;
        at[(int)Field.Players] = Poe2.AreaInstance.LocalPlayers;
        at[(int)Field.AreaInfo] = Poe2.AreaInstance.AreaInfoPtr;
        at[(int)Field.Entities] = Poe2.AreaInstance.AwakeEntities;
        at[(int)Field.Terrain] = Poe2.AreaInstance.TerrainMetadata;
        at[(int)Field.Camera] = Poe2.InGameState.Camera;
        at[(int)Field.CameraMatrix] = Poe2.Camera.WorldToScreenMatrix;
        at[(int)Field.Position] = Poe2.Render.CurrentWorldPosition;
        at[(int)Field.MapElement] = Poe2.MapUiElement.DefaultShift;
        return at;
    }

    /// <summary>The offset in use. Read on every frame: an array read, no lock.</summary>
    public int this[Field field] => Volatile.Read(ref _at[(int)field]);

    /// <summary>What the offsets table says, found again or not.</summary>
    public static int Expected(Field field) => Known[(int)field];

    /// <summary>Uses another place from now on. False when it is the one already in use.</summary>
    public bool Set(Field field, int offset)
    {
        if (Interlocked.Exchange(ref _at[(int)field], offset) == offset) return false;
        Console.WriteLine(offset == Expected(field)
            ? $"[patch] {field} is back at 0x{offset:X}"
            : $"[patch] {field} moved: 0x{Expected(field):X} -> 0x{offset:X}. Found by itself; update Poe2Offsets.cs.");
        return true;
    }

    /// <summary>The fields that are not where the table says.</summary>
    public IReadOnlyList<Move> Moved => [.. Enum.GetValues<Field>().Where(f => this[f] != Expected(f)).Select(f => new Move(f, Expected(f), this[f]))];

    private volatile bool _areaIdFromAddress;
    /// <summary>The game's own number for the area can't be trusted: its address tells one from another instead (<see cref="Poe2Live.AreaHash"/>).
    /// Here because the world and the render loop must agree on it, or the map is never drawn.</summary>
    public bool AreaIdFromAddress { get => _areaIdFromAddress; set => _areaIdFromAddress = value; }
}
