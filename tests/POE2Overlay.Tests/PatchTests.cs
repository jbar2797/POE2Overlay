using System.Text;
using POE2Overlay.App.Diagnostics;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;
using Xunit;

namespace POE2Overlay.Tests;

/// <summary>What happens when a game patch moves things: found again when the answer is certain, never guessed, and told only when it is real.</summary>
public sealed class PatchTests
{
    // ── When a reading counts as wrong ──

    private static void Feed(PatchWatch w, Reading r, bool? good, long from, long to, long step = 1000) { for (var t = from; t <= to; t += step) w.Observe(r, good, t); }

    [Fact]
    public void Reading_that_never_made_sense_is_wrong_after_a_while_and_told_once()
    {
        var w = new PatchWatch();
        Feed(w, Reading.Terrain, false, 1000, 14_000); Assert.Equal(ReadingState.NotSeen, w[Reading.Terrain]);
        Feed(w, Reading.Terrain, false, 15_000, 17_000); Assert.True(w.Wrong(Reading.Terrain));
        Assert.Empty(w.TakeNews(17_000));                                     // others may follow: all are told together
        Assert.Equal([Reading.Terrain], w.TakeNews(17_000 + PatchWatch.GatherMs)); Assert.Empty(w.TakeNews(90_000));
    }

    [Fact]
    public void Reading_that_was_right_once_is_never_a_patch()
    {
        var w = new PatchWatch();
        Feed(w, Reading.Camera, true, 0, 3000); Feed(w, Reading.Camera, false, 4000, 400_000);
        Assert.Equal(ReadingState.Good, w[Reading.Camera]); Assert.False(w.AnyWrong);
    }

    [Fact]
    public void Loading_screens_and_the_opening_cutscene_are_no_patch()
    {
        var w = new PatchWatch();
        for (var i = 0; i < 20; i++) Feed(w, Reading.Entities, false, i * 60_000, i * 60_000 + 12_000);     // bad for a moment in every area
        Assert.False(w.AnyWrong);
        Feed(w, Reading.Camera, false, 0, 80_000); Assert.False(w.AnyWrong);
        Feed(w, Reading.Life, null, 0, 80_000); Assert.Equal(ReadingState.NotSeen, w[Reading.Life]);        // nothing to look at is no evidence
    }

    [Fact]
    public void Wrong_reading_that_starts_to_make_sense_comes_back()
    {
        var w = new PatchWatch();
        Feed(w, Reading.Position, false, 0, 100_000); Assert.True(w.Wrong(Reading.Position));
        Feed(w, Reading.Position, true, 101_000, 102_000); Assert.True(w.Wrong(Reading.Position));
        w.Observe(Reading.Position, true, 103_000); Assert.False(w.AnyWrong);
    }

    [Fact]
    public void Evidence_gathered_while_playing_wins_over_an_earlier_proof()
    {
        var w = new PatchWatch();
        Feed(w, Reading.Monsters, true, 0, 5000); w.Refute(Reading.Monsters, 6000, "test"); w.Refute(Reading.Monsters, 7000, "test");
        Assert.True(w.Wrong(Reading.Monsters)); Assert.Single(w.TakeNews(20_000));
    }

    [Fact]
    public void Every_reading_has_words_for_the_player()
    {
        foreach (var r in Enum.GetValues<Reading>()) { Assert.NotEmpty(PatchNotes.Of(r).Name); Assert.EndsWith(".", PatchNotes.Of(r).Without); }
        Assert.Contains("area level and terrain", PatchNotes.Toast([Reading.AreaLevel, Reading.Terrain], true).Replace("ground of the map", "terrain"));
        Assert.Contains("and 2 more", PatchNotes.Toast([Reading.AreaLevel, Reading.Terrain, Reading.Life, Reading.Side, Reading.Map], false));
    }

    [Theory]
    [InlineData("MapExcavation", 80, true)] [InlineData("MapExcavation", 0, false)] [InlineData("MapExcavation", 1, false)] [InlineData("MapSomethingNew", 81, true)]
    [InlineData("MapSomethingNew", 1_702_000_000, false)] [InlineData("HideoutShoreline", 65, null)] [InlineData("HideoutShoreline", 0, null)]
    public void Area_level_has_to_fit_the_area(string code, int level, bool? fits) => Assert.Equal(fits, Poe2Live.LevelFits(code, level));

