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

/// <summary>Health bars and the prices of items on the ground. World thread.</summary>
public sealed partial class RadarApp
{
    /// <summary>Decide which monsters get an HP bar and precompute each bar's style (width + packed
    /// fill/border colours) at WORLD rate. This is the work that used to run per entity per render frame in
    /// the renderer (rarity gate + rule resolve + colour parse); doing it once per world tick — only for
    /// mobs with a live HP pool — leaves the render-frame path to just re-read position/HP and draw, which
    /// is what keeps 50–100 bars smooth without re-resolving thousands of entities every frame.</summary>
    private List<HpBarSpec> BuildHpSpecs()
    {
        var specs = new List<HpBarSpec>();
        var hb = _settings.HpBars;
        foreach (var e in _entities)
        {
            if (!e.IsAlive || e.HpMax <= 0) continue;                 // needs a live HP pool
            var on = e.Rarity switch                                   // per-rarity master toggle (Settings)
            {
                Poe2Live.Rarity.Normal => _settings.HpBarNormal,
                Poe2Live.Rarity.Magic  => _settings.HpBarMagic,
                Poe2Live.Rarity.Rare   => _settings.HpBarRare,
                Poe2Live.Rarity.Unique => _settings.HpBarUnique,
                _                      => false,
            };
            if (!on) continue;
            var rule = _displayRules.Resolve(e);
            if (rule is null || rule.Hide) continue;                   // no bars over hidden mobs
            var (bw, fillHex, borderW, borderHex) = e.Rarity switch    // geometry per rarity; fill = dot colour
            {
                Poe2Live.Rarity.Normal => (hb.WidthNormal, rule.Color, hb.BorderNormal, hb.BorderColorNormal),
                Poe2Live.Rarity.Magic  => (hb.WidthMagic,  rule.Color, hb.BorderMagic,  hb.BorderColorMagic),
                Poe2Live.Rarity.Rare   => (hb.WidthRare,   rule.Color, hb.BorderRare,   hb.BorderColorRare),
                Poe2Live.Rarity.Unique => (hb.WidthUnique, rule.Color, hb.BorderUnique, hb.BorderColorUnique),
                _                      => (0f, "#FFFFFF", 0f, "#FFFFFF"),
            };
            if (bw <= 0f) continue;
            // Capture the mob's Render/Life component addresses (resolved by the Entities() walk just now,
            // on THIS world reader) so the render thread can read live pos/HP off its own reader stack.
            if (!_live.TryBarComponents(e.Address, out var render, out var life)) continue;
            specs.Add(new HpBarSpec(e.Address, render, life, bw, PackColor(fillHex), borderW, PackColor(borderHex)));
        }
        return specs;
    }

