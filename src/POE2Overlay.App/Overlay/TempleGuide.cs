using POE2Overlay.Core.Game;

namespace POE2Overlay.App;

public enum TempleTone { Title, Name, Text, Hint, Warn, Head }
/// <summary>What stands for a room or a medallion in the panel: its art in the temple sheet, or a Path's corridors.</summary>
public readonly record struct TempleMark(string? Icon, TempleSide Exits = TempleSide.None)
{
    public bool Any => Icon != null || Exits != TempleSide.None;
    public static TempleMark Of(TempleCard c) => c.Room == TempleRoom.Path ? new(null, c.Exits) : Of(c.Room);
    public static TempleMark Of(TempleRoom r) => new(GameIcons.Temple.Has(r.ToString()) ? r.ToString() : null);
    public static TempleMark Of(TempleMedallion m) => m.Kind == TempleMedal.Uromoti && Of(m.Room) is { Any: true } room ? room   // the game draws the room on it
        : new(GameIcons.Temple.Has(m.Kind.ToString()) ? m.Kind.ToString() : null);
}
/// <summary>One line of the temple panel. <see cref="Next"/> draws the arrow of the step to do now before it.</summary>
public readonly record struct TempleLine(TempleTone Tone, string Text, TempleMark Mark = default, bool Next = false);
public enum TempleSpot { EmptyCell, Room, Card, Medallion }
/// <summary>Where the step to do now points at, in screen pixels: the card or medallion to take, and the cell it goes on.
/// Only that step is marked: placing it replans the rest, so a number on a later one would change under the player.</summary>
public readonly record struct TempleArrow(float X, float Y, TempleSpot Spot);
/// <summary>What the renderer draws over the Temple Console. <see cref="RightEdge"/> = left edge of the game's own right column.</summary>
public sealed record TempleGuideView(IReadOnlyList<TempleLine> Lines, IReadOnlyList<TempleArrow> Arrows, float RightEdge, bool ShowPanel);

