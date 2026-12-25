using POE2Overlay.Core.Game;
using Xunit;
using Grid = (int X, int Y);

namespace POE2Overlay.Tests;

public sealed class AtlasRouteTests
{
    private const byte Closed = 0, Open = 1, Done = 3, Corrupted = 4;

    private static Dictionary<Grid, List<(int, int)>> Graph(params (Grid A, Grid B)[] edges)
    {
        var g = new Dictionary<Grid, List<(int, int)>>();
        void Add(Grid a, Grid b) { if (!g.TryGetValue(a, out var l)) g[a] = l = []; l.Add(b); }
        foreach (var (a, b) in edges) { Add(a, b); Add(b, a); }
        return g;
    }

    private static Poe2Atlas.AtlasNodeLive Node(Grid g, byte state, string name = "")
    {
        var (accessible, completed) = Poe2Atlas.Progress(state);
        return new Poe2Atlas.AtlasNodeLive(0, 0, 0, state, 0, state, 0, 0, 0, 0, 0, 1, true, 0, g.X, g.Y, name, "", [], accessible, completed, "Normal", "", "", [], state);
    }

    private static Poe2Atlas.AtlasLink Beam(Grid from, Grid to, string kind = "Sandstorm") => new(from, to, kind);

    private static AtlasNav.GoalResult Route(Dictionary<Grid, List<(int, int)>> graph, Poe2Atlas.AtlasLink[] links, Poe2Atlas.AtlasNodeLive[] nodes, string goal = "Goal", int maxHops = 0)
        => Assert.Single(AtlasNav.Solve(graph, links, nodes, new HashSet<string> { goal }, maxHops, null).Results);

    [Theory]
    [InlineData(0x00, false, false)]
    [InlineData(0x11, true, false)]
    [InlineData(0x02, true, false)]
    [InlineData(0x13, false, true)]
    [InlineData(0x04, false, false)]
    [InlineData(0x05, true, false)]    // corrupted, available
    [InlineData(0x17, false, true)]    // corrupted, completed
    [InlineData(0x1D, true, false)]    // corruption nexus, available
    [InlineData(0x1F, false, true)]
    public void State_byte(byte state, bool accessible, bool completed) => Assert.Equal((accessible, completed), Poe2Atlas.Progress(state));

    [Theory]
    [InlineData("Metadata/Effects/Environment/EndGame_World_Map/Sandstorm/direction_beam.ao", "Sandstorm")]
    [InlineData("Metadata/Effects/Environment/EndGame_World_Map/WaterMaelstrom/direction_beam.ao", "WaterMaelstrom")]
    [InlineData("Metadata/Effects/Environment/EndGame_World_Map/Sandstorm/FX_attachment.ao", "")]
    [InlineData("Metadata/Effects/Environment/EndGame_World_Map/direction_beam.ao", "")]
    [InlineData("", "")]
    public void Beam_kind(string path, string kind) => Assert.Equal(kind, Poe2Atlas.ParseBeamKind(path));

    // The Atlas this was reported on: one of three maps done (it touches the goal), one open, one closed two maps from anything open.
    private static readonly Grid Goal = (82, 54), Razed = (82, 52), Seepage = (84, 52), Cloister = (81, 56), Crypt = (86, 52), Plantation = (82, 50);

    [Fact]
    public void Every_map_still_streaming_into_the_goal_is_finished_first()
    {
        var graph = Graph((Goal, Razed), (Goal, Seepage), (Goal, Cloister), (Seepage, Crypt), (Crypt, Plantation), (Plantation, Razed));
        var r = Route(graph, [Beam(Razed, Goal), Beam(Seepage, Goal)],
            [Node(Goal, Closed, "Goal"), Node(Razed, Closed), Node(Seepage, Open | Corrupted), Node(Cloister, Done), Node(Crypt, Closed), Node(Plantation, Closed)]);
        Assert.Equal("ok", r.Status);
        Assert.Equal([Seepage, Razed], r.Stops!);
        Assert.Equal(4, r.Hops);   // Seepage, Crypt, Plantation, Razed: not straight through the locked goal
        Assert.DoesNotContain(r.Legs!.SkipLast(1), l => l.Contains(Goal));
        Assert.Equal([Razed, Goal], r.Path!);
    }

    [Fact]
    public void Finished_maps_are_not_asked_for_and_none_left_is_a_plain_route()
    {
        var graph = Graph((Goal, Razed), (Goal, Seepage), (Seepage, Crypt));
        Poe2Atlas.AtlasLink[] links = [Beam(Razed, Goal), Beam(Seepage, Goal)];
        var one = Route(graph, links, [Node(Goal, Closed, "Goal"), Node(Razed, Done | Corrupted), Node(Seepage, Closed), Node(Crypt, Open)]);
        Assert.Equal([Seepage], one.Stops!);
        Assert.Equal(2, one.Hops);
        var none = Route(graph, [], [Node(Goal, Closed, "Goal"), Node(Razed, Done), Node(Seepage, Closed), Node(Crypt, Open)]);
        Assert.Null(none.Stops);
        Assert.Equal([Crypt, Seepage, Goal], none.Path!);
    }

