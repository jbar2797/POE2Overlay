namespace POE2Overlay.Core.Game;

/// <summary>A room card in hand. <see cref="TempleRoom.Unknown"/> = the card was read but not recognised.</summary>
public readonly record struct TempleCard(TempleRoom Room, TempleSide Exits = TempleSide.None, bool InHand = false);

/// <summary>Medallions, numbered as in the game's Incursion2Medallions table.</summary>
public enum TempleMedal : byte { Unknown = 0, Juatalotli = 1, Hayoxi = 2, Quipolatl = 3, Uromoti = 4, Estazunti = 7, Puhuarte = 8, Zantipi = 9 }
public readonly record struct TempleMedallion(TempleMedal Kind, TempleRoom Room = TempleRoom.None);

/// <summary>What the temple is built for. Leveling covers the campaign's Lost Temple too: same rules, fewer rooms, no medallions.</summary>
public enum TempleGoal { Currency, Atziri, Leveling }

public enum TempleSkip { Unknown, OtherRule, Path, NotWorth }
public enum TempleHold { None, Unknown, NotWorth, ConsoleOnly, NothingLeft, TempleOpen }

public sealed record TempleRise(TempleRoom Room, int Tier, bool Turned);
/// <summary>One numbered placement. <see cref="Card"/> is -1 when the room comes from <see cref="Medallion"/>.</summary>
public sealed record TempleStep(int Card, int Medallion, int Cell, TempleRoom Room, int Tier, int Enters, IReadOnlyList<TempleRise> Rises, int Links, TempleRole Role);
/// <summary>What to do with one medallion: now (on <see cref="Cell"/>, when it takes one), if wanted, or keep it (<see cref="Hold"/>).</summary>
public sealed class TempleUse
{
    public int Medallion; public bool Now, Optional; public int Cell = -1, Tier, Swap; public TempleRoom Room; public TempleHold Hold;
}
public sealed record TemplePlan(IReadOnlyList<TempleStep> Steps, IReadOnlyList<(int Card, TempleSkip Why)> Left, IReadOnlyList<TempleUse> Uses, bool Full, TempleRun? Run, double Gain);

/// <summary>
/// Where each card in hand goes: tries the whole hand in sequence and keeps the best-scoring temple. The rules are
/// <see cref="TempleRules"/>'s; the SCORE is an estimate (nobody published what each room drops), so it uses the price of the
/// currency the room gives at tier III and what it does for its neighbours. Pure logic, ported from Cavaleiros do Redondo.
/// </summary>
public static class TemplePlanner
{
    /// <summary>poe.ninja prices, in divine, taken on this date. Smithy = average of the three Vaal Infusers.</summary>
    public const string PricesFrom = "17 Dec 2026";
    private static readonly double[] Price = Table((TempleRoom.Smithy, 0.51), (TempleRoom.SacrificialChamber, 0.7), (TempleRoom.Thaumaturge, 0.57), (TempleRoom.CorruptionChamber, 0.39),
        (TempleRoom.AlchemyLab, 0.27 * 0.5));   // one source says the Alchemy Lab stops at II: until checked, its III is worth half
    private static double[] Table(params (TempleRoom R, double V)[] v) { var t = new double[256]; foreach (var (r, x) in v) t[(int)r] = x; return t; }

