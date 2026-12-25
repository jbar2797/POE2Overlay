using POE2Overlay.Core.Game;
using POE2Overlay.App;
using Xunit;
using Entry = POE2Overlay.Core.Game.Poe2CurrencyExchange.StockEntry;

namespace POE2Overlay.Tests;

public sealed class PanelLayoutTests
{
    public static TheoryData<int, int> Screens => new()
    {
        { 1024, 768 }, { 1280, 720 }, { 1280, 800 }, { 1280, 1024 }, { 1366, 768 }, { 1920, 1080 }, { 1920, 1200 }, { 2560, 1080 }, { 2560, 1440 }, { 3424, 1353 },
        { 3440, 1440 }, { 3840, 1080 }, { 3840, 1600 }, { 3840, 2160 }, { 5120, 1440 }, { 7680, 2160 }, { 1080, 1920 },
    };

    private static float Scale(int w, int h) => Math.Clamp(OverlayPen.WindowScale(w, h), 0.85f, 4f);
    private static bool Whole(Box b, float w, float h) => b.X >= 0 && b.Y >= 0 && b.Right <= w && b.Bottom <= h;

    [Theory, MemberData(nameof(Screens))]
    public void Panel_is_whole_on_the_screen_wherever_the_window_is(int w, int h)
    {
        var s = Scale(w, h); float pw = 320 * s, ph = 260 * s;
        foreach (var x in new[] { -0.5f, 0f, 0.3f, 0.6f, 0.95f, 1.5f })
            foreach (var y in new[] { -0.5f, 0f, 0.5f, 0.91f, 1.5f })
            {
                var game = new Box(x * w, y * h, h * 0.6f, h * 0.8f);
                var b = PanelLayout.Place(pw, ph, [(game.X - pw - 8, game.Y), (game.Right + 8, game.Y)], [game], w, h, 8 * s);
                Assert.True(Whole(b, w, h), $"{b}");
            }
    }

    [Theory, MemberData(nameof(Screens))]
    public void Side_panels_keep_off_the_inventory_and_the_stash_when_there_is_room(int w, int h)
    {
        var s = Scale(w, h); float side = h * 986 / 1600f, pw = 268 * s, ph = 200 * s;
        Box[] windows = [new(w - side, 0, side, h), new(0, 0, side, h)];
        foreach (var open in new[] { windows[..1], windows[1..], windows })
        {
            Assert.All(open, o => Assert.True(PanelLayout.IsWindow(o, w, h) || side > w * 0.9f));
            var b = PanelLayout.Place(pw, ph, [(w - h * 0.27f - pw, 8)], open, w, h, 8 * s);
            Assert.True(Whole(b, w, h));
            if (w - side * open.Length >= pw + 60 * s) Assert.Equal(0f, PanelLayout.Covered(b, open));
        }
    }

    [Theory, MemberData(nameof(Screens))]
    public void Tooltip_zone_is_on_the_screen_and_over_the_item(int w, int h)
    {
        foreach (var x in new[] { 0f, 0.5f, 0.97f })
        {
            var item = new Box(x * w, h * 0.5f, 0.03f * w, 0.05f * h); var z = PanelLayout.TooltipZone(item, w, h);
            Assert.True(Whole(z, w + 0.5f, h)); Assert.True(z.X <= item.X + 0.5f && z.Right >= item.Right - 0.5f);
        }
    }

    [Fact]
    public void Tag_flips_to_the_left_at_the_edge()
    {
        Assert.Equal(208f, PanelLayout.Beside(new Box(100, 50, 100, 20), 60, 22, 8, 1920, 1080).X);
        Assert.Equal(1742f, PanelLayout.Beside(new Box(1810, 50, 100, 20), 60, 22, 8, 1920, 1080).X);
    }

    [Theory]
    [InlineData(3440, 1440, 0, 0, 3440, 1440)]        // the whole screen
    [InlineData(3440, 1440, 2041, 1313, 57, 57)]      // a skill icon
    [InlineData(1920, 1080, 10, 371, 702, 432)]       // the chat
    public void Hud_is_not_a_window(int w, int h, float x, float y, float bw, float bh) => Assert.False(PanelLayout.IsWindow(new Box(x, y, bw, bh), w, h));

    [Fact]
    public void Exchange_book_is_told_from_garbage()
    {
        Assert.True(Poe2CurrencyExchange.IsBook([new(50, 1, 1200), new(51, 1, 300), new(0, 0, 9000)]));
        Assert.True(Poe2CurrencyExchange.IsBook([new(50, 1, 1200)]));
        // Read live 2026-12-24 off a skill icon, with the exchange closed.
        Assert.False(Poe2CurrencyExchange.IsBook([new(48760, 44336, 1028534448), new(12504, 15694, 1028534488), new(12536, 15694, 490290160), new(0, 0, 0), new(0, 0, 1028534544), new(12560, 15694, 1028534576)]));
        Assert.False(Poe2CurrencyExchange.IsBook([new(0, 0, 5)]));
        Assert.False(Poe2CurrencyExchange.IsBook([]));
        Assert.False(Poe2CurrencyExchange.IsBook([new(51, 50, 3145776), new(38, 48, 101)]));                    // text read as numbers
        Assert.False(Poe2CurrencyExchange.IsBook([new(50, 1, 5), new(40, 1, 5), new(60, 1, 5)]));               // not sorted by price
    }

    [Fact]
    public void Exchange_with_a_controller_is_read_from_its_tables()
    {
        // Live 2026-12-24: buying Chaos with Divine.
        static string R(string v) => $" <kalguurlightgrey>{{{v}}} : <kalguurlightgrey>{{1}}";
        var sell = Poe2CurrencyExchange.FromTable([(R("24.83"), "298"), (R("24.80"), "372"), (R("24.60"), "1,476"), ("< " + R("24.56"), "9,999")], available: true);
        Assert.Equal([12, 15, 60], sell.Select(e => e.ListedCount));              // in Divine, what the player pays
        Assert.Equal(24.83, 1 / sell[0].Ratio, 3);
        Assert.True(sell[0].Ratio < sell[1].Ratio);                               // the best one first
        var buy = Poe2CurrencyExchange.FromTable([(R("24.90"), "60"), (R("25"), "6,956")], available: false);
        Assert.Equal(24.90, buy[0].Get / (double)buy[0].Give, 3); Assert.Equal(6956, buy[1].ListedCount);
        Assert.Equal((1d, 1234.5), Poe2CurrencyExchange.ParseRatio("<a>{1} : <a>{1,234.5}"));
        Assert.Null(Poe2CurrencyExchange.ParseRatio("Ratio"));
        Assert.Equal("1:24.83", OverlayRenderer.Rate(sell[0].Ratio)); Assert.Equal("487:1", OverlayRenderer.Rate(487));
    }

    [Fact]
    public void Only_untouched_map_colors_are_lightened()
    {
        var old = new POE2Overlay.App.Config.TerrainSettings { InteriorColor = "#506482", InteriorOpacity = 0.118f, EdgeColor = "#FF0000", EdgeOpacity = 0.706f };
        old.LightenIfStock();
        Assert.True(old.InteriorOpacity < 0.05f); Assert.Equal("#FF0000", old.EdgeColor); Assert.Equal(0.706f, old.EdgeOpacity);
    }
}
