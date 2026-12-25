namespace POE2Radar.Overlay;

/// <summary>A rectangle in overlay pixels.</summary>
public readonly record struct Box(float X, float Y, float W, float H)
{
    public float Right => X + W;
    public float Bottom => Y + H;
    public float Overlap(in Box o) => MathF.Max(0f, MathF.Min(Right, o.Right) - MathF.Max(X, o.X)) * MathF.Max(0f, MathF.Min(Bottom, o.Bottom) - MathF.Max(Y, o.Y));
}

/// <summary>
/// Where the overlay's panels go, at any resolution and window shape: always whole on the screen, off the game's windows and off each other.
/// Pure logic. Every panel asks here; none works out its own limits.
/// </summary>
public static class PanelLayout
{
    /// <summary>Moves a box back inside the screen. One larger than the screen keeps its top left corner in view.</summary>
    public static Box Inside(Box b, float screenW, float screenH, float margin) => b with
    {
        X = MathF.Round(Math.Clamp(b.X, margin, MathF.Max(margin, screenW - margin - b.W))),
        Y = MathF.Round(Math.Clamp(b.Y, margin, MathF.Max(margin, screenH - margin - b.H))),
    };

    /// <summary>The first preferred spot that is free; else the free spot closest to the first one; else the one that covers least.</summary>
    public static Box Place(float w, float h, IReadOnlyList<(float X, float Y)> preferred, IReadOnlyList<Box> avoid, float screenW, float screenH, float margin)
    {
        var best = default(Box); var least = float.MaxValue;
        foreach (var (x, y) in preferred)
        {
            var b = Inside(new Box(x, y, w, h), screenW, screenH, margin); var covered = Covered(b, avoid);
            if (covered <= 0f) return b;
            if (covered < least) { least = covered; best = b; }
        }
        const int cols = 32, rows = 18;
        var from = Inside(new Box(preferred[0].X, preferred[0].Y, w, h), screenW, screenH, margin);
        float spanX = MathF.Max(0f, screenW - margin * 2f - w), spanY = MathF.Max(0f, screenH - margin * 2f - h), nearest = float.MaxValue;
        for (var r = 0; r <= rows; r++)
            for (var c = 0; c <= cols; c++)
            {
                var b = Inside(new Box(margin + spanX * c / cols, margin + spanY * r / rows, w, h), screenW, screenH, margin);
                var covered = Covered(b, avoid);
                var far = (b.X - from.X) * (b.X - from.X) + (b.Y - from.Y) * (b.Y - from.Y);
                if (covered > least || (covered == least && far >= nearest)) continue;
                least = covered; nearest = far; best = b;
            }
        return best;
    }

    public static float Covered(in Box b, IReadOnlyList<Box> avoid)
    {
        var sum = 0f;
        foreach (var a in avoid) sum += b.Overlap(a);
        return sum;
    }

    /// <summary>A tag next to a row: on its right, or on its left when the screen ends there.</summary>
    public static Box Beside(Box row, float w, float h, float gap, float screenW, float screenH)
    {
        var x = row.Right + gap;
        if (x + w > screenW && row.X - gap - w >= 0f) x = row.X - gap - w;
        return Inside(new Box(x, row.Y + (row.H - h) * 0.5f, w, h), screenW, screenH, 0f);
    }

    /// <summary>Where the game may draw the tooltip of a hovered item: a column over the item, moved inside the screen like the tooltip is.
    /// Its real rectangle can't be read, so this is the widest one, over the whole height.</summary>
    public static Box TooltipZone(Box item, float screenW, float screenH)
    {
        var w = MathF.Min(screenW, screenH * 0.6f);
        return new Box(Math.Clamp(item.X + (item.W - w) * 0.5f, 0f, screenW - w), 0f, w, screenH);
    }

    /// <summary>Whether a rectangle of the game's interface is a window (inventory, stash, vendor): tall, and not the whole screen. The game
    /// sizes them by the height.</summary>
    public static bool IsWindow(in Box b, float screenW, float screenH)
        => b.H >= screenH * 0.55f && b.H <= screenH * 1.1f && b.W >= screenH * 0.3f && b.W <= screenH * 1.3f && b.W <= screenW * 0.9f
           && b.Right > 0f && b.X < screenW && b.Bottom > 0f && b.Y < screenH;

    /// <summary>What the panels that are always there keep off: the game's own HUD and the middle, where the fight is.</summary>
    public static Box[] Hud(float screenW, float screenH, float uiMargin) =>
    [
        new(screenW - uiMargin - screenH * 0.27f, 0f, uiMargin + screenH * 0.27f, screenH * 0.3f),   // minimap
        new(0f, 0f, uiMargin + screenH * 0.5f, screenH * 0.085f),                                    // buffs
        new(0f, screenH * 0.73f, uiMargin + screenH * 0.27f, screenH * 0.27f),                       // life
        new(screenW - uiMargin - screenH * 0.27f, screenH * 0.73f, uiMargin + screenH * 0.27f, screenH * 0.27f),   // mana
        new(screenW * 0.3f, screenH * 0.85f, screenW * 0.4f, screenH * 0.15f),                       // skills
        new(screenW * 0.36f, screenH * 0.3f, screenW * 0.28f, screenH * 0.4f),                       // the player
    ];
}
