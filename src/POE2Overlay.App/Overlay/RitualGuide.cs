using System.Globalization;
using POE2Overlay.Core.Game;

namespace POE2Overlay.App;

/// <summary>What the renderer draws for the Ritual guide: the text panel left of the window and one arrow, on what to click now
/// (<see cref="ArrowDown"/>: it sits above a button; otherwise on the corner of an item, pointing into it).</summary>
public sealed record RitualGuideView(IReadOnlyList<TempleLine> Lines, float ArrowX, float ArrowY, bool ArrowDown, (float X, float Y, float W, float H) Window);

/// <summary>Turns the Favours window and its plan into one suggested next step (the title says it is a suggestion): a title, why, and what comes after.</summary>
internal static class RitualGuide
{
    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>False when the tribute, or the cost of something worth stopping for, was not read (a patch moved the fields): with half a
    /// reading the plan would say to reroll over the best item, so there is no guide at all.</summary>
    public static bool Readable(Poe2Live.RitualView v, IReadOnlyList<double?> values)
        => v.Tribute >= 0 && !v.Rewards.Where((r, k) => !r.Deferred && r.Cost == 0 && r.FullCost == 0 && values[k] >= RitualPlanner.Worth).Any();

    /// <param name="names">Name shown for each reward.</param>
    /// <param name="values">Value of each stack in divine; null = no price.</param>
    /// <param name="price">Reward index → its value as text in the chosen currency (only asked for rewards with a price).</param>
    public static RitualGuideView Build(Poe2Live.RitualView v, IReadOnlyList<string> names, IReadOnlyList<double?> values, RitualPlan plan, double fee, Func<int, string> price)
    {
        var lines = new List<TempleLine>();
        void Say(TempleTone t, string s) => lines.Add(new TempleLine(t, s));
        var step = plan.Steps[0]; var king = v.KingButton.W > 0;
        string Worth(int k) => $"Worth {price(k)}";
        var cost = step.Offer < 0 ? 0 : v.Deferring ? v.Rewards[step.Offer].FullCost : v.Rewards[step.Offer].Cost;   // a deferred item that came back asks a little less than its full price
        var target = step.Offer >= 0 ? (v.Rewards[step.Offer].X, v.Rewards[step.Offer].Y, v.Rewards[step.Offer].W, v.Rewards[step.Offer].H) : step.Act switch
        { RitualAct.Reroll => v.RerollButton, RitualAct.King => v.KingButton, _ => default };
        var button = step.Offer < 0;

        switch (step.Act)
        {
            case RitualAct.Take:
                Say(TempleTone.Title, $"Suggestion: take {names[step.Offer]}");
                Say(TempleTone.Text, $"{Worth(step.Offer)}, costs {N(cost)} tribute.");
                break;
            case RitualAct.Defer:
                Say(TempleTone.Title, $"Suggestion: defer {names[step.Offer]}");
                Say(TempleTone.Text, $"{Worth(step.Offer)}, costs {N(cost)}. Deferring costs {(v.Deferring ? "" : "about ")}{N(v.Deferring ? v.Rewards[step.Offer].Cost : (int)Math.Ceiling(cost * fee))}.");
                break;
            case RitualAct.Spend:
                Say(TempleTone.Title, $"Suggestion: take {names[step.Offer]}");
                Say(TempleTone.Text, king ? $"{Worth(step.Offer)} for {N(cost)} tribute: a better deal than the king." : $"{Worth(step.Offer)} for {N(cost)}. The king takes no tribute on this map.");
                break;
            case RitualAct.Reroll:
                Say(TempleTone.Title, v.Rerolls < 0 ? "Suggestion: reroll, if you still can" : "Suggestion: reroll");
                Say(TempleTone.Text, $"Nothing worth 1 divine or more to take. It costs 1,000 and leaves {N(step.Left)}.");
                break;
            case RitualAct.King:
                Say(TempleTone.Title, "Suggestion: give the tribute to the king");
                Say(TempleTone.Text, (v.Rerolls == 0 ? "No rerolls left" : $"A reroll costs 1,000 and you have {N(v.Tribute)}") + ". Leftover tribute is lost when you leave the map.");
                break;
            default:
                Say(TempleTone.Title, "Nothing else to take");
                Say(TempleTone.Text, king ? "The tribute is gone." : "The king takes no tribute on this map.");
                break;
        }
        // The hourglass changes what a click on an item does, so it can be the thing to click first.
        if (step.Act == RitualAct.Defer && !v.Deferring) { target = v.DeferButton; button = true; Say(TempleTone.Text, "Click the hourglass, then the item."); }
        else if (step.Act is RitualAct.Take or RitualAct.Spend && v.Deferring) { target = v.DeferButton; button = true; Say(TempleTone.Warn, "The hourglass is on: click it first, or the item is deferred."); }

        if (plan.Steps.Count > 1)
        {
            var next = plan.Steps[1];
            Say(TempleTone.Hint, "Then: " + next.Act switch
            {
                RitualAct.Take or RitualAct.Spend => $"take {names[next.Offer]}",
                RitualAct.Defer => $"defer {names[next.Offer]}",
                RitualAct.Reroll => "reroll",
                RitualAct.King => "give the rest to the king",
                _ => "nothing else to take",
            } + ".");
        }
        if (plan.Missed >= 0) Say(TempleTone.Warn, $"{names[plan.Missed]} is worth {price(plan.Missed)}, but there is not enough tribute even to defer it.");
        var blind = v.Rewards.Select((r, k) => (r, k)).Count(x => !x.r.Deferred && values[x.k] is null);
        if (blind > 0) Say(TempleTone.Warn, blind == 1 ? "One item has no price: check it first." : $"{blind} items have no price: check them first.");
        return new RitualGuideView(lines, button ? target.Item1 + target.Item3 * 0.5f : target.Item1, target.Item3 > 0 ? target.Item2 : -1f, button, v.Window);
    }
}
