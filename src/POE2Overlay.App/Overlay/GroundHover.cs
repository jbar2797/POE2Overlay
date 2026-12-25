namespace POE2Overlay.App;

/// <summary>Ground prices only with the mouse on the item (<c>groundItems.onlyOnHover</c>). Pure logic, one instance per render loop.
/// The game redraws a label while the mouse is on it, and its element can stop matching right then, which is exactly when the price is
/// wanted: the label under the mouse is kept at its last place until the mouse leaves it, the player clicks (the item was picked up) or the
/// area changes.</summary>
public sealed class GroundHover
{
    private LootTagLabel? _on;
    private uint _area;

    /// <summary>Leave in <paramref name="tags"/> only the label under the mouse, if any.</summary>
    public void Keep(List<LootTagLabel> tags, float cx, float cy, bool click, uint area)
    {
        bool Over(LootTagLabel t) => cx >= t.X && cx <= t.X + t.W && cy >= t.Y && cy <= t.Y + t.H;
        if (area != _area) { _on = null; _area = area; }
        var live = tags.FindIndex(t => Over(t));
        if (live >= 0) _on = tags[live];
        else if (_on is { } last && (click || !Over(last))) _on = null;
        tags.Clear();
        if (_on is { } t2) tags.Add(t2);
    }
}
