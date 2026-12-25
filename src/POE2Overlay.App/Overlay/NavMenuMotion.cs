namespace POE2Overlay.App;

/// <summary>
/// How open the in-game menu is, frame by frame. Closed it is only the mark, so it covers almost nothing of the game's windows;
/// resting the cursor on it widens it into the header bar, and the list (pinned by a click) drops after that. Pure logic.
/// </summary>
public sealed class NavMenuMotion
{
    // The wait before opening keeps a cursor that only crosses the mark from unfolding it over what is being clicked; the wait
    // before closing keeps it open while the cursor slips off the edge.
    private const float OpenDelay = 0.12f, CloseDelay = 0.45f, Duration = 0.18f;
    private float _over, _away, _open, _drop;

    /// <param name="pinned">The list was opened by a click: stays until clicked again.</param>
    public (float Open, float Drop) Step(bool hovered, bool pinned, float seconds)
    {
        var dt = Math.Clamp(seconds, 0f, 0.05f);
        if (hovered) { _over += dt; _away = 0f; } else { _away += dt; _over = 0f; }
        var wanted = pinned || (hovered ? _open > 0f || _over >= OpenDelay : _open > 0f && _away < CloseDelay);
        _open = Toward(_open, wanted || _drop > 0f, dt);        // closing: the list goes up first, then the bar narrows
        _drop = Toward(_drop, pinned && _open >= 1f, dt);
        return (Ease(_open), Ease(_drop));
    }

    private static float Toward(float v, bool up, float dt) => Math.Clamp(v + (up ? dt : -dt) / Duration, 0f, 1f);
    private static float Ease(float t) => t * t * (3f - 2f * t);
}
