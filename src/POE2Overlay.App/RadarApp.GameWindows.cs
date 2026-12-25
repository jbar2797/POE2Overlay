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

/// <summary>The game's own windows: the Temple Console, the runeforge, the Currency Exchange, the Ritual Favours, loot tags and item tooltips. World thread.</summary>
public sealed partial class RadarApp
{
    // ── Temple Console guide: board and cards read here (world thread), the plan computed on a worker (up to ~0.1 s). ──
    private volatile TempleGuideView? _templeView;
    private string _templeKey = "";
    private Task<TemplePlan>? _templeJob;
    private bool _templeLogged;
    private long _templeNextRead;

    private void UpdateTemple(nint inGameState)
    {
        var cfg = _settings.Temple;
        if (!cfg.Enabled) { _templeView = null; return; }
        if (Environment.TickCount64 < _templeNextRead) return;
        _templeNextRead = Environment.TickCount64 + 120;
        if (_live.ReadTemple(inGameState, _window.Width, _window.Height) is not { } v) { _templeView = null; return; }

        var key = $"{cfg.Aim} {(cfg.FullTree ? "IV" : "III")} {TempleGrid(v.Board)} | {string.Join(" ", v.Cards.Select(c => $"{c.Room}:{(int)c.Exits}"))} | {string.Join(" ", v.Medallions.Select(m => $"{m.Kind}:{m.Room}"))}";
        if (_templeJob == null || key != _templeKey)
        {
            if (_templeJob is { IsCompleted: false }) return;      // one plan at a time: the new hand is picked up on the next read
            _templeKey = key; _templeLogged = false;
            _templeView = null;                                    // never leave the arrows of the previous hand on the board
            var (goal, tree) = (cfg.Aim, cfg.FullTree);
            _templeJob = Task.Run(() => TemplePlanner.Decide(v.Board, v.Cards, v.Medallions, goal, tree));
            return;
        }
        if (!_templeJob.IsCompleted) return;
        if (!_templeJob.IsCompletedSuccessfully)
        {
            if (!_templeLogged) Console.Error.WriteLine($"[temple] plan failed: {_templeJob.Exception?.GetBaseException()}");
            _templeLogged = true; return;
        }
        var plan = _templeJob.Result;
        if (!_templeLogged)
        {
            _templeLogged = true;
            Console.WriteLine($"[temple] {key} => {string.Join("; ", plan.Steps.Select(s => $"{s.Room} {s.Cell % 9},{s.Cell / 9}"))} | {string.Join("; ", plan.Uses.Select(u => $"{v.Medallions[u.Medallion].Kind} {(u.Now ? $"now {u.Cell % 9},{u.Cell / 9}" : u.Hold)}"))}");
        }
        _watch.Observe(Reading.Temple, true, Environment.TickCount64);
        _templeView = TempleGuide.Build(v, plan, cfg.Aim, cfg.FullTree, cfg.ShowPanel);
    }

    /// <summary>The board as one log line, rows from Atziri's side to the entrance.</summary>
    private static string TempleGrid(TempleCell[] b) => string.Join("/", Enumerable.Range(0, 9).Select(r => string.Join(",", b.Skip(r * 9).Take(9)
        .Select(c => c.Empty ? "." : c.Room == TempleRoom.Path ? $"P{(int)c.Exits}" : $"{c.Room}{c.Tier}{(c.Boosted ? "+" : "")}"))));

