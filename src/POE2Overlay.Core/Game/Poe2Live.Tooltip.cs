namespace POE2Overlay.Core.Game;

/// <summary>One line of a tooltip as it is on screen: its text without the game's markup, and its rectangle in overlay pixels.</summary>
public readonly record struct TooltipLine(string Text, float X, float Y, float W, float H);

/// <summary>The tooltip the game shows for an item slot.</summary>
public sealed record ItemTooltip(float X, float Y, float W, float H, IReadOnlyList<TooltipLine> Lines);

// The tooltip of an item: it is no part of the visible tree, each slot points at its own (✓ live 2026-12-25 with mouse and controller, Research --tooltip-hunt).
public sealed partial class Poe2Live
{
    /// <summary>Reads the tooltip of the slot that is selected or under the mouse. Null when it has none yet, or when the pointer isn't a tooltip of this
    /// slot (a patch moved it). ONLY for that slot: the others keep their last one, still marked visible.</summary>
    /// <param name="withLines">False = only where it is, which costs a tenth.</param>
    public ItemTooltip? ReadTooltip(in ItemSlot slot, nint inGameState, float winW, float winH, bool withLines)
    {
        var tip = Ptr(slot.El + Poe2.UiElement.Tooltip);
        if (tip == 0 || Ptr(tip + Poe2.UiElement.Self) != tip || Ptr(tip + Poe2.UiElement.Parent) != slot.El) return null;
        var controller = _ui.Resolve(inGameState).Controller;
        if (!TryUiElementRect(tip, winW, winH, out var x, out var y, out var w, out var h, rescale: controller) || w < slot.W || h < 20f) return null;
        var lines = new List<TooltipLine>();
        if (withLines) Collect(tip, 0);
        return new ItemTooltip(x, y, w, h, lines);

        // Hidden branches are left out: the lines are in it twice, the second time with the ranges that show while the details key is held.
        void Collect(nint el, int depth)
        {
            if (depth > 8 || lines.Count > 60 || !IsVisible(el)) return;
            if (ReadStdWString(el + Poe2.UiElement.Text) is { Length: > 2 } text && TryUiElementRect(el, winW, winH, out var lx, out var ly, out var lw, out var lh, rescale: controller))
                lines.Add(new TooltipLine(TooltipText.Plain(text), lx, ly, lw, lh));
            if (ChildSpan(el, out var first, out var n)) for (long i = 0; i < Math.Min(n, 64); i++) Collect(Ptr(first + (nint)(i * 8)), depth + 1);
        }
    }
}
