namespace POE2Overlay.Core.Game;

public enum TempleRole { None, Line, Next, Bait, Key, NearLine, Corner }
public enum TempleStage { Architect, Atziri, KeyConsole, Console }

/// <summary>What to do in this run when the goal is Atziri. <see cref="Missing"/> = cards still missing (99 = no way seen).</summary>
public sealed record TempleRun(TempleStage Stage, int Missing, int Rooms, int Clear, bool LosesKey, IReadOnlyList<TempleRole>? Advice);

/// <summary>
/// The "reach Atziri" goal: a temple is worth how little it lacks to reach her. Two runs repeat: the line reaches the Architect,
/// who gives the Royal Access Chamber (the key); then it goes through the key to Atziri. Pure logic, ported from Cavaleiros do Redondo.
/// </summary>
internal sealed class TempleRoute
{
    /// <summary>Atziri's room sits outside the board, against this cell.</summary>
    private const int Door = 4;
    private const int Far = 99;
    private static readonly double[] BaitBoss = { 24, 16, 10, 6 }, BaitNoBoss = { 24, 8 };

    private readonly int[] _boosts;
    private readonly Func<TempleCell[], int[], double> _coin;
    public TempleRoute(int[] boosts, Func<TempleCell[], int[], double> coin) { _boosts = boosts; _coin = coin; }

    /// <summary>Where the line ends: it can be entered, not counted on to go further.</summary>
    private static bool IsEnd(TempleRoom r) => r is TempleRoom.Architect or TempleRoom.Unknown || TempleRules.IsRestricted(r);
    private static int Cost(TempleCell[] t, int i) => t[i].Empty ? 1 : 0;
    private static IEnumerable<int> Around(int i) => TempleRules.Neighbours[i].Select(v => v.Cell);
    private static int Least(int[] d, int i) { var m = -1; foreach (var v in Around(i)) if (m < 0 || d[v] < d[m]) m = v; return m; }

    private sealed record Reach(int[] Dist, int[] From, int[] Count);

    private static Reach Distances(TempleCell[] t, IEnumerable<int> starts, bool back = false, int afterRoom = 1)
    {
        var dist = new int[TempleRules.Cells]; var count = new int[TempleRules.Cells]; var from = new int[TempleRules.Cells];
        Array.Fill(dist, Far); Array.Fill(from, -1);
        var levels = new List<int>?[Far];
        void Arrive(int i, int d, int origin)
        {
            if (d >= dist[i]) return;
            dist[i] = d; from[i] = origin; count[i] = Cost(t, i) + (origin < 0 ? 0 : count[origin]);
            (levels[d] ??= new()).Add(i);
        }
        foreach (var i in starts) if (t[i].Empty || !IsEnd(t[i].Room)) Arrive(i, Cost(t, i), -1);
        for (var d = 0; d < Far; d++)
            for (var k = 0; k < (levels[d]?.Count ?? 0); k++)
            {
                var a = levels[d]![k];
                if (dist[a] != d) continue;
                foreach (var (side, b) in TempleRules.Neighbours[a])
                {
                    if (!t[b].Empty && IsEnd(t[b].Room)) continue;
                    if (!t[a].Empty && !t[b].Empty && !TempleRules.Linked(t, a, side, b)) continue;
                    var before = back ? t[b] : t[a]; var after = back ? t[a] : t[b];
                    Arrive(b, d + Cost(t, b) + (!before.Empty && before.Room != TempleRoom.Path && after.Empty ? afterRoom : 0), a);
                }
            }
        return new Reach(dist, from, count);
    }

    private sealed class State
    {
        public required TempleCell[] T; public required Reach Go;
        public int Key, Architect, Atziri, PathOnly, ToArchitect, ToKey = Far, Missing, Cards, Next;
        public int[] Ends = Array.Empty<int>();
        public bool Ready => Missing == 0;
        public bool LosesKey => Key >= 0 && ToKey == 0 && Atziri > 0;
    }

