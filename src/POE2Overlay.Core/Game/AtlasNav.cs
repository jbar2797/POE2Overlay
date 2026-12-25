namespace POE2Overlay.Core.Game;

/// <summary>
/// Atlas auto-routing ("Nav" rules) — the single implementation shared by the overlay (RadarApp.UpdateAtlas)
/// and the Research probe (<c>--atlas-nav-debug</c>), so what the probe reports is exactly what the overlay draws.
/// Pure logic over a <see cref="Poe2Atlas.ReadNodes"/> snapshot + the cached connection graph; no memory reads.
/// </summary>
public static class AtlasNav
{
    /// <summary>A node matches a rule set if its map name, one of its content tags, its map-archetype KIND
    /// (Citadel/Boss/Tower/Unique/Merchant), its maps.json type, or one of its maps.json tags is in the set.
    /// Returns the matched token (drives label + colour), or null.</summary>
    public static string? Match(ISet<string> set, in Poe2Atlas.AtlasNodeLive nd)
    {
        if (set.Count == 0) return null;
        // Map NAME: a plain name matches normal maps (and ocean-only unique maps such as The Jade Isles) but NOT an
        // Expedition-area island that merely shares a normal map's display name — those match "Island:<name>" only
        // (AtlasNodeLive.RuleName). "Expedition Island" matches every island.
        if (!string.IsNullOrEmpty(nd.MapName) && set.Contains(nd.RuleName)) return nd.RuleName;
        if (nd.IsExpeditionIsland && set.Contains(Poe2Atlas.AtlasNodeLive.ExpeditionIslandTag)) return Poe2Atlas.AtlasNodeLive.ExpeditionIslandTag;
        // Internal MapId too (e.g. a rule saved as "MapMothersoul_Female"), so id-keyed rules still match.
        if (!string.IsNullOrEmpty(nd.MapCode) && set.Contains(nd.MapCode)) return nd.MapCode;
        if (!string.IsNullOrEmpty(nd.EndgameRowId) && nd.EndgameRowId != nd.MapCode && set.Contains(nd.EndgameRowId)) return nd.EndgameRowId;
        if (nd.Tags is { Count: > 0 }) foreach (var t in nd.Tags) if (set.Contains(t)) return t;
        if (!string.IsNullOrEmpty(nd.Kind) && nd.Kind != "Normal" && set.Contains(nd.Kind)) return nd.Kind;
        if (!string.IsNullOrEmpty(nd.MapType) && set.Contains(nd.MapType)) return nd.MapType;
        if (nd.MapDataTags is { Count: > 0 }) foreach (var t in nd.MapDataTags) if (set.Contains(t)) return t;
        return null;
    }

    /// <summary>What to write next to a node a rule matched. A rule on a whole category (the kind "Citadel", a map type, "Expedition
    /// Island") or on an internal id says less than the map itself, so the map's name wins: "The Iron Citadel", not "Citadel". A rule on
    /// a map name or on rolled content keeps its own text.</summary>
    public static string Label(string matched, in Poe2Atlas.AtlasNodeLive nd)
    {
        if (string.IsNullOrEmpty(nd.MapName)) return matched;
        bool Is(string? s) => string.Equals(s, matched, StringComparison.OrdinalIgnoreCase);
        var broad = Is(nd.Kind) || Is(nd.MapType) || Is(nd.MapCode) || Is(nd.EndgameRowId) || Is(Poe2Atlas.AtlasNodeLive.ExpeditionIslandTag);
        if (!broad && nd.MapDataTags is { Count: > 0 }) foreach (var t in nd.MapDataTags) broad |= Is(t);
        return broad ? nd.MapName : matched;
    }

    /// <summary>Player-hideout reward filter: a comma-separated list of case-insensitive substrings matched against
    /// the reward display text, reward id and owner. Empty/blank filter ⇒ every player hideout. Non-player-hideout
    /// nodes never match.</summary>
    public static bool MatchHideoutFilter(string? filter, in Poe2Atlas.AtlasNodeLive nd)
    {
        if (!nd.IsPlayerHideout) return false;
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var any = false;
        foreach (var raw in filter.Split(','))
        {
            var t = raw.Trim();
            if (t.Length == 0) continue;
            any = true;
            if ((nd.HideoutReward?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false)
                || (nd.HideoutRewardId?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false)
                || (nd.HideoutOwner?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false)) return true;
        }
        return !any;   // filter was only commas/blanks ⇒ treat as empty
    }

    /// <summary>"Owner · Reward" label for a player hideout node (null for any other node).</summary>
    public static string? HideoutLabel(in Poe2Atlas.AtlasNodeLive nd)
    {
        if (!nd.IsPlayerHideout) return null;
        var owner = string.IsNullOrEmpty(nd.HideoutOwner) ? "Player Hideout" : nd.HideoutOwner;
        return string.IsNullOrEmpty(nd.HideoutReward) ? owner : $"{owner} · {nd.HideoutReward}";
    }

