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

/// <summary>Monoliths and essences: what they give and what it is worth. World thread.</summary>
public sealed partial class RadarApp
{
    /// <summary>Resolve every runeshape-monolith device in the area (the persistent Expedition2Encounter
    /// POI entities, already in <see cref="_entities"/>), read its hole count + anchor rune off the device→
    /// station chain, compute the rewards it will offer (<see cref="RuneMonolithCatalog"/>, level-gated),
    /// price each via the PriceBook, and publish a value-coloured <see cref="MonolithRender"/> bundle. Works
    /// area-wide and BEFORE the panel is opened (the station persists out of the network bubble).</summary>
    private void UpdateMonoliths(nint areaInstance, int areaLevel, uint areaHash)
    {
        var cfg = _settings.Monoliths;
        if (!cfg.Enabled || !_priceBook.IsLoaded || !_monoCatalog.IsLoaded)
        {
            if (_monoRender.Markers.Count > 0) _monoRender = MonolithRender.Empty;
            return;
        }

        if (_monoIdentArea != areaHash) { _monoIdentArea = areaHash; _monoIdent.Clear(); }
        var markers = new List<MonolithMarker>();
        var ids = new List<uint>(); int silent = 0, resolved = 0;
        foreach (var e in _entities)
        {
            if (e.Metadata.IndexOf("Expedition2Encounter", StringComparison.OrdinalIgnoreCase) < 0) continue;
            var m = _live.ReadMonolith(e.Address);
            if (!m.Resolved) { if (NumVec2.Distance(e.Grid, _worldPlayer) < 80f) silent++; continue; }
            resolved++;
            if (cfg.HideCollected && m.Collected) continue;

            var offers = _monoCatalog.Offers(m.AnchorIdx, m.AnchorPos, m.HoleCount, m.IsUnique, areaLevel);
            var rewards = new List<MonolithReward>(offers.Count);
            double best = 0; var bestName = ""; var bestTrade = false;
            foreach (var o in offers)
            {
                var ex = o.Name.Length > 0 && _priceBook.TryByName(o.Name) is { } pr ? pr.Exalted * Math.Max(1, o.Count) : 0;
                bool trade = false, pending = false;
                // Level-20 Kalguran gems have no poe.ninja market → official trade API (lazy, throttled, cached).
                if (ex <= 0 && o.IsGemLevel20 && o.Name.Length > 0 && cfg.TradeGemPrices)
                {
                    var tp = _tradeGems.TryGet(o.Name, out pending);
                    if (tp is { Found: true } t) { ex = t.Exalted * Math.Max(1, o.Count); trade = true; }
                }
                rewards.Add(new MonolithReward(o.Name.Length > 0 ? o.Name : o.Description, o.Count, ex, o.Size, o.Runes, trade, pending));
                if (ex > best) { best = ex; bestName = o.Name; bestTrade = trade; }
            }
            // Whole-structure value gate: below the floor, surface nothing (no icon/panel) — and, because
            // BuildNavTargets keys auto-pathing off a surviving marker, no auto-route either.
            if (cfg.MinValueEx > 0 && best < cfg.MinValueEx) continue;
            rewards.Sort((a, b) => b.Ex.CompareTo(a.Ex));

            var anchor = m.IsUnique ? "Unique" : m.AnchorIdx >= 0 ? _monoCatalog.RuneName(m.AnchorIdx) : "?";
            markers.Add(new MonolithMarker(
                e.Grid, m.HoleCount, m.IsUnique, m.Collected, anchor, best, bestName,
                MonolithColor(best, cfg.HighlightMinEx), rewards, bestTrade));
            ids.Add(e.Id);
        }
        // Identity colours only for the monoliths the panel lists (top MonoPanelMax by value, same order as
        // OverlayRenderer.DrawMonolithPanel); every other ring stays white.
        var top = Enumerable.Range(0, markers.Count).OrderByDescending(i => markers[i].BestEx).Take(MonoPanelMax).ToHashSet();
        for (var i = 0; i < markers.Count; i++)
            markers[i] = markers[i] with { IdentColor = top.Contains(i) ? MonolithIdentColor(ids[i]) : 0xFFFFFFFFu };
        // A far one may not have been sent yet. One next to the player that says nothing, and none that does, is a patch.
        if (resolved + silent > 0) _watch.Observe(Reading.Expedition, resolved > 0, Environment.TickCount64, $"{resolved} answer, {silent} near ones don't");
        _monoRender = new MonolithRender(areaHash, markers);
    }

