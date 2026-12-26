using POE2Overlay.Core.Game;
using Vortice.Mathematics;
using RawRectF = Vortice.RawRectF;

namespace POE2Overlay.App;

/// <summary>A waystone or tablet with a mark, and its slot.</summary>
public readonly record struct MapItemTile(Box Slot, MapItemMark Mark);

/// <summary>A line of the game's tooltip to mark.</summary>
public readonly record struct TooltipMark(AffixTier Tier, Box Line, bool Bad = false);

/// <summary>The waystone or tablet under the cursor. <paramref name="Tooltip"/> = the game's tooltip, when every affix to mark was found on it.</summary>
public sealed record SelectedMapItem(MapItemRating Rating, Box Slot, Box? Tooltip, IReadOnlyList<TooltipMark> Marks);

/// <summary>The waystones and tablets on screen. <paramref name="Tooltip"/> is the open tooltip of any item, theirs or not, <paramref name="Cursor"/> that item's slot.</summary>
public sealed record MapItemsView(IReadOnlyList<MapItemTile> Tiles, Box? Tooltip, SelectedMapItem? Selected, bool ShowPanel, Box? Cursor = null)
{
    /// <summary>The view for this very frame: what was found out a moment ago, on the tooltip as it is now. It can have moved, or be another item's.</summary>
    public MapItemsView Now(Box? cursor, Box? tooltip)
    {
        var on = Selected;
        if (on != null && on.Slot != cursor) on = null;
        if (on is { Tooltip: { } was } && tooltip is { } now && now != was)
            on = MathF.Abs(now.W - was.W) > 1f || MathF.Abs(now.H - was.H) > 1f ? null       // other text: wait for the next look
                : on with { Tooltip = now, Marks = on.Marks.Select(m => m with { Line = m.Line with { X = m.Line.X + now.X - was.X, Y = m.Line.Y + now.Y - was.Y } }).ToList() };
        return this with { Cursor = cursor, Tooltip = tooltip, Selected = on };
    }
}

// The guide for waystones and tablets: a mark on every one worth a look in the open stash or inventory; for the selected one, green or gold on what is worth
// having and red on what is dangerous, on the game's own tooltip, and next to it the verdict and the next orb.
public sealed partial class OverlayRenderer
{
    private void DrawMapItems(RenderContext ctx)
    {
        if (ctx.MapItems is not { } view) return;
        var pen = _pen!; var tip = view.Tooltip;
        foreach (var t in view.Tiles)
        {
            var side = MathF.Min(pen.U(18), MathF.Round(t.Slot.W * 0.42f));
            var at = new Box(t.Slot.Right - side - pen.U(1), t.Slot.Y + pen.U(1), side, side);
            if (tip is { } z && t.Slot != view.Cursor && z.Overlap(at) > 0f) continue;       // under the game's tooltip
            pen.Fill(new RawRectF(at.X, at.Y, at.Right, at.Bottom), Skin.Steel.Fade(0.85f), side * 0.5f);
            DrawMapItemMark(t.Mark, at.X, at.Y, side);
        }
        if (view.Selected is not { } on) return;
        if (on.Tooltip is { } own) foreach (var m in on.Marks) DrawTooltipMark(m, own);
        if (view.ShowPanel) DrawMapItemPanel(ctx, on, on.Tooltip ?? tip ?? on.Slot);
    }

    private static Color4 Tone(MapItemMark mark) => mark switch { MapItemMark.Sell => Skin.Wait, MapItemMark.Use => Skin.Good, MapItemMark.Craft => Skin.Blue, MapItemMark.Danger => Skin.Bad, _ => Skin.Ivory2 };
    private void DrawMapItemMark(MapItemMark mark, float x, float y, float side)
    {
        var pen = _pen!; var color = Tone(mark);
        switch (mark)
        {
            case MapItemMark.Sell: pen.Star(x, y, side, color); break;
            case MapItemMark.Use: pen.Tick(x, y, side, color); break;
            case MapItemMark.Craft: pen.Plus(x, y, side, color); break;
            case MapItemMark.Danger: pen.Alert(x, y, side, color); break;
        }
    }

    /// <summary>A faint band over the line and its mark in the tooltip's left margin, where the marks of all lines stand in one column.</summary>
    private void DrawTooltipMark(TooltipMark m, Box tip)
    {
        var pen = _pen!; var star = m.Tier == AffixTier.S; var weak = !m.Bad && m.Tier == AffixTier.B;
        var color = m.Bad ? Skin.Bad : star ? Skin.Wait : Skin.Good; float side = pen.U(18), left = tip.X + pen.U(5);
        pen.Fill(new RawRectF(left, m.Line.Y, tip.Right - pen.U(5), m.Line.Bottom), color.Fade(weak ? 0.07f : 0.15f), pen.U(3));
        var y = m.Line.Y + (m.Line.H - side) * 0.5f;
        if (m.Bad) pen.Alert(left + pen.U(2), y, side, color); else if (star) pen.Star(left + pen.U(2), y, side, color); else pen.Tick(left + pen.U(2), y, side, weak ? color.Fade(0.6f) : color);
    }

