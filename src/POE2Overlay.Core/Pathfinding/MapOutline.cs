using POE2Overlay.Core.Game;
using V2 = System.Numerics.Vector2;

namespace POE2Overlay.Core.Pathfinding;

/// <summary>The outline of the walkable ground as closed lines, laid exactly where the game's own map draws its line, so that ours covers it.
/// Pure logic. The grid is softened a little and the line follows the level <see cref="Level"/>: that smooths the steps and puts the line
/// about one and a half cells outside the walkable cells, where the game has it (measured on screenshots, 2026-12-24).</summary>
public static class MapOutline
{
    private const float Level = 20.5f;                       // of 256
    private static readonly int[] Soft = [1, 4, 6, 4, 1];    // adds up to 16; both ways: 256

    /// <summary>Closed lines in grid cells, already moved by the height of the ground (<see cref="Poe2Live.TerrainData.Lift"/>).</summary>
    public static List<V2[]> Trace(Poe2Live.TerrainData t)
    {
        int w = t.Width, h = t.Height;
        var walk = t.Walkable;
        var rows = new byte[w * h]; var soft = new byte[w * h];
        Parallel.For(0, h, y =>
        {
            var o = y * w;
            for (var x = 0; x < w; x++)
            {
                var s = 0;
                for (var k = -2; k <= 2; k++) if (x + k >= 0 && x + k < w && walk[o + x + k] != 0) s += Soft[k + 2];
                rows[o + x] = (byte)s;
            }
        });
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var s = 0;
                for (var k = -2; k <= 2; k++) if (y + k >= 0 && y + k < h) s += rows[(y + k) * w + x] * Soft[k + 2];
                soft[y * w + x] = (byte)Math.Min(s, 255);
            }
        });

        // Marching squares between cell centers. A point lies on the edge between two neighbouring cells and joins at most two pieces of line.
        int At(int x, int y) => x < 0 || y < 0 || x >= w || y >= h ? 0 : soft[y * w + x];
        long Across(int x, int y) => 2L * ((y + 1L) * (w + 2) + x + 1);        // between (x, y) and (x + 1, y)
        long Down(int x, int y) => Across(x, y) + 1;                            // between (x, y) and (x, y + 1)
        var next = new Dictionary<long, (long A, long B)>();
        void Join(long a, long b)
        {
            next[a] = next.TryGetValue(a, out var l) ? (l.A, b) : (b, -1);
            next[b] = next.TryGetValue(b, out l) ? (l.A, a) : (a, -1);
        }
        for (var y = -1; y < h; y++)
            for (var x = -1; x < w; x++)
            {
                int a = At(x, y), b = At(x + 1, y), c = At(x + 1, y + 1), d = At(x, y + 1);
                var kind = (a > Level ? 1 : 0) | (b > Level ? 2 : 0) | (c > Level ? 4 : 0) | (d > Level ? 8 : 0);
                if (kind is 0 or 15) continue;
                long top = Across(x, y), bottom = Across(x, y + 1), left = Down(x, y), right = Down(x + 1, y);
                switch (kind)
                {
                    case 1 or 14: Join(left, top); break;
                    case 2 or 13: Join(top, right); break;
                    case 4 or 11: Join(right, bottom); break;
                    case 8 or 7: Join(bottom, left); break;
                    case 3 or 12: Join(left, right); break;
                    case 6 or 9: Join(top, bottom); break;
                    case 5: Join(left, top); Join(right, bottom); break;
                    case 10: Join(top, right); Join(bottom, left); break;
                }
            }

        V2 Point(long id)
        {
            var cell = id / 2; int y = (int)(cell / (w + 2)) - 1, x = (int)(cell % (w + 2)) - 1;
            bool down = (id & 1) != 0; int x2 = down ? x : x + 1, y2 = down ? y + 1 : y;
            float a = At(x, y), b = At(x2, y2), f = (Level - a) / (b - a);
            var p = new V2(x + 0.5f + (down ? 0f : f), y + 0.5f + (down ? f : 0f));
            var lift = Near(t, p);
            return new V2(p.X + lift, p.Y + lift);
        }
        var lines = new List<V2[]>(); var line = new List<V2>();
        foreach (var start in next.Keys.ToArray())
        {
            if (!next.ContainsKey(start)) continue;
            line.Clear();
            long at = start, from = -1;
            while (next.Remove(at, out var l)) { line.Add(Point(at)); var to = l.A == from ? l.B : l.A; from = at; at = to; }
            if (line.Count >= 4) lines.Add([.. line]);
        }
        return lines;
    }

    /// <summary>The lift of the walkable ground next to a wall. The wall's own cells may be the top of a cliff.</summary>
    private static float Near(Poe2Live.TerrainData t, V2 p)
    {
        if (t.Height16 is not { } high) return 0f;
        int cx = (int)p.X, cy = (int)p.Y; float sum = 0, all = 0;
        for (var y = Math.Max(0, cy - 3); y <= Math.Min(t.Height - 1, cy + 3); y++)
            for (var x = Math.Max(0, cx - 3); x <= Math.Min(t.Width - 1, cx + 3); x++)
            {
                var i = y * t.Width + x; if (t.Walkable[i] == 0) continue;
                var k = 1f / (0.5f + V2.DistanceSquared(p, new V2(x + 0.5f, y + 0.5f))); sum += k * high[i]; all += k;
            }
        return all > 0f ? sum / all * GroundHeight.UnitInCells * 0.5f : 0f;
    }
}