    // Per-monolith IDENTITY colour (map ring == its panel entry), stable for the area: assigned in first-seen order.
    private static readonly uint[] MonoIdentPalette =
    {
        0xFF4FC3F7u, 0xFFFF8A65u, 0xFFBA68C8u, 0xFFAED581u, 0xFFFFD54Fu, 0xFFF06292u,
        0xFF4DB6ACu, 0xFF9575CDu, 0xFFE0E0E0u, 0xFFFFB74Du, 0xFF81D4FAu, 0xFFDCE775u,
    };
    public const int MonoPanelMax = 6; // the Monoliths panel lists this many (by value); only these get an identity colour
    private readonly Dictionary<uint, int> _monoIdent = new();
    private uint _monoIdentArea;
    private uint MonolithIdentColor(uint entityId)
    {
        if (!_monoIdent.TryGetValue(entityId, out var i)) _monoIdent[entityId] = i = _monoIdent.Count;
        return MonoIdentPalette[i % MonoIdentPalette.Length];
    }

    /// <summary>Essence crystals: for each "MiscellaneousObjects/Monolith" entity, read its held essences, price them
    /// (poe.ninja via PriceBook) and publish a compact label + the co-located imprisoned rare(s) (Monster/Rare within
    /// ±2 grid). Throttled to ~3 Hz (rows are static; the vector only changes when the crystal is released).</summary>
    private void UpdateEssences(nint areaInstance, uint areaHash)
    {
        var cfg = _settings.Essences;
        if (!cfg.Enabled)
        {
            if (_essRender.Markers.Count > 0) _essRender = EssenceRender.Empty;
            return;
        }
        var now = Environment.TickCount64;
        if (now < _essNextMs && _essRender.AreaHash == areaHash) return;
        _essNextMs = now + 350;

        var markers = new List<EssenceMarker>();
        foreach (var e in _entities)
        {
            if (!e.Metadata.EndsWith(POE2Overlay.Core.Game.Poe2.EssenceMonolith.EntityMetadata, StringComparison.OrdinalIgnoreCase)) continue;
            var info = _live.ReadEssenceMonolith(e.Address, areaInstance);
            if (info == null || info.Essences.Count == 0) continue;   // released / unreadable → nothing

            double total = 0; var names = new List<string>(info.Essences.Count);
            foreach (var (_, name) in info.Essences)
            {
                var s = name.Replace("Essence of the ", "", StringComparison.OrdinalIgnoreCase)
                            .Replace("Essence of ", "", StringComparison.OrdinalIgnoreCase);
                names.Add(s);
                if (_priceBook.IsLoaded && _priceBook.TryByName(name) is { } pr) total += pr.Exalted;
            }
            var label = "Essence: " + string.Join(", ", names)
                      + (total > 0 ? $"  (≈{_priceBook.Format(total)})" : "");

            var rares = new List<NumVec2>();
            if (cfg.HighlightRare)
                foreach (var m in _entities)
                    if (m.Category == Poe2Live.EntityCategory.Monster && m.Rarity == Poe2Live.Rarity.Rare && m.IsAlive
                        && Math.Abs(m.Grid.X - e.Grid.X) <= 2f && Math.Abs(m.Grid.Y - e.Grid.Y) <= 2f)
                        rares.Add(m.Grid);

            markers.Add(new EssenceMarker(e.Grid, label, total, EssenceColor(total, cfg.HighlightMinEx), rares, names));
        }
        _essRender = new EssenceRender(areaHash, markers);
    }

    private static uint EssenceColor(double ex, double threshold)
    {
        if (ex <= 0 || threshold <= 0) return 0xFF6FC1D6u;        // cyan (stock Essence colour)
        if (ex >= threshold) return 0xFF83C995u;                  // green
        if (ex >= 0.6 * threshold) return 0xFFE0B15Au;            // amber
        return 0xFF6FC1D6u;
    }

    /// <summary>Value tier for a monolith's best reward (packed 0xAARRGGBB): green at/above the threshold,
    /// yellow from 0.6×, neutral white below (or when nothing priced). Mirrors the ground-item tiers.</summary>
    private static uint MonolithColor(double bestEx, double threshold)
    {
        if (bestEx <= 0 || threshold <= 0) return 0xFFFFFFFFu;
        if (bestEx >= threshold) return 0xFF83C995u;          // green
        if (bestEx >= 0.6 * threshold) return 0xFFE0B15Au;    // amber
        return 0xFFFFFFFFu;                                   // neutral
    }
}
