namespace POE2Overlay.Core.Game;

/// <summary>
/// Whether what is read still makes sense, and where it went when a patch moved it. Every check asks for something a wrong reading would not give by
/// chance: the player stands on the ground of the map, the camera sees the player near the middle, the area's own list has the player in it.
/// <para>World loop only, about once a second (<see cref="Check"/>). <see cref="PatchWatch"/> decides what the answers mean.</para>
/// </summary>
public sealed partial class Poe2Live
{
    /// <summary>One check. <paramref name="Good"/>: null = nothing to look at right now.</summary>
    public readonly record struct Sample(Reading Reading, bool? Good, string Detail);

    /// <summary>How often something read once per entity made sense, since the program started.</summary>
    public sealed class Tally
    {
        public int Right, Wrong;
        public string LastWrong = "";
        public void Add(bool right, string what = "") { if (right) Right++; else { Wrong++; LastWrong = what; } }
        /// <summary>Null until there is enough of it.</summary>
        public bool? Good(int enough) => Right + Wrong < enough ? null : Right > Wrong;
        public override string ToString() => $"{Right} right, {Wrong} wrong{(LastWrong.Length > 0 ? $", last {LastWrong}" : "")}";
    }

    public sealed class Tallies { public readonly Tally Rarity = new(), Items = new(), Icons = new(); }
    public Tallies Seen { get; } = new();

    /// <summary>Set when friend and foe can't be told apart: every monster then counts as an enemy. Showing too much is better than hiding one.</summary>
    public bool ReactionWrong { get; set; }

    private const int MapShiftBefore = Poe2.MapUiElement.DefaultShift - Poe2.MapUiElement.Shift, MapZoomAfter = Poe2.MapUiElement.Zoom - Poe2.MapUiElement.DefaultShift;
    private const float NearMiddleX = 0.7f, NearMiddleY = 0.8f;     // of half the window: open windows and cutscenes push the player aside

    private nint _idArea; private uint _idWas; private int _idChanges;
    private long _healAt;
    private nint _rowArea;       // the area whose name was looked for already

    /// <summary>Looks at every basic reading. What is wrong and can be found again is searched for here, at most every 2 seconds.</summary>
    public List<Sample> Check(nint inGameState, nint area, nint player, IReadOnlyList<EntityDot> entities)
    {
        var found = new List<Sample>(16);
        void Say(Reading r, bool? good, string detail = "") => found.Add(new Sample(r, good, detail));
        var heal = Environment.TickCount64 >= _healAt;
        if (heal) _healAt = Environment.TickCount64 + 2000;

        // The area: its name, its level, its number.
        if (area != _rowArea && heal && FindAreaInfo(area)) _rowArea = area;
        var named = IsAreaInfo(Ptr(area + _layout[Field.AreaInfo]), out var code, out var name);
        Say(Reading.AreaName, named, $"{code} / {name}");
        var level = AreaLevel(area);
        Say(Reading.AreaLevel, named ? LevelFits(code, level) : null, $"{level}");
        CheckAreaId(area);

        // The ground, and the player on it.
        var ground = MatchesTerrain(area + ResolveTerrainOffset(area));
        Say(Reading.Terrain, ground, $"area+0x{TerrainOffset:X}");
        var listed = MapHas(_reader, area + ResolveAwakeOffset(area, player), player);
        Say(Reading.Entities, listed, $"area+0x{AwakeOffset:X}, {entities.Count}");
        bool? standing = null;
        if (ground)
        {
            standing = Stands(area, EntityWorld(player));
            if (standing == false && heal && listed && FindPosition(area, player, entities)) standing = Stands(area, EntityWorld(player));
        }
        var at = EntityWorld(player);
        Say(Reading.Position, standing, at is { } w ? $"{w.X / Poe2.WorldToGridRatio:0}, {w.Y / Poe2.WorldToGridRatio:0}" : "unreadable");

        // What the camera sees: only worth asking with a good position.
        bool? seen = null;
        if (standing == true && at is { } feet)
        {
            seen = CameraMatrix(inGameState) is { } m && NearMiddle(m, feet);
            if (seen == false && heal && FindCamera(inGameState, feet)) seen = true;
        }
        Say(Reading.Camera, seen, $"state+0x{_layout[Field.Camera]:X} +0x{_layout[Field.CameraMatrix]:X}");

        // The player: life, and which side.
        Say(Reading.Life, PlayerVitals(player) is { } v ? v.HpUnreserved > 0 && v.HpCur <= v.HpUnreserved * 4 : false, $"+0x{_healthOff:X}");
        Say(Reading.Mana, ManaFits(player), $"+0x{_manaOff:X}");
        var side = ResolveComponent(player, "Positioned") is not 0 and var pos && _reader.TryReadStruct<byte>(pos + Poe2.Positioned.Reaction, out var b) ? b : (byte)255;
        Say(Reading.Side, (side & 0x7F) == 1, $"{side}");

        // The monsters have their own watcher; the rest is counted as it is read.
        Say(Reading.Monsters, MonsterReads.FlagTrusted && !MonsterReads.HealthBroken ? true : null);
        Say(Reading.Rarity, Seen.Rarity.Good(15), Seen.Rarity.ToString());
        Say(Reading.Icons, Seen.Icons.Good(8), Seen.Icons.ToString());
        Say(Reading.Items, Seen.Items.Good(8), Seen.Items.ToString());

        var league = LeagueName(area);
        Say(Reading.League, league.Length is >= 3 and <= 60 && Printable(league), league);

        // The interface: its root points at itself and has something in it.
        var root = _ui.Root(inGameState);
        Say(Reading.Interface, root != 0 && Ptr(root + Poe2.UiElement.Self) == root && ChildSpan(root, out _, out _), $"state+0x{Poe2.InGameState.UiRoot:X}");
        return found;
    }