    [Fact]
    public void Branches_share_the_maps_they_have_in_common()
    {
        // open → hub, and three needed maps around the hub: 5 maps, whatever the order.
        Grid open = (0, 0), hub = (1, 0), a = (2, 1), b = (2, 0), c = (2, -1), goal = (3, 0);
        var graph = Graph((open, hub), (hub, a), (hub, b), (hub, c), (a, goal), (b, goal), (c, goal));
        var r = Route(graph, [Beam(a, goal), Beam(b, goal), Beam(c, goal)], [Node(open, Open), Node(hub, Closed), Node(a, Closed), Node(b, Closed), Node(c, Closed), Node(goal, Closed, "Goal")]);
        Assert.Equal(5, r.Hops);
        Assert.Equal(3, r.Stops!.Count);
        Assert.Equal(4, r.Legs!.Count);
    }

    [Fact]
    public void A_needed_map_nobody_can_reach_gives_no_route()
    {
        Grid open = (0, 0), a = (1, 0), lost = (9, 9), goal = (2, 0);
        var graph = Graph((open, a), (a, goal), (lost, (9, 8)));
        Assert.Equal("unreachable", Route(graph, [Beam(a, goal), Beam(lost, goal)], [Node(open, Open), Node(a, Closed), Node(lost, Closed), Node(goal, Closed, "Goal")]).Status);
    }

    [Fact]
    public void A_needed_map_behind_another_locked_one_is_reached_through_it()
    {
        // open - b - a - goal: b is locked by a beam of its own, so a can't be the first one.
        Grid open = (0, 0), b = (2, 0), a = (1, 0), goal = (3, 0), far = (9, 9);
        var graph = Graph((open, b), (b, a), (a, goal), (b, goal), (far, (9, 8)));
        var r = Route(graph, [Beam(a, goal), Beam(b, goal), Beam(far, b, "WaterMaelstrom")], [Node(open, Open), Node(a, Closed), Node(b, Closed), Node(far, Closed), Node(goal, Closed, "Goal")]);
        Assert.Equal("ok", r.Status);
        Assert.Equal([b, a], r.Stops!);
        Assert.Equal(3, r.Hops);   // open, b, a
    }

    [Fact]
    public void Hop_limit_counts_every_map_to_run()
    {
        Grid open = (0, 0), a = (1, 0), b = (0, 1), goal = (1, 1);
        var graph = Graph((open, a), (open, b), (a, goal), (b, goal));
        Poe2Atlas.AtlasNodeLive[] nodes = [Node(open, Open), Node(a, Closed), Node(b, Closed), Node(goal, Closed, "Goal")];
        Assert.Equal("ok", Route(graph, [Beam(a, goal), Beam(b, goal)], nodes, maxHops: 3).Status);
        Assert.Equal("too-many-hops", Route(graph, [Beam(a, goal), Beam(b, goal)], nodes, maxHops: 2).Status);
    }

    [Fact]
    public void Other_kinds_need_only_the_way_there_but_nothing_goes_through_them()
    {
        // open - a - vault - far, and the long way round open - x - y - z - far
        Grid open = (0, 0), a = (1, 0), b = (2, 1), vault = (2, 0), far = (3, 0), x = (0, 5), y = (1, 5), z = (2, 5);
        var graph = Graph((open, a), (a, vault), (b, vault), (vault, far), (open, x), (x, y), (y, z), (z, far));
        Poe2Atlas.AtlasLink[] links = [Beam(a, vault, "BloodSphereBarrier"), Beam(b, vault, "BloodSphereBarrier")];
        Poe2Atlas.AtlasNodeLive[] Nodes(byte v) => [Node(open, Open), Node(a, Closed), Node(b, Closed), Node(vault, v, "Vault"), Node(far, Closed, "Goal"), Node(x, Closed), Node(y, Closed), Node(z, Closed)];
        Assert.Equal([open, a, vault], Route(graph, links, Nodes(Closed), "Vault").Path!);
        Assert.Equal([open, x, y, z, far], Route(graph, links, Nodes(Closed)).Path!);
        Assert.Equal([vault, far], Route(graph, links, Nodes(Open)).Path!);
    }

    [Fact]
    public void Manual_route_is_one_line_through_the_needed_maps()
    {
        Grid start = (0, 0), a = (1, 0), b = (0, 1), goal = (1, 1);
        var graph = Graph((start, a), (start, b), (a, goal), (b, goal));
        Assert.Equal([start, a, start, b, goal], AtlasNav.LineWithNeeds(graph, start, [a, b], goal)!);
    }
}
