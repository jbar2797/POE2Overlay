using NVec2 = System.Numerics.Vector2;

namespace POE2Overlay.Core.Game;

/// <summary>The way from one explosive to the next over walkable ground, for the arrows: a bridge or a corner makes the straight line useless.
/// Pure logic, searched only in a box around the two points.</summary>
public static class ExpeditionFuse
{
    private const int Margin = 60, MaxSide = 700;

    /// <summary>The corners of the way, both ends included. Just the two ends when there is no terrain, no way inside the box, or nothing in between.</summary>
    public static IReadOnlyList<NVec2> Path(NVec2 from, NVec2 to, Func<int, int, bool>? walkable)
    {
        NVec2[] straight = [from, to];
        if (walkable == null || Clear(from, to, walkable)) return straight;
        int x0 = (int)MathF.Min(from.X, to.X) - Margin, y0 = (int)MathF.Min(from.Y, to.Y) - Margin;
        int w = (int)MathF.Abs(from.X - to.X) + 2 * Margin + 1, h = (int)MathF.Abs(from.Y - to.Y) + 2 * Margin + 1;
        if (w > MaxSide || h > MaxSide) return straight;
        bool Ok(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && walkable(x + x0, y + y0);
        int Near(NVec2 p)      // the detonator and the remnants stand on blocked cells: start from the closest free one
        {
            int px = (int)p.X - x0, py = (int)p.Y - y0;
            for (var r = 0; r <= 8; r++)
                for (var dy = -r; dy <= r; dy++)
                    for (var dx = -r; dx <= r; dx++)
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) == r && Ok(px + dx, py + dy)) return (py + dy) * w + px + dx;
            return -1;
        }
        int start = Near(from), goal = Near(to);
        if (start < 0 || goal < 0) return straight;

        var cost = new float[w * h]; Array.Fill(cost, float.MaxValue); var came = new int[w * h]; var open = new PriorityQueue<int, float>();
        float Left(int c) { float dx = c % w - goal % w, dy = c / w - goal / w; return MathF.Sqrt(dx * dx + dy * dy); }
        cost[start] = 0; came[start] = -1; open.Enqueue(start, Left(start));
        while (open.TryDequeue(out var c, out var f) && c != goal)
        {
            if (f > cost[c] + Left(c) + 0.01f) continue;       // an older, worse entry
            int cx = c % w, cy = c / w;
            for (var d = 0; d < 9; d++)
            {
                int dx = d % 3 - 1, dy = d / 3 - 1, nx = cx + dx, ny = cy + dy;
                if (d == 4 || !Ok(nx, ny) || dx != 0 && dy != 0 && (!Ok(nx, cy) || !Ok(cx, ny))) continue;
                var g = cost[c] + (dx != 0 && dy != 0 ? 1.41421f : 1f); var n = ny * w + nx;
                if (g < cost[n]) { cost[n] = g; came[n] = c; open.Enqueue(n, g + Left(n)); }
            }
        }
        if (cost[goal] == float.MaxValue) return straight;

        var cells = new List<NVec2>();
        for (var c = goal; c >= 0; c = came[c]) cells.Add(new NVec2(c % w + x0 + 0.5f, c / w + y0 + 0.5f));
        cells.Reverse();
        var way = new List<NVec2> { from };                    // keep only the corners: jump to the farthest cell still in a clear line
        for (var i = 0; i < cells.Count - 1;)
        {
            var j = cells.Count - 1;
            while (j > i + 1 && !Clear(cells[i], cells[j], walkable)) j--;
            if (j < cells.Count - 1) way.Add(cells[j]);
            i = j;
        }
        way.Add(to);
        return way;
    }

    private static bool Clear(NVec2 a, NVec2 b, Func<int, int, bool> walkable)
    {
        var n = Math.Max(1, (int)MathF.Ceiling(NVec2.Distance(a, b) * 2f));
        for (var i = 0; i <= n; i++) { var p = NVec2.Lerp(a, b, i / (float)n); if (!walkable((int)p.X, (int)p.Y)) return false; }
        return true;
    }
}