    private static State Look(TempleCell[] board)
    {
        var t = TempleRules.Convert(board);
        var go = Distances(t, new[] { TempleRules.EntranceCell });
        var s = new State { T = t, Go = go, Key = Array.FindIndex(t, x => x.Room == TempleRoom.RoyalAccessChamber), Architect = Array.FindIndex(t, x => x.Room == TempleRoom.Architect), Atziri = go.Dist[Door] };
        int AtDoor(int i) => i < 0 ? -1 : Least(go.Dist, i);
        var firm = Distances(t, new[] { TempleRules.EntranceCell }, false, Far).Dist;
        s.PathOnly = Math.Min(Far, firm[Door]) + (s.Key >= 0 ? firm[Least(firm, s.Key)] : s.Architect >= 0 ? firm[Least(firm, s.Architect)] : 0);
        s.ToArchitect = s.Architect < 0 ? Far : go.Dist[AtDoor(s.Architect)];
        if (s.Key >= 0)
        {
            s.ToKey = go.Dist[AtDoor(s.Key)];
            var fromKey = Distances(t, Around(s.Key), true); var fromDoor = Distances(t, new[] { Door }, true);
            s.Missing = s.Cards = Far;
            for (var i = 0; i < TempleRules.Cells; i++)
            {
                if (go.Dist[i] == Far || fromKey.Dist[i] == Far || fromDoor.Dist[i] == Far) continue;
                var m = go.Dist[i] + fromKey.Dist[i] + fromDoor.Dist[i] - 2 * Cost(t, i);
                if (m < s.Missing) { s.Missing = m; s.Cards = go.Count[i] + fromKey.Count[i] + fromDoor.Count[i] - 2 * Cost(t, i); }
            }
            s.Next = s.ToArchitect;
            s.Ends = s.Missing != 0 ? new[] { Door, AtDoor(s.Key) } : new[] { Door };
        }
        else
        {
            s.Missing = s.Architect < 0 ? s.Atziri : s.ToArchitect;
            var goal = s.Architect < 0 ? Door : AtDoor(s.Architect);
            s.Cards = go.Dist[goal] == Far ? Far : go.Count[goal];
            s.Next = s.Atziri;
            s.Ends = s.Missing != 0 ? new[] { AtDoor(s.Architect < 0 ? Door : s.Architect), Door } : new[] { Door };
        }
        return s;
    }

    private static int Tip(Reach go, int i)
    {
        var a = i < 0 || go.Dist[i] == Far ? -1 : i;
        while (a >= 0 && go.Dist[a] > 0) a = go.From[a];
        return a;
    }

    /// <summary>How many cells hang loose without <paramref name="cut"/>: they fall before it does.</summary>
    private static int Behind(State s, int cut)
    {
        if (cut < 0 || cut == TempleRules.EntranceCell) return 0;
        var linked = s.Go.Dist.Count(d => d == 0);
        var seen = new HashSet<int> { TempleRules.EntranceCell };
        var todo = new Stack<int>(); todo.Push(TempleRules.EntranceCell);
        while (todo.TryPop(out var a))
            foreach (var (side, b) in TempleRules.Neighbours[a])
                if (b != cut && !seen.Contains(b) && s.Go.Dist[b] == 0 && TempleRules.Linked(s.T, a, side, b)) { seen.Add(b); todo.Push(b); }
        return linked - 1 - seen.Count;
    }