    /// <summary>Stable key for a player hideout's dashboard selection checkbox: the owner ("Name#1234") when
    /// known (survives the node moving on the grid), else "@x,y" (grid position).</summary>
    public static string HideoutKey(in Poe2Atlas.AtlasNodeLive nd)
        => !string.IsNullOrEmpty(nd.HideoutOwner) ? nd.HideoutOwner! : $"@{nd.GridX},{nd.GridY}";

    /// <summary>Route SOURCES: every map that can be run now (progress 1 or 2; completed maps are not in it, their open neighbours
    /// are). Falls back to the current-node marker when nothing is accessible (fresh atlas).</summary>
    public static List<(int X, int Y)> Sources(Poe2Atlas atlas, IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes, (int X, int Y)? curGrid)
        => Sources(atlas.GraphView(), nodes, curGrid);

    private static List<(int X, int Y)> Sources(IReadOnlyDictionary<(int X, int Y), List<(int, int)>> graph, IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes, (int X, int Y)? curGrid)
    {
        var src = new List<(int X, int Y)>();
        foreach (var n in nodes) if (n.Accessible && graph.ContainsKey(n.Grid)) src.Add(n.Grid);
        if (src.Count == 0 && curGrid is { } c && graph.ContainsKey(c)) src.Add(c);
        return src;
    }

    /// <summary>Hops = maps to run before the goal. For a goal with maps to finish first (<see cref="Needs"/>), Legs holds the lines to draw
    /// (they can branch), Stops those maps in the order to run them, and Path is the last leg.</summary>
    public sealed record GoalResult((int X, int Y) Goal, List<(int X, int Y)>? Path, int Hops, string Status,
        List<List<(int X, int Y)>>? Legs = null, List<(int X, int Y)>? Stops = null);

    /// <summary>Beams whose maps must ALL be finished before the target opens: the three Temporal Tethers of the Sacred Reservoir. In the
    /// other kinds (The Jade Isles, the Vaal Vault) what opens the map is in one of the linked maps, so the plain route already passes by.</summary>
    private const string AllNeededKind = "Sandstorm";

    /// <summary>The maps still to finish before <paramref name="goal"/> opens, in a fixed order; empty when nothing holds it.</summary>
    public static List<(int X, int Y)> Needs(IReadOnlyList<Poe2Atlas.AtlasLink> links, IReadOnlySet<(int X, int Y)> completed, (int X, int Y) goal)
        => links.Where(l => l.To == goal && l.Kind == AllNeededKind && !completed.Contains(l.From)).Select(l => l.From).Distinct().Order().ToList();

    /// <summary>Fewest-hops route from the nearest source to each goal (source…goal inclusive), reachable goals only. A route may end on a
    /// <paramref name="closed"/> map but never goes through one.</summary>
    public static Dictionary<(int X, int Y), List<(int X, int Y)>> ShortestRoutes(IReadOnlyDictionary<(int X, int Y), List<(int, int)>> graph,
        IEnumerable<(int, int)> sources, IEnumerable<(int, int)> goals, IReadOnlySet<(int X, int Y)>? closed = null)
    {
        var from = new Dictionary<(int X, int Y), (int X, int Y)>();   // a source comes from itself
        var queue = new Queue<(int X, int Y)>();
        foreach (var s in sources) if (graph.ContainsKey(s) && from.TryAdd(s, s)) queue.Enqueue(s);
        while (queue.TryDequeue(out var cur))
        {
            if (closed != null && closed.Contains(cur) && from[cur] != cur) continue;
            foreach (var nb in graph[cur]) if (graph.ContainsKey(nb) && from.TryAdd(nb, cur)) queue.Enqueue(nb);
        }
        var result = new Dictionary<(int X, int Y), List<(int X, int Y)>>();
        foreach (var goal in goals)
        {
            if (!from.ContainsKey(goal)) continue;
            var path = new List<(int X, int Y)> { goal };
            while (from[path[^1]] is var prev && prev != path[^1]) path.Add(prev);
            path.Reverse();
            result[goal] = path;
        }
        return result;
    }