    /// <summary>Whether an area can have this level. Null where any number would do: towns and hideouts prove nothing.</summary>
    internal static bool? LevelFits(string code, int level)
        => code.StartsWith("Hideout", StringComparison.Ordinal) || ZoneGuide.Shared.Area(code) is { Town: true } ? null
            : code.StartsWith("Map", StringComparison.Ordinal) ? level is >= 60 and <= 100       // the first maps are level 65
            : level is >= 1 and <= 100;

    /// <summary>The number of the area has to stay the same while the player is in it. One that keeps changing would keep the whole map from being drawn.</summary>
    private void CheckAreaId(nint area)
    {
        if (_layout.AreaIdFromAddress) return;
        var id = AreaHash(area);
        if (area != _idArea) { _idArea = area; _idWas = id; _idChanges = 0; return; }
        if (id == _idWas && id > 1) { _idChanges = 0; return; }       // 1 = the field reads 0
        _idWas = id;
        if (++_idChanges < 5) return;
        _layout.AreaIdFromAddress = true;
        Console.WriteLine($"[patch] the number of the area can't be read (0x{Poe2.AreaInstance.InstanceSequence:X}). Its address is used instead.");
    }

    // ── What the right thing looks like ──

    /// <summary>Text a person would read, in any language the game comes in.</summary>
    private static bool Printable(string s) => s.Length > 0 && s.All(c => char.IsLetterOrDigit(c) || char.IsPunctuation(c) || char.IsSymbol(c) || c is ' ' or (char)0xA0
        || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark);

    private bool IsAreaInfo(nint row, out string code, out string name)
    {
        code = name = "";
        if (row == 0) return false;
        code = _reader.ReadStringUtf16(Ptr(row + Poe2.AreaInfo.Code), 64); name = _reader.ReadStringUtf16(Ptr(row + Poe2.AreaInfo.Name), 64);
        return code.Length is >= 3 and <= 60 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') && name.Length >= 2 && Printable(name);
    }

    private bool Walkable(nint terrain, float x, float y)
    {
        if (!TryGrid(terrain, out var first, out var bytes, out var perRow) || !(x >= 0f && y >= 0f) || x >= perRow * 2 || y >= bytes / perRow) return false;
        return _reader.TryReadStruct<byte>(first + (int)y * perRow + (int)x / 2, out var two) && ((int)x % 2 == 0 ? two & 0x0F : two & 0xF0) != 0;
    }