    /// <summary>What a room yields besides currency (packs, rares, rarity, chests), by tier. Our own scale.</summary>
    private static readonly double[]?[] Effect = Effects();
    private static double[]?[] Effects()
    {
        var e = new double[]?[256];
        e[(int)TempleRoom.Garrison] = [0.05, 0.09, 0.14, 0.16]; e[(int)TempleRoom.LegionBarracks] = [0.05, 0.12, 0.18, 0.2];
        e[(int)TempleRoom.TranscendentBarracks] = [0.04, 0.09, 0.13, 0.15]; e[(int)TempleRoom.Commander] = [0.05, 0.11, 0.16, 0.18];
        e[(int)TempleRoom.Armoury] = [0.04, 0.09, 0.13, 0.15]; e[(int)TempleRoom.Smithy] = [0.04, 0.08, 0.12, 0.14];
        e[(int)TempleRoom.Generator] = [0.08, 0.12, 0.16, 0.18]; e[(int)TempleRoom.GolemWorks] = [0.04, 0.07, 0.1, 0.12];
        e[(int)TempleRoom.Spymaster] = [0.04, 0.07, 0.11, 0.13]; e[(int)TempleRoom.SynthfleshLab] = [0.03, 0.05, 0.08, 0.1];
        e[(int)TempleRoom.FleshSurgeon] = [0.03, 0.05, 0.08, 0.1]; e[(int)TempleRoom.AlchemyLab] = [0.05, 0.12, 0.18, 0.2];
        e[(int)TempleRoom.Thaumaturge] = [0.04, 0.07, 0.11, 0.13]; e[(int)TempleRoom.CorruptionChamber] = [0.04, 0.08, 0.12, 0.14];
        e[(int)TempleRoom.SacrificialChamber] = [0.05, 0.1, 0.15, 0.17]; e[(int)TempleRoom.TreasureVault] = [0.1, 0.1, 0.1, 0.1];
        return e;
    }
    /// <summary>How much each room tends to fall when the temple closes, by number of links (measured over 7 closings).</summary>
    private static readonly double[] FallWeight = { 3.5, 3.5, 1.9, 1, 0.5 };
    private const int Beam = 250;
    private const double MinRoom = 0.015, MinPath = 0.04, MinMedallion = 0.05;

    /// <summary>The Temple Atlas tree: with all points, rooms reach IV and fall 18% less.</summary>
    private readonly record struct Tree(int Cap, double Fall)
    {
        public static readonly Tree Partial = new(3, 0.11), Full = new(4, 0.11 * (1 - 0.18));
    }
    private sealed record Goal(Func<TempleCell[], int[], double> Score, int Width, double Spend, Func<Piece, double> Min);
    private readonly record struct Piece(int Card, int Medallion, TempleRoom Room, TempleSide Exits)
    {
        public int Key => (int)Room | (int)Exits << 8;
    }
    private readonly record struct Move(int K, int I);

    private static bool NotMine(TempleRoom r) => r is TempleRoom.Path or TempleRoom.Unknown or TempleRoom.Architect;
    private static bool NoMedallion(TempleRoom r) => NotMine(r) || TempleRules.IsRestricted(r);

    private static double Worth(TempleRoom r, int tier)
        => (Effect[(int)r]?[Math.Min(4, tier) - 1] ?? 0) + (tier >= 3 ? Price[(int)r] * (tier >= 4 ? 1 + (r == TempleRoom.Smithy ? 1 : 0) : 1) : 0);