/// <summary>Turns a temple reading and its plan into the arrows and sentences shown over the game (text ported from Cavaleiros do Redondo).</summary>
internal static class TempleGuide
{
    public static TempleGuideView Build(Poe2Live.TempleView v, TemplePlan plan, TempleGoal goal, bool fullTree, bool showPanel)
    {
        var lines = new List<TempleLine>(); var arrows = new List<TempleArrow>();
        void Say(TempleTone t, string s, TempleMark mark = default, bool next = false) => lines.Add(new TempleLine(t, s, mark, next));
        var run = plan.Run; var console = run?.Advice != null;
        var now = plan.Uses.Where(u => u.Now).ToList(); var total = plan.Steps.Count + now.Count;
        var onlyCards = now.Count == 0 && plan.Steps.All(s => s.Medallion < 0);

        Say(TempleTone.Title, console ? "Architect's console" : total > 0 ? onlyCards ? "Place in this order" : "Do this in order" : v.Cards.Count > 0 ? "Nothing to place now" : "No cards in hand");
        Say(TempleTone.Hint, $"{goal switch { TempleGoal.Atziri => "Atziri Farm", TempleGoal.Leveling => "Leveling", _ => "Currency Farm" }}, rooms up to {(fullTree ? "IV" : "III")}");
        if (run != null)
        {
            var (go, mind) = ThisRun(run, plan.Steps.Count > 0);
            Say(TempleTone.Text, go);
            if (run.LosesKey) Say(TempleTone.Warn, "The key is connected and Atziri is not: running now loses the key.");
            Say(TempleTone.Hint, mind);
        }
        if (plan.Full) Say(TempleTone.Warn, "Medallions at 6 of 6: the next one that drops is lost.");

        var next = true;                                     // until the first step is written
        void Step(string name, string why, TempleMark mark, int card, int medallion, int cell)
        {
            Say(TempleTone.Name, name, mark, next); Say(TempleTone.Text, why);
            if (!next) return;
            next = false;
            if (card >= 0 && card < v.CardRects.Count && v.CardRects[card] is { W: > 0 } c) arrows.Add(new TempleArrow(c.X + c.W, c.Y + c.H / 2, TempleSpot.Card));
            if (medallion >= 0 && medallion < v.MedallionRects.Count && v.MedallionRects[medallion] is { W: > 0 } m) arrows.Add(new TempleArrow(m.X, m.Y, TempleSpot.Medallion));
            if (cell < 0 || v.Entry[cell] is not { Y: > 0 } at) return;
            arrows.Add(v.Board[cell].Empty ? new TempleArrow(at.X, at.Y, TempleSpot.EmptyCell) : new TempleArrow(at.X, at.Y - v.CellHalfHeight, TempleSpot.Room));
        }
        foreach (var s in plan.Steps)
            if (s.Card >= 0) Step(CardName(v.Cards[s.Card]), Why(s, goal), TempleMark.Of(v.Cards[s.Card]), s.Card, -1, s.Cell);
            else Step($"Uromoti's: {TempleNames.Card(s.Room)}", Why(s, goal), TempleMark.Of(s.Room), -1, s.Medallion, s.Cell);
        foreach (var u in now)
            Step(Medal(v.Medallions[u.Medallion].Kind), UseText(u, v.Medallions[u.Medallion].Kind), TempleMark.Of(v.Medallions[u.Medallion]), -1, u.Medallion, u.Cell);

        if (console)
        {
            var marked = plan.Steps.Select(s => s.Card).ToHashSet();
            var rest = v.Cards.Select((c, k) => (c, k)).Where(x => !marked.Contains(x.k)).ToList();
            if (rest.Count > 0) Say(TempleTone.Head, "Console cards");
            foreach (var (c, k) in rest)
                Say(TempleTone.Text, $"{CardName(c)}: {run!.Advice![k] switch { TempleRole.Key => "first, it is the key to Atziri", TempleRole.NearLine => "vault, goes near the line", TempleRole.Corner => "no use on this run, goes in the corner", _ => "card not recognised" }}", TempleMark.Of(c));
        }
        else if (plan.Left.Count > 0)
        {
            Say(TempleTone.Head, $"Leave out ({plan.Left.Count})");
            foreach (var g in plan.Left.Select(l => (Name: CardName(v.Cards[l.Card]), Why: LeftText(l.Why, goal), Mark: TempleMark.Of(v.Cards[l.Card]))).GroupBy(x => x))
                Say(TempleTone.Text, $"{g.Key.Name}{(g.Count() > 1 ? $" ({g.Count()})" : "")}: {g.Key.Why}", g.Key.Mark);
        }
        var kept = plan.Uses.Where(u => !u.Now).ToList();
        if (kept.Count > 0)
        {
            Say(TempleTone.Head, $"Medallions ({v.Medallions.Count} of 6)");
            foreach (var g in kept.Select(u => (Name: MedalOf(v.Medallions[u.Medallion]), What: UseText(u, v.Medallions[u.Medallion].Kind), Mark: TempleMark.Of(v.Medallions[u.Medallion]))).GroupBy(x => x))
                Say(TempleTone.Text, $"{g.Key.Name}{(g.Count() > 1 ? $" ({g.Count()})" : "")}: {g.Key.What}", g.Key.Mark);
        }
        if (total > 0) Say(TempleTone.Hint, goal switch
        {
            TempleGoal.Atziri => "The order is an estimate: which rooms fall is random.",
            TempleGoal.Leveling => "The order is an estimate, from the XP each room gives.",
            _ => $"The order is an estimate, with prices from {TemplePlanner.PricesFrom}.",
        });
        return new TempleGuideView(lines, arrows, v.MedallionsPanel.W > 0 ? v.MedallionsPanel.X : float.MaxValue, showPanel);
    }

    private static string CardName(TempleCard c) => c.Room == TempleRoom.Unknown ? "Card" : TempleNames.Card(c.Room);

    private static string Medal(TempleMedal m) => m == TempleMedal.Unknown ? "Medallion" : m + "'s";
    private static string MedalOf(TempleMedallion m) => m.Kind == TempleMedal.Uromoti && m.Room != TempleRoom.None ? $"Uromoti's, {TempleNames.Card(m.Room)}" : Medal(m.Kind);

    private static string LeftText(TempleSkip why, TempleGoal goal) => why switch
    {
        TempleSkip.Unknown => "card not recognised",
        TempleSkip.OtherRule => "the guide does not cover this card yet",
        _ when goal == TempleGoal.Atziri => "does not help reach Atziri",
        TempleSkip.Path when goal == TempleGoal.Leveling => "does not fit the temple now",
        TempleSkip.Path => "opens no better cell now",
        _ => "does not improve the temple now",
    };