    /// <summary>Read the open "Runeshape Combinations" panel (cheap when closed) and publish a priced label
    /// per visible reward (stack-total = unit × count, in Exalted, colored by value tier) for the renderer
    /// to draw on each row. Screen rects are scaled for the current game-window size. World thread.</summary>
    private void UpdateRuneforge(nint inGameState)
    {
        var cfg = _settings.GroundItems;   // shares the ground-item pricing toggle + league
        if (!cfg.Enabled || !cfg.ShowRuneforge || !_priceBook.IsLoaded)
        {
            if (!ReferenceEquals(_runeRender, RuneRender.Closed)) _runeRender = RuneRender.Closed;
            return;
        }
        var rewards = _runeforge.ReadRewards(inGameState, _window.Width, _window.Height);
        if (!_runeforge.PanelOpen || rewards.Count == 0)
        {
            if (!ReferenceEquals(_runeRender, RuneRender.Closed)) _runeRender = RuneRender.Closed;
            return;
        }
        var labels = new List<RuneLabel>(rewards.Count);
        foreach (var r in rewards)
        {
            var count = Math.Max(1, r.Count);
            double totalEx; string text;
            if (_priceBook.TryByName(r.Name) is { } pr)
            {
                totalEx = pr.Exalted * count;
                // Show ONLY the value of the offer itself (full-stack value) — no "N×" count prefix, which
                // read confusingly next to the price (e.g. "2× greater chaos orbs" → just its value).
                text = _priceBook.Format(totalEx, pr.Name);
            }
            else if (_settings.Monoliths.TradeGemPrices && Level20GemName(r.Name) is { } gem)
            {
                // "Skill Level 20: Bitter Dead" — no poe.ninja market; official trade API (lazy/throttled/cached).
                var tp = _tradeGems.TryGet(gem, out var pending);
                if (tp is { Found: true } t) { totalEx = t.Exalted * count; text = _priceBook.Format(totalEx) + " trade"; }
                else if (pending) { labels.Add(new RuneLabel(r.X, r.Y, r.W, r.H, "… trade", 0xFF98A2A8u)); continue; }
                else continue;                                            // no listings → no label
            }
            else continue;                                                // unknown reward → no label
            // Value tier (absolute Exalted): ≥5 ex green, <0.5 ex dim red, else amber.
            var color = totalEx >= 5.0 ? 0xFF83C995u : totalEx < 0.5 ? 0xFFEE8476u : 0xFFE0B15Au;
            labels.Add(new RuneLabel(r.X, r.Y, r.W, r.H, text, color));
        }
        _watch.Observe(Reading.Runeforge, true, Environment.TickCount64);
        _runeRender = new RuneRender(labels.Count > 0, labels);
    }