    // ── Finding it again, in a made-up game ──

    private static readonly nint Program = unchecked((nint)0x140000000), ProgramEnd = unchecked((nint)0x140100000);

    /// <summary>Just enough of the game in memory: its states, an area with ground, a list of entities, and the player on the ground.</summary>
    private sealed class FakeGame : MemoryReader.ISource
    {
        private readonly Dictionary<long, byte[]> _pages = new(); private nint _next = 0x20000000;
        public static readonly nint Slot = Program + 0x8000;
        public readonly nint Root, State, Area, Player; public readonly List<nint> Others = [];
        public MemoryReader Reader => new(this);

        public FakeGame(int shift = 0, string code = "MapExcavation", bool atLogin = false, int areaInfo = Poe2.AreaInstance.AreaInfoPtr)
        {
            Set(Program + 0x100, Program + 0x200);                                      // a table of methods inside the program
            Root = New(0x200); Set(Slot, Root);
            var states = Enumerable.Range(0, Poe2.GameState.StateSlotCount).Select(_ => { var s = New(0x1000); Set(s, Program + 0x100); return s; }).ToArray();
            for (var i = 0; i < states.Length; i++) Set(Root + Poe2.GameState.States + i * Poe2.GameState.StateSlotStride, states[i]);
            State = states[GameFinder.InGameIndex];
            var active = New(0x20); Set(Root + Poe2.GameState.CurrentStatePtr, active); Set(active, atLogin ? states[6] : State);
            if (atLogin) return;

            Area = New(0x2000); Set(State + Poe2.InGameState.AreaInstanceData + shift, Area);
            Player = Entity("Metadata/Characters/Dex/DexFourb", 1, 1000f, 1000f, shift);
            var players = New(0x10); Set(players, Player);
            Vector(Area + Poe2.AreaInstance.LocalPlayers + shift, players, 8);

            // 10 x 10 tiles, everything walkable.
            var ground = Area + Poe2.AreaInstance.TerrainMetadata + shift; const int side = 10 * Poe2.Terrain.TileGridCells, row = (side + 1) / 2;
            Set(ground + Poe2.Terrain.TotalTiles, 10L); Set(ground + Poe2.Terrain.TotalTiles + 8, 10L); Set(ground + Poe2.Terrain.BytesPerRow, row);
            var cells = New(row * side); for (var i = 0; i < row * side; i++) Set(cells + i, (byte)0x55);
            Vector(ground + Poe2.Terrain.GridWalkableData, cells, row * side);

            for (var i = 0; i < 8; i++) Others.Add(Entity("Metadata/Monsters/Test", (uint)(2 + i), 700f + i * 90f, 1300f - i * 60f, shift));
            // The list of entities: the player at the top and the others to the right, as a tree.
            var head = New(0x40); Set(head + Poe2.StdMapNode.IsNil, (byte)1);
            var nodes = Others.Prepend(Player).Select((e, i) => { var n = New(0x40); Set(n + Poe2.StdMapNode.KeyId, (uint)(1 + i)); Set(n + Poe2.StdMapNode.ValueEntityPtr, e); Set(n + Poe2.StdMapNode.Left, head); Set(n + Poe2.StdMapNode.Right, head); return n; }).ToArray();
            for (var i = 0; i + 1 < nodes.Length; i++) Set(nodes[i] + Poe2.StdMapNode.Right, nodes[i + 1]);
            Set(head + Poe2.StdMapNode.Parent, nodes[0]);
            Set(Area + Poe2.AreaInstance.AwakeEntities + shift, head); Set(Area + Poe2.AreaInstance.AwakeEntities + shift + 8, nodes.Length);

            // The area's name, and behind it the hideout the player came from.
            Set(Area + areaInfo + shift, Row(code, "Digsite")); Set(Area + areaInfo + shift + 0x10, Row("HideoutShoreline", "Shoreline Hideout"));
        }

        /// <summary>Something with the shape of the game's states, "in game" and without a character.</summary>
        public nint LookAlike()
        {
            var root = New(0x200); var active = New(0x20); Set(root + Poe2.GameState.CurrentStatePtr, active);
            for (var i = 0; i < Poe2.GameState.StateSlotCount; i++)
            {
                var s = New(0x1000); Set(s, Program + 0x100); Set(root + Poe2.GameState.States + i * Poe2.GameState.StateSlotStride, s);
                if (i == GameFinder.InGameIndex) Set(active, s);
            }
            return root;
        }

