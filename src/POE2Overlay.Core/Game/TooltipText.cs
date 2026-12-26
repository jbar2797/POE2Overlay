using System.Text.RegularExpressions;

namespace POE2Overlay.Core.Game;

/// <summary>The text of the game's tooltips: without its markup, and which line of it an affix is. Pure logic.</summary>
public static partial class TooltipText
{
    [GeneratedRegex(@"\[(?:[^\]|]*\|)?([^\]]*)\]")] private static partial Regex Link();            // [MonsterEffectiveness|Effectiveness], [Rarity]
    [GeneratedRegex(@"<[^<>]*>|[{}]")] private static partial Regex Style();                         // <augmented>{+39%}
    [GeneratedRegex(@"(?<=\d)\(-?\d+(?:\.\d+)?--?\d+(?:\.\d+)?\)")] private static partial Regex Range();   // 14(10-15)%
    [GeneratedRegex(@"\d+(?:\.\d+)?|[a-z]+", RegexOptions.IgnoreCase)] private static partial Regex Word();

    public static string Plain(string text) => Range().Replace(Style().Replace(Link().Replace(text, "$1"), ""), "").Replace("\r", "").Trim();

    /// <summary>The line that says the same as <paramref name="text"/>, or -1. The game words some affixes a little differently on a tablet than its
    /// own descriptions do ("in Map" for "in Area"), so most of the words are enough, but the numbers must be the same.</summary>
    public static int Find(string text, IReadOnlyList<TooltipLine> lines)
    {
        var wanted = Words(text); var best = -1; var most = 0.6f;
        if (wanted.Count == 0) return -1;
        for (var i = 0; i < lines.Count; i++)
            foreach (var part in lines[i].Text.Split('\n'))
            {
                var words = Words(part);
                if (words.Count == 0 || !wanted.Where(IsNumber).ToHashSet().SetEquals(words.Where(IsNumber))) continue;
                var alike = wanted.Count(words.Contains) / (float)Math.Max(wanted.Count, words.Count);
                if (alike > most) (best, most) = (i, alike);
            }
        return best;
    }

    private static HashSet<string> Words(string text) => Word().Matches(text).Select(m => m.Value.ToLowerInvariant()).ToHashSet();
    private static bool IsNumber(string word) => char.IsDigit(word[0]);
}