    /// <summary>On walkable ground, or next to it: jumps and doors put the player a little off.</summary>
    private bool Stands(nint area, Vector3? world)
    {
        if (world is not { } w || !float.IsFinite(w.X) || !float.IsFinite(w.Y) || !float.IsFinite(w.Z) || MathF.Abs(w.Z) > 50_000f || !(w.X > 1f && w.Y > 1f)) return false;     // zeros are an empty field, not the corner of the map
        var terrain = area + TerrainOffset; float x = w.X / Poe2.WorldToGridRatio, y = w.Y / Poe2.WorldToGridRatio;
        for (var dy = -4; dy <= 4; dy += 2) for (var dx = -4; dx <= 4; dx += 2) if (Walkable(terrain, x + dx, y + dy)) return true;
        return false;
    }

    private static bool OnScreen(ReadOnlySpan<float> m, Vector3 p, out float x, out float y)
    {
        var w = p.X * m[3] + p.Y * m[7] + p.Z * m[11] + m[15];
        x = (p.X * m[0] + p.Y * m[4] + p.Z * m[8] + m[12]) / w; y = (p.X * m[1] + p.Y * m[5] + p.Z * m[9] + m[13]) / w;
        return w > 1f && float.IsFinite(x) && float.IsFinite(y);
    }

    /// <summary>The camera sees the player near the middle, and a step of the player moves it a little and not a lot.</summary>
    private static bool NearMiddle(ReadOnlySpan<float> m, Vector3 p)
    {
        if (!OnScreen(m, p, out var x, out var y) || MathF.Abs(x) > NearMiddleX || MathF.Abs(y) > NearMiddleY) return false;
        const float step = 10f * Poe2.WorldToGridRatio;
        return OnScreen(m, p with { X = p.X + step }, out var x1, out var y1) && OnScreen(m, p with { Y = p.Y + step }, out var x2, out var y2)
            && MathF.Abs(x1 - x) + MathF.Abs(y1 - y) is > 0.01f and < 1f && MathF.Abs(x2 - x) + MathF.Abs(y2 - y) is > 0.01f and < 1f
            && MathF.Abs((x1 - x) * (y2 - y) - (x2 - x) * (y1 - y)) > 1e-4f;       // the two steps go different ways
    }

    // ── Where it went ──

    /// <summary>The row of the area, by its code and name. Next to it the game keeps the one of the hideout the player came from (✓ live 2026-12-25: +0xA8 and
    /// +0xB8), which looks just as good: a patch that moved them a little would show the wrong area. The first one is the area. One the guide doesn't know
    /// (there are maps it never had) never makes the search go on to the hideout.</summary>
    private bool FindAreaInfo(nint area)
    {
        for (var at = 0; at <= 0x400; at += 8)
        {
            if (Ptr(area + at) is not (not 0 and var row) || !IsAreaInfo(row, out var code, out _)) continue;
            if (at != _layout[Field.AreaInfo] && ZoneGuide.Shared.Area(code) is null && !code.StartsWith("Map", StringComparison.Ordinal)) return false;
            if (_layout.Set(Field.AreaInfo, at)) _areaCodeFor = _areaNameFor = -1;
            return true;
        }
        return false;
    }

    /// <summary>The position inside the Render component: the only three numbers that put the player and everything around on the ground, each in its own place.</summary>
    private bool FindPosition(nint area, nint player, IReadOnlyList<EntityDot> entities)
    {
        const int from = 0x80, to = 0x240; const int size = to - from;
        var who = entities.Where(e => e.Address != player && e.Grid is not { X: 0f, Y: 0f })
            .Take(32).Select(e => e.Address).Prepend(player).ToArray();
        var blocks = new List<byte[]>();
        foreach (var e in who)
        {
            var block = new byte[size]; var render = ResolveComponent(e, "Render");
            if (render != 0 && _reader.TryReadBytes(render + from, block) == size) blocks.Add(block); else if (e == player) return false;
        }
        if (blocks.Count < 4) return false;

        var best = -1; const int usual = Poe2.Render.CurrentWorldPosition;
        for (var at = 0; at + 12 <= size; at += 4)
        {
            Vector3 Read(byte[] b) => new() { X = BitConverter.ToSingle(b, at), Y = BitConverter.ToSingle(b, at + 4), Z = BitConverter.ToSingle(b, at + 8) };
            var me = Read(blocks[0]);
            if (!Stands(area, me)) continue;
            var places = blocks.Skip(1).Select(Read).ToArray();
            var near = places.Count(p => Stands(area, p) && MathF.Abs(p.X - me.X) + MathF.Abs(p.Y - me.Y) < 600f * Poe2.WorldToGridRatio);
            var apart = places.Append(me).Select(p => ((int)(p.X / 20f), (int)(p.Y / 20f))).Distinct().Count();
            if (near < 3 || near < places.Length * 0.4f || apart < 3) continue;       // doors and pillars stand in the walls
            if (best < 0 || Math.Abs(at + from - usual) < Math.Abs(best - usual)) best = at + from;
        }
        return best >= 0 && _layout.Set(Field.Position, best);
    }

