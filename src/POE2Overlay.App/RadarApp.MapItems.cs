using POE2Overlay.App.Config;
using POE2Overlay.App.Native;
using POE2Overlay.Core.Game;

namespace POE2Overlay.App;

// The item slots on screen (shared with the hover price) and the guide for waystones and tablets: which of them are worth using or selling, and why.
public sealed partial class RadarApp
{
    /// <summary>The item slots of the last look and the one under the cursor. World thread.</summary>
    private IReadOnlyList<Poe2Live.ItemSlot> _slots = [];
    private Poe2Live.ItemSlot? _slotUnderCursor;
    private ItemTooltip? _tooltip;                               // of the slot under the cursor
    private long _onSlotSince;                                   // when the cursor got there
    private bool _tooltipSettling;                               // the game is still opening it: look in every pass
    private const int SettleMs = 400;
    private bool _slotsNew;                                      // looked again in this pass: what depends on them has work to do

    private sealed record FoundMapItems(MapItemsView View, IReadOnlyList<Poe2Live.ItemSlot> Slots);
    private volatile FoundMapItems? _mapItems;                   // null = none on screen
    private sealed record RatedItem(MapItemRating? Rating, long At);
    private Dictionary<nint, RatedItem> _ratedItems = new();
    private readonly PlayerFile<MapItemGuide> _guideFile = new(Path.Combine(RadarSettings.ConfigDirectory, "map_item_guide.json"), MapItemGuide.Parse, () => MapItemGuide.BuiltIn);
    private MapItemGuide? _ratedBy; private MapItemSettings? _ratedFor; private MapItemWants _wants = new();      // the panel saves a new settings object on every change
    private Task? _itemTables;                                   // read once, off this thread: they take 0.2 s
    private const int NewItemsPerLook = 40, OldItemsPerLook = 8; // reading an item takes about 0.1 ms, and a stash tab can hold 576

    /// <summary>One look at every item slot on screen, eight times a second, for all that needs one. What the cursor is on is looked up in every pass, so
    /// moving to another item shows at once.</summary>
    private void UpdateItemSlots(nint inGameState)
    {
        _slotsNew = false;
        if (!(_settings.HoverPrice.Enabled || _settings.MapItems.Enabled) || GetForegroundWindow() != _gameHwnd) { _slotsNew = _slots.Count > 0; ForgetItemSlots(); return; }
        var now = DateTime.UtcNow;
        if (now >= _nextHoverScanUtc)
        {
            _nextHoverScanUtc = now.AddMilliseconds(HoverScanThrottleMs);
            _slots = _live.ReadItemSlots(inGameState, _window.Width, _window.Height);
            _slotsNew = true;
        }
        var before = _slotUnderCursor?.El;
        _slotUnderCursor = CursorOnInterface(_live, inGameState) is var (x, y) ? Poe2Live.SlotAt(_slots, x, y) : null;
        if (_slotUnderCursor?.El != before) { _onSlotSince = Environment.TickCount64; _slotsNew = true; }
        if (!_slotsNew && !_tooltipSettling) return;
        _slotsNew = true;
        _tooltip = _slotUnderCursor is { } on && _settings.MapItems is { Enabled: true, MarkTooltip: true } && _live.IsMapItem(on.Item) ? _live.ReadTooltip(on, inGameState, _window.Width, _window.Height, true) : null;
        _hoveredItem = _slotUnderCursor is { } s ? new HoveredSlot(new Box(s.X, s.Y, s.W, s.H)) : null;
    }

    private void ForgetItemSlots() { _slots = []; _slotUnderCursor = null; _tooltip = null; _tooltipSettling = false; _hoveredItem = null; }

    /// <summary>The cursor in overlay pixels: the slot the controller has selected, or the mouse. Null when there is none.</summary>
    private (float X, float Y)? CursorOnInterface(Poe2Live live, nint inGameState)
    {
        if (live.TryControllerFocus(inGameState, _window.Width, _window.Height, out var fx, out var fy)) return (fx, fy);
        if (_controllerMode || !OverlayNative.GetCursorPos(out var pt)) return null;
        var (x, y) = ScreenToClientPoint(pt);
        return (x, y);
    }

