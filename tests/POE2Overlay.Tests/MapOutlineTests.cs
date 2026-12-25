using POE2Overlay.Core.Game;
using POE2Overlay.Core.Pathfinding;
using POE2Overlay.App;
using POE2Overlay.App.Config;
using Xunit;
using V2 = System.Numerics.Vector2;

namespace POE2Overlay.Tests;

/// <summary>The outline of the map: the height of the ground and the line that covers the game's own.</summary>
public class MapOutlineTests
{
    private static Poe2Live.TerrainData Map(int w, int h, Func<int, int, bool> walk, Func<int, int, int>? high = null)
    {
        var cells = new byte[w * h]; var up = high is null ? null : new short[w * h];
        for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) { cells[y * w + x] = (byte)(walk(x, y) ? 1 : 0); if (up != null) up[y * w + x] = (short)high!(x, y); }
        return new(cells, w, h) { Height16 = up };
    }

    [Fact]
    public void Every_size_of_height_data_gives_the_value_of_its_cell()
    {
        Assert.Equal(0, GroundHeight.Value([], 5)); Assert.Equal(-3, GroundHeight.Value([253], 528)); Assert.Equal(0, GroundHeight.Value(new byte[40], 5));
        var one = new byte[69]; one[0] = 7; one[1] = 254; one[2 + 66] = 1;                       // the last cell takes the second value
        Assert.Equal(-2, GroundHeight.Value(one, 528)); Assert.Equal(7, GroundHeight.Value(one, 527));
        var two = new byte[137]; two[3] = 9; two[4] = 0b1100;                                    // cell 1 takes the fourth
        Assert.Equal(9, GroundHeight.Value(two, 1)); Assert.Equal(0, GroundHeight.Value(two, 0));
        var four = new byte[281]; four[15] = 11; four[16] = 0xF0;
        Assert.Equal(11, GroundHeight.Value(four, 1)); Assert.Equal(0, GroundHeight.Value(four, 0));
        var all = new byte[529]; all[100] = 200;
        Assert.Equal(-56, GroundHeight.Value(all, 100));
    }

    [Fact]
    public void Each_of_the_eight_turns_uses_every_cell_once_and_none_is_the_same()
    {
        var turns = Enumerable.Range(0, 8).Select(r => Enumerable.Range(0, 529).Select(i => GroundHeight.Turned(r, i % 23, i / 23)).ToArray()).ToList();
        foreach (var t in turns) Assert.Equal(529, t.Distinct().Count());
        Assert.Equal(8, turns.Select(t => string.Join(",", t)).Distinct().Count());
        Assert.Equal(1, GroundHeight.Turned(0, 1, 0)); Assert.Equal(23, GroundHeight.Turned(7, 1, 0));
    }

    [Fact]
    public void The_outline_is_a_closed_line_a_little_outside_the_ground()
    {
        var room = MapOutline.Trace(Map(60, 60, (x, y) => x is >= 20 and < 40 && y is >= 20 and < 40));
        var line = Assert.Single(room);
        Assert.InRange(line.Min(p => p.X), 18f, 19.4f); Assert.InRange(line.Max(p => p.X), 40.6f, 42f);
        for (var i = 0; i < line.Length; i++) Assert.True(V2.Distance(line[i], line[(i + 1) % line.Length]) < 1.5f);     // no jumps: it is one line
        Assert.Equal(2, MapOutline.Trace(Map(60, 60, (x, y) => x is >= 5 and < 55 && y is >= 5 and < 55 && !(x is >= 25 and < 35 && y is >= 25 and < 35))).Count);   // a pillar has its own
        Assert.Single(MapOutline.Trace(Map(30, 30, (_, _) => true)));                             // ground up to the edge of the grid is closed too
        Assert.Empty(MapOutline.Trace(Map(30, 30, (_, _) => false)));
    }

    [Fact]
    public void Higher_ground_moves_the_outline_and_the_markers_alike()
    {
        static bool Room(int x, int y) => x is >= 20 and < 40 && y is >= 20 and < 40;
        var flat = Assert.Single(MapOutline.Trace(Map(60, 60, Room)));
        var raised = Map(60, 60, Room, (x, y) => Room(x, y) ? 20 : 90);                          // the rock around it is higher: it must not count
        var up = Assert.Single(MapOutline.Trace(raised));
        var lift = 20 * GroundHeight.UnitInCells / 2f;
        for (var i = 0; i < flat.Length; i++) Assert.True(V2.Distance(flat[i] + new V2(lift), up[i]) < 0.01f);
        Assert.Equal(lift, raised.Lift(new(30, 30)), 3);
        Assert.Equal(0f, raised.Lift(new(-5, 30))); Assert.Equal(0f, raised.Lift(new(float.NaN, 0))); Assert.Equal(0f, Map(9, 9, Room).Lift(new(3, 3)));
        // On the map, higher is up and never sideways.
        var moved = MapProjection.GridDeltaToMapDelta(new() { X = lift, Y = lift }, 1f);
        Assert.Equal(0f, moved.X, 3); Assert.True(moved.Y < 0f);
    }

    [Fact]
    public void The_sheet_is_painted_again_before_the_window_sees_its_edge()
    {
        V2 window = new(3440, 1440), middle = window * 0.5f;
        Assert.False(TerrainLayer.PastEdge(new(0, 0), middle, window)); Assert.False(TerrainLayer.PastEdge(new(800, -350), middle, window));
        Assert.True(TerrainLayer.PastEdge(new(900, 0), middle, window)); Assert.True(TerrainLayer.PastEdge(new(0, 400), middle, window));
    }

    [Fact]
    public void Only_an_untouched_outline_takes_the_look_of_the_games()
    {
        foreach (var old in new[] { 0.62f, 0.95f })
        {
            var stock = new TerrainSettings { EdgeColor = "#BEE6F5", EdgeOpacity = old }; stock.LikeTheGameIfStock();
            Assert.Equal("#9898CC", stock.EdgeColor); Assert.Equal(0.55f, stock.EdgeOpacity);
        }
        var own = new TerrainSettings { EdgeColor = "#FF0000", EdgeOpacity = 0.62f }; own.LikeTheGameIfStock(); Assert.Equal("#FF0000", own.EdgeColor); Assert.Equal(0.62f, own.EdgeOpacity);
        var faint = new TerrainSettings { EdgeColor = "#BEE6F5", EdgeOpacity = 0.3f }; faint.LikeTheGameIfStock(); Assert.Equal("#BEE6F5", faint.EdgeColor); Assert.Equal(0.3f, faint.EdgeOpacity);
    }
}
