namespace POE2Overlay.Core.Game;

using NVec2 = System.Numerics.Vector2;

/// <summary>
/// Grand Expedition route planner (v2). PURE LOGIC — no memory reads: given the detonator / placed-explosive chain,
/// the Verisium remnants (with their propagated runes), the WEIGHTED unearth targets (ordinary ExpeditionMarker, reward
/// chests by type, ExpeditionRelic), the explosive budget and (optionally) a walkability predicate, it plans where to
/// put the remaining explosives.
///
/// <para>Model (validated live 2026-12-19, all distances in GRID units): each explosive must be within
/// <c>Range</c> of the previous one (the first one from the detonator); an explosion activates a remnant / unearths a
/// marker when it is within <c>Radius</c> of the explosive. Chain order = placement order. Terrain (user rules, not
/// measured): an explosive can't sit on a non-walkable cell; the fuse needs a free path that may bend — a leg is valid
/// when its straight segment is walkable, else when a bounded grid path (A*, octile) of length ≤ <c>Range</c> exists
/// (the bend consumes range — conservative). Blasts are assumed to reach through walls (<see cref="BlastIgnoresWalls"/>).</para>
///
/// <para>Algorithm: (1) remnants/targets already inside a placed explosion are done; their propagated runes count as
/// used. (2) Order the pending remnants by minimising <c>explosives + TierWeight·Σ position·marginalTier</c>
/// (exhaustive for ≤7 remnants, else nearest-neighbour + swap/relocate/2-opt local search). (3) Walk the order: each
/// leg needs k = ⌈(d − cover)/Range⌉ explosives; every step samples candidate points around the evenly-spaced straight
/// line point that keep the rest of the leg reachable, are walkable and fuse-reachable, and picks the one with the best
/// NEW weighted coverage minus <c>OverlapPenalty × (overlap with earlier blast circles)</c>; a terrain-blocked leg falls
/// back to the reachable point closest to the remnant (unreachable after a few extra steps → reported, re-planned
/// without it). (4) Over budget → drop the remnant with the lowest <see cref="Remnant.Value"/> per explosive it costs
/// (never a <see cref="Remnant.Priority"/> one while a non-priority remnant can still go) and re-plan. (5) Leftover
/// explosives chase weighted targets (1-step greedy, else a 2-step look-ahead "bridge" toward a far chest). (5b) Trade
/// pass: a non-priority remnant is dropped only when the plan without it is worth MORE (objective = Σ remnant
/// <see cref="Remnant.Value"/> + Σ covered target weight, same units) by at least <see cref="TradeMargin"/>. (6) Local improvement: nudge each
/// planned explosive on a shrinking 8-direction grid, keeping every leg legal and every point's remnant set unchanged
/// (so the activation order can't change), while the weighted union coverage − overlap penalty improves. Bounded by
/// <see cref="Input.ImproveMs"/> + pass caps; A* bounded by per-search and per-plan expansion budgets.</para>
/// </summary>
public static class ExpeditionPlanner
{
    // ── rune tiers (Fubgun 1.0): Opulent SS; Power/Death/Bond S; Time/Oath/Rebirth A; other rare B; other normal C ──
    private static readonly HashSet<string> RareRunes = new(StringComparer.OrdinalIgnoreCase)
        { "Power", "Death", "Bond", "Time", "Oath", "Soul", "Life", "Sky", "Earth", "Ward", "Bait" };