    /// <summary>The verdict, the next orb and, on a waystone, what it has of what it needs. The affixes are listed only when they could not be marked on the tooltip.</summary>
    private void DrawMapItemPanel(RenderContext ctx, SelectedMapItem on, Box tip)
    {
        var item = on.Rating; var list = on.Tooltip is null;
        var pen = _pen!; float pad = pen.U(12), mark = pen.U(18), gap = pen.U(8), line = pen.U(18), row = pen.U(20);
        float w = MathF.Min(pen.U(list ? 380 : 290), ctx.WindowWidth - gap * 2f), inner = w - pad * 2f;
        var danger = item.Affixes.Any(a => a.Bad); var sign = danger ? MapItemMark.Danger : item.Mark; var tone = Tone(sign);     // said here even when the item gets no mark in its corner

        // Measure first: the plate needs the height.
        var verdict = Wrap(item.Verdict, Face.Strong, inner - mark); var next = item.Next.Length > 0 ? Wrap("Next: " + item.Next, Face.SmallStrong, inner) : []; var detail = item.Detail.Length > 0 ? Wrap(item.Detail, Face.Small, inner) : [];
        var sums = item.Bonuses.Where(b => list || b.Wanted).ToList();
        var rows = item.Affixes.Where(a => list || (item.Tablet && a.Note.Length > 0)).Select(a =>
        {
            var note = a.Note;
            return (a.Tier, a.Bad, Lines: Wrap(a.Text, Face.Small, inner - mark - (note.Length > 0 ? pen.Width(note, Face.Small) + gap : 0f)), Note: note);
        }).ToList();
        var h = pad * 2f + verdict.Count * row + (next.Count + detail.Count) * line + (sums.Count > 0 ? pen.U(9) + sums.Count * line : 0f) + (rows.Count > 0 ? pen.U(9) + rows.Sum(r => r.Lines.Count * line + pen.U(3)) : 0f);

        // Next to the tooltip, on the side that covers less of the game's windows.
        var windows = ctx.GameWindows ?? [];
        var sides = new[] { (X: tip.Right + gap, tip.Y), (X: tip.X - gap - w, tip.Y) }.OrderBy(s => PanelLayout.Covered(new Box(s.X, s.Y, w, h), windows)).ToList();
        var box = PanelLayout.Place(w, h, sides, [tip, on.Slot], ctx.WindowWidth, ctx.WindowHeight, gap);
        _claimed.Add(box);

        pen.Plate(new RawRectF(box.X, box.Y, box.Right, box.Bottom));
        float x = box.X + pad, cy = box.Y + pad;
        DrawMapItemMark(sign, x - pen.U(3), cy, row);
        foreach (var l in verdict) { pen.Text(l, Face.Strong, sign != MapItemMark.None ? x + mark : x, cy, row, tone); cy += row; }
        foreach (var l in next) { pen.Text(l, Face.SmallStrong, x, cy, line, Skin.Blue); cy += line; }
        foreach (var l in detail) { pen.Text(l, Face.Small, x, cy, line, Skin.Ivory2); cy += line; }
        void Rule() { pen.Rule(x, x + inner, cy + pen.U(4)); cy += pen.U(9); }
        if (sums.Count > 0) Rule();
        foreach (var b in sums)
        {
            if (b.Met) pen.Tick(x - pen.U(2), cy, line, Skin.Good);
            pen.Text(b.Name, b.Wanted ? Face.SmallStrong : Face.Small, x + mark, cy, line, b.Wanted ? Skin.Ivory : Skin.Mail);
            pen.TextRight(b.Need > 0 ? $"{b.Value} (needs {b.Need})" : b.Value.ToString(), b.Wanted ? Face.SmallStrong : Face.Small, x + inner, cy, line, b.Met ? Skin.Good : b.Wanted ? Skin.Wait : Skin.Mail);
            cy += line;
        }
        if (rows.Count > 0) Rule();
        foreach (var (tier, bad, lines, note) in rows)
        {
            if (bad) pen.Alert(x - pen.U(2), cy, line, Skin.Bad);
            else if (tier == AffixTier.S) pen.Star(x - pen.U(2), cy, line, Skin.Wait);
            else if (tier > AffixTier.None) pen.Tick(x - pen.U(2), cy, line, tier == AffixTier.A ? Skin.Good : Skin.Good.Fade(0.6f));
            if (note.Length > 0) pen.TextRight(note, Face.Small, x + inner, cy, line, Skin.Mail);
            foreach (var l in lines) { pen.Text(l, Face.Small, x + mark, cy, line, bad ? Skin.Bad : tier switch { AffixTier.S => Skin.Wait, > AffixTier.None => Skin.Ivory, _ => item.Tablet ? Skin.Mail : Skin.Ivory2 }); cy += line; }
            cy += pen.U(3);
        }
    }
}