    /// <summary>The fewest maps that finish every one of <paramref name="needs"/> and then reach <paramref name="goal"/>. A finished map opens
    /// all its neighbours for good, so the maps form a tree, not one line: each need joins at the closest map already in the plan or at any
    /// map open now. Every need is tried as the first one and the smallest plan wins; an order that gets stuck is skipped (a need may only be
    /// reachable through another). Null when no order works.</summary>
    public static GoalResult? RouteWithNeeds(IReadOnlyDictionary<(int X, int Y), List<(int, int)>> graph, IReadOnlyCollection<(int X, int Y)> open,
        IReadOnlyList<(int X, int Y)> needs, (int X, int Y) goal, IReadOnlySet<(int X, int Y)>? closed = null)
    {
        var shut = new HashSet<(int X, int Y)>(closed ?? new HashSet<(int X, int Y)>()) { goal };
        GoalResult? best = null;
        foreach (var firstNeed in needs)
        {
            var run = new List<(int X, int Y)>(); var inRun = new HashSet<(int X, int Y)>();
            var legs = new List<List<(int X, int Y)>>(); var stops = new List<(int X, int Y)>();
            var left = new HashSet<(int X, int Y)>(needs);
            while (left.Count > 0)
            {
                // From the plan the maps already in it are free; from an open map outside the plan that map has to be run too.
                var viaRun = ShortestRoutes(graph, run, left, shut);
                var viaOpen = ShortestRoutes(graph, open, left, shut);
                List<(int X, int Y)>? leg = null; var legCost = int.MaxValue;
                IEnumerable<(int X, int Y)> candidates = run.Count == 0 ? [firstNeed] : left.Order();
                foreach (var need in candidates)
                {
                    if (viaRun.TryGetValue(need, out var a) && a.Count - 1 < legCost) { leg = a; legCost = a.Count - 1; }
                    if (viaOpen.TryGetValue(need, out var b) && b.Count < legCost) { leg = b; legCost = b.Count; }
                }
                if (leg == null) break;
                legs.Add(leg);
                foreach (var map in leg) { if (inRun.Add(map)) run.Add(map); if (left.Remove(map)) stops.Add(map); }
            }
            if (left.Count > 0) continue;
            // The goal opens next to any finished map; from the last one run when several touch it.
            if (!ShortestRoutes(graph, Enumerable.Reverse(run), [goal], closed).TryGetValue(goal, out var last)) continue;
            legs.Add(last);
            foreach (var map in last) if (map != goal && inRun.Add(map)) run.Add(map);
            if (best == null || run.Count < best.Hops) best = new GoalResult(goal, last, run.Count, "ok", legs, stops);
        }
        return best;
    }

    /// <summary>One line from <paramref name="start"/> through every map that must be finished first to the goal (the F10 route), or null.</summary>
    public static List<(int X, int Y)>? LineWithNeeds(IReadOnlyDictionary<(int X, int Y), List<(int, int)>> graph, (int X, int Y) start,
        IReadOnlyList<(int X, int Y)> needs, (int X, int Y) goal, IReadOnlySet<(int X, int Y)>? closed = null)
    {
        if (RouteWithNeeds(graph, [start], needs, goal, closed) is not { Stops: { } stops }) return null;
        var shut = new HashSet<(int X, int Y)>(closed ?? new HashSet<(int X, int Y)>()) { goal };
        var line = new List<(int X, int Y)> { start };
        foreach (var stop in stops.Append(goal))
        {
            if (!ShortestRoutes(graph, [line[^1]], [stop], shut).TryGetValue(stop, out var part)) return null;
            line.AddRange(part.Skip(1));
        }
        return line;
    }

    public sealed record Plan(List<(int X, int Y)> Sources, List<(int X, int Y)> Goals, List<GoalResult> Results)
    {
        /// <summary>The goals that produce a drawable route (Status == "ok"), nearest first.</summary>
        public IEnumerable<GoalResult> Drawable => Results.Where(r => r.Status == "ok");
    }

    /// <summary>Solve routes from <see cref="Sources"/> to every non-completed node matching
    /// <paramref name="navSet"/>. Every goal gets a result with a reason (ok / not-in-graph / unreachable /
    /// too-many-hops / is-source / not-nearest / capped). <paramref name="nearestPerRule"/> keeps, for EACH tag of
    /// <paramref name="navSet"/> on its own, only the nearest routable node (one node that is the nearest of two tags gives
    /// one route) and ignores <paramref name="cap"/>, which otherwise limits the "ok" results (view readability).
    /// <paramref name="exclude"/> drops nodes from the goal set (e.g. player hideouts the user turned off).
    /// <paramref name="always"/> adds goals that match no tag and are never dropped by "nearest" (highlighted player hideouts).</summary>
    public static Plan Solve(Poe2Atlas atlas, IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes, ISet<string> navSet,
        int maxHops, (int X, int Y)? curGrid, int cap = 30, Func<Poe2Atlas.AtlasNodeLive, bool>? exclude = null,
        bool nearestPerRule = false, Func<Poe2Atlas.AtlasNodeLive, bool>? always = null)
        => Solve(atlas.GraphView(), atlas.Links, nodes, navSet, maxHops, curGrid, cap, exclude, nearestPerRule, always);