    /// <summary>The camera and the matrix in it, by what it sees. The game keeps two copies: any that agree will do, the one nearest to the usual place is taken.</summary>
    private bool FindCamera(nint inGameState, Vector3 feet)
    {
        const int usualCam = Poe2.InGameState.Camera, usualMatrix = Poe2.Camera.WorldToScreenMatrix;
        var block = new byte[0x600]; var hits = new List<(int Cam, int Matrix, float X, float Y)>(); Span<float> m = stackalloc float[16];
        for (var cam = 0x200; cam <= 0x500; cam += 8)
        {
            var at = Ptr(inGameState + cam);
            if (at == 0) continue;
            var size = block.Length;
            while (size >= 0x200 && _reader.TryReadBytes(at, block.AsSpan(0, size)) != size) size /= 2;
            if (size < 0x200) continue;
            for (var off = 0; off + 64 <= size; off += 4)
            {
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(block.AsSpan(off, 64)).CopyTo(m);
                if (NearMiddle(m, feet) && OnScreen(m, feet, out var x, out var y)) hits.Add((cam, off, x, y));
            }
        }
        if (hits.Count == 0) return false;
        var best = hits.OrderBy(h => Math.Abs(h.Cam - usualCam) + Math.Abs(h.Matrix - usualMatrix)).First();
        if (hits.Any(h => MathF.Abs(h.X - best.X) + MathF.Abs(h.Y - best.Y) > 0.05f)) return false;      // they see different things: no guessing
        _layout.Set(Field.Camera, best.Cam); _layout.Set(Field.CameraMatrix, best.Matrix);
        return true;
    }

    /// <summary>Whether the game's map window was found. Render reader: the one that looks for it.</summary>
    public bool MapFound { get; private set; }

    /// <summary>The map elements when their fields moved: they are the only ones with a (0, -20) in them, always at the same place. The shift just before it
    /// and the zoom after it moved together with it so far; when they didn't, the zoom makes no sense and the map stays unread.</summary>
    private bool FindMapFields(nint root)
    {
        const int from = 0x240, to = 0x480;
        var body = new byte[to + MapZoomAfter + 8]; var times = new Dictionary<int, int>();
        var queue = new Queue<nint>([root]); var seen = new HashSet<nint>();
        while (queue.Count > 0 && seen.Count < 30000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !seen.Add(el)) continue;
            if (ChildSpan(el, out var first, out var n)) for (long k = 0; k < n; k++) queue.Enqueue(Ptr(first + (nint)(k * 8)));
            if (_reader.TryReadBytes(el, body) < body.Length) continue;
            for (var at = from; at <= to; at += 4)
            {
                if (BitConverter.ToInt32(body, at) != 0 || BitConverter.ToSingle(body, at + 4) != -20f) continue;
                if (BitConverter.ToSingle(body, at + MapZoomAfter) is not (>= 0.2f and <= 4f)) continue;
                if (!(MathF.Abs(BitConverter.ToSingle(body, at - MapShiftBefore)) < 20_000f && MathF.Abs(BitConverter.ToSingle(body, at - MapShiftBefore + 4)) < 20_000f)) continue;
                times[at] = times.GetValueOrDefault(at) + 1;
            }
        }
        if (times.Where(t => t.Value is >= 2 and <= 8).ToArray() is not [var only]) return false;
        return _layout.Set(Field.MapElement, only.Key);
    }
}