    /// <summary>The gem name from a runeforge panel row that offers a level-20 gem ("Skill Level 20: Bitter Dead",
    /// "Support Level 20: Fist Of Kalguur"); null for any other row.</summary>
    private static string? Level20GemName(string? row)
    {
        if (string.IsNullOrEmpty(row)) return null;
        var i = row.IndexOf("Level 20:", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var name = row[(i + "Level 20:".Length)..].Trim();
        return name.Length > 0 ? name : null;
    }

    /// <summary>Read the open Currency Exchange (Kalguur market) order book (cheap when closed — the reader
    /// returns <c>Book.Closed</c> without a panel) and publish an aggregated depth ladder per side for the
    /// renderer to draw in the top-right corner. OFFERED ("I Have") is sorted best-ratio-first (Ratio
    /// descending), WANTED ("I Want") best-first too (Ratio ascending); the "&lt; rest" everything-below bucket
    /// is excluded from the drawn rows. Mirrors <see cref="UpdateRuneforge"/>'s gate→read→publish shape. World thread.</summary>
    private void UpdateCurrencyExchange(nint inGameState)
    {
        var cfg = _settings.CurrencyExchange;
        if (!cfg.Enabled)
        {
            if (!ReferenceEquals(_exchangeRender, ExchangeRender.Closed)) _exchangeRender = ExchangeRender.Closed;
            return;
        }
        var book = _exchange.Read(inGameState);
        if (!book.Open)
        {
            if (!ReferenceEquals(_exchangeRender, ExchangeRender.Closed)) _exchangeRender = ExchangeRender.Closed;
            return;
        }

        // Build the OFFERED ladder — the orders the user actually transacts with. Validated live 2026-06-29
        // (Research --exchange-read, Exalt→Divine): each OFFERED entry is a counterparty selling the user's
        // WANT currency. The user PAYS `Get` units of their HAVE currency and RECEIVES `Give` units of their
        // WANT currency, so rate = Get/Give = HAVE-per-WANT (LOWER is the better price for the user), and
        // `ListedCount` is that order's depth in HAVE currency (the cap on how much the user can pay into it).
        // Sort cheapest-rate-first (the order the game fills) and accumulate HAVE-currency depth. The "< rest"
        // everything-below bucket is dropped from the drawn rows.
        static List<ExchangeRow> BuildSellLadder(IReadOnlyList<Poe2CurrencyExchange.StockEntry> side)
        {
            var priced = new List<Poe2CurrencyExchange.StockEntry>(side.Count);
            foreach (var e in side) if (!e.IsRest && e.Get > 0 && e.Give > 0 && e.ListedCount > 0) priced.Add(e);
            priced.Sort((a, b) => a.Ratio.CompareTo(b.Ratio));   // Ratio = Get/Give = have-per-want; cheapest first
            var rows = new List<ExchangeRow>(priced.Count);
            long cum = 0;
            for (var i = 0; i < priced.Count; i++)
            {
                long depthHave = priced[i].ListedCount;          // depth in HAVE currency (what the user pays)
                cum += depthHave;
                rows.Add(new ExchangeRow(priced[i].Ratio, depthHave, cum, Recommended: i == 0, Give: priced[i].Give, Get: priced[i].Get));
            }
            return rows;
        }

        var offered = BuildSellLadder(book.Offered);
        // WANTED = competing buyers (people paying their HAVE for the user's WANT). For the spread display only,
        // express their bid in the SAME have-per-want unit: a WANTED entry GETS `Get` want-units and GIVES
        // `Give` have-units, so its bid = Give/Get. Highest bid first.
        var wanted = new List<ExchangeRow>();
        {
            var bids = new List<Poe2CurrencyExchange.StockEntry>(book.Wanted.Count);
            foreach (var e in book.Wanted) if (!e.IsRest && e.Get > 0 && e.Give > 0 && e.ListedCount > 0) bids.Add(e);
            bids.Sort((a, b) => (b.Give / (double)b.Get).CompareTo(a.Give / (double)a.Get));
            long cum = 0;
            foreach (var e in bids) { var rate = e.Give / (double)e.Get; cum += e.ListedCount; wanted.Add(new ExchangeRow(rate, e.ListedCount, cum, Recommended: false, Give: e.Give, Get: e.Get)); }
        }

        var bestOfferedRatio = offered.Count > 0 ? offered[0].Ratio : 0.0;   // best (cheapest) price the user pays
        var bestWantedRatio = wanted.Count > 0 ? wanted[0].Ratio : 0.0;      // best competing buy bid

        // Summary (API + subtitle source): best price each side + the spread between them, all have-per-want.
        var parts = new List<string>(3);
        if (offered.Count > 0) parts.Add($"buy @ {OverlayRenderer.Rate(bestOfferedRatio)}");
        if (wanted.Count > 0) parts.Add($"bid {OverlayRenderer.Rate(bestWantedRatio)}");
        if (offered.Count > 0 && wanted.Count > 0 && bestOfferedRatio > 0 && bestWantedRatio > 0)
        {
            var spreadPct = System.Math.Abs(bestOfferedRatio - bestWantedRatio) / System.Math.Min(bestOfferedRatio, bestWantedRatio) * 100.0;
            parts.Add($"spread {spreadPct:0.#}%");
        }

        // RECOMMENDED FILL (the headline): simulate the game filling the user's "I Have" quantity against the
        // sell ladder, cheapest tier first, accumulating the WANT units received (= pay / rate). Then recommend
        // the clean WHOLE-want-unit result: the HAVE spent to receive exactly `whole` want units, the blended
        // rate, and any HAVE left over. (e.g. 1000 exalt → "spend 974 → get 2  @ 487:1  ·  26 left".)
        var fillNote = "";
        var haveQty = book.HaveQty;
        if (offered.Count > 0)
        {
            if (haveQty <= 0)
            {
                fillNote = $"Best rate {OverlayRenderer.Rate(bestOfferedRatio)}. Fill in I Have.";
            }
            else
            {
                long remaining = haveQty;   // HAVE-currency still to spend
                double received = 0;        // WANT-currency received (fractional)
                foreach (var r in offered)
                {
                    if (remaining <= 0) break;
                    long pay = System.Math.Min(remaining, r.Stock);   // r.Stock = HAVE-currency depth at this tier
                    if (r.Ratio > 0) received += pay / r.Ratio;       // want received = have paid / (have-per-want)
                    remaining -= pay;
                }
                var whole = (long)System.Math.Floor(received);
                if (whole <= 0)
                {
                    // not even one whole want-unit fills — show the fractional result + effective rate
                    var eff = received > 0 ? (haveQty - remaining) / received : bestOfferedRatio;
                    fillNote = $"{haveQty:N0} gives {received:0.##} ({OverlayRenderer.Rate(eff)})";
                }
                else
                {
                    // HAVE needed for exactly `whole` want units: re-sweep, stopping once `whole` is reached.
                    long payForWhole = 0; double acc = 0;
                    foreach (var r in offered)
                    {
                        if (acc >= whole || r.Ratio <= 0) break;
                        var needWant = whole - acc;                                  // want units still needed
                        var canWant = System.Math.Min(needWant, r.Stock / r.Ratio);  // want available at this tier
                        payForWhole += (long)System.Math.Ceiling(canWant * r.Ratio); // have for that
                        acc += canWant;
                    }
                    var effRate = payForWhole / (double)whole;
                    var leftover = haveQty - payForWhole;
                    fillNote = leftover > 0
                        ? $"Spend {payForWhole:N0}, get {whole:N0} ({OverlayRenderer.Rate(effRate)}), {leftover:N0} left"
                        : $"Spend {payForWhole:N0}, get {whole:N0} ({OverlayRenderer.Rate(effRate)})";
                }
            }
        }
        // Pin anchor: the exchange panel's screen rect (read live on its own element) so the renderer can
        // place the card next to it. An empty box → renderer uses its default corner.
        var panel = default(Box);
        if (book.PanelAddr != 0 && _live.TryUiElementRect(book.PanelAddr, _window.Width, _window.Height, out var px, out var py, out var pw, out var ph, rescale: _controllerMode))
            panel = new Box(px, py, pw, ph);

        _watch.Observe(Reading.Exchange, offered.Count + wanted.Count > 0 ? true : null, Environment.TickCount64);
        _exchangeRender = new ExchangeRender(true, offered, wanted, string.Join(" · ", parts), haveQty, fillNote,
            panel, _settings.CurrencyExchange.Collapsed);
    }

    private double _ritualFee = 0.1;      // share of the price the game asks to defer; passives change it, so it is learned from the window

    /// <summary>Read the open Ritual Favours window (cheap when closed) and publish a price label per offered reward and the guide's next
    /// step. Uniques price by 2D-art basename, everything else by base-type name (same rule as ground items). Shares the ground-item
    /// pricing toggle + league. World thread.</summary>
    private void UpdateRitualRewards(nint inGameState)
    {
        var cfg = _settings.GroundItems;
        var view = cfg.Enabled && (cfg.ShowRitual || cfg.RitualGuide) && _priceBook.IsLoaded ? _live.ReadRitual(inGameState, _window.Width, _window.Height) : null;
        if (view is not { Rewards.Count: > 0 })
        {
            if (!ReferenceEquals(_ritualRender, RitualRender.Closed)) _ritualRender = RitualRender.Closed;
            return;
        }
        var labels = new List<RitualLabel>(); var names = new List<string>(); var items = new List<string?>(); var values = new List<double?>();
        foreach (var r in view.Rewards)
        {
            // Uniques key off art (each has its own icon; an unID unique's name is hidden); everything else
            // keys off the base-type name (currency/omen tiers share one art). Same logic as BuildItemLabels.
            var pr = r.Rarity == Poe2Live.Rarity.Unique
                ? _priceBook.TryByArt(r.Art)
                : (r.Name is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
            items.Add(pr?.Name); names.Add((pr?.Name ?? r.Name ?? "unnamed item") + (r.Stack > 1 ? $" ({r.Stack})" : ""));
            var ex = pr?.Exalted * r.Stack;
            values.Add(ex is { } e && _priceBook.ExPerDivine > 1 ? e / _priceBook.ExPerDivine : null);
            if (!cfg.ShowRitual || ex is not { } total) continue;    // unknown reward → no label
            // Value tier (absolute Exalted): ≥5 ex green, <0.5 ex dim red, else amber (same palette as runeforge).
            var color = total >= 5.0 ? 0xFF83C995u : total < 0.5 ? 0xFFEE8476u : 0xFFE0B15Au;
            labels.Add(new RitualLabel(r.X, r.Y, r.W, r.H, _priceBook.Format(total, pr?.Name), color, total >= cfg.HighlightMinEx));
        }
        RitualGuideView? guide = null;
        if (cfg.RitualGuide && _priceBook.ExPerDivine > 1 && RitualGuide.Readable(view, values))
        {
            if (view.Deferring && view.Rewards.Where(r => r.FullCost >= 500).Select(r => (double)r.Cost / r.FullCost).DefaultIfEmpty(0).Max() is > 0 and < 0.5 and var fee) _ritualFee = fee;
            var plan = RitualPlanner.Plan(view.Rewards.Select((r, k) => new RitualOffer(values[k], r.FullCost == 0 ? r.Cost : view.Deferring ? r.FullCost : r.Cost, r.Deferred)).ToList(), view.Tribute, view.Rerolls, view.KingButton.W > 0, _ritualFee);
            guide = RitualGuide.Build(view, names, values, plan, _ritualFee, k => _priceBook.Format(values[k]!.Value * _priceBook.ExPerDivine, items[k]));
        }
        _watch.Observe(Reading.Ritual, view.Rewards.Count > 0 ? true : null, Environment.TickCount64);
        _ritualRender = new RitualRender(true, labels, view.Rewards, guide);
    }

    /// <summary>The price labels to draw now. The game's item tooltip opens over the neighbouring tiles, so with the mouse on an item only
    /// that item keeps its price. Render thread, every frame.</summary>
    private IReadOnlyList<RitualLabel>? VisibleRitualLabels(RitualRender rit)
    {
        if (!rit.Open) return null;
        if (_controllerMode || !OverlayNative.GetCursorPos(out var pt)) return rit.Labels;
        var (cx, cy) = ScreenToClientPoint(pt);
        bool On(float x, float y, float w, float h) => cx >= x && cx < x + w && cy >= y && cy < y + h;
        return rit.Tiles.Any(t => On(t.X, t.Y, t.W, t.H)) ? rit.Labels.Where(l => On(l.X, l.Y, l.W, l.H)).ToList() : rit.Labels;
    }

    /// <summary>Scan the visible UI tree for loot-tag text (world thread, THROTTLED + invisible-subtree
    /// pruned, so it's cheap) and match each tag's first line to a priced item by NAME — the tag's text IS
    /// the item name, so no item-entity link is needed. Publishes a spec per match (the tag's UiElement
    /// address + formatted value + highlight); the render thread reads each element's LIVE screen rect
    /// (<see cref="Poe2Live.TryUiElementRect"/> → game-computed, smooth, perfectly aligned) and draws a value
    /// chip on it. Covers everything the game already names — currency, runes, essences, fragments, IDENTIFIED
    /// uniques — leaving only UNIDENTIFIED uniques (name hidden by the game) to the world-projected reveal in
    /// <see cref="BuildItemLabels"/>. Cheap no-op when disabled or between throttle windows.</summary>
    private void UpdateLootTags(nint inGameState)
    {
        var cfg = _settings.GroundItems;
        var enabled = cfg.Categories is { Count: > 0 }
            ? new HashSet<string>(cfg.Categories, StringComparer.OrdinalIgnoreCase) : null;
        if (!cfg.Enabled || !cfg.AnchorValuesToTags || !_priceBook.IsLoaded || (enabled is null && !PriceOnHoverOnly))
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            return;
        }

        // ScanLootLabels grabs EVERY visible UI text element, including the open "Runeshape Combinations"
        // (monolith) reward panel rows ("3x Glassblower's Bauble"). Those would be priced at the UNIT value
        // (StripCount drops the "3x") and chipped on top of the runeforge stack-total chip — two overlapping
        // labels. While that panel is open you're interacting with it, not the ground, so suppress ground
        // tags (UpdateRuneforge ran earlier this tick, so PanelOpen is current).
        if (_runeforge.PanelOpen)
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            return;
        }

        var now = DateTime.UtcNow;
        if (now < _nextLootScanUtc) return;   // between scans: keep the last published specs (render re-reads rects live)
        _nextLootScanUtc = now.AddMilliseconds(LootScanThrottleMs);

        var tags = _live.ScanLootLabels(inGameState);
        if (tags.Count == 0)
        {
            if (!ReferenceEquals(_lootTags, LootTagRender.Empty)) _lootTags = LootTagRender.Empty;
            return;
        }

        var specs = new List<LootTagSpec>();
        var seen = new HashSet<nint>();
        foreach (var (el, text) in tags)
        {
            if (!seen.Add(el)) continue;
            // The tag's text is the item name; stacks may read "5x Chaos Orb" — try the raw line, then the
            // count-stripped name. Uniques are indexed by name too, so identified-unique tags resolve here.
            var pr = _priceBook.TryByName(text) ?? _priceBook.TryByName(StripCount(text));
            if (pr is not { } p) continue;
            var group = CategoryGroup(p.Category);
            if (!PriceOnHoverOnly && (!enabled!.Contains(group) || p.Exalted < GroundFloor(group))) continue;   // category off, or below its value floor
            // Low-listing confidence: a price backed by fewer than MinQuantity live listings is flagged
            // with a "?" rather than hidden (0 volume = no data, not low confidence — see LowConfidence).
            var value = _priceBook.Format(p.Exalted, p.Name);
            if (LowConfidence(p.Quantity)) value += " ?";
            specs.Add(new LootTagSpec(el, text, value, p.Exalted >= cfg.HighlightMinEx));
        }
        _lootTags = specs.Count > 0 ? new LootTagRender(specs) : LootTagRender.Empty;
    }

