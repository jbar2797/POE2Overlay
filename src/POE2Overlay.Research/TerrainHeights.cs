using System.Globalization;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary><c>--terrain-heights --out dir [--secs N]</c> — READ-ONLY dump of what the ground's height is worked out from: the terrain struct, the
/// tiles, the height data of each kind of tile, the walkable grid, the outline the radar draws, where every entity stands (its Z is the answer to compare with),
/// and then the player's position and the map's shift and zoom for a few seconds, to line up with a screenshot.</summary>
internal static class TerrainHeights
{
    public static int Run(ProcessHandle process, MemoryReader r, string dir, int secs)
    {
        Directory.CreateDirectory(dir);
        nint P(nint a) => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;
        Poe2Live? live = null; nint igs = 0, area = 0, me = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, r, pat).Distinct())
                if (live is null && new Poe2Live(r, s) is var l && l.TryResolve(out igs, out area, out me)) live = l;
        if (live is null) { Console.WriteLine("Chain not resolved (in game?)."); return 1; }

        string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);
        void Save(string name, byte[] b) => File.WriteAllBytes(Path.Combine(dir, name), b);
        var terrain = area + Poe2.AreaInstance.TerrainMetadata;
        var head = new byte[0x240]; r.TryReadBytes(terrain, head); Save("terrain.bin", head);
        var clock = System.Diagnostics.Stopwatch.StartNew(); var grid = live.Terrain(area); var took = clock.ElapsedMilliseconds; if (grid is null) { Console.WriteLine("No terrain."); return 1; }
        Save("walk.bin", grid.Walkable);
        Console.WriteLine($"read and traced in {took} ms: heights {(grid.Height16 is { } hs ? $"{hs.Min()} to {hs.Max()}" : "NOT READ")}, {grid.Outline.Count} lines, {grid.Outline.Sum(l => l.Length)} points");
        File.WriteAllLines(Path.Combine(dir, "outline.csv"), grid.Outline.SelectMany((l, i) => l.Select(p => $"{i},{F(p.X)},{F(p.Y)}")));
        long tx = BitConverter.ToInt64(head, Poe2.Terrain.TotalTiles), ty = BitConverter.ToInt64(head, Poe2.Terrain.TotalTiles + 8);
        var tiles = new byte[tx * ty * Poe2.TileStructureSize];
        r.TryReadBytes(P(terrain + Poe2.Terrain.TileDetailsPtr), tiles); Save("tiles.bin", tiles);
        using (var subs = new BinaryWriter(File.Create(Path.Combine(dir, "subs.bin"))))
        {
            var seen = new HashSet<long>();
            for (var i = 0; i < tiles.Length; i += Poe2.TileStructureSize)
            {
                var p = BitConverter.ToInt64(tiles, i); if (p < 0x10000 || !seen.Add(p)) continue;
                long a = P((nint)p), b = P((nint)p + 8); var n = a != 0 && b > a && b - a < 0x4000 ? (int)(b - a) : 0;
                var data = new byte[n]; if (n > 0) r.TryReadBytes((nint)a, data);
                subs.Write(p); subs.Write(n); subs.Write(data);
            }
            Console.WriteLine($"{live.AreaCode(area)} grid {grid.Width}x{grid.Height} tiles {tx}x{ty}, {seen.Count} kinds");
        }
        File.WriteAllLines(Path.Combine(dir, "entities.csv"), live.Entities(area, me).Concat(live.SleepingAll(area))
            .Select(e => $"{F(e.Grid.X)},{F(e.Grid.Y)},{F(e.World.Z)},{e.Category},{e.Metadata}"));
        File.WriteAllText(Path.Combine(dir, "size.txt"), $"{grid.Width} {grid.Height} {tx} {ty}");
        using var log = new StreamWriter(Path.Combine(dir, "player.csv")) { AutoFlush = true };
        for (var until = DateTime.Now.AddSeconds(secs); DateTime.Now < until; Thread.Sleep(5))
            if (live.PlayerWorld(me) is { } w && live.PlayerGrid(me) is { } g && live.ReadMap(igs, area) is var m)
                log.WriteLine($"{DateTime.Now.TimeOfDay.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)},{F(g.X)},{F(g.Y)},{F(w.Z)},{m.IsVisible},{F(m.ShiftX)},{F(m.ShiftY)},{F(m.Zoom)},{F(grid.Lift(g))}");
        return 0;
    }
}