    /// <summary>Maps a beam points at that are not open yet: a route can end there, not go through.</summary>
    public static HashSet<(int X, int Y)> Closed(IReadOnlyList<Poe2Atlas.AtlasLink> links, IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes)
    {
        var closed = links.Select(l => l.To).ToHashSet();
        foreach (var n in nodes) if (n.Unlocked) closed.Remove(n.Grid);
        return closed;
    }

    public static HashSet<(int X, int Y)> CompletedGrids(IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes) => nodes.Where(n => n.Completed).Select(n => n.Grid).ToHashSet();

    /// <summary>The same over plain data (tests).</summary>
    public static Plan Solve(IReadOnlyDictionary<(int X, int Y), List<(int, int)>> graph, IReadOnlyList<Poe2Atlas.AtlasLink> links,
        IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes, ISet<string> navSet, int maxHops, (int X, int Y)? curGrid, int cap = 30,
        Func<Poe2Atlas.AtlasNodeLive, bool>? exclude = null, bool nearestPerRule = false, Func<Poe2Atlas.AtlasNodeLive, bool>? always = null)
    {
        var goals = new List<(int X, int Y)>();
        var goalNodes = new Dictionary<(int X, int Y), Poe2Atlas.AtlasNodeLive>();
        foreach (var n in nodes)
            if (!n.Completed && (Match(navSet, n) != null || always?.Invoke(n) == true) && (exclude == null || !exclude(n))) { goals.Add(n.Grid); goalNodes[n.Grid] = n; }
        var sources = goals.Count > 0 ? Sources(graph, nodes, curGrid) : new List<(int X, int Y)>();
        var results = new List<GoalResult>(goals.Count);
        if (goals.Count == 0) return new Plan(sources, goals, results);

        var closed = Closed(links, nodes); var completed = CompletedGrids(nodes);
        var routes = ShortestRoutes(graph, sources, goals, closed);
        var srcSet = new HashSet<(int X, int Y)>(sources);
        foreach (var g in goals)
        {
            if (!graph.ContainsKey(g)) { results.Add(new GoalResult(g, null, -1, "not-in-graph")); continue; }
            if (sources.Count == 0) { results.Add(new GoalResult(g, null, -1, "no-sources")); continue; }
            if (!srcSet.Contains(g) && Needs(links, completed, g) is { Count: > 0 } needs)
            {
                var r = RouteWithNeeds(graph, sources, needs, g, closed);
                results.Add(r == null ? new GoalResult(g, null, -1, "unreachable") : maxHops > 0 && r.Hops > maxHops ? r with { Status = "too-many-hops" } : r);
                continue;
            }
            if (!routes.TryGetValue(g, out var path)) { results.Add(new GoalResult(g, null, -1, "unreachable")); continue; }
            var hops = path.Count - 1;
            if (hops <= 0 || srcSet.Contains(g)) { results.Add(new GoalResult(g, path, hops, "is-source")); continue; }
            if (maxHops > 0 && hops > maxHops) { results.Add(new GoalResult(g, path, hops, "too-many-hops")); continue; }
            results.Add(new GoalResult(g, path, hops, "ok"));
        }
        results.Sort((a, b) => (a.Status == "ok" ? 0 : 1).CompareTo(b.Status == "ok" ? 0 : 1) is var c && c != 0 ? c
            : a.Hops.CompareTo(b.Hops) is var h && h != 0 ? h : a.Goal.CompareTo(b.Goal));   // ties: fixed order, so the pick never flips
        if (nearestPerRule)
        {
            // Match() reports only a node's FIRST token, so each tag is tested on its own: with "Boss" and "Matriarch
            // Hall" both ticked, a Matriarch Hall is still a candidate for the nearest Boss.
            var keep = new HashSet<(int X, int Y)>();
            foreach (var tag in navSet)
            {
                var one = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tag };
                foreach (var r in results)
                {
                    if (r.Status != "ok") break;   // "ok" results come first, nearest first
                    if (Match(one, goalNodes[r.Goal]) == null) continue;
                    keep.Add(r.Goal);
                    break;
                }
            }
            if (always != null) foreach (var (g, n) in goalNodes) if (always(n)) keep.Add(g);
            for (var i = 0; i < results.Count; i++)
                if (results[i].Status == "ok" && !keep.Contains(results[i].Goal)) results[i] = results[i] with { Status = "not-nearest" };
            return new Plan(sources, goals, results);
        }
        var okSeen = 0;
        for (var i = 0; i < results.Count; i++)
            if (results[i].Status == "ok" && ++okSeen > cap) results[i] = results[i] with { Status = "capped" };
        return new Plan(sources, goals, results);
    }
}