    /// <summary>Tier score of a rune by name: SS=5, S=4, A=3, B=2 (other rare), C=1 (other normal), 0 = unknown.</summary>
    public static int RuneTier(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('#')) return 0;
        return name.ToLowerInvariant() switch
        {
            "opulent" => 5,
            "power" or "death" or "bond" => 4,
            "time" or "oath" or "rebirth" => 3,
            _ => RareRunes.Contains(name) ? 2 : 1,
        };
    }

    public static string TierLabel(int t) => t switch { 5 => "SS", 4 => "S", 3 => "A", 2 => "B", 1 => "C", _ => "?" };

    /// <summary>A pending remnant. <see cref="PropRunes"/> = catalog rune indices that propagate (-1 = unknown);
    /// <see cref="Value"/> = what activating it is worth, in the SAME units as <see cref="Target.Weight"/> (the overlay
    /// converts the best offered reward's price: divines × a weight-per-divine, + a small rune-tier bonus) — it is a term of
    /// the objective, so a valuable remnant outweighs chests; <see cref="Priority"/> = high-value remnant: never dropped for
    /// budget while a non-priority remnant can be dropped instead, and never traded for chests.</summary>
    public sealed record Remnant(uint Id, NVec2 Pos, IReadOnlyList<int> PropRunes, IReadOnlyList<int> PropTiers, double Value,
                                 bool Priority = false);

    /// <summary>An unearth target with its weight (ordinary marker 1, chests by type, relic — caller-defined).</summary>
    public readonly record struct Target(uint Id, NVec2 Pos, float Weight);

    /// <summary>Planner input. <see cref="Walkable"/> (grid x, y → walkable) enables the terrain rules (null = open
    /// field); <see cref="OverlapPenalty"/> = weight units lost per fully-overlapped blast circle; <see cref="ImproveMs"/>
    /// = wall-clock cap of the local-improvement pass.</summary>
    public sealed record Input(
        NVec2 Detonator, IReadOnlyList<NVec2> Placed, IReadOnlyList<Remnant> Remnants, IReadOnlyList<Target> Targets,
        int Budget, float Range, float Radius, float TierWeight = 0.15f,
        Func<int, int, bool>? Walkable = null, float OverlapPenalty = DefaultOverlapPenalty, double ImproveMs = DefaultImproveMs);

    /// <summary>One planned explosive (1-based <see cref="Number"/> within the plan) and what it newly covers.</summary>
    public sealed record Step(int Number, NVec2 Pos, IReadOnlyList<uint> Remnants, int Targets, float Weight);

    public sealed record Plan(
        IReadOnlyList<Step> Steps,
        IReadOnlyList<uint> Order,            // remnants in planned activation order (pending only)
        IReadOnlyList<uint> AlreadyCovered,   // remnants inside an already-placed explosion, placement order
        IReadOnlyList<uint> Dropped,          // remnants dropped for budget
        IReadOnlyList<(uint Id, int Rune)> DuplicateProps, // remnant propagating a rune that an earlier one already propagates
        int TargetsCovered, int TargetsTotal, int TargetsAlready, int Used, int Left, NVec2 Start)
    {
        /// <summary>Target ids newly covered by the planned steps (not by already-placed explosives).</summary>
        public IReadOnlyList<uint> CoveredTargets { get; init; } = Array.Empty<uint>();
        /// <summary>Σ weight of <see cref="CoveredTargets"/>.</summary>
        public float WeightCovered { get; init; }
        /// <summary>Σ <see cref="Remnant.Value"/> of the remnants the planned steps activate (objective = this + <see cref="WeightCovered"/>).</summary>
        public double RemnantValue { get; init; }
        /// <summary>Remnants the terrain rules made unreachable (no legal fuse path found within the search budget).</summary>
        public IReadOnlyList<uint> Unreachable { get; init; } = Array.Empty<uint>();
        /// <summary>Accepted local-improvement moves and the total compute time (diagnostics).</summary>
        public int ImproveMoves { get; init; }
        public double ComputeMs { get; init; }

        public static readonly Plan Empty = new(Array.Empty<Step>(), Array.Empty<uint>(), Array.Empty<uint>(),
            Array.Empty<uint>(), Array.Empty<(uint, int)>(), 0, 0, 0, 0, 0, NVec2.Zero);
    }

    private const float CoverMargin = 0.85f;      // aim the covering explosive inside 85% of the radius (position noise)
    public const float DefaultOverlapPenalty = 1f;
    public const double DefaultImproveMs = 25;

    /// <summary>TODO(live): whether a blast reaches targets through walls is unverified — assumed YES (pure radius).
    /// If it turns out walls block, add a line-of-sight test (same sampler as the fuse) to every coverage check.</summary>
    public const bool BlastIgnoresWalls = true;

    private const int ExtraLegSteps = 3;          // explosives allowed beyond the straight-line estimate on a blocked leg
    private const int MaxPathExpansionsPerSearch = 25_000;
    private const int MaxPathExpansionsPerPlan = 300_000;
    private const float FuseStartClearance = 3f;  // blocked cells this close to a leg's start are ignored (the object itself)
    private const int MaxImprovePasses = 12;
    private const float ProgressWeight = 0.002f;  // weight units per grid unit still to go (tie-break toward the remnant)
    private const int MaxSearchesPerStep = 4;     // fuse path searches (A*) per candidate selection; others need a clear segment
    private const float GeoMinProgress = 0.3f;    // a blocked-leg step must cut the walkable distance by ≥ 30% of the range
    private const float GeoWeight = 0.05f;        // weight units per walkable grid unit still to go on a blocked leg
    private const float CoverBonus = 1000f;       // on a blocked leg, a point that already covers the remnant wins
    private const int MaxGeoCells = 2_500_000;    // cap of a walkable-distance field (cells)
    /// <summary>A non-priority remnant is traded for leftover-explosive coverage only when that gains at least this much.</summary>
    public const double TradeMargin = 1.0;
    private const int MaxTradeTries = 3;          // remnants tried in the trade pass (each try = one more build)

    public static Plan Compute(Input inp)
    {
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var range = MathF.Max(10f, inp.Range);
        var radius = MathF.Max(5f, inp.Radius);
        var x = new Ctx(inp.Targets, radius, radius * CoverMargin, range, MathF.Max(0f, inp.OverlapPenalty), new Fuse(inp.Walkable, range));

        // (1) what the already-placed chain covers
        var placed = inp.Placed;
        var start = placed.Count > 0 ? placed[^1] : inp.Detonator;
        var startExplodes = placed.Count > 0;
        var targetCovered = new bool[inp.Targets.Count];
        var already = 0;
        for (var t = 0; t < inp.Targets.Count; t++)
            foreach (var p in placed)
                if (Covers(p, inp.Targets[t].Pos, radius)) { targetCovered[t] = true; already++; break; }

        var alreadyRem = new List<(uint id, int idx)>();
        var pending = new List<Remnant>();
        foreach (var r in inp.Remnants)
        {
            var first = -1;
            for (var i = 0; i < placed.Count; i++) if (Covers(placed[i], r.Pos, radius)) { first = i; break; }
            if (first >= 0) alreadyRem.Add((r.Id, first)); else pending.Add(r);
        }
        alreadyRem.Sort((a, b) => a.idx != b.idx ? a.idx.CompareTo(b.idx) : a.id.CompareTo(b.id));
        var usedRunes = new HashSet<int>();
        var byId = inp.Remnants.ToDictionary(r => r.Id);
        foreach (var (id, _) in alreadyRem) foreach (var ru in byId[id].PropRunes) if (ru >= 0) usedRunes.Add(ru);

        // (2)+(3)+(4)+(5) order, build, drop until it fits the budget (terrain-unreachable remnants are set aside first),
        // then the leftover explosives chase targets
        var budget = Math.Max(0, inp.Budget);
        var dropped = new List<uint>();
        var unreachable = new List<uint>();
        Assembled Assemble(List<Remnant> set)
        {
            var order = OrderRemnants(set, start, startExplodes, range, x.Cover, inp.TierWeight, usedRunes);
            var b = Build(order, start, startExplodes, x, (bool[])targetCovered.Clone(), new List<NVec2>(placed));
            var pts0 = b.Pts; var cov0 = b.Covered;
            if (b.Unreachable.Count == 0 && pts0.Count <= budget)
            {
                var circ = new List<NVec2>(placed); circ.AddRange(pts0);
                var left0 = budget - pts0.Count;
                var c0 = pts0.Count > 0 ? pts0[^1] : start;
                while (left0 > 0 && FreeStep(c0, left0, x, cov0, circ) is { } next)
                {
                    Mark(next, x, cov0);
                    pts0.Add(next); circ.Add(next); c0 = next; left0--;
                }
            }
            double obj = 0;
            for (var t = 0; t < cov0.Length; t++) if (cov0[t] && !targetCovered[t]) obj += inp.Targets[t].Weight;
            foreach (var id in b.ActivationOrder) if (byId.TryGetValue(id, out var rr)) obj += rr.Value;
            return new Assembled(order, pts0, b.Unreachable, obj);
        }
        Assembled best;
        while (true)
        {
            best = Assemble(pending);
            if (best.Unreachable.Count > 0)
            {
                foreach (var id in best.Unreachable) { pending.RemoveAll(r => r.Id == id); unreachable.Add(id); }
                continue;
            }
            if (best.Pts.Count <= budget || pending.Count == 0) break;
            var worst = DropCandidate(pending, best.Order, start, startExplodes, range, x.Cover);
            pending.Remove(worst); dropped.Add(worst.Id);
        }

        // (5b) trade pass: drop a cheap (non-priority) remnant only when the explosives it frees are worth MORE elsewhere
        // (value-per-explosive order, bounded tries; an accepted trade restarts from the cheapest)
        for (var tries = 0; tries < MaxTradeTries && best.Pts.Count <= budget; tries++)
        {
            var order0 = best.Order;
            var full = Legs(order0, start, startExplodes, range, x.Cover);
            var cand = pending.Where(r => !r.Priority)
                .OrderBy(r => r.Value / Math.Max(0.5, full - Legs(order0.Where(o => o.Id != r.Id).ToList(), start, startExplodes, range, x.Cover)))
                .ThenBy(r => r.Id).Skip(tries).FirstOrDefault();
            if (cand is null) break;
            var without = pending.Where(r => r.Id != cand.Id).ToList();
            var alt = Assemble(without);
            if (alt.Unreachable.Count > 0 || alt.Pts.Count > budget || alt.Objective < best.Objective + TradeMargin) continue;
            pending = without; dropped.Add(cand.Id); best = alt; tries = -1;
        }
        var pts = best.Pts;

        // (6) local improvement (bounded), then the final step records
        var deadline = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(System.Diagnostics.Stopwatch.Frequency * Math.Max(0.0, inp.ImproveMs) / 1000.0);
        var moves = Improve(pts, start, placed, inp.Remnants, x, deadline);

        var cov = (bool[])targetCovered.Clone();
        var remDone = new HashSet<uint>(alreadyRem.Select(a => a.id));
        var activation = new List<uint>();
        var steps = new List<Step>(pts.Count);
        var coveredIds = new List<uint>();
        float wsumAll = 0f;
        double remValue = 0;
        foreach (var p in pts)
        {
            var hit = new List<uint>();
            foreach (var r in inp.Remnants)   // incl. dropped/unreachable ones a blast happens to reach anyway
                if (!remDone.Contains(r.Id) && Covers(p, r.Pos, radius)) { remDone.Add(r.Id); hit.Add(r.Id); activation.Add(r.Id); remValue += r.Value; }
            var n = 0; var w = 0f;
            for (var t = 0; t < inp.Targets.Count; t++)
                if (!cov[t] && Covers(p, inp.Targets[t].Pos, radius)) { cov[t] = true; n++; w += inp.Targets[t].Weight; coveredIds.Add(inp.Targets[t].Id); }
            wsumAll += w;
            steps.Add(new Step(steps.Count + 1, p, hit, n, w));
        }
        dropped.RemoveAll(remDone.Contains);
        unreachable.RemoveAll(remDone.Contains);

        // duplicate propagation along the final chain (already-covered first, then the planned order)
        var dups = new List<(uint, int)>();
        var seen = new HashSet<int>();
        foreach (var (id, _) in alreadyRem) foreach (var ru in byId[id].PropRunes) if (ru >= 0 && !seen.Add(ru)) dups.Add((id, ru));
        foreach (var id in activation) foreach (var ru in byId[id].PropRunes) if (ru >= 0 && !seen.Add(ru)) dups.Add((id, ru));

        var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return new Plan(steps, activation, alreadyRem.Select(a => a.id).ToList(), dropped, dups,
            coveredIds.Count, inp.Targets.Count, already, steps.Count, Math.Max(0, budget - steps.Count), start)
        {
            CoveredTargets = coveredIds, WeightCovered = wsumAll, RemnantValue = remValue, Unreachable = unreachable,
            ImproveMoves = moves, ComputeMs = ms,
        };
    }

    // ── helpers for a frozen plan (used by the overlay between re-plans) ─────────────────────────────────

    /// <summary>Match each newly placed explosive (placement order) to the nearest not-yet-matched planned point within
    /// <paramref name="tolerance"/>. Returns, per placed explosive, the index into <paramref name="planned"/> or -1 when
    /// it deviates (→ the caller re-plans with the placed chain as the fixed prefix).</summary>
    public static int[] MatchPlaced(IReadOnlyList<NVec2> planned, IReadOnlyList<NVec2> placed, float tolerance)
    {
        var res = new int[placed.Count];
        var used = new bool[planned.Count];
        var tol2 = tolerance * tolerance;
        for (var i = 0; i < placed.Count; i++)
        {
            var best = -1; var bd = float.MaxValue;
            for (var j = 0; j < planned.Count; j++)
            {
                if (used[j]) continue;
                var d = NVec2.DistanceSquared(placed[i], planned[j]);
                if (d <= tol2 && d < bd) { bd = d; best = j; }
            }
            res[i] = best;
            if (best >= 0) used[best] = true;
        }
        return res;
    }

    /// <summary>Whether the remaining planned chain is still legal from <paramref name="start"/> (the last placed
    /// explosive): every leg within range (the first one gets <paramref name="firstLegSlack"/> extra — the player placed
    /// within the match tolerance, and the game itself caps the next placement) and fuse-reachable under the terrain rules.</summary>
    public static bool ChainLegal(NVec2 start, IReadOnlyList<NVec2> pts, float range, Func<int, int, bool>? walkable, float firstLegSlack = 0f)
    {
        if (pts.Count == 0) return true;
        range = MathF.Max(10f, range);
        if (!new Fuse(walkable, range + MathF.Max(0f, firstLegSlack)).Leg(start, pts[0])) return false;
        var fuse = new Fuse(walkable, range);
        for (var i = 1; i < pts.Count; i++)
            if (!fuse.Leg(pts[i - 1], pts[i])) return false;
        return true;
    }

    // ── shared context ─────────────────────────────────────────────────────────────────────────────────
    private sealed record Ctx(IReadOnlyList<Target> Targets, float Radius, float Cover, float Range, float Lambda, Fuse Fuse)
    {
        private readonly Dictionary<uint, GeoField> _geo = new();

        /// <summary>The walkable-distance field toward remnant <paramref name="r"/> (cached per plan; rebuilt when
        /// <paramref name="from"/> lies outside the cached field's box).</summary>
        public GeoField GeoFor(Remnant r, NVec2 from)
        {
            if (_geo.TryGetValue(r.Id, out var g) && g.Contains(from)) return g;
            // the margin grows while the chain point can't reach the remnant inside the box (detour around a wall/water)
            for (var margin = Range; ; margin *= 2f)
            {
                g = new GeoField(Fuse.Walk!, r.Pos, from, margin);
                if (g.Near(from) < float.MaxValue || margin >= Range * 4f) break;
            }
            _geo[r.Id] = g;
            return g;
        }

        // spatial buckets (cell = radius) so a coverage query only looks at the targets in the 3×3 cells around it
        private Dictionary<long, List<int>>? _buckets;
        private static long Key(int bx, int by) => ((long)bx << 32) | (uint)by;

        /// <summary>Indices of the targets that can lie within <paramref name="reach"/> (≤ 2·radius) of <paramref name="c"/>.</summary>
        public IEnumerable<int> Near(NVec2 c, float reach = 0f)
        {
            if (_buckets is null)
            {
                _buckets = new Dictionary<long, List<int>>();
                for (var t = 0; t < Targets.Count; t++)
                {
                    var k = Key(Fuse.Cell(Targets[t].Pos.X / Radius), Fuse.Cell(Targets[t].Pos.Y / Radius));
                    if (!_buckets.TryGetValue(k, out var l)) _buckets[k] = l = new List<int>();
                    l.Add(t);
                }
            }
            var span = reach > Radius ? 2 : 1;
            int cx = Fuse.Cell(c.X / Radius), cy = Fuse.Cell(c.Y / Radius);
            for (var by = cy - span; by <= cy + span; by++)
                for (var bx = cx - span; bx <= cx + span; bx++)
                    if (_buckets.TryGetValue(Key(bx, by), out var l))
                        foreach (var t in l) yield return t;
        }
    }

    /// <summary>Blast coverage test (pure radius — see <see cref="BlastIgnoresWalls"/>).</summary>
    private static bool Covers(NVec2 blast, NVec2 p, float radius) => NVec2.DistanceSquared(blast, p) <= radius * radius;

    /// <summary>Fraction of a blast circle's area shared with another circle of the same radius at distance d.</summary>
    private static float LensFrac(float d, float r)
    {
        if (d >= 2f * r) return 0f;
        if (d <= 1e-4f) return 1f;
        var a = 2f * r * r * MathF.Acos(d / (2f * r)) - 0.5f * d * MathF.Sqrt(4f * r * r - d * d);
        return a / (MathF.PI * r * r);
    }

    private static float Overlap(NVec2 c, List<NVec2> circles, float r)
    {
        var s = 0f;
        foreach (var o in circles) s += LensFrac(NVec2.Distance(c, o), r);
        return s;
    }

    private static float Gain(NVec2 c, Ctx x, bool[] covered)
    {
        float w = 0f;
        foreach (var t in x.Near(c))
            if (!covered[t] && Covers(c, x.Targets[t].Pos, x.Radius)) w += x.Targets[t].Weight;
        return w;
    }

    private static void Mark(NVec2 c, Ctx x, bool[] covered)
    {
        foreach (var t in x.Near(c))
            if (!covered[t] && Covers(c, x.Targets[t].Pos, x.Radius)) covered[t] = true;
    }

    // ── ordering ───────────────────────────────────────────────────────────────────────────────────────
    private static int LegCount(NVec2 from, bool fromExplodes, NVec2 to, float range, float cover)
    {
        var d = NVec2.Distance(from, to);
        if (fromExplodes && d <= cover) return 0;
        return Math.Max(1, (int)MathF.Ceiling(MathF.Max(0f, d - cover) / range));
    }

    /// <summary>Approximate end point of a leg (where its covering explosive lands): on the straight line, `cover` short.</summary>
    private static NVec2 LegEnd(NVec2 from, NVec2 to, float cover, int k)
    {
        if (k == 0) return from;
        var d = NVec2.Distance(from, to);
        if (d <= cover || d < 1e-3f) return from;
        return from + (to - from) * ((d - cover) / d);
    }

    /// <summary>Explosives the straight-line leg estimate needs to activate <paramref name="o"/> in that order.</summary>
    private static int Legs(IReadOnlyList<Remnant> o, NVec2 start, bool startExplodes, float range, float cover)
    {
        var n = 0; var cur = start; var curExp = startExplodes;
        foreach (var r in o)
        {
            var k = LegCount(cur, curExp, r.Pos, range, cover);
            n += k; cur = LegEnd(cur, r.Pos, cover, k); curExp = curExp || k > 0;
        }
        return n;
    }

    /// <summary>Over budget: the remnant to drop = lowest <see cref="Remnant.Value"/> per explosive its removal saves (leg
    /// estimate along the current order), among the non-priority remnants while any is left (a priority one goes only
    /// when nothing else can); tie → farthest from the start, then id.</summary>
    private static Remnant DropCandidate(List<Remnant> pending, IReadOnlyList<Remnant> order, NVec2 start, bool startExplodes, float range, float cover)
    {
        var group = pending.Any(r => !r.Priority) ? pending.Where(r => !r.Priority).ToList() : pending;
        var full = Legs(order, start, startExplodes, range, cover);
        return group
            .OrderBy(r => r.Value / Math.Max(0.5, full - Legs(order.Where(o => o.Id != r.Id).ToList(), start, startExplodes, range, cover)))
            .ThenByDescending(r => NVec2.Distance(start, r.Pos)).ThenBy(r => r.Id).First();
    }

    private static double OrderCost(IReadOnlyList<Remnant> o, NVec2 start, bool startExplodes, float range, float cover,
                                    float tierWeight, HashSet<int> usedRunes)
    {
        double cost = 0;
        var cur = start; var curExp = startExplodes;
        var used = new HashSet<int>(usedRunes);
        for (var i = 0; i < o.Count; i++)
        {
            var k = LegCount(cur, curExp, o[i].Pos, range, cover);
            cost += k;
            cur = LegEnd(cur, o[i].Pos, cover, k); curExp = curExp || k > 0;
            var tier = 0;
            for (var j = 0; j < o[i].PropRunes.Count; j++)
            {
                var ru = o[i].PropRunes[j];
                if (ru >= 0 && !used.Add(ru)) continue;      // repeated rune: no value
                tier += j < o[i].PropTiers.Count ? o[i].PropTiers[j] : 0;
            }
            cost += tierWeight * i * tier;
        }
        return cost;
    }

    private static List<Remnant> OrderRemnants(List<Remnant> rem, NVec2 start, bool startExplodes, float range, float cover,
                                               float tierWeight, HashSet<int> usedRunes)
    {
        var items = rem.OrderBy(r => r.Id).ToList();   // deterministic base order
        if (items.Count <= 1) return items;
        double Cost(List<Remnant> o) => OrderCost(o, start, startExplodes, range, cover, tierWeight, usedRunes);

        if (items.Count <= 7)
        {
            List<Remnant>? best = null; var bestC = double.MaxValue;
            foreach (var perm in Permutations(items))
            {
                var c = Cost(perm);
                if (c < bestC - 1e-9) { bestC = c; best = perm; }
            }
            return best ?? items;
        }

        // nearest neighbour from the start
        var nn = new List<Remnant>(); var left = new List<Remnant>(items); var cur = start;
        while (left.Count > 0)
        {
            var nx = left.OrderBy(r => NVec2.DistanceSquared(cur, r.Pos)).ThenBy(r => r.Id).First();
            nn.Add(nx); left.Remove(nx); cur = nx.Pos;
        }
        // local search: pair swaps, single relocations (or-opt) and segment reversals (2-opt) until no improvement
        var bestOrder = nn; var bc = Cost(nn);
        for (var iter = 0; iter < 200; iter++)
        {
            var improved = false;
            for (var i = 0; i < bestOrder.Count && !improved; i++)
                for (var j = 0; j < bestOrder.Count && !improved; j++)
                {
                    if (i == j) continue;
                    var sw = new List<Remnant>(bestOrder); (sw[i], sw[j]) = (sw[j], sw[i]);
                    var c = Cost(sw);
                    if (c < bc - 1e-9) { bestOrder = sw; bc = c; improved = true; continue; }
                    var mv = new List<Remnant>(bestOrder); var x = mv[i]; mv.RemoveAt(i); mv.Insert(j, x);
                    c = Cost(mv);
                    if (c < bc - 1e-9) { bestOrder = mv; bc = c; improved = true; continue; }
                    if (j > i + 1)
                    {
                        var rv = new List<Remnant>(bestOrder); rv.Reverse(i, j - i + 1);
                        c = Cost(rv);
                        if (c < bc - 1e-9) { bestOrder = rv; bc = c; improved = true; }
                    }
                }
            if (!improved) break;
        }
        return bestOrder;
    }

    private static IEnumerable<List<Remnant>> Permutations(List<Remnant> items)
    {
        var n = items.Count; var idx = Enumerable.Range(0, n).ToArray(); var c = new int[n];
        yield return idx.Select(i => items[i]).ToList();
        var k = 0;
        while (k < n)
        {
            if (c[k] < k)
            {
                if (k % 2 == 0) (idx[0], idx[k]) = (idx[k], idx[0]); else (idx[c[k]], idx[k]) = (idx[k], idx[c[k]]);
                yield return idx.Select(i => items[i]).ToList();
                c[k]++; k = 0;
            }
            else { c[k] = 0; k++; }
        }
    }

    // ── building the explosive chain ───────────────────────────────────────────────────────────────────
    private sealed record BuildResult(List<NVec2> Pts, bool[] Covered, List<uint> ActivationOrder, List<uint> Unreachable);
    /// <summary>One candidate plan for a remnant set: its order, the explosive points (incl. leftover/free steps when it
    /// fits the budget), the remnants terrain made unreachable and its objective (Σ activated remnant value + Σ new target weight).</summary>
    private sealed record Assembled(List<Remnant> Order, List<NVec2> Pts, List<uint> Unreachable, double Objective);

    private static BuildResult Build(List<Remnant> order, NVec2 start, bool startExplodes, Ctx x, bool[] covered, List<NVec2> circles)
    {
        var pts = new List<NVec2>();
        var remDone = new HashSet<uint>();
        var activation = new List<uint>();
        var unreachable = new List<uint>();
        var cur = start; var curExp = startExplodes;
        var cands = new List<(NVec2 c, float v, float dr)>(64);
        foreach (var r in order)
        {
            if (remDone.Contains(r.Id)) continue;
            var maxSteps = LegCount(cur, curExp, r.Pos, x.Range, x.Cover) + ExtraLegSteps;
            var taken = 0;
            GeoField? geo = null;   // built lazily, once terrain blocks the straight approach to this remnant
            while (!remDone.Contains(r.Id))
            {
                var k = LegCount(cur, curExp, r.Pos, x.Range, x.Cover);
                if (k == 0) { remDone.Add(r.Id); activation.Add(r.Id); break; }   // inside the previous blast's cover
                if (taken >= maxSteps) { unreachable.Add(r.Id); break; }
                NVec2? best = null;

                if (geo is null)
                {
                    var d = NVec2.Distance(cur, r.Pos);
                    var remainAfter = k - 1;
                    var s = MathF.Max(0f, d - x.Cover) / k;
                    var ideal = d < 1e-3f ? cur : cur + (r.Pos - cur) * (s / d);
                    var maxToR = x.Cover + remainAfter * x.Range;

                    // score every candidate (cheap), then test legality best-first (the fuse path search is the costly bit)
                    cands.Clear();
                    foreach (var c in Around(ideal, x.Range).Prepend(ideal))
                    {
                        var dr = NVec2.Distance(c, r.Pos);
                        if (dr > maxToR + 1e-3f || NVec2.Distance(c, cur) > x.Range || !x.Fuse.Walkable(c)) continue;
                        // a small pull toward the remnant breaks ties (open ground) and stops sideways zig-zags
                        cands.Add((c, Gain(c, x, covered) - x.Lambda * Overlap(c, circles, x.Radius) - ProgressWeight * dr, dr));
                    }
                    cands.Sort((a, b) => a.v != b.v ? b.v.CompareTo(a.v) : a.dr.CompareTo(b.dr));
                    x.Fuse.StepSearchesLeft = MaxSearchesPerStep;
                    foreach (var (c, _, _) in cands) if (x.Fuse.Leg(cur, c)) { best = c; break; }
                }
                if (best is null && x.Fuse.HasTerrain)
                {
                    // terrain blocks the straight approach: follow the walkable (geodesic) distance to the remnant instead
                    if (geo is null)
                    {
                        geo = x.GeoFor(r, cur);
                        var g0 = geo.Near(cur);
                        if (g0 < float.MaxValue) maxSteps = taken + (int)MathF.Ceiling(g0 / (x.Range * GeoMinProgress)) + 1;
                    }
                    best = GeoStep(cur, r, geo, x, covered, circles, cands);
                }
                if (best is null) { unreachable.Add(r.Id); break; }
                var bp = best.Value;
                Mark(bp, x, covered);
                foreach (var o in order)
                    if (!remDone.Contains(o.Id) && Covers(bp, o.Pos, x.Radius)) { remDone.Add(o.Id); activation.Add(o.Id); }
                pts.Add(bp); circles.Add(bp);
                cur = bp; curExp = true; taken++;
            }
            if (unreachable.Count > 0) break;   // the caller re-plans without it
        }
        return new BuildResult(pts, covered, activation, unreachable);
    }

    /// <summary>One step of a terrain-blocked leg: the legal ring point around <paramref name="cur"/> that best trades
    /// weighted gain − overlap against the remaining WALKABLE distance to the remnant, provided it either covers the
    /// remnant or makes at least <see cref="GeoMinProgress"/>·range of geodesic progress. Null = stuck.</summary>
    private static NVec2? GeoStep(NVec2 cur, Remnant r, GeoField geo, Ctx x, bool[] covered, List<NVec2> circles,
                                  List<(NVec2 c, float v, float dr)> cands)
    {
        var g0 = geo.Near(cur);
        if (g0 == float.MaxValue) return null;
        cands.Clear();
        foreach (var c in Ring(cur, x.Range).Concat(Around(cur + (r.Pos - cur) * MathF.Min(1f, x.Range * 0.8f / MathF.Max(1f, NVec2.Distance(cur, r.Pos))), x.Range)))
        {
            if (NVec2.Distance(c, cur) > x.Range || !x.Fuse.Walkable(c)) continue;
            var g = geo.At(c);
            if (g == float.MaxValue) continue;
            var covers = NVec2.Distance(c, r.Pos) <= x.Cover;
            if (!covers && g > g0 - x.Range * GeoMinProgress) continue;
            var v = Gain(c, x, covered) - x.Lambda * Overlap(c, circles, x.Radius) - GeoWeight * g + (covers ? CoverBonus : 0f);
            cands.Add((c, v, g));
        }
        cands.Sort((a, b) => a.v != b.v ? b.v.CompareTo(a.v) : a.dr.CompareTo(b.dr));
        x.Fuse.StepSearchesLeft = MaxSearchesPerStep * 2;
        foreach (var (c, _, _) in cands) if (x.Fuse.Leg(cur, c)) return c;
        return null;
    }

    /// <summary>The next leftover (free) explosive from <paramref name="cur"/>: the legal ring point with the best
    /// weighted gain − overlap penalty (needs ≥ one ordinary marker's worth); failing that, with ≥2 explosives left, a
    /// "bridge" point whose best follow-up point reaches a target cluster one more leg away. Null = stop.</summary>
    private static NVec2? FreeStep(NVec2 cur, int left, Ctx x, bool[] covered, List<NVec2> circles)
    {
        var ring = Ring(cur, x.Range).Where(c => x.Fuse.Walkable(c)).ToList();
        var cands = new List<(NVec2 c, float v)>(ring.Count);
        foreach (var c in ring)
        {
            var g = Gain(c, x, covered);
            var v = g - x.Lambda * Overlap(c, circles, x.Radius);
            if (g >= 1f - 1e-3f && v > 1e-3f) cands.Add((c, v));
        }
        cands.Sort((a, b) => b.v.CompareTo(a.v));
        x.Fuse.StepSearchesLeft = MaxSearchesPerStep;
        foreach (var (c, _) in cands) if (x.Fuse.Leg(cur, c)) return c;
        if (left < 2) return null;

        // 2-step look-ahead (follow-up legality is checked when it is actually placed)
        var bridge = new List<(NVec2 c, float v)>();
        foreach (var c in ring)
        {
            var g1 = Gain(c, x, covered);
            var best2 = 0f;
            foreach (var c2 in Ring(c, x.Range)) best2 = MathF.Max(best2, Gain(c2, x, covered));
            if (best2 < 1f - 1e-3f) continue;
            var v = g1 + best2 - x.Lambda * Overlap(c, circles, x.Radius);
            if (v > 1e-3f) bridge.Add((c, v));
        }
        bridge.Sort((a, b) => b.v.CompareTo(a.v));
        x.Fuse.StepSearchesLeft = MaxSearchesPerStep;
        foreach (var (c, _) in bridge) if (x.Fuse.Leg(cur, c)) return c;
        return null;
    }

    // ── local improvement ──────────────────────────────────────────────────────────────────────────────
    private static readonly NVec2[] Dirs =
    {
        new(1, 0), new(-1, 0), new(0, 1), new(0, -1),
        new(0.7071f, 0.7071f), new(-0.7071f, 0.7071f), new(0.7071f, -0.7071f), new(-0.7071f, -0.7071f),
    };

    /// <summary>Nudge each planned explosive (shrinking step: ½, ¼, ⅛ radius; 8 directions) while the weighted union
    /// coverage − overlap penalty improves. Constraints: walkable, legal legs to both neighbours, and the exact same
    /// set of remnants inside the moved blast (those that were within the cover margin stay within it) — so the remnant
    /// activation order never changes. Stops at <paramref name="deadline"/> (Stopwatch ticks) or after the pass caps.
    /// Returns the number of accepted moves.</summary>
    private static int Improve(List<NVec2> pts, NVec2 start, IReadOnlyList<NVec2> placed, IReadOnlyList<Remnant> remnants, Ctx x, long deadline)
    {
        var n = pts.Count;
        if (n == 0) return 0;
        var T = x.Targets.Count;
        var cnt = new int[T];
        for (var t = 0; t < T; t++)
        {
            foreach (var p in placed) if (Covers(p, x.Targets[t].Pos, x.Radius)) cnt[t]++;
            foreach (var p in pts) if (Covers(p, x.Targets[t].Pos, x.Radius)) cnt[t]++;
        }
        var moves = 0; var passes = 0;
        foreach (var stepFrac in new[] { 0.5f, 0.25f, 0.125f })
        {
            var stepLen = x.Radius * stepFrac;
            var improved = true;
            while (improved && passes++ < MaxImprovePasses)
            {
                improved = false;
                for (var i = 0; i < n; i++)
                {
                    if (System.Diagnostics.Stopwatch.GetTimestamp() > deadline) return moves;
                    var old = pts[i];
                    var prev = i == 0 ? start : pts[i - 1];
                    var ovOld = 0f;
                    foreach (var p in placed) ovOld += LensFrac(NVec2.Distance(old, p), x.Radius);
                    for (var j = 0; j < n; j++) if (j != i) ovOld += LensFrac(NVec2.Distance(old, pts[j]), x.Radius);
                    var near = x.Near(old, x.Radius * 1.5f).ToList();   // every target the moved blast can touch

                    var bestD = 1e-3f; NVec2? best = null;
                    foreach (var dir in Dirs)
                    {
                        var c = old + dir * stepLen;
                        var delta = 0f;
                        foreach (var t in near)
                        {
                            var inOld = Covers(old, x.Targets[t].Pos, x.Radius);
                            var inNew = Covers(c, x.Targets[t].Pos, x.Radius);
                            if (inNew && !inOld && cnt[t] == 0) delta += x.Targets[t].Weight;
                            else if (inOld && !inNew && cnt[t] == 1) delta -= x.Targets[t].Weight;
                        }
                        var ovNew = 0f;
                        foreach (var p in placed) ovNew += LensFrac(NVec2.Distance(c, p), x.Radius);
                        for (var j = 0; j < n; j++) if (j != i) ovNew += LensFrac(NVec2.Distance(c, pts[j]), x.Radius);
                        delta -= x.Lambda * (ovNew - ovOld);
                        if (delta <= bestD) continue;
                        if (!SameRemnants(old, c, remnants, x)) continue;
                        x.Fuse.StepSearchesLeft = 2;
                        if (!x.Fuse.Walkable(c) || !x.Fuse.Leg(prev, c) || (i + 1 < n && !x.Fuse.Leg(c, pts[i + 1]))) continue;
                        bestD = delta; best = c;
                    }
                    if (best is not { } nb) continue;
                    foreach (var t in near)
                    {
                        if (Covers(old, x.Targets[t].Pos, x.Radius)) cnt[t]--;
                        if (Covers(nb, x.Targets[t].Pos, x.Radius)) cnt[t]++;
                    }
                    pts[i] = nb; moves++; improved = true;
                }
            }
        }
        return moves;
    }

    private static bool SameRemnants(NVec2 old, NVec2 c, IReadOnlyList<Remnant> remnants, Ctx x)
    {
        foreach (var r in remnants)
        {
            var inOld = Covers(old, r.Pos, x.Radius);
            if (inOld != Covers(c, r.Pos, x.Radius)) return false;
            if (!inOld) continue;
            var dOld = NVec2.Distance(old, r.Pos);
            if (NVec2.Distance(c, r.Pos) > MathF.Max(x.Cover, dOld)) return false;   // don't drift toward the blast edge
        }
        return true;
    }

    /// <summary>Candidate points around the ideal straight-line point: rings at up to half the range, 12 bearings.</summary>
    private static IEnumerable<NVec2> Around(NVec2 ideal, float range)
    {
        for (var ring = 1; ring <= 4; ring++)
        {
            var rr = range * 0.125f * ring;
            for (var a = 0; a < 12; a++)
            {
                var ang = a * MathF.PI / 6f + ring * 0.26f;
                yield return ideal + new NVec2(MathF.Cos(ang), MathF.Sin(ang)) * rr;
            }
        }
    }

    /// <summary>Candidate points for a free (leftover) explosive: rings around the previous one, up to the range.</summary>
    private static IEnumerable<NVec2> Ring(NVec2 from, float range)
    {
        foreach (var f in new[] { 0.35f, 0.6f, 0.8f, 0.98f })
            for (var a = 0; a < 16; a++)
            {
                var ang = a * MathF.PI / 8f + f;
                yield return from + new NVec2(MathF.Cos(ang), MathF.Sin(ang)) * (range * f);
            }
    }

    // ── terrain: walkable placement + fuse legality ────────────────────────────────────────────────────
    /// <summary>Per-plan terrain helper over the caller's walkability predicate (null = open field). A leg is legal when
    /// it is within range and its end cell is walkable, and either its straight segment is walkable (sampled every ½
    /// cell, ignoring the first <see cref="FuseStartClearance"/> cells — the start object) or a bounded A* (8-connected,
    /// octile) finds a walkable path no longer than the range. Path results are cached per integer endpoint pair; the
    /// search is capped per call and per plan — when the budget is spent a blocked leg counts as illegal (conservative).</summary>
    private sealed class Fuse
    {
        private readonly Func<int, int, bool>? _walk;
        private readonly float _range;
        private readonly Dictionary<(int, int, int, int), bool> _cache = new();
        private int _expansionsLeft = MaxPathExpansionsPerPlan;
        private float[] _g = Array.Empty<float>();

        public Fuse(Func<int, int, bool>? walk, float range) { _walk = walk; _range = range; }

        public bool HasTerrain => _walk != null;
        public Func<int, int, bool>? Walk => _walk;
        /// <summary>Path searches the current candidate selection may still run (set by the caller per selection).</summary>
        public int StepSearchesLeft { get; set; } = int.MaxValue;

        public static int Cell(float v) => (int)MathF.Floor(v);

        public bool Walkable(NVec2 p) => _walk == null || _walk(Cell(p.X), Cell(p.Y));

        public bool Leg(NVec2 a, NVec2 b)
        {
            var d = NVec2.Distance(a, b);
            if (d > _range + 1e-3f) return false;
            if (_walk == null) return true;
            if (!Walkable(b)) return false;
            if (StraightClear(a, b, d)) return true;
            var key = (Cell(a.X), Cell(a.Y), Cell(b.X), Cell(b.Y));
            if (_cache.TryGetValue(key, out var ok)) return ok;
            if (_expansionsLeft <= 0 || StepSearchesLeft <= 0) return false;   // budget spent: conservative, not cached
            StepSearchesLeft--;
            ok = PathWithin(key.Item1, key.Item2, key.Item3, key.Item4);
            _cache[key] = ok;
            return ok;
        }

        private bool StraightClear(NVec2 a, NVec2 b, float d)
        {
            var n = Math.Max(1, (int)MathF.Ceiling(d * 2f));
            for (var i = 1; i <= n; i++)
            {
                var t = i / (float)n;
                if (t * d < FuseStartClearance) continue;
                var p = a + (b - a) * t;
                if (!_walk!(Cell(p.X), Cell(p.Y))) return false;
            }
            return true;
        }

        private bool PathWithin(int ax, int ay, int bx, int by)
        {
            var dx0 = bx - ax; var dy0 = by - ay;
            var straight = MathF.Sqrt(dx0 * dx0 + dy0 * dy0);
            if (straight > _range) return false;
            // every node on a path of length ≤ range lies in the ellipse |a-n|+|n-b| ≤ range → inside this box
            var slack = (int)MathF.Ceiling((_range - straight) / 2f) + 1;
            int x0 = Math.Min(ax, bx) - slack, y0 = Math.Min(ay, by) - slack;
            int w = Math.Abs(dx0) + 2 * slack + 1, h = Math.Abs(dy0) + 2 * slack + 1;
            var size = w * h;
            if (size <= 0 || size > 1_000_000) return false;
            if (_g.Length < size) _g = new float[size];
            Array.Fill(_g, float.PositiveInfinity, 0, size);

            float H(int cx, int cy) { var ex = bx - cx; var ey = by - cy; return MathF.Sqrt(ex * ex + ey * ey); }
            var open = new PriorityQueue<int, float>();
            var s = (ay - y0) * w + (ax - x0);
            _g[s] = 0f;
            open.Enqueue(s, H(ax, ay));
            var clear2 = FuseStartClearance * FuseStartClearance;
            var expansions = 0;
            while (open.TryDequeue(out var cur, out var f))
            {
                if (f > _range) return false;                   // admissible heuristic: nothing shorter remains
                var cx = cur % w + x0; var cy = cur / w + y0;
                var g = _g[cur];
                if (g + H(cx, cy) < f - 1e-3f) continue;      // stale queue entry
                if (cx == bx && cy == by) return true;
                if (++expansions > MaxPathExpansionsPerSearch || --_expansionsLeft <= 0) return false;
                for (var oy = -1; oy <= 1; oy++)
                    for (var ox = -1; ox <= 1; ox++)
                    {
                        if (ox == 0 && oy == 0) continue;
                        int nx = cx + ox, ny = cy + oy;
                        int lx = nx - x0, ly = ny - y0;
                        if ((uint)lx >= (uint)w || (uint)ly >= (uint)h) continue;
                        var ng = g + (ox != 0 && oy != 0 ? 1.41421356f : 1f);
                        var hn = H(nx, ny);
                        if (ng + hn > _range) continue;
                        var ni = ly * w + lx;
                        if (ng >= _g[ni]) continue;
                        var nearStart = (nx - ax) * (nx - ax) + (ny - ay) * (ny - ay) <= clear2;
                        if (!nearStart && !_walk!(nx, ny)) continue;
                        _g[ni] = ng;
                        open.Enqueue(ni, ng + hn);
                    }
            }
            return false;
        }
    }

    /// <summary>Walkable distance (8-connected BFS, Chebyshev steps — a ranking metric, not a fuse length) from a
    /// remnant to every cell of a box spanning the remnant and the chain point plus a margin. The remnant's own cell
    /// may be blocked by its object, so every walkable cell within <see cref="FuseStartClearance"/> seeds the search.</summary>
    private sealed class GeoField
    {
        private readonly int _x0, _y0, _w, _h;
        private readonly int[] _d;

        public GeoField(Func<int, int, bool> walk, NVec2 src, NVec2 other, float margin)
        {
            int sx = Fuse.Cell(src.X), sy = Fuse.Cell(src.Y), ox = Fuse.Cell(other.X), oy = Fuse.Cell(other.Y);
            var m = (int)MathF.Ceiling(margin);
            while (true)
            {
                _x0 = Math.Min(sx, ox) - m; _y0 = Math.Min(sy, oy) - m;
                _w = Math.Abs(ox - sx) + 2 * m + 1; _h = Math.Abs(oy - sy) + 2 * m + 1;
                if ((long)_w * _h <= MaxGeoCells || m <= 8) break;
                m /= 2;
            }
            if ((long)_w * _h > MaxGeoCells) { _w = 1; _h = 1; }   // pathological span: empty field (everything unreachable)
            _d = new int[_w * _h];
            Array.Fill(_d, int.MaxValue);
            var q = new Queue<int>();
            var c = (int)MathF.Ceiling(FuseStartClearance);
            for (var dy = -c; dy <= c; dy++)
                for (var dx = -c; dx <= c; dx++)
                {
                    int x = sx + dx, y = sy + dy, lx = x - _x0, ly = y - _y0;
                    if ((uint)lx >= (uint)_w || (uint)ly >= (uint)_h || dx * dx + dy * dy > c * c) continue;
                    if (!walk(x, y)) continue;
                    _d[ly * _w + lx] = 0; q.Enqueue(ly * _w + lx);
                }
            while (q.Count > 0)
            {
                var i = q.Dequeue();
                int lx = i % _w, ly = i / _w, nd = _d[i] + 1;
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = lx + dx, ny = ly + dy;
                        if ((uint)nx >= (uint)_w || (uint)ny >= (uint)_h) continue;
                        var ni = ny * _w + nx;
                        if (_d[ni] <= nd) continue;   // visited (or known blocked = -1)
                        if (!walk(nx + _x0, ny + _y0)) { _d[ni] = -1; continue; }
                        _d[ni] = nd; q.Enqueue(ni);
                    }
            }
        }

        public bool Contains(NVec2 p)
        {
            int lx = Fuse.Cell(p.X) - _x0, ly = Fuse.Cell(p.Y) - _y0;
            return (uint)lx < (uint)_w && (uint)ly < (uint)_h;
        }

        /// <summary>Walkable distance at <paramref name="p"/>; float.MaxValue when outside the box or unreachable.</summary>
        public float At(NVec2 p)
        {
            int lx = Fuse.Cell(p.X) - _x0, ly = Fuse.Cell(p.Y) - _y0;
            if ((uint)lx >= (uint)_w || (uint)ly >= (uint)_h) return float.MaxValue;
            var d = _d[ly * _w + lx];
            return d < 0 || d == int.MaxValue ? float.MaxValue : d;   // -1 = blocked, MaxValue = unreached
        }

        /// <summary>Like <see cref="At"/> but the minimum over the cells within <see cref="FuseStartClearance"/> (a chain
        /// point such as the detonator may itself stand on a blocked cell).</summary>
        public float Near(NVec2 p)
        {
            var best = At(p);
            var c = (int)MathF.Ceiling(FuseStartClearance);
            for (var dy = -c; dy <= c; dy++)
                for (var dx = -c; dx <= c; dx++)
                    best = MathF.Min(best, At(p + new NVec2(dx, dy)));
            return best;
        }
    }
}
