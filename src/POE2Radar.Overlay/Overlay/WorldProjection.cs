using System.Numerics;

namespace POE2Radar.Overlay;

/// <summary>
/// World to screen through the game's camera matrix. The matrix knows the shape of the picture it is for, so when the game shows a
/// picture of another shape than its window (black bars at the sides, or above and below) the points still land on it.
/// </summary>
public readonly struct WorldProjection
{
    private readonly float[] _m;
    private readonly float _x, _y, _w, _h;

    public WorldProjection(float[] matrix, float winW, float winH)
    {
        _m = matrix; _x = _y = 0f; _w = winW; _h = winH;
        var aspect = Length(matrix, 1) / Length(matrix, 0);
        var window = winW / winH;
        if (!float.IsFinite(aspect) || aspect is < 0.3f or > 8f || MathF.Abs(aspect / window - 1f) < 0.01f) return;
        if (aspect < window) { _w = winH * aspect; _x = (winW - _w) * 0.5f; }
        else { _h = winW / aspect; _y = (winH - _h) * 0.5f; }
    }

    private static float Length(float[] m, int column) => new Vector3(m[column], m[column + 4], m[column + 8]).Length();

    /// <summary>Null when the point is behind the camera.</summary>
    public Vector2? Project(float x, float y, float z)
    {
        var w = x * _m[3] + y * _m[7] + z * _m[11] + _m[15];
        if (w <= 0.0001f) return null;
        var cx = x * _m[0] + y * _m[4] + z * _m[8] + _m[12];
        var cy = x * _m[1] + y * _m[5] + z * _m[9] + _m[13];
        return new Vector2(_x + (cx / w / 2f + 0.5f) * _w, _y + (0.5f - cy / w / 2f) * _h);
    }
}