        private nint Row(string code, string name) { var row = New(0x20); Set(row, Text(code)); Set(row + 8, Text(name)); return row; }
        private nint Text(string s) { var at = New(s.Length * 2 + 2); Write(at, Encoding.Unicode.GetBytes(s)); return at; }

        private nint Entity(string path, uint id, float x, float y, int shift)
        {
            var e = New(0x100); var details = New(0x40); var lookup = New(0x40); var names = New(0x10); var name = New(0x10); var list = New(0x10); var render = New(0x300);
            Set(e + Poe2.Entity.EntityDetailsPtr, details); Set(e + Poe2.Entity.Id, id);
            Set(details + Poe2.EntityDetails.Name, Text(path)); Set(details + Poe2.EntityDetails.Name + 0x10, path.Length); Set(details + Poe2.EntityDetails.Name + 0x18, path.Length);
            Set(details + Poe2.EntityDetails.ComponentLookUpPtr, lookup); Vector(lookup + Poe2.ComponentLookUp.NameAndIndexBucket, names, 0x10);
            Write(name, Encoding.UTF8.GetBytes("Render\0")); Set(names, name); Set(names + 8, 0);
            Vector(e + Poe2.Entity.ComponentList, list, 8); Set(list, render);
            var at = render + Poe2.Render.CurrentWorldPosition + shift; Set(at, x); Set(at + 4, y); Set(at + 8, -40f);
            return e;
        }

        public nint New(int size) { var at = _next; _next += (size + 0x1F) & ~0xF; return at; }
        private void Vector(nint at, nint first, int bytes) { Set(at, first); Set(at + 8, first + bytes); Set(at + 16, first + bytes); }
        public void Set<T>(nint at, T value) where T : unmanaged => Write(at, System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));