    /// <summary>Rates the waystones and tablets on screen. The one under the cursor is read every time (it may be getting crafted); of the others,
    /// the new ones first and a few old ones, so a full stash tab costs no more than a small one. World thread.</summary>
    private void UpdateMapItems()
    {
        var cfg = _settings.MapItems;
        if (!cfg.Enabled) { ForgetMapItems(); return; }
        if (!_slotsNew) return;
        if (_slots.Count == 0) { ForgetMapItems(); return; }
        _itemTables ??= Task.Run(() => { _ = ItemTables.Shared; _ = ItemModTranslator.Shared; _ = MapItemGuide.BuiltIn; });
        if (!_itemTables.IsCompleted) return;

        var guide = _guideFile.Value;
        if (guide != _ratedBy || cfg != _ratedFor) { _ratedItems.Clear(); (_ratedBy, _ratedFor, _wants) = (guide, cfg, new MapItemWants(guide.Farm(cfg.Farm), cfg.Avoid, cfg.TabletAffixes)); }
        var mine = _slots.Where(s => _live.IsMapItem(s.Item)).ToList();
        if (mine.Count == 0) { ForgetMapItems(); return; }

        var now = Environment.TickCount64; var hovered = _slotUnderCursor?.Item ?? 0;
        var known = _ratedItems; var next = new Dictionary<nint, RatedItem>(mine.Count);
        foreach (var s in mine) if (s.Item != hovered && known.TryGetValue(s.Item, out var old)) next[s.Item] = old;
        void Read(nint item) => next[item] = new RatedItem(_live.ReadItemFacts(item) is { } facts ? MapItemRater.Rate(facts, guide, _wants) : null, now);
        if (mine.Exists(s => s.Item == hovered)) Read(hovered); else hovered = 0;
        var again = next.Where(r => r.Value.At != now).OrderBy(r => r.Value.At).Take(OldItemsPerLook).Select(r => r.Key).ToList();
        foreach (var item in mine.Select(s => s.Item).Where(i => !next.ContainsKey(i)).Distinct().Take(NewItemsPerLook).Concat(again).ToList()) Read(item);
        _ratedItems = next;

        var tiles = mine.Where(s => next.GetValueOrDefault(s.Item)?.Rating is { Mark: not MapItemMark.None }).Select(s => new MapItemTile(new Box(s.X, s.Y, s.W, s.H), next[s.Item].Rating!.Mark)).ToList();
        SelectedMapItem? selected = null; _tooltipSettling = false;
        if (_slotUnderCursor is { } on && next.GetValueOrDefault(on.Item)?.Rating is { } rating)
        {
            selected = Select(rating, new Box(on.X, on.Y, on.W, on.H), _tooltip);
            // A tooltip that just opened still has the text of the one before (0.3 s). Only one that stays unreadable is replaced by the list in the panel.
            if (selected.Tooltip != null) _marked = (on.Item, selected, now);
            else if (cfg.MarkTooltip && _marked.Item == on.Item && now - _marked.At < SettleMs) (selected, _tooltipSettling) = (_marked.Selected, true);
            else if (cfg.MarkTooltip && now - _onSlotSince < SettleMs) (selected, _tooltipSettling) = (null, true);
        }
        _mapItems = new(new MapItemsView(cfg.ShowBadges ? tiles : [], null, selected, cfg.ShowPanel), _slots);
    }
    private (nint Item, SelectedMapItem? Selected, long At) _marked;

    /// <summary>Finds the lines to mark on the game's own tooltip: the wanted and the dangerous affixes and, on a waystone, the sums that are enough.</summary>
    private static SelectedMapItem Select(MapItemRating rating, Box slot, ItemTooltip? tooltip)
    {
        if (tooltip is not { Lines.Count: > 0 } tip) return new SelectedMapItem(rating, slot, null, []);
        var marks = new List<TooltipMark>(); var all = true;
        void Mark(int line, AffixTier tier, bool bad) { var l = tip.Lines[line]; var box = new Box(l.X, l.Y, l.W, l.H); if (!marks.Exists(m => m.Line == box)) marks.Add(new TooltipMark(tier, box, bad)); }
        foreach (var a in rating.Affixes.Where(a => a.Bad || a.Tier > AffixTier.None))
        {
            var found = a.Lines.Select(l => TooltipText.Find(l, tip.Lines)).Where(i => i >= 0).ToList();
            all &= found.Count > 0;
            foreach (var i in found) Mark(i, a.Tier, a.Bad);
        }
        foreach (var b in rating.Bonuses.Where(b => b.Met))
            for (var i = 0; i < tip.Lines.Count; i++) if (tip.Lines[i].Text.StartsWith(b.Name + ":", StringComparison.Ordinal)) Mark(i, AffixTier.A, false);
        return new SelectedMapItem(rating, slot, all ? new Box(tip.X, tip.Y, tip.W, tip.H) : null, all ? marks : []);
    }

    /// <summary>What to draw in this frame. The marks belong to one tooltip and the corner marks go under any: where it is, is read every frame, not
    /// at the last look. Render thread.</summary>
    private MapItemsView? MapItemsNow(nint inGameState)
    {
        if (_mapItems is not { } found) { _frameTooltip = default; return null; }
        Poe2Live.ItemSlot? slot = CursorOnInterface(_liveRender, inGameState) is var (x, y) ? Poe2Live.SlotAt(found.Slots, x, y) : null;
        if (slot is not { } on) { _frameTooltip = default; return found.View.Now(null, null); }

        var now = Environment.TickCount64; var cursor = new Box(on.X, on.Y, on.W, on.H);
        if (_frameTooltip.Slot != on.El) _frameTooltip = (on.El, null, now);
        if (_liveRender.ReadTooltip(on, inGameState, _window.Width, _window.Height, false) is { } t) _frameTooltip = (on.El, new Box(t.X, t.Y, t.W, t.H), now);
        else if (now - _frameTooltip.At > SettleMs) _frameTooltip.Tooltip = PanelLayout.TooltipZone(cursor, _window.Width, _window.Height);      // can't be read: where it may be
        return found.View.Now(cursor, _frameTooltip.Tooltip);
    }
    private (nint Slot, Box? Tooltip, long At) _frameTooltip;

    private void ForgetMapItems() { _mapItems = null; _marked = default; _tooltipSettling = false; if (_ratedItems.Count > 0) _ratedItems = new(); }
}