    /// <summary>The score of a temple: what each room yields, minus its chance to fall, plus the space left to grow.</summary>
    private static double Score(TempleCell[] board, int[] boosts, Tree tree)
    {
        var (t, tiers, power, loose) = TempleRules.Solve(board, boosts, tree.Cap);
        Span<double> weight = stackalloc double[TempleRules.Cells];
        double weights = 0; var rooms = 0;
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            if (t[i].Empty || NotMine(t[i].Room)) continue;
            weight[i] = FallWeight[TempleRules.Links(t, i)];
            weights += weight[i]; rooms++;
        }
        var fall = tree.Fall * rooms; double total = 0;
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            if (weight[i] == 0 || loose[i]) continue;
            var stays = 1 - Math.Min(0.9, fall * weight[i] / weights);
            total += Worth(t[i].Room, tiers[i]) * stays * stays;      // two runs ahead: a good room on a tip loses more
        }
        return total + Future(t, tiers, power);
    }

    /// <summary>What can still be built: a powered cell with a free neighbour for a Smithy III, a currency room with space for its partner.</summary>
    private static double Future(TempleCell[] t, int[] tiers, int[] power)
    {
        var left = new int[TempleRules.Cells];
        TempleRules.Power(t, tiers, left);
        double best = 0, second = 0;
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            if (!t[i].Empty) continue;
            bool fed = false, golemNear = false, free = false;
            foreach (var (_, v) in TempleRules.Neighbours[i])
            {
                fed |= t[v].Room == TempleRoom.Path && left[v] >= 1;
                golemNear |= t[v].Room == TempleRoom.GolemWorks; free |= t[v].Empty;
            }
            if (!fed) continue;
            var golem = golemNear ? 1 : free ? 0.7 : 0;
            if (golem > best) (best, second) = (golem, best);
            else if (golem > second) second = golem;
        }
        var s = Price[(int)TempleRoom.Smithy] * (0.35 * best + 0.12 * second);
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            if (tiers[i] >= 3) continue;
            TempleRoom a, b = TempleRoom.None;
            switch (t[i].Room)
            {
                case TempleRoom.Smithy: a = TempleRoom.GolemWorks; if (power[i] == 0) continue; break;
                case TempleRoom.AlchemyLab: a = b = TempleRoom.Thaumaturge; break;
                case TempleRoom.CorruptionChamber: a = TempleRoom.Thaumaturge; b = TempleRoom.SacrificialChamber; break;
                default: continue;
            }
            var free = 0;
            foreach (var (_, v) in TempleRules.Neighbours[i])
            {
                if (t[v].Empty) free++;
                else if (t[v].Room == a) a = TempleRoom.None;
                else if (t[v].Room == b) b = TempleRoom.None;
            }
            var missing = (a != TempleRoom.None ? 1 : 0) + (b != TempleRoom.None ? 1 : 0);
            if (missing > 0 && free >= missing) s += Price[(int)t[i].Room] * (missing == 1 ? 0.35 : 0.15);
        }
        return s;
    }

    // ── leveling ──

    /// <summary>Share of extra experience each room gives, by tier: the game's own percentages (ExileDB, 0.5.5), with Effectiveness
    /// counted at half (2% of it grants 1% experience, poe2wiki) and weighed by a GUESS of how much of the experience comes from each
    /// kind of monster: normal 35%, magic 30%, rare 30%; humanoid 50%, construct 25%. Rooms that boost others, the additional
    /// minibosses and the loot useful on the way (equipment, quality, sockets, chests) are small guesses of our own.</summary>
    private static readonly double[]?[] Xp = Experience();
    private static double[]?[] Experience()
    {
        var e = new double[]?[256];
        e[(int)TempleRoom.SynthfleshLab] = [0.1, 0.2, 0.3, 0.35]; e[(int)TempleRoom.Garrison] = [0.08, 0.137, 0.186, 0.23];
        e[(int)TempleRoom.LegionBarracks] = [0.075, 0.075, 0.105, 0.12]; e[(int)TempleRoom.TranscendentBarracks] = [0.075, 0.075, 0.105, 0.12];
        e[(int)TempleRoom.Commander] = [0.015, 0.038, 0.053, 0.06]; e[(int)TempleRoom.Armoury] = [0.045, 0.083, 0.108, 0.12];
        e[(int)TempleRoom.Generator] = [0.013, 0.031, 0.064, 0.07]; e[(int)TempleRoom.GolemWorks] = [0.04, 0.06, 0.1, 0.11];
        e[(int)TempleRoom.Spymaster] = [0.03, 0.06, 0.1, 0.11]; e[(int)TempleRoom.FleshSurgeon] = [0.005, 0.01, 0.015, 0.02];
        e[(int)TempleRoom.Smithy] = [0.02, 0.03, 0.03, 0.03]; e[(int)TempleRoom.Thaumaturge] = [0.01, 0.01, 0.03, 0.03];
        e[(int)TempleRoom.CorruptionChamber] = [0.01, 0.02, 0.04, 0.04]; e[(int)TempleRoom.SacrificialChamber] = [0.01, 0.01, 0.03, 0.03];
        e[(int)TempleRoom.AlchemyLab] = [0.005, 0.01, 0.01, 0.01]; e[(int)TempleRoom.TreasureVault] = [0.03, 0.03, 0.03, 0.03];
        return e;
    }
    /// <summary>The monsters a room or a corridor holds by itself, whatever its modifier: in a temple of some 20 rooms, about 5% each.</summary>
    private const double RoomXp = 0.05, PathXp = 0.025, OpenCell = 0.015, NearArchitect = 0.008;
    private const int OpenCells = 10;

    /// <summary>A temple for experience: every reachable room counts, more of the same counts less from the 4th copy on, and there must
    /// be room left to grow. Getting closer to the Architect is worth a little (monsters gain a level once a room connects to him).</summary>
    private static double LevelScore(TempleCell[] board, int[] boosts, Tree tree)
    {
        var (t, tiers, _, loose) = TempleRules.Solve(board, boosts, tree.Cap);
        Span<double> weight = stackalloc double[TempleRules.Cells];
        double weights = 0, total = 0; var rooms = 0; var architect = -1; var gap = 16;
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            if (t[i].Room == TempleRoom.Architect) architect = i;
            if (t[i].Empty || NotMine(t[i].Room)) continue;
            weight[i] = FallWeight[TempleRules.Links(t, i)];
            weights += weight[i]; rooms++;
        }
        var fall = tree.Fall * rooms; var open = 0;
        Span<int> copies = stackalloc int[256]; copies.Clear();
        for (var tier = 4; tier >= 1; tier--)                    // the game discounts the lower tiers first
            for (var i = 0; i < TempleRules.Cells; i++)
            {
                if (weight[i] == 0 || loose[i] || Math.Clamp(tiers[i], 1, 4) != tier) continue;
                var stays = 1 - Math.Min(0.9, fall * weight[i] / weights);
                var worth = (Xp[(int)t[i].Room]?[tier - 1] ?? 0) * Math.Pow(0.9, Math.Max(0, ++copies[(int)t[i].Room] - 3));
                total += (RoomXp + worth) * (0.5 + 0.5 * stays);  // this run counts in full, the next one only if the room stays
            }
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            if (t[i].Empty)
            {
                foreach (var (_, v) in TempleRules.Neighbours[i]) if (t[v].Room == TempleRoom.Path && !loose[v]) { open++; break; }
                continue;
            }
            if (loose[i]) continue;
            if (t[i].Room == TempleRoom.Path) total += PathXp;
            if (architect >= 0) gap = Math.Min(gap, Math.Abs(i % TempleRules.N - architect % TempleRules.N) + Math.Abs(i / TempleRules.N - architect / TempleRules.N));
        }
        return total + OpenCell * Math.Min(OpenCells, open) + (architect >= 0 ? NearArchitect * (16 - gap) : 0);
    }

    private static string BoardKey(TempleCell[] t) => string.Create(TempleRules.Cells, t, (s, b) => { for (var i = 0; i < s.Length; i++) s[i] = (char)((int)b[i].Room | (int)b[i].Exits << 8); });

    private sealed record Node(TempleCell[] T, int[] Rest, Move[] Moves, double Score);

    private static (List<Move> Order, TempleCell[] Final, double Base, double Score) Plan(TempleCell[] t0, IReadOnlyList<Piece> hand, int[] boosts, Dictionary<int, HashSet<int>> green, Goal goal)
    {
        var first = TempleRules.Convert(t0);
        bool Can(TempleCell[] converted, int i, Piece p) => TempleRules.Fits(converted, i, p.Room, p.Exits)
            && (!green.TryGetValue(p.Key, out var g) || g.Contains(i) || !TempleRules.Fits(first, i, p.Room, p.Exits));
        var start = goal.Score(t0, boosts);
        var beam = new List<Node> { new(t0, Enumerable.Range(0, hand.Count).ToArray(), Array.Empty<Move>(), start) };
        var best = beam[0];
        for (var step = 0; step < hand.Count; step++)
        {
            var seen = new HashSet<string>(); var found = new List<(TempleCell[] T, int[] Hand, Move[] Moves)>();
            foreach (var e in beam)
            {
                var converted = TempleRules.Convert(e.T);
                var tried = new HashSet<int>();
                foreach (var k in e.Rest)
                {
                    if (!tried.Add(hand[k].Key)) continue;            // two equal cards: either one goes first
                    for (var i = 0; i < TempleRules.Cells; i++)
                    {
                        if (!e.T[i].Empty || !Can(converted, i, hand[k])) continue;
                        var t = (TempleCell[])e.T.Clone();
                        t[i] = new TempleCell(hand[k].Room, hand[k].Exits);
                        if (seen.Add(BoardKey(t))) found.Add((t, e.Rest.Where(x => x != k).ToArray(), e.Moves.Append(new Move(k, i)).ToArray()));
                    }
                }
            }
            var scores = new double[found.Count];
            Parallel.For(0, found.Count, new ParallelOptions { MaxDegreeOfParallelism = 2 }, x => scores[x] = goal.Score(found[x].T, boosts));
            beam = found.Select((f, x) => new Node(f.T, f.Hand, f.Moves, scores[x])).OrderByDescending(n => n.Score).Take(goal.Width).ToList();
            if (beam.Count == 0) break;
            if (beam[0].Score > best.Score + 1e-9) best = beam[0];
        }

        // The same moves, in the order each one yields most: stopping halfway already leaves the best start.
        List<Move>? Sort(IReadOnlyList<Move> moves, TempleCell[] final)
        {
            var missing = moves.ToList(); var order = new List<Move>(); var t = t0;
            while (missing.Count > 0)
            {
                (Move J, TempleCell[] T, double N)? pick = null;
                var converted = TempleRules.Convert(t);
                foreach (var j in missing)
                {
                    if (!Can(converted, j.I, hand[j.K])) continue;
                    var next = (TempleCell[])t.Clone(); next[j.I] = final[j.I];
                    var n = goal.Score(next, boosts);
                    if (pick is null || n > pick.Value.N) pick = (j, next, n);
                }
                if (pick is not { } p) return null;
                order.Add(p.J); missing.Remove(p.J); t = p.T;
            }
            return order;
        }

        var cur = (Order: Sort(best.Moves, best.T) ?? best.Moves.ToList(), best.T, best.Score);
        // Drop, worst first, the card that barely changes the score (and that no other one needs to fit).
        while (true)
        {
            (double Loses, TempleCell[] T, List<Move> Order, double Score)? drop = null;
            foreach (var j in cur.Order)
            {
                var t = (TempleCell[])cur.T.Clone(); t[j.I] = default;
                var loses = cur.Score - goal.Score(t, boosts);
                if (loses >= goal.Min(hand[j.K]) || (drop is { } d && loses >= d.Loses)) continue;
                if (Sort(cur.Order.Where(x => x != j).ToList(), t) is { } order) drop = (loses, t, order, cur.Score - loses);
            }
            if (drop is not { } o) break;
            cur = (o.Order, o.T, o.Score);
        }
        return (cur.Order, cur.T, start, cur.Score);
    }

    // ── medallions ──

    /// <summary>The room falls when the temple closes: with two links or more it becomes a Path, alone it vanishes.</summary>
    private static TempleCell[] Fallen(TempleCell[] t, int i)
    {
        var c = TempleRules.Convert(t);
        var sides = TempleSide.None; var n = 0;
        foreach (var (side, v) in TempleRules.Neighbours[i]) if (TempleRules.Linked(c, i, side, v)) { sides |= side; n++; }
        var o = (TempleCell[])t.Clone();
        o[i] = n >= 2 ? new TempleCell(TempleRoom.Path, sides) : default;
        return o;
    }

    private sealed record Pick(int I, double Gain, int Tier = 0);

    /// <summary>Quipolatl's: +1 tier, once per room.</summary>
    private static Pick? BestTier(TempleCell[] t, int[] boosts, Goal goal, HashSet<int> used, int cap)
    {
        var c = TempleRules.Convert(t); var start = goal.Score(t, boosts); var tiers = TempleRules.Solve(t, boosts, cap).Tiers;
        Pick? best = null;
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            if (c[i].Empty || NoMedallion(c[i].Room) || used.Contains(i) || tiers[i] >= cap) continue;
            if (c[i].Boosted && c[i].Room is not (TempleRoom.SacrificialChamber or TempleRoom.Spymaster)) continue;
            var r = (int[])boosts.Clone(); r[i]++;
            var gain = goal.Score(t, r) - start;
            if (gain > 1e-9 && (best is null || gain > best.Gain)) best = new Pick(i, gain, TempleRules.Solve(t, r, cap).Tiers[i]);
        }
        return best;
    }

    /// <summary>Juatalotli's: holds one room at the next closing. Worth the loss it avoids.</summary>
    private static Pick? BestLock(TempleCell[] t, int[] boosts, Goal goal, HashSet<int> used, double fall)
    {
        var c = TempleRules.Convert(t); var start = goal.Score(t, boosts);
        var rooms = new List<(int I, double W)>(); double weights = 0;
        for (var i = 0; i < TempleRules.Cells; i++)
        {
            if (c[i].Empty || NoMedallion(c[i].Room)) continue;
            var w = FallWeight[TempleRules.Links(c, i)]; weights += w; rooms.Add((i, w));
        }
        Pick? best = null;
        foreach (var (i, w) in rooms)
        {
            if (used.Contains(i)) continue;
            var gain = Math.Min(0.9, fall * rooms.Count * w / weights) * (start - goal.Score(Fallen(t, i), boosts));
            if (gain > 1e-9 && (best is null || gain > best.Gain)) best = new Pick(i, gain);
        }
        return best;
    }

    private static int UseOrder(TempleMedal m) => m switch
    { TempleMedal.Quipolatl => 0, TempleMedal.Juatalotli => 1, TempleMedal.Estazunti => 2, TempleMedal.Hayoxi => 3, TempleMedal.Zantipi => 4, TempleMedal.Puhuarte => 5, TempleMedal.Uromoti => 6, _ => 9 };

    /// <summary>What to do with each medallion, on the temple as it is after the cards. Room medallions can't be used with the
    /// temple open (patch 0.5.0), and the Architect's console is inside it.</summary>
    private static List<TempleUse> UseMedallions(IReadOnlyList<TempleMedallion> all, TempleCell[] t, int[] boosts, Goal goal, int spare, bool console, HashSet<int> placed, bool full, Tree tree)
    {
        var c = TempleRules.Convert(t); var r = (int[])boosts.Clone();
        HashSet<int> raised = new(), locked = new();
        var uses = new List<TempleUse>(); var candidates = new List<(TempleUse Use, bool Raise, Pick P)>(); var swapped = false;
        void Apply(TempleUse use, bool raise, Pick p)
        {
            (raise ? raised : locked).Add(p.I);
            use.Now = true; use.Hold = TempleHold.None; use.Cell = p.I; use.Room = c[p.I].Room;
            if (raise) { r[p.I]++; use.Tier = p.Tier; } else use.Tier = TempleRules.Solve(t, r, tree.Cap).Tiers[p.I];
        }
        foreach (var (m, k) in all.Select((m, k) => (m, k)).Where(x => !placed.Contains(x.k)).OrderBy(x => UseOrder(x.m.Kind)))
        {
            var use = new TempleUse { Medallion = k };
            uses.Add(use);
            switch (m.Kind)
            {
                case TempleMedal.Unknown: use.Hold = TempleHold.Unknown; break;
                case TempleMedal.Quipolatl or TempleMedal.Juatalotli or TempleMedal.Uromoti when console: use.Hold = TempleHold.TempleOpen; break;
                case TempleMedal.Quipolatl or TempleMedal.Juatalotli:
                    var raise = m.Kind == TempleMedal.Quipolatl;
                    var p = raise ? BestTier(t, r, goal, raised, tree.Cap) : BestLock(t, r, goal, locked, tree.Fall);
                    if (p != null && p.Gain >= goal.Spend) Apply(use, raise, p);
                    else { use.Hold = TempleHold.NotWorth; if (p != null) candidates.Add((use, raise, p)); }
                    break;
                case TempleMedal.Uromoti: use.Hold = TempleRules.Placeable(m.Room) ? TempleHold.NotWorth : TempleHold.Unknown; break;
                case TempleMedal.Estazunti: if (console) use.Now = true; else use.Hold = TempleHold.ConsoleOnly; break;
                case TempleMedal.Hayoxi: if (console) use.Optional = true; else use.Hold = TempleHold.ConsoleOnly; break;
                case TempleMedal.Zantipi: use.Optional = true; break;
                case TempleMedal.Puhuarte:
                    if (!console && !swapped && spare >= 2) { use.Now = true; use.Swap = spare; swapped = true; } else use.Hold = TempleHold.NothingLeft;
                    break;
            }
        }
        if (full && placed.Count == 0 && !uses.Any(u => u.Now))
        {
            var swap = uses.FirstOrDefault(u => all[u.Medallion].Kind == TempleMedal.Puhuarte);
            if (candidates.Count > 0) { var b = candidates.OrderByDescending(x => x.P.Gain).First(); Apply(b.Use, b.Raise, b.P); }
            else if (swap != null && !console && spare >= 1) { swap.Now = true; swap.Swap = spare; swap.Hold = TempleHold.None; }
        }
        return uses.Where(u => u.Now).Concat(uses.Where(u => !u.Now).OrderBy(u => u.Medallion)).ToList();
    }

    /// <summary>From what was read to the guide. <paramref name="green"/>: the cells the game allows for the card in hand (null = not read;
    /// the rules decide). <paramref name="fullTree"/>: all Temple points of the Atlas tree taken (rooms up to IV).</summary>
    public static TemplePlan Decide(TempleCell[] board, IReadOnlyList<TempleCard> cards, IReadOnlyList<TempleMedallion> medallions, TempleGoal aim, bool fullTree, IReadOnlyList<int>? green = null)
    {
        var tree = fullTree ? Tree.Full : Tree.Partial;
        var boosts = TempleRules.Boosts(board, tree.Cap);
        var hand = new List<Piece>(); var left = new List<(int Card, TempleSkip Why)>();
        for (var k = 0; k < cards.Count; k++)
        {
            var c = cards[k];
            if (c.Room == TempleRoom.Unknown) left.Add((k, TempleSkip.Unknown));
            else if (TempleRules.Placeable(c.Room)) hand.Add(new Piece(k, -1, c.Room, c.Room == TempleRoom.Path ? c.Exits : TempleSide.None));
            else left.Add((k, TempleSkip.OtherRule));
        }
        // Only restricted cards in hand: it is the Architect's console, with the temple open.
        var console = cards.Any(c => TempleRules.IsRestricted(c.Room)) && cards.All(c => TempleRules.IsRestricted(c.Room) || c.Room == TempleRoom.Unknown);
        if (!console)
            for (var k = 0; k < medallions.Count; k++)
                if (medallions[k].Kind == TempleMedal.Uromoti && TempleRules.Placeable(medallions[k].Room)) hand.Add(new Piece(-1, k, medallions[k].Room, TempleSide.None));
        var full = medallions.Count >= 6;
        green ??= Array.Empty<int>();
        var allowed = new Dictionary<int, HashSet<int>>();
        var held = hand.FindIndex(p => p.Card >= 0 && cards[p.Card].InHand);
        if (held >= 0 && green.Count > 0) allowed[hand[held].Key] = new HashSet<int>(green);

        double Coin(TempleCell[] t, int[] r) => aim == TempleGoal.Leveling ? LevelScore(t, r, tree) : Score(t, r, tree);
        var route = aim == TempleGoal.Atziri ? new TempleRoute(boosts, Coin) : null;
        var spend = route != null ? 50 : MinMedallion;
        double MinOf(Piece p)
        {
            var min = route != null ? 1 : aim == TempleGoal.Leveling ? 0.01 : p.Room == TempleRoom.Path ? MinPath : MinRoom;
            return p.Medallion >= 0 && !full ? Math.Max(spend, min) : min;
        }
        var goal = new Goal(route != null ? route.Score : Coin, route != null ? 30 : Beam, spend, MinOf);
        var (order, final, start, score) = Plan(board, hand, boosts, allowed, goal);

        var end = TempleRules.Solve(final, boosts, tree.Cap);
        var role = route?.Roles(final);
        var cur = board; var before = TempleRules.Solve(board, boosts, tree.Cap);
        var steps = new List<TempleStep>();
        foreach (var (k, i) in order)
        {
            cur = (TempleCell[])cur.Clone(); cur[i] = final[i];
            var now = TempleRules.Solve(cur, boosts, tree.Cap);
            var rises = new List<TempleRise>();
            for (var j = 0; j < TempleRules.Cells; j++)
            {
                if (j == i || now.T[j].Empty || now.T[j].Room == TempleRoom.Path) continue;
                var turned = !before.T[j].Empty && now.T[j].Room != before.T[j].Room;
                if (turned || now.Tiers[j] > before.Tiers[j]) rises.Add(new TempleRise(now.T[j].Room, now.Tiers[j], turned));
            }
            before = now;
            steps.Add(new TempleStep(hand[k].Card, hand[k].Medallion, i, hand[k].Room, end.Tiers[i], now.Tiers[i], rises, TempleRules.Links(now.T, i), role?.Invoke(i) ?? TempleRole.None));
        }
        for (var k = 0; k < hand.Count; k++)
            if (hand[k].Medallion < 0 && !order.Any(m => m.K == k)) left.Add((hand[k].Card, hand[k].Room == TempleRoom.Path ? TempleSkip.Path : TempleSkip.NotWorth));
        TempleRun? run = null;
        if (route != null)
        {
            (run, var place) = route.Run(final, cards, green, console);
            if (place is { } p)
            {
                steps.Add(new TempleStep(p.Card, -1, p.Cell, cards[p.Card].Room, 1, 1, Array.Empty<TempleRise>(), 0, p.Role));
                left.RemoveAll(f => f.Card == p.Card);
            }
        }
        var uses = UseMedallions(medallions, final, boosts, goal, left.Count(f => f.Why is TempleSkip.Path or TempleSkip.NotWorth), console,
            steps.Where(s => s.Medallion >= 0).Select(s => s.Medallion).ToHashSet(), full, tree);
        return new TemplePlan(steps, left, uses, full, run, Math.Round((score - start) * 100) / 100);
    }
}
