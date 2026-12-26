using POE2Overlay.App;
using POE2Overlay.Core.Game;
using Xunit;

namespace POE2Overlay.Tests;

/// <summary>What the waystone and tablet guide draws in a frame, from what was found a moment before.</summary>
public sealed class MapItemsViewTests
{
    private static readonly Box Slot = new(100, 600, 65, 65), Other = new(165, 600, 65, 65), Tip = new(50, 100, 900, 500);
    private static readonly MapItemRating Rating = new(true, "Abyss Tablet", MapItemGrade.Good, MapItemMark.Use, "Good", "", "", [], []);
    private static readonly MapItemsView Found = new([], null, new SelectedMapItem(Rating, Slot, Tip, [new TooltipMark(AffixTier.A, new Box(60, 200, 880, 30))]), true);

    [Fact]
    public void Nothing_changes_while_the_tooltip_stays()
    {
        var now = Found.Now(Slot, Tip);
        Assert.Same(Found.Selected, now.Selected);
        Assert.Equal(Tip, now.Tooltip);
    }

    [Fact]
    public void The_marks_follow_a_tooltip_that_moves()
    {
        var now = Found.Now(Slot, Tip with { X = 40, Y = 129 });
        Assert.Equal(new Box(50, 229, 880, 30), now.Selected!.Marks[0].Line);
    }

    [Fact]
    public void Another_item_or_another_text_has_no_marks_but_keeps_its_tooltip_clear()
    {
        var next = Tip with { X = 115 };
        Assert.Null(Found.Now(Other, next).Selected);
        Assert.Equal(next, Found.Now(Other, next).Tooltip);
        Assert.Null(Found.Now(Slot, Tip with { H = 470 }).Selected);
        Assert.Null(Found.Now(null, null).Selected);
    }
}