        private void Write(nint at, ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                if (!_pages.TryGetValue(at >> 12, out var page)) _pages[at >> 12] = page = new byte[4096];
                page[(int)(at++ & 0xFFF)] = b;
            }
        }

        public bool Read(nint address, Span<byte> to)
        {
            for (var i = 0; i < to.Length; i++)
            {
                if (!_pages.TryGetValue((address + i) >> 12, out var page)) return false;
                to[i] = page[(int)((address + i) & 0xFFF)];
            }
            return true;
        }

        public byte[] Bytes(nint at, int size) { var b = new byte[size]; for (var i = 0; i < size; i++) if (_pages.TryGetValue((at + i) >> 12, out var p)) b[i] = p[(int)((at + i) & 0xFFF)]; return b; }
    }

    private static GameFinder Finder(FakeGame game, GameLayout layout, bool knownCode = true, bool known = false)
        => new(game.Reader, layout, Program, ProgramEnd, () => knownCode ? [FakeGame.Slot, Program + 0x9000] : [], () => [(Program + 0x7000, game.Bytes(Program + 0x7000, 0x3000))]) { Known = known };

    [Fact]
    public void Nothing_moves_when_nothing_changed()
    {
        var layout = new GameLayout(); var finder = Finder(new FakeGame(), layout);
        Assert.Equal(GameStage.InArea, finder.Look()); Assert.Equal(FakeGame.Slot, finder.Slot); Assert.Empty(layout.Moved);
    }

    [Fact]
    public void Login_screen_is_not_taken_for_a_patch() => Assert.Equal(GameStage.NotInArea, Finder(new FakeGame(atLogin: true), new GameLayout()).Look());

    [Theory] [InlineData(0x10)] [InlineData(-0x18)] [InlineData(0x40)]
    public void Everything_that_moved_is_found_again(int shift)
    {
        var game = new FakeGame(shift); var layout = new GameLayout(); var finder = Finder(game, layout);
        Assert.Equal(GameStage.Lost, finder.Look(heal: false)); Assert.Empty(layout.Moved);
        Assert.Equal(GameStage.InArea, finder.Look());
        Assert.Equal(Poe2.InGameState.AreaInstanceData + shift, layout[Field.Area]); Assert.Equal(Poe2.AreaInstance.LocalPlayers + shift, layout[Field.Players]);

        var live = new Poe2Live(game.Reader, finder.Slot, layout);
        Assert.True(live.TryResolve(out var state, out var area, out var player)); Assert.Equal(game.Player, player);
        var around = game.Others.Select(e => new Poe2Live.EntityDot { Address = e, Grid = new(1f, 1f) }).ToArray();
        var checks = live.Check(state, area, player, around).ToDictionary(s => s.Reading, s => s.Good);
        Assert.True(checks[Reading.AreaName]); Assert.True(checks[Reading.Terrain]); Assert.True(checks[Reading.Entities]); Assert.True(checks[Reading.Position]);
        Assert.Equal(Poe2.AreaInstance.TerrainMetadata + shift, layout[Field.Terrain]); Assert.Equal(Poe2.AreaInstance.AwakeEntities + shift, layout[Field.Entities]);
        Assert.Equal(Poe2.AreaInstance.AreaInfoPtr + shift, layout[Field.AreaInfo]); Assert.Equal(Poe2.Render.CurrentWorldPosition + shift, layout[Field.Position]);
        Assert.Equal("MapExcavation", live.AreaCode(area));
    }

    [Fact]
    public void Start_is_found_by_its_shape_when_the_code_changed()
    {
        var finder = Finder(new FakeGame(), new GameLayout(), knownCode: false);
        Assert.Equal(GameStage.InArea, finder.Look()); Assert.Equal(FakeGame.Slot, finder.Slot);
    }

    /// <summary>2026-12-25: the overlay was waiting when the game was opened, looked at it a second later, and took something else for its state for good.</summary>
    [Theory] [InlineData(true)] [InlineData(false)]
    public void Game_that_is_still_opening_is_not_taken_for_a_patch(bool known)
    {
        var game = new FakeGame(); var real = game.Root; var alike = game.LookAlike();
        game.Set(FakeGame.Slot, (nint)0); game.Set(FakeGame.Slot + 0x100, alike);
        var layout = new GameLayout(); var finder = Finder(game, layout, known: known);
        for (var i = 0; i < 5; i++) Assert.Equal(GameStage.NoStart, finder.Look());
        game.Set(FakeGame.Slot, real);
        Assert.Equal(GameStage.InArea, finder.Look()); Assert.Equal(FakeGame.Slot, finder.Slot); Assert.Empty(layout.Moved);
    }

    [Fact]
    public void Checked_version_is_never_lost_nor_searched()
    {
        var layout = new GameLayout();      // an area that is loading: the game is in it and the character isn't
        Assert.Equal(GameStage.NotInArea, Finder(new FakeGame(0x10), layout, known: true).Look()); Assert.Empty(layout.Moved);
    }

    [Fact]
    public void Empty_memory_is_no_start_and_no_crash()
    {
        var game = new FakeGame(); game.Set(FakeGame.Slot, (nint)0);
        Assert.Equal(GameStage.NoStart, Finder(game, new GameLayout()).Look());
        game.Set(FakeGame.Slot, unchecked((nint)0xDEADBEEFDEADBEEF)); Assert.Equal(GameStage.NoStart, Finder(game, new GameLayout()).Look());
    }

    [Fact]
    public void Two_possible_characters_are_not_guessed_between()
    {
        var game = new FakeGame(0x10);
        // A second area with its own player in the same state: which one is real can't be known.
        var other = game.New(0x2000); for (var i = 0; i < 0x1200; i++) game.Set(other + i, game.Bytes(game.Area + i, 1)[0]);
        game.Set(game.State + 0x100, other);
        var layout = new GameLayout();
        Assert.Equal(GameStage.Lost, Finder(game, layout).Look()); Assert.Empty(layout.Moved);
    }

    [Theory] [InlineData(0, "MapBrandNewLeague", 0)] [InlineData(0x10, "MapBrandNewLeague", 0x10)] [InlineData(0, "G9_new", 0)] [InlineData(0x10, "G9_new", 0)]
    public void Area_the_guide_does_not_know_never_becomes_the_hideout(int shift, string code, int moved)
    {
        var game = new FakeGame(shift, code); var layout = new GameLayout(); var finder = Finder(game, layout); finder.Look();
        var live = new Poe2Live(game.Reader, finder.Slot, layout); live.TryResolve(out var state, out var area, out var player);
        live.Check(state, area, player, []);
        Assert.Equal(Poe2.AreaInstance.AreaInfoPtr + moved, layout[Field.AreaInfo]);
        Assert.Equal(moved == shift ? code : "", live.AreaCode(area));
    }
}