    private static string UseText(TempleUse u, TempleMedal kind) => u.Hold switch
    {
        TempleHold.Unknown => "not recognised, check it in the game",
        TempleHold.NotWorth => "keep it, no gain for the temple now",
        TempleHold.ConsoleOnly => "keep it for the Architect's console",
        TempleHold.NothingLeft => "keep it for a bad hand",
        TempleHold.TempleOpen => "only at the outside console, before the next run",
        _ => kind switch
        {
            TempleMedal.Quipolatl => $"{TempleNames.Placed(u.Room, u.Tier - 1)} goes up to {TempleNames.Tier(u.Tier)}",
            TempleMedal.Juatalotli => $"{TempleNames.Placed(u.Room, u.Tier)} does not fall at the next closing",
            TempleMedal.Puhuarte => u.Swap == 1 ? "Last: swaps the leftover card" : $"Last: swaps the {u.Swap} leftover cards",
            TempleMedal.Estazunti => "Before you choose: one more Restricted Room at this console",
            TempleMedal.Hayoxi => "optional: swaps an unused card for another",
            TempleMedal.Zantipi => "optional, before opening: +1 Waystone modifier for 10 temples",
            _ => "",
        },
    };

    private static string Why(TempleStep s, TempleGoal goal)
    {
        switch (s.Role)
        {
            case TempleRole.Line: return "Path of this run";
            case TempleRole.Next: return "A head start on the next run";
            case TempleRole.Bait: return "Bait: falls instead of the line";
            case TempleRole.Key: return "The key, on the cell with the shortest path";
            case TempleRole.NearLine: return "Vault near the line: loot it on the Atziri run";
            case TempleRole.Corner: return "In the corner: the next key lands near the line";
        }
        var parts = s.Rises.Select(r => r.Turned ? $"Garrison becomes {TempleNames.Family(r.Room)}"
            // One source says the Alchemy Lab stops at II: until checked in game, its III is "should".
            : $"{TempleNames.Family(r.Room)} {(r.Room == TempleRoom.AlchemyLab && r.Tier >= 3 ? "should go up" : "goes up")} to {TempleNames.Tier(r.Tier)}").ToList();
        if (s.Room == TempleRoom.Path) return parts.Count > 0 ? $"Carries the power: {string.Join(", ", parts)}" : goal == TempleGoal.Leveling ? "Makes space for more rooms" : "Opens a good cell near the corridor";
        if (s.Enters > 1) parts.Insert(0, $"Enters at {TempleNames.Tier(s.Enters)}");
        else if (s.Tier > 1) parts.Insert(0, $"Reaches {TempleNames.Tier(s.Tier)} with the other cards");
        if (parts.Count > 0) return string.Join(". ", parts);
        if (s.Room == TempleRoom.TreasureVault) return "One more chest on this run";
        if (goal == TempleGoal.Leveling)
            return s.Room switch
            {
                TempleRoom.SynthfleshLab => "Every monster gives more XP",
                TempleRoom.Garrison => "More monsters in the temple",
                TempleRoom.Commander or TempleRoom.Armoury or TempleRoom.Generator => "Stronger monsters, which give more XP",
                _ => "One more room with monsters",
            };
        if (s.Room == TempleRoom.Generator) return "Powers the Paths around it";
        return s.Links > 1 ? "Holds the neighbouring rooms at the closing" : "Bait: can fall instead of a good room";
    }

    private static (string Go, string Mind) ThisRun(TempleRun r, bool marked)
    {
        string Missing(string until) => r.Missing == 0 ? $"The line already reaches {until}." : r.Missing >= 99 ? $"No path to {until} yet." : $"{(r.Missing == 1 ? "1 more card" : $"{r.Missing} more cards")} for the line to reach {until}.";
        var door = r.Clear > 1 ? $" Clear about {r.Clear} rooms to open the door." : "";
        switch (r.Stage)
        {
            case TempleStage.KeyConsole or TempleStage.Console when marked: return ("Put the card on the cell with the arrow.", "Then click the next card.");
            case TempleStage.KeyConsole: return ("Start with the key: the Royal Access Chamber.", "Of the green cells, the best has the shortest path to the line.");
            case TempleStage.Console: return ("The key is already in the temple.", "Vaults go near the line, the rest in the corner.");
            case TempleStage.Architect: return (Missing("the Architect") + (r.Missing == 0 ? " Kill it and place the key from the console there." : ""), "The key only comes with the temple at level 75 or higher." + door);
            default: return (Missing("the key and Atziri") + (r.Missing > 0 ? " Do not run for the boss yet." : ""), "Go through the key first, do not kill the Architect, and take Atziri's Medallion." + door);
        }
    }
}