    /// <summary>Hover price: resolve the item under the cursor in any item UI (inventory/stash/vendor),
    /// price it (uniques by art — works on unidentified ones — everything else by base name), and publish a
    /// <see cref="HoverPriceSpec"/> the render thread anchors beside the game tooltip. Ignores the ground
    /// value floors/toggles (hovering is explicit intent). Stacks carry per-unit + total. Throttled + gated
    /// to PoE2 foreground; publishes null when nothing priceable is hovered. World thread.</summary>
    private void UpdateHoverPrice(nint inGameState)
    {
        var cfg = _settings.HoverPrice;
        if (!cfg.Enabled || !_priceBook.IsLoaded)
        {
            if (_hoverPrice != null) _hoverPrice = null;
            if (_hoveredItem != null) _hoveredItem = null;
            return;
        }
        var now = DateTime.UtcNow;
        if (now < _nextHoverScanUtc) return;
        _nextHoverScanUtc = now.AddMilliseconds(HoverScanThrottleMs);

        // Cursor in overlay-client pixels (same space as TryUiElementRect); only while PoE2 is foreground.
        if (GetForegroundWindow() != _gameHwnd || !OverlayNative.GetCursorPos(out var pt)) { _hoverPrice = null; _hoveredItem = null; return; }
        var (cx, cy) = ScreenToClientPoint(pt);
        if (_live.TryControllerFocus(inGameState, _window.Width, _window.Height, out var fx, out var fy)) (cx, cy) = ((int)fx, (int)fy);   // the slot the controller has selected
        else if (_controllerMode) { _hoverPrice = null; _hoveredItem = null; return; }
        var hov = _live.ReadHoveredItem(inGameState, _window.Width, _window.Height, cx, cy);
        _hoveredItem = hov is { } on ? new HoveredSlot(new Box(on.BoxX, on.BoxY, on.BoxW, on.BoxH)) : null;
        if (hov is not { } h) { _hoverPrice = null; return; }

        // Ritual tribute shop: each priced tile already carries its own value chip (UpdateRitualRewards ran
        // earlier this tick), so hovering one would show the same value twice. Suppress the hover chip only
        // for the hovered item that sits on a chipped tile (cursor or hovered slot centre inside its rect).
        if (cfg.SuppressOnRitualTiles && _ritualRender is { Open: true } rit)
        {
            float hx = h.BoxX + h.BoxW * 0.5f, hy = h.BoxY + h.BoxH * 0.5f;
            foreach (var t in rit.Labels)
            {
                bool In(float px, float py) => px >= t.X && px <= t.X + t.W && py >= t.Y && py <= t.Y + t.H;
                if (In(cx, cy) || In(hx, hy)) { _hoverPrice = null; return; }
            }
        }

        // Uniques key off art (each has its own icon, and an unID unique's name is hidden); the rest off name.
        var isUnique = h.Rarity == Poe2Live.Rarity.Unique;
        var pr = isUnique ? _priceBook.TryByArt(h.Art)
                          : (h.Name is { Length: > 0 } nm ? _priceBook.TryByName(nm) : null);
        if (pr is not { } p) { _hoverPrice = null; return; }

        // Anchored to the item icon (small slot), so keep it to two short lines: the headline stack TOTAL,
        // and a per-unit breakdown beneath it for stacks (empty for singles). Both stay narrow so they line up.
        var stack = h.Stack > 1 ? h.Stack : 1;
        var text = _priceBook.Format(p.Exalted * stack, p.Name);
        var sub = stack > 1 ? $"{stack} × {_priceBook.Format(p.Exalted, p.Name)}" : "";
        // Same low-listing "?" confidence flag as the ground overlay (shared MinQuantity threshold).
        if (LowConfidence(p.Quantity)) text += " ?";
        var highlight = p.Exalted * stack >= cfg.HighlightMinEx;

        _hoverPrice = new HoverPriceRender(new HoverPriceSpec(
            h.BoxX, h.BoxY, h.BoxW, h.BoxH, text, sub, highlight));
    }

