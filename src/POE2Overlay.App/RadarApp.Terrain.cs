using System.Linq;
using System.Runtime.InteropServices;
using NumVec2 = System.Numerics.Vector2;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;
using POE2Overlay.App.Config;
using POE2Overlay.App.Native;
using POE2Overlay.App.Navigation;
using POE2Overlay.App.Web;

namespace POE2Overlay.App;

/// <summary>The ground of the area, read here and worked out on a worker. World thread.</summary>
public sealed partial class RadarApp
{
    private Task<Poe2Live.TerrainData>? _terrainJob;     // the heights and the outline take a while: never in the world loop

    private void StartTerrain(nint areaInstance)
    {
        if (_worldTimes.Run("Terrain, reading", () => _live.ReadTerrain(areaInstance)) is not { } bytes) return;
        var before = _terrain;
        _terrainJob = Task.Run(() => Poe2Live.BuildTerrain(bytes, before));
    }

    /// <summary>World thread, every pass: asks for the terrain of a new area and takes what the worker has ready.</summary>
    private void UpdateTerrain(nint areaInstance, string areaCode)
    {
        if (_terrainJob is null) { if (_terrain is null) StartTerrain(areaInstance); return; }
        if (!_terrainJob.IsCompleted) return;
        var job = _terrainJob; _terrainJob = null;
        if (!job.IsCompletedSuccessfully) { Console.Error.WriteLine($"[terrain] {job.Exception?.GetBaseException()}"); return; }
        var (before, fresh) = (_terrain, job.Result);
        _terrain = fresh;
        if (before is null || ReferenceEquals(before.Outline, fresh.Outline)) return;      // new area, or a change that doesn't show
        if (before.TileKinds != fresh.TileKinds) _live.InvalidateLandmarks();
        Console.WriteLine($"[terrain] the ground changed in {areaCode}: {before.Width}x{before.Height} -> {fresh.Width}x{fresh.Height}");
    }

    /// <summary>
    /// Every ~2 s (world thread): (1) poll a cheap hash of the packed walkable grid and, when it differs from
    /// the grid we have, read it again (<see cref="UpdateTerrain"/>) — the terrain is NOT static in every area (the Breachstone "Twisted
    /// Domain" grows its arena as the breach expands; doors/bridges open; a grid read during load can be
    /// partially streamed), and the old read-once-per-area cache left the radar map incomplete. A new
    /// <see cref="Poe2Live.TerrainData"/> instance makes the renderer re-bake and new replans use it; the
    /// tile landmarks are re-scanned too (tiles can be swapped with the grid). (2) In boss-landmark areas
    /// without a "Map Boss" yet, re-scan the tiles a bounded number of times (late tile streaming).
    /// </summary>
    private void RefreshTerrainIfChanged(nint areaInstance, string areaCode)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now < _terrainCheckAt) return;
        _terrainCheckAt = now + System.Diagnostics.Stopwatch.Frequency * 2;

        if (_terrainJob is null && _terrain is { } cur && _live.TerrainSignature(areaInstance) is var sig && sig != 0 && sig != cur.Signature)
            StartTerrain(areaInstance);

        if (_settings.MapBossLandmarks && _bossRescans < 15 && Poe2Live.IsBossLandmarkArea(areaCode)
            && !_landmarks.Any(l => l.CuratedName == "Map Boss"))
        {
            _bossRescans++;
            _live.InvalidateLandmarks();
        }
    }
}