    /// <summary>
    /// Build the priced ground-item label set (world rate): for each dropped UNIQUE (its art basename
    /// read by Poe2Live), look up the name + Exalted value in the PriceBook and emit a label at the item's
    /// world position. The label shows the resolved unique name (so UNIDENTIFIED uniques reveal what they
    /// are) + value, and flags Highlight when the value clears the configured threshold (→ border). Gated
    /// by the GroundItems setting; cheap (a dictionary lookup per drop, no memory reads here).
    /// </summary>
    private List<ItemLabelSpec> BuildItemLabels()
    {
        var labels = new List<ItemLabelSpec>();
        var cfg = _settings.GroundItems;
        if (!cfg.Enabled || !_priceBook.IsLoaded) return labels;
        // User-enabled value categories (group keys). Empty ⇒ nothing shows.
        var enabled = cfg.Categories is { Count: > 0 }
            ? new HashSet<string>(cfg.Categories, StringComparer.OrdinalIgnoreCase) : null;
        if (enabled is null && !PriceOnHoverOnly) return labels;
        foreach (var e in _entities)
        {
            // Needs at least an art (uniques) or a rendered name (everything else) to resolve.
            if (e.ItemArt is not { Length: > 0 } && e.ItemName is not { Length: > 0 }) continue;

            // RESOLVE by the rendered base NAME for everything EXCEPT uniques. Currency/runes/essences share
            // one .dds art across tiers, so art mis-prices them (a plain Exalted read as Perfect's 678ex);
            // the exact name does not. UNIQUES use art — each unique has its own icon (no collision) AND an
            // unidentified unique's name is hidden by the game, so art is the only key that works for them.
            var isUnique = e.Rarity == Poe2Live.Rarity.Unique;
            // When values are anchored to the game's loot tags, the world-projected label is reserved for
            // UNIDENTIFIED uniques only — the game hides their name, so there's no tag text to match. Every
            // other priced drop (currency/runes/essences/identified uniques) is drawn on its loot tag in
            // UpdateLootTags instead, so skip it here to avoid a double label.
            if (cfg.AnchorValuesToTags && !(isUnique && !e.ItemIdentified)) continue;
            var lookup = isUnique
                ? _priceBook.TryByArt(e.ItemArt)
                : (e.ItemName is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
            if (lookup is not { } pr) continue;
            var group = CategoryGroup(pr.Category);
            if (!PriceOnHoverOnly && (!enabled!.Contains(group) || pr.Exalted < GroundFloor(group))) continue;   // category off, or below its value floor
            if (!_live.TryBarComponents(e.Address, out var render, out _)) continue;
            // Reveal the NAME only for an UNIDENTIFIED unique (the game's tag hides it). Everything else —
            // identified uniques, currency, runes, essences, … — draws a value-only chip over the drop.
            var showName = isUnique && !e.ItemIdentified;
            // Low-listing confidence: flag a price backed by a positive-but-sub-threshold listing count
            // with a "?" rather than hiding it (see LowConfidence — 0 volume = no data, still trusted).
            var value = _priceBook.Format(pr.Exalted, pr.Name);
            if (LowConfidence(pr.Quantity)) value += " ?";
            labels.Add(new ItemLabelSpec(render, pr.Name, value, pr.Exalted >= cfg.HighlightMinEx, ShowName: showName));
        }
        return labels;
    }

    /// <summary>Map a PriceBook category (the poe.ninja overview TYPE string — "Currency", "UniqueWeapons",
    /// "SoulCores", …) to the user-facing ground-item GROUP key (<see cref="GroundItemSettings.Categories"/>).
    /// The unique sub-types collapse to "Uniques"; the rest pass through. (Earlier this switched on poe2scout's
    /// lowercase names and so returned "Other" for every poe.ninja type — the bug that hid all non-uniques.)</summary>
    private static string CategoryGroup(string category)
    {
        if (category.StartsWith("Unique", StringComparison.OrdinalIgnoreCase)) return "Uniques";
        return category switch
        {
            "PrecursorTablets" => "Tablets",
            "Currency"   => "Currency",
            "Runes"      => "Runes",
            "SoulCores"  => "SoulCores",
            "Essences"   => "Essences",
            "Fragments"  => "Fragments",
            "UncutGems"  => "UncutGems",
            "Delirium"   => "Delirium",
            "Breach"     => "Breach",
            "Ritual"     => "Ritual",
            "Abyss"      => "Abyss",
            "Expedition" => "Expedition",
            "Verisium"   => "Verisium",
            "Idols"      => "Idols",
            "LineageSupportGems" => "Gems",
            _ => "Other",
        };
    }

    /// <summary>The Exalted value FLOOR for a group, from its threshold bucket (Uniques / Currency / Other).</summary>
    private double GroundFloor(string group) => group switch
    {
        "Uniques"  => _settings.GroundItems.UniqueMinEx,
        "Currency" => _settings.GroundItems.CurrencyMinEx,
        _          => _settings.GroundItems.OtherMinEx,
    };

    /// <summary>True when a PriceBook listing is backed by a positive-but-sub-threshold live-listing count
    /// (<see cref="GroundItemSettings.MinQuantity"/>) — the low-confidence signal the overlay flags with a
    /// "?" suffix on the value. poe.ninja reports volume=0 for many legitimately-priced fungibles (most
    /// runes), so 0 means "no volume data", NOT low confidence — it's trusted. Only qty in [1,Min) flags.
    /// The threshold lives on GroundItems as the shared pricing-confidence setting (ground + hover).</summary>
    private bool LowConfidence(int quantity)
    {
        var min = _settings.GroundItems.MinQuantity;
        return min > 0 && quantity > 0 && quantity < min;
    }

    /// <summary>Parse a "#RRGGBB" hex colour to packed 0xFFRRGGBB once (opacity = 1, matching the old
    /// per-frame ParseColor(hex, 1f) for HP bars). Falls back to opaque white on a malformed string.</summary>
    private static uint PackColor(string hex)
    {
        if (hex is { Length: >= 7 } && hex[0] == '#'
            && byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out var r)
            && byte.TryParse(hex.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out var g)
            && byte.TryParse(hex.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        return 0xFFFFFFFFu;
    }
}