    /// <summary>Which of the game's windows are open and where, four times a second. World thread.</summary>
    private void UpdateGameWindows(nint inGameState)
    {
        var now = Environment.TickCount64;
        if (now < _nextWindowScan) return;
        _nextWindowScan = now + 250;
        float w = _window.Width, h = _window.Height;
        // What has been there since the interface was built is part of the HUD, not a window somebody opened.
        var tall = _live.TallElements(inGameState, w, h).Where(e => PanelLayout.IsWindow(new Box(e.X, e.Y, e.W, e.H), w, h)).ToList();
        if (_live.UiRoot(inGameState) is var root && root != _windowRoot) { _windowRoot = root; _alwaysThere = tall.Select(e => e.El).ToHashSet(); }
        else _alwaysThere.IntersectWith(tall.Select(e => e.El));
        _gameWindows = tall.Where(e => _controllerMode || !_alwaysThere.Contains(e.El)).Select(e => new Box(e.X, e.Y, e.W, e.H)).Distinct().ToArray();
    }

    /// <summary>Strip a leading "&lt;count&gt;x " from a stack tag ("5x Chaos Orb" → "Chaos Orb") so the name
    /// matches the PriceBook key; returns the input trimmed when there's no count prefix.</summary>
    private static string StripCount(string raw)
    {
        var name = raw?.Trim() ?? "";
        var i = 0;
        while (i < name.Length && char.IsDigit(name[i])) i++;
        return i > 0 && i < name.Length && (name[i] == 'x' || name[i] == 'X')
            ? name[(i + 1)..].TrimStart() : name;
    }
}