    private static (int Rooms, int Restricted) LinkedRooms(State s)
    {
        int rooms = 0, restricted = 0;
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            var r = s.T[i].Room;
            if (r is TempleRoom.None or TempleRoom.Path or TempleRoom.Unknown) continue;
            if (!IsEnd(r)) rooms += s.Go.Dist[i] == 0 ? 1 : 0;
            else if (Around(i).Any(v => s.Go.Dist[v] == 0 && !s.T[v].Empty)) { if (r == TempleRoom.Architect) rooms++; else restricted++; }
        }
        return (rooms, restricted);
    }

    public double Score(TempleCell[] t, int[] boosts)
    {
        var s = Look(t);
        var (rooms, restricted) = LinkedRooms(s);
        var bait = s.Ready ? BaitBoss : BaitNoBoss;
        double n = -1000.0 * s.Missing - 100.0 * s.PathOnly - (s.Ready ? 120.0 : 60.0) * s.Next;
        if (s.LosesKey) n -= 3000;
        var k = 0;
        foreach (var p in s.Ends.Select(p => Tip(s.Go, p)).Distinct()) n += bait.Take(Math.Max(0, Behind(s, p))).Sum() / ++k;
        return n - 4 * rooms - (s.Ready ? 0 : 8 * restricted) + 10 * _coin(t, boosts);
    }

    private static HashSet<int> Trail(State s, int goal)
    {
        var cells = new HashSet<int>();
        for (var a = goal < 0 || s.Go.Dist[goal] == Far ? -1 : goal; a >= 0; a = s.Go.From[a]) cells.Add(a);
        return cells;
    }
    private static HashSet<int> TrailTo(State s, int room) => room < 0 ? new() : Trail(s, Least(s.Go.Dist, room));

    /// <summary>What the card placed on a cell of the final board is for.</summary>
    public Func<int, TempleRole> Roles(TempleCell[] final)
    {
        var s = Look(final);
        var now = s.Key >= 0 ? TrailTo(s, s.Key) : s.Architect >= 0 ? TrailTo(s, s.Architect) : Trail(s, Door);
        if (s.Key >= 0) now.UnionWith(Trail(s, Door));
        var later = s.Key >= 0 ? TrailTo(s, s.Architect) : Trail(s, Door);
        return i =>
        {
            if (now.Contains(i)) return TempleRole.Line;
            if (later.Contains(i)) return TempleRole.Next;
            var without = (TempleCell[])final.Clone(); without[i] = default;
            return Look(without).PathOnly > s.PathOnly ? TempleRole.Line : TempleRole.Bait;
        };
    }

    private static TempleRole AdviceFor(TempleRoom r) => r == TempleRoom.RoyalAccessChamber ? TempleRole.Key
        : r is TempleRoom.CurrencyVault or TempleRoom.TabletsVault or TempleRoom.UniquesVault or TempleRoom.LineageGemsVault or TempleRoom.AugmentsVault ? TempleRole.NearLine
        : TempleRules.IsRestricted(r) ? TempleRole.Corner : TempleRole.None;

    private static int Apart(int a, int b) => Math.Abs(a % TempleRules.N - b % TempleRules.N) + Math.Abs(a / TempleRules.N - b / TempleRules.N);

    /// <summary>The run's summary and, on the Architect's console with a card in hand, where that card goes among the cells the game
    /// allows (<paramref name="allowed"/>).</summary>
    public (TempleRun Run, (int Card, int Cell, TempleRole Role)? Place) Run(TempleCell[] final, IReadOnlyList<TempleCard> cards, IReadOnlyList<int> allowed, bool console)
    {
        var s = Look(final);
        var (rooms, restricted) = LinkedRooms(s);
        var total = rooms + restricted;
        var run = new TempleRun(s.Key >= 0 ? TempleStage.Atziri : TempleStage.Architect, s.Cards, total, total / 2, s.LosesKey, null);
        if (!console) return (run, null);
        run = run with { Stage = cards.Any(c => c.Room == TempleRoom.RoyalAccessChamber) ? TempleStage.KeyConsole : TempleStage.Console, Advice = cards.Select(c => AdviceFor(c.Room)).ToList() };
        var k = cards.ToList().FindIndex(c => c.InHand);
        var role = k < 0 ? TempleRole.None : AdviceFor(cards[k].Room);
        var free = allowed.Where(i => final[i].Empty).ToList();
        if (role == TempleRole.None || free.Count == 0) return (run, null);
        var line = Trail(s, Door);
        if (s.Key >= 0) line.UnionWith(TrailTo(s, s.Key));
        if (s.Architect >= 0) line.UnionWith(TrailTo(s, s.Architect));
        if (line.Count == 0) line.Add(Door);
        var options = free.Select(i =>
        {
            var t = (TempleCell[])final.Clone(); t[i] = new TempleCell(cards[k].Room);
            var v = Look(t);
            return (Cell: i, Cost: role == TempleRole.Key ? v.Missing : v.Missing + v.Next, v.Cards, Alone: v.LosesKey ? 1 : 0, Off: line.Min(j => Apart(i, j)), Atziri: Apart(i, Door));
        });
        var best = (role switch
        {
            TempleRole.Key => options.OrderBy(o => o.Cost).ThenBy(o => o.Alone).ThenBy(o => o.Atziri),
            TempleRole.NearLine => options.OrderBy(o => o.Cost).ThenBy(o => o.Off).ThenBy(o => o.Atziri),
            _ => options.OrderBy(o => o.Cost).ThenByDescending(o => o.Off),
        }).First();
        if (role == TempleRole.Key) run = run with { Missing = best.Cards };
        return (run, (k, best.Cell, role));
    }
}
