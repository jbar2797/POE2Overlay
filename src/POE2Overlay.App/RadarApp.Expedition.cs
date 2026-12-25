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

/// <summary>The expedition planner: what it reads from the game and when it plans again. The plan itself is <see cref="ExpeditionPlanner"/>. World thread.</summary>
public sealed partial class RadarApp
{
    // ── Grand Expedition route planner (world thread) ──────────────────────────────────────────────────
    private sealed record ExpPlanRender(uint AreaHash, ExpeditionPlanView? View)
    {
        public static readonly ExpPlanRender Empty = new(0, null);
    }
    private volatile ExpPlanRender _expPlanRender = ExpPlanRender.Empty;
    private uint _expArea;
    // Markers/relics/chests/explosives stream in and out with the network bubble → cache every one seen in this area (by
    // entity id). Targets (markers/chests/relics) are NEVER dropped before the detonation (they can't vanish before it —
    // a stream-out or a missed entity walk must not change the plan inputs); an explosive is dropped only when it has been
    // missing for ExpGoneChecks checks in a row while the player is close enough that it SHOULD be streamed in (= the
    // player undid it / it detonated). The whole cache is dropped on an area change. A marker's kind (ordinary / chest
    // type) comes from its MinimapIcons.dat id (Poe2Live.ReadMinimapIconId, cached per entity).
    private readonly record struct ExpTarget(NumVec2 Pos, ExpeditionTargetKind Kind);
    private readonly Dictionary<uint, ExpTarget> _expTargets = new();
    private readonly Dictionary<uint, NumVec2> _expExplosives = new();
    private readonly Dictionary<uint, int> _expGoneStreak = new();   // explosive id → consecutive checks it was missing nearby
    // Remnants: the last GOOD read per entity id — a transient read failure or a stream-out keeps it; collected → dropped.
    private readonly Dictionary<uint, (Poe2Live.EntityDot E, Poe2Live.MonolithState M)> _expRemCache = new();
    private NumVec2? _expDetonator;
    private nint _expHudEl;
    private long _expHudNextMs, _expNextMs, _expFirstSeenMs;
    private int _expModScans;
    private bool _expModsSeen;
    private float _expModRangePct, _expModRadiusPct;
    private int _expMinRuneSlots;                            // "All Verisium Remnants have at least N Rune slots" map mod (0 = not seen)
    private int _expSig;                                     // view signature (re-publish only when something shown changed)
    // The current (possibly frozen) plan and what it was computed on — see UpdateExpeditionPlanner for the replan rules.
    private ExpeditionPlanner.Plan? _expPlan;
    private uint[] _expPlanPlacedIds = Array.Empty<uint>(); // placed chain the plan was computed on (its fixed prefix)
    private ExpeditionInputs? _expPlanInputs;                // what the plan was computed on
    private bool _expPlanAssumed;                            // … with a guessed number of explosives
    private HashSet<uint> _expPlanRemIds = new(), _expPlanChestIds = new();    // remnants / high-value chests it knew
    private int _expPlanTotal, _expReplanSeen, _expReplans;
    private int _expPendingSig, _expPendingCount;            // Preparation debounce: changed input state + checks in a row seen
    private string _expPlanReason = "";
    private int _expMatchKey;                                // placed-set key of the cached match (null cache = chain broken)
    private int[]? _expMatchCache;
    private readonly ExpeditionBudget _expBudget = new();
    private const float ExpStreamCheckDist = 60f;   // grid; well inside the entity network bubble
    private const int ExpGoneChecks = 2;            // an explosive must be missing this many checks (500 ms apart) in a row
    private const int ExpSettleChecks = 2;          // Preparation: a changed input state must be seen this many checks in a row
    private const long ExpFirstPlanSettleMs = 1500; // first plan of an area: wait this long after the detonator appears…
    private const long ExpTerrainWaitMs = 4000;     // …and for the terrain grid (up to this long) — no half-loaded first plan
    private const double ExpChangeMinGainEx = 1.0;  // a "choose" (⚠) also needs at least this absolute gain (Exalted)
    /// <summary>Tag/panel prefix of a high-value remnant the plan doesn't cover (the renderer colours these lines red).</summary>
    public const string ExpMissedPrefix = "⚠ off route: ";
    // Phase detection (see UpdateExpeditionPlanner 2b): detonator entity, latched "detonated".
    private bool? _expDetUsed;                              // the detonator's last "activated"
    private nint _expDetAddr;
    private bool _expDetonated;
    // Offered reward set per remnant (catalog, level-gated), keyed by anchor/holes/level — recomputed only when those change.
    private readonly Dictionary<uint, (int Key, List<RuneMonolithCatalog.Offer> Offers)> _expOffers = new();

    /// <summary>A remnant with its reward decision (see <see cref="ExpReadRemnant"/>). <see cref="ValueEx"/> = what the
    /// remnant is worth to the planner (best offered reward; the current one when fixed); <see cref="RerollCand"/> = passes
    /// the ↻ thresholds (the per-map cap is applied afterwards, cheapest first).</summary>
    private sealed record ExpRem(Poe2Live.EntityDot E, Poe2Live.MonolithState M, IReadOnlyList<int> Prop, IReadOnlyList<int> PropTiers,
        string CurName, int CurCount, double CurEx, string BestName, int BestCount, double BestEx, bool BestIsCurrent,
        ExpeditionDecision Decision, double ValueEx, bool RerollCand);

    private static readonly System.Text.RegularExpressions.Regex ExpModRx = new(
        @"(\d+)%\s+(increased|reduced)\s+.*Explosive\s+(Placement Range|Radius)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    // "All Verisium Remnants have at least 6 Rune slots" (wording UNVERIFIED — matched loosely; the texts are logged once per
    // area as "[expedition] map mods: …" so the real line can be confirmed).
    private static readonly System.Text.RegularExpressions.Regex ExpRuneSlotRx = new(
        @"Remnants?\b.*?(?:at least|minimum(?:\s+of)?)\s+(\d+)\s+(?:\w+\s+)?Rune\s*Slots?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Chest kind from a chest marker's MinimapIcons.dat id (✓ live 2026-12-19); "" / non-chest id = ordinary marker.</summary>
    private static ExpeditionTargetKind ExpChestKind(string iconId) => iconId switch
    {
        "RewardChestCurrencyRare" => ExpeditionTargetKind.CurrencyRare,
        "RewardChestUnique" => ExpeditionTargetKind.Unique,
        "RewardChestMaps" => ExpeditionTargetKind.Maps,
        "RewardChestRunes" => ExpeditionTargetKind.Runes,
        "RewardChestCurrency" => ExpeditionTargetKind.Currency,
        _ when iconId.StartsWith("RewardChest", StringComparison.Ordinal) => ExpeditionTargetKind.Generic,
        _ => ExpeditionTargetKind.Marker,
    };

    private static float ExpTargetWeight(ExpeditionTargetKind k, ExpeditionTargetWeights w) => k switch
    {
        ExpeditionTargetKind.CurrencyRare => w.CurrencyRare,
        ExpeditionTargetKind.Unique => w.Unique,
        ExpeditionTargetKind.Maps => w.Maps,
        ExpeditionTargetKind.Runes => w.Runes,
        ExpeditionTargetKind.Currency => w.Currency,
        ExpeditionTargetKind.Generic => w.Generic,
        ExpeditionTargetKind.Relic => w.Relic,
        _ => w.Marker,
    };

    /// <summary>Grand Expedition planner: gathers the detonator, placed explosives (chain order = entity-id order), remnants
    /// (Expedition2Encounter → <see cref="Poe2Live.ReadMonolith"/>: recipe, propagated runes, fixed flag; last good read kept),
    /// cached markers/chests/relics (weighted by kind) and the explosives-left HUD counter, then runs <see cref="ExpeditionPlanner"/>
    /// (≤2 Hz check). Publishes an immutable <see cref="ExpeditionPlanView"/>.
    /// <para>OBJECTIVE: each remnant enters the planner with a value in target-weight units = best offered reward (divines)
    /// × <c>RemnantWeightPerDiv</c> + its best propagated rune tier + 1; ≥ <c>HighValueDiv</c> divines = PRIORITY (never
    /// dropped/traded while something cheaper can go). A high-value remnant the plan still doesn't cover is flagged
    /// "⚠ off route" (red) on the map and at the top of the panel.</para>
    /// <para>REPLAN RULES. The input is split into named components (remnants, recipes, fixed, propagate, values, chests,
    /// markers, detonator, range/radius, budget, settings, terrain); every replan logs which ones changed.
    /// <list type="bullet">
    /// <item>First plan of an area: only once the inputs settled (detonator seen ≥ 1.5 s, terrain grid loaded or 4 s
    /// passed, same input state on 2 checks in a row) — no half-loaded first plan that flips a second later.</item>
    /// <item>Preparation (nothing placed): any component except "recipes" (picking a reward only updates the tag) re-plans,
    /// but only after the new state was seen on <see cref="ExpSettleChecks"/> checks in a row (an alternating read never
    /// re-plans).</item>
    /// <item>Placement (≥1 placed, FreezeRoute): the plan is FROZEN — terrain re-reads, budget/HUD changes, recipe / reward
    /// picks, propagation, prices, markers streaming do NOT re-plan. Only: the "replan now" action; an already-placed
    /// explosive removed; a placed explosive matching no planned point (deviation, MatchTolerance); the rest of the chain no
    /// longer legal; a NEW remnant not in the plan; a NEW chest of weight ≥ <c>ReplanChestMinWeight</c> not covered by the
    /// plan. An area change drops everything.</item>
    /// <item><c>FreezeRoute = false</c>: v1 behaviour (any component change or new placement re-plans at once).</item>
    /// </list></para>
    /// <para>PHASES (<see cref="ExpeditionPhase"/>): Preparation = nothing placed; Placement = ≥1 placed; Detonated (latched per
    /// area, hides everything when <c>HideAfterDetonation</c>; no planner work) = the detonator
    /// says "activated" (<see cref="Poe2Live.DetonatorUsed"/>; explosives taken back are not a detonation). Remnant decisions: <see cref="ExpReadRemnant"/>
    /// + the soft per-map reroll cap (see <see cref="ExpeditionPlannerSettings.RerollMaxPerMap"/>).</para></summary>
    private void UpdateExpeditionPlanner(nint inGameState, uint areaHash, string areaCode, NumVec2 player, int areaLevel)
    {
        var cfg = _settings.ExpeditionPlanner;
        if (areaHash != _expArea)
        {
            _expArea = areaHash;
            _expTargets.Clear(); _expExplosives.Clear(); _expGoneStreak.Clear(); _expRemCache.Clear(); _expDetonator = null;
            _expHudEl = 0; _expHudNextMs = 0; _expModScans = 0; _expModsSeen = false; _expFirstSeenMs = 0;
            _expModRangePct = 0f; _expModRadiusPct = 0f; _expMinRuneSlots = 0; _expSig = 0;
            _expPlan = null; _expPlanPlacedIds = Array.Empty<uint>(); _expPlanReason = "";
            _expPlanInputs = null; _expPlanRemIds = new(); _expPlanChestIds = new(); _expPendingSig = 0; _expPendingCount = 0;
            _expMatchKey = 0; _expMatchCache = null; _expBudget.Reset();
            _expDetAddr = 0; _expDetUsed = null; _expDetonated = false;
            _expOffers.Clear();
            if (_expPlanRender.View != null) _expPlanRender = ExpPlanRender.Empty;
        }
        if (!cfg.Enabled)
        {
            if (_expPlanRender.View != null) { _expPlanRender = ExpPlanRender.Empty; _expSig = 0; }
            _expPlan = null;
            return;
        }
        var now = Environment.TickCount64;
        if (now < _expNextMs) return;
        _expNextMs = now + 500;

        // 1) entities → caches
        _expDetAddr = 0;
        var seen = new HashSet<uint>();
        var remnantEnts = new List<Poe2Live.EntityDot>();
        foreach (var e in _entities)
        {
            var m = e.Metadata;
            if (m.IndexOf("Expedition", StringComparison.Ordinal) < 0) continue;
            if (m.Contains("Expedition/ExpeditionDetonator", StringComparison.Ordinal)) { _expDetonator = e.Grid; _expDetAddr = e.Address; }
            else if (m.Contains("Expedition/ExpeditionExplosive", StringComparison.Ordinal))
            {
                if (m.Contains("Fuse", StringComparison.Ordinal)) continue;
                _expExplosives[e.Id] = e.Grid; seen.Add(e.Id);
            }
            else if (m.Contains("Expedition/ExpeditionMarker", StringComparison.Ordinal))
            {
                _expTargets[e.Id] = new ExpTarget(e.Grid, ExpChestKind(_live.ReadMinimapIconId(e.Address))); seen.Add(e.Id);
            }
            else if (m.Contains("Expedition/ExpeditionRelic", StringComparison.Ordinal)) { _expTargets[e.Id] = new ExpTarget(e.Grid, ExpeditionTargetKind.Relic); seen.Add(e.Id); }
            else if (m.Contains("Expedition2/Expedition2Encounter", StringComparison.Ordinal)) remnantEnts.Add(e);
        }
        if (_expDetonator is not { } det)
        {
            if (_expPlanRender.View != null) _expPlanRender = ExpPlanRender.Empty;
            return;   // no expedition here (or detonator never streamed in yet)
        }
        if (_expFirstSeenMs == 0) _expFirstSeenMs = now;
        List<uint>? gone = null;
        if (_expDetonated)   // targets only vanish when unearthed (= after the detonation)
            foreach (var (id, t) in _expTargets)
                if (!seen.Contains(id) && NumVec2.Distance(t.Pos, player) < ExpStreamCheckDist) (gone ??= new()).Add(id);
        foreach (var (id, p) in _expExplosives)
        {
            if (seen.Contains(id) || NumVec2.Distance(p, player) >= ExpStreamCheckDist) { _expGoneStreak.Remove(id); continue; }
            var n = _expGoneStreak.GetValueOrDefault(id) + 1;
            _expGoneStreak[id] = n;
            if (n >= ExpGoneChecks) (gone ??= new()).Add(id);   // missing twice in a row → really gone (one missed walk isn't)
        }
        if (gone != null)
        {
            foreach (var id in gone) { _expTargets.Remove(id); _expExplosives.Remove(id); _expGoneStreak.Remove(id); }
        }

        // 2) HUD explosives counter (+ map-mod texts) — the UI search is throttled; the counter read is cheap.
        var wantMods = cfg.AutoMapMods && !_expModsSeen && _expModScans < 4;
        if ((_expHudEl == 0 || wantMods) && now >= _expHudNextMs)
        {
            _expHudNextMs = now + 3000;
            var scan = _live.ScanExpeditionUi(inGameState, wantMods);
            if (scan.HudElement != 0) _expHudEl = scan.HudElement;
            if (wantMods) ExpParseMapMods(scan.ExplosiveTexts);
        }
        var hudLeft = _live.ReadExpeditionExplosivesLeft(_expHudEl);
        if (hudLeft < 0) _expHudEl = 0;

        var placedIds = _expExplosives.Keys.Order().ToArray();
        var placedOrdered = placedIds.Select(id => _expExplosives[id]).ToList();

        // 2b) phase. Detonated = the detonator itself says so (kept while it is out of range). "Replan now" shows the plan again anyway.
        if (_live.DetonatorUsed(_expDetAddr) is { } used && used != _expDetUsed)
        {
            _expDetUsed = used;
            if (used) ExpMarkDetonated("detonator activated"); else _expDetonated = false;
        }
        var replanReq = ExpeditionPlannerSettings.ReplanRequests;
        if (_expDetonated && replanReq != _expReplanSeen)
        {
            _expDetonated = false;
            Console.WriteLine("[expedition] detonated phase cleared (replan requested)");
        }
        if (_expDetonated && cfg.HideAfterDetonation)
        {
            if (_expPlanRender.AreaHash != areaHash || _expPlanRender.View is not { Phase: ExpeditionPhase.Detonated })
                _expPlanRender = new ExpPlanRender(areaHash, new ExpeditionPlanView(ExpeditionPhase.Detonated, det, det,
                    Array.Empty<ExpeditionStepView>(), Array.Empty<ExpeditionRemnantView>(), Array.Empty<ExpeditionChestView>(), 0f,
                    ExpeditionPlanView.PhaseName(ExpeditionPhase.Detonated), Array.Empty<string>(),
                    new[] { "planner hidden after the detonation (\"replan now\" shows it again)" },
                    cfg.ShowPanel, false, false, false, 0, 0f, ExpeditionBudget.IsGrand(areaCode)));
            _expSig = 0;
            return;
        }
        var phase = placedOrdered.Count == 0 ? ExpeditionPhase.Preparation : ExpeditionPhase.Placement;

        var grand = ExpeditionBudget.IsGrand(areaCode);
        var total = _expBudget.Total(hudLeft, placedOrdered.Count, grand ? cfg.DefaultExplosives : cfg.MapExplosives);
        // The Atlas passives add explosives to the ones in maps: what the game shows here is the best guess for the next map.
        if (!grand && hudLeft > 0 && placedOrdered.Count == 0 && cfg.MapExplosives != hudLeft)
        {
            Console.WriteLine($"[expedition] explosives in a map: {cfg.MapExplosives} -> {hudLeft}");
            cfg.MapExplosives = hudLeft; _settings.Save();
        }
        var budget = Math.Max(0, total - placedOrdered.Count);
        var modR = cfg.AutoMapMods ? _expModRangePct : 0f;
        var modA = cfg.AutoMapMods ? _expModRadiusPct : 0f;
        // The Atlas passives lengthen the range: a step the game accepted in a map is possible in the next one too.
        if (!grand)
            for (var i = 0; i < placedOrdered.Count; i++)
                if (NumVec2.Distance(i == 0 ? det : placedOrdered[i - 1], placedOrdered[i]) is var step && modR == 0f && cfg.ExtraRangePct == 0f && step > cfg.MapRange + 1f && step < cfg.MapRange * 2f)
                {
                    Console.WriteLine($"[expedition] range in a map: {cfg.MapRange:F0} -> {step:F0}");
                    cfg.MapRange = step; _settings.Save();
                }
        var range = (grand ? cfg.BaseRange : cfg.MapRange) * MathF.Max(0.1f, 1f + (modR + cfg.ExtraRangePct) / 100f);
        var radius = (grand ? cfg.BaseRadius : cfg.MapRadius) * MathF.Max(0.1f, 1f + (modA + cfg.ExtraRadiusPct) / 100f);
        var w = cfg.Weights ?? new ExpeditionTargetWeights();

        // Terrain: the planner only sees a walkability predicate over the (immutable per instance) grid snapshot.
        Func<int, int, bool>? walk = null;
        if (cfg.UseTerrain && _terrain is { Width: > 0, Height: > 0 } ter)
        {
            var wa = ter.Walkable; int tw = ter.Width, th = ter.Height;
            walk = (x, y) => (uint)x < (uint)tw && (uint)y < (uint)th && wa[y * tw + x] != 0;
        }

        // 3) remnants (current recipe, offered set, priced, decision — see ExpReadRemnant). The LAST GOOD read per remnant is
        // kept: a failed read or a remnant streaming out of the bubble never removes it (that alone used to re-plan).
        var cat = _monoCatalog;
        // live poe.ninja rates when loaded, else the configured fallbacks (Divine ≈ 355 ex, Liquid Verisium ≈ 20 ex)
        var divEx = _priceBook.IsLoaded && _priceBook.ExPerDivine > 1 ? _priceBook.ExPerDivine : Math.Max(0, cfg.FallbackExPerDiv);
        foreach (var e in remnantEnts)
        {
            var m = _live.ReadMonolith(e.Address);
            if (!m.Resolved) continue;
            if (m.Collected) _expRemCache.Remove(e.Id); else _expRemCache[e.Id] = (e, m);
        }
        var aggressive = _expMinRuneSlots >= 5;
        var verisiumLive = ExpPrice("Liquid Verisium", 1, false);
        var verisiumEx = verisiumLive > 0 ? verisiumLive : Math.Max(0, cfg.FallbackVerisiumEx);
        var rerollMaxEx = (aggressive ? cfg.RerollAggressiveCostMultiple : cfg.RerollCostMultiple) * verisiumEx;
        var rems = new List<ExpRem>();
        foreach (var (_, (e, m)) in _expRemCache) rems.Add(ExpReadRemnant(e, m, areaLevel, cfg, rerollMaxEx));
        rems.Sort((a, b) => a.E.Id.CompareTo(b.E.Id));
        bool HighValue(ExpRem r) => divEx > 0 && r.ValueEx >= cfg.HighValueDiv * divEx;
        double ValueW(ExpRem r) => (divEx > 0 ? r.ValueEx / divEx * cfg.RemnantWeightPerDiv : 0) + (r.PropTiers.Count > 0 ? r.PropTiers.Max() : 0) + 1.0;
        bool HighChest(ExpTarget t) => t.Kind != ExpeditionTargetKind.Marker && ExpTargetWeight(t.Kind, w) >= cfg.ReplanChestMinWeight;

        // 4) input components (named, so every replan can say WHAT changed)
        var inputs = new ExpeditionInputs(); var comps = inputs.Parts;
        void Comp(string name, string info, Action<ExpeditionInputs.Mark> f) => inputs.Set(name, info, f);
        Comp("remnants", rems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), h => { foreach (var r in rems) { h.Add(r.E.Id); h.Add((int)r.E.Grid.X); h.Add((int)r.E.Grid.Y); } });
        Comp("recipes", "", h => { foreach (var r in rems) h.Add(r.M.RecipeId); });
        Comp("fixed", rems.Count(r => r.M.Fixed).ToString(System.Globalization.CultureInfo.InvariantCulture), h => { foreach (var r in rems) h.Add(r.M.Fixed); });
        Comp("propagate", "", h => { foreach (var r in rems) { h.Add(r.E.Id); foreach (var p in r.Prop) h.Add(p); } });
        Comp("values", "", h => { foreach (var r in rems) { h.Add(HighValue(r)); h.Add((int)Math.Round(ValueW(r))); } });
        var chestN = _expTargets.Count(kv => kv.Value.Kind != ExpeditionTargetKind.Marker);
        Comp("chests", chestN.ToString(System.Globalization.CultureInfo.InvariantCulture), h => { foreach (var kv in _expTargets.OrderBy(kv => kv.Key)) if (kv.Value.Kind != ExpeditionTargetKind.Marker) { h.Add(kv.Key); h.Add((int)kv.Value.Kind); } });
        Comp("markers", (_expTargets.Count - chestN).ToString(System.Globalization.CultureInfo.InvariantCulture), h => { foreach (var kv in _expTargets.OrderBy(kv => kv.Key)) if (kv.Value.Kind == ExpeditionTargetKind.Marker) h.Add(kv.Key); });
        Comp("detonator", "", h => { h.Add((int)det.X); h.Add((int)det.Y); });
        Comp("range/radius", $"{range:F0}/{radius:F0}", h => { h.Add(range); h.Add(radius); });
        Comp("budget", total.ToString(System.Globalization.CultureInfo.InvariantCulture), h => h.Add(total));
        Comp("settings", "", h =>
        {
            h.Add(cfg.TierWeight); h.Add(cfg.OverlapPenalty); h.Add(cfg.UseTerrain); h.Add(cfg.RemnantWeightPerDiv); h.Add(cfg.HighValueDiv);
            h.Add(w.CurrencyRare); h.Add(w.Unique); h.Add(w.Maps); h.Add(w.Runes); h.Add(w.Currency); h.Add(w.Generic); h.Add(w.Marker); h.Add(w.Relic);
        });
        Comp("terrain", walk == null ? "none" : "grid", h => h.Add(walk != null ? _terrain?.Shape ?? 0UL : 0UL));
        var changed = inputs.ChangedSince(_expPlanInputs);
        string Describe(IEnumerable<string> names) => string.Join(", ", names.Select(n =>
            _expPlanInputs is { } was && was.Parts.TryGetValue(n, out var o) && o.Info != comps[n].Info && comps[n].Info.Length > 0 ? $"{n} {o.Info}→{comps[n].Info}" : n));
        // Preparation debounce over every component but "recipes"; true once the same changed state was seen N checks in a row
        bool Settled()
        {
            var h = new HashCode();
            foreach (var kv in comps.OrderBy(kv => kv.Key, StringComparer.Ordinal)) if (kv.Key != "recipes") h.Add(kv.Value.Sig);
            var s = h.ToHashCode();
            if (s == _expPendingSig) _expPendingCount++; else { _expPendingSig = s; _expPendingCount = 1; }
            return _expPendingCount >= ExpSettleChecks;
        }

        // 5) keep the frozen plan, or re-plan (see the summary for the rules)
        string? reason = null;
        var quiet = false;   // ordinary markers streaming in (Preparation) re-plan without a log line
        int[]? match = null;
        var prefix = new HashSet<uint>(_expPlanPlacedIds);
        var newIds = placedIds.Where(id => !prefix.Contains(id)).ToArray();
        if (_expPlan is null)
        {
            var age = now - _expFirstSeenMs;
            var ready = age >= ExpFirstPlanSettleMs && (walk != null || !cfg.UseTerrain || age >= ExpTerrainWaitMs);
            if (Settled() && ready) reason = "new plan";
            else return;   // still settling — nothing shown yet
        }
        else if (replanReq != _expReplanSeen) reason = "requested";
        else if (_expPlanPlacedIds.Any(id => !_expExplosives.ContainsKey(id))) reason = "explosive removed";
        else if (!cfg.FreezeRoute)
        {
            if (changed.Count > 0) reason = "inputs changed: " + Describe(changed);
            else if (newIds.Length > 0) reason = "explosive placed";
        }
        else if (placedIds.Length == 0)
        {
            // Preparation: everything but a reward pick is material — once it has settled
            var mat = changed.Where(c => c != "recipes").ToList();
            if (mat.Count == 0) _expPendingCount = 0;
            else if (Settled()) { reason = "inputs changed: " + Describe(mat); quiet = mat.All(c => c == "markers"); }
        }
        else
        {
            // Placement — FROZEN: only a new remnant / new high-value chest, or the placed chain itself, can re-plan
            var newRem = rems.Where(r => !_expPlanRemIds.Contains(r.E.Id)).Select(r => r.E.Id).ToList();
            var circles = new List<NumVec2>(placedOrdered); circles.AddRange(_expPlan.Steps.Select(s => s.Pos));
            var newChest = _expTargets.Where(kv => HighChest(kv.Value) && !_expPlanChestIds.Contains(kv.Key)
                                                   && !circles.Any(c => NumVec2.Distance(c, kv.Value.Pos) <= radius)).ToList();
            if (_expPlanAssumed && _expBudget.Read && total != _expPlanTotal) reason = $"explosives {_expPlanTotal}→{total}";   // planned on a guess
            else if (newRem.Count > 0) reason = $"new remnant {string.Join(",", newRem)}";
            else if (newChest.Count > 0) reason = "new chest " + string.Join(", ", newChest.Select(kv => $"{kv.Value.Kind}#{kv.Key}"));
            else if (newIds.Length > 0)
            {
                // matching + chain check only when the placed set changed since the last check (the fuse check may path-search)
                var mk = new HashCode(); mk.Add(_expReplans); mk.Add(cfg.MatchTolerance); foreach (var id in newIds) mk.Add(id);
                var mkV = mk.ToHashCode();
                if (mkV == _expMatchKey && _expMatchCache != null) match = _expMatchCache;
                else
                {
                    var planned = _expPlan.Steps.Select(s => s.Pos).ToList();
                    match = ExpeditionPlanner.MatchPlaced(planned, newIds.Select(id => _expExplosives[id]).ToList(), cfg.MatchTolerance);
                    if (match.All(i => i >= 0))
                    {
                        var remaining = Enumerable.Range(0, planned.Count).Where(i => Array.IndexOf(match, i) < 0).Select(i => planned[i]).ToList();
                        if (!ExpeditionPlanner.ChainLegal(placedOrdered[^1], remaining, range, walk, cfg.MatchTolerance)) match = null;
                    }
                    _expMatchKey = mkV; _expMatchCache = match;
                }
                if (match is null) reason = "chain broken";
                else if (match.Any(i => i < 0)) reason = "deviation";
            }
        }

        if (reason != null)
        {
            _expReplanSeen = replanReq; _expPendingCount = 0; match = null;
            var inputRems = rems.Select(r => new ExpeditionPlanner.Remnant(r.E.Id, r.E.Grid, r.Prop, r.PropTiers, ValueW(r), HighValue(r))).ToList();
            var targetsIn = _expTargets.OrderBy(kv => kv.Key)
                .Select(kv => new ExpeditionPlanner.Target(kv.Key, kv.Value.Pos, ExpTargetWeight(kv.Value.Kind, w))).ToList();
            _expPlan = ExpeditionPlanner.Compute(new ExpeditionPlanner.Input(det, placedOrdered, inputRems, targetsIn, budget, range, radius,
                cfg.TierWeight, walk, cfg.OverlapPenalty));
            _expPlanPlacedIds = placedIds; _expPlanInputs = inputs; _expPlanTotal = total; _expPlanAssumed = !_expBudget.Read;
            _expPlanRemIds = rems.Select(r => r.E.Id).ToHashSet();
            _expPlanChestIds = _expTargets.Where(kv => HighChest(kv.Value)).Select(kv => kv.Key).ToHashSet();
            _expPlanReason = reason; _expReplans++;
            if (!quiet)
            {
                var inPlan = _expPlan.AlreadyCovered.Concat(_expPlan.Order).ToHashSet();
                var remDiv = divEx > 0 ? rems.Where(r => inPlan.Contains(r.E.Id)).Sum(r => r.ValueEx) / divEx : 0;
                Console.WriteLine($"[expedition] plan ({reason}): {_expPlan.Used}/{budget} explosives, remnants {inPlan.Count}/{rems.Count} " +
                                  $"({remDiv:F1} div, value {_expPlan.RemnantValue:F1}) + chests/markers {_expPlan.WeightCovered:F1}, " +
                                  $"{placedOrdered.Count} placed, {_expPlan.ImproveMoves} moves, {_expPlan.ComputeMs:F1} ms");
            }
        }
        var plan = _expPlan!;

        // activation order over the whole chain: remnants the plan's placed prefix covers, then the planned order
        var orderIdx = new Dictionary<uint, int>();
        foreach (var id in plan.AlreadyCovered.Concat(plan.Order)) if (!orderIdx.ContainsKey(id)) orderIdx[id] = orderIdx.Count + 1;
        // reroll cap per map: remnants already rerolled (fixed) count; the cheapest in-plan candidates get the rest
        var spend = cfg.SpendsVerisium(grand);     // off = never advise a reroll: the rest of the advice stays
        var rerollCap = !spend ? 0 : aggressive ? cfg.RerollMaxPerMapAggressive : cfg.RerollMaxPerMap;
        var rerollUsed = rems.Count(r => r.M.Fixed);
        var rerollIds = rems.Where(r => r.RerollCand && orderIdx.ContainsKey(r.E.Id))
            .OrderBy(r => r.BestEx).ThenBy(r => r.E.Id).Take(Math.Max(0, rerollCap - rerollUsed)).Select(r => r.E.Id).ToHashSet();
        var doneIds = new HashSet<uint>();   // remnants inside a CURRENTLY placed explosion
        foreach (var r in rems)
            foreach (var p in placedOrdered) if (NumVec2.Distance(p, r.E.Grid) <= radius) { doneIds.Add(r.E.Id); break; }
        var missedIds = rems.Where(r => HighValue(r) && !doneIds.Contains(r.E.Id) && !orderIdx.ContainsKey(r.E.Id)).Select(r => r.E.Id).ToHashSet();

        // 6) view — only rebuilt when something it shows changed
        var vs = new HashCode();
        vs.Add(_expReplans); vs.Add(budget); vs.Add(hudLeft); vs.Add(phase); vs.Add(cfg.ShowPanel); vs.Add(cfg.ShowChests); vs.Add(cfg.FreezeRoute);
        vs.Add(cfg.PanelFullList); vs.Add(cfg.ShowOnGround); vs.Add(cfg.NextCircles); vs.Add(cfg.DetailMaxDist);
        vs.Add(_expMinRuneSlots); vs.Add(rerollCap); vs.Add(_priceBook.Unit);
        foreach (var id in placedIds) vs.Add(id);
        foreach (var id in _expTargets.Keys.Order()) vs.Add(id);
        foreach (var r in rems)
        {
            vs.Add(r.E.Id); vs.Add((int)r.CurEx); vs.Add((int)r.BestEx); vs.Add(r.Decision); vs.Add(r.M.Fixed);
            vs.Add(rerollIds.Contains(r.E.Id)); vs.Add(missedIds.Contains(r.E.Id));
        }
        var vsV = vs.ToHashCode();
        if (vsV == _expSig && _expPlanRender.AreaHash == areaHash && _expPlanRender.View != null) return;
        _expSig = vsV;

        var matchedIdx = match is null ? new HashSet<int>() : match.Where(i => i >= 0).ToHashSet();
        var remainingSteps = plan.Steps.Where((_, i) => !matchedIdx.Contains(i)).ToList();
        var startPos = placedOrdered.Count > 0 ? placedOrdered[^1] : det;

        string RuneNm(int i) => i >= 0 ? cat.RuneName(i) : "?";
        string RuneT(int i) => $"{RuneNm(i)} {ExpeditionPlanner.TierLabel(i >= 0 ? ExpeditionPlanner.RuneTier(cat.RuneName(i)) : 0)}";
        var dupIds = plan.DuplicateProps.Select(d => d.Id).ToHashSet();
        var droppedIds = plan.Dropped.ToHashSet();
        var blockedIds = plan.Unreachable.ToHashSet();

        var remViews = new List<ExpeditionRemnantView>();
        foreach (var r in rems)
        {
            var order = orderIdx.GetValueOrDefault(r.E.Id);
            var missed = missedIds.Contains(r.E.Id);
            var dec = order == 0 ? ExpeditionDecision.Ignore : rerollIds.Contains(r.E.Id) ? ExpeditionDecision.Reroll : r.Decision;
            var cur = ExpShort(r.CurName, r.CurCount);
            var propBest = r.Prop.Count == 0 ? -1 : r.Prop.OrderByDescending(i => i >= 0 ? ExpeditionPlanner.RuneTier(cat.RuneName(i)) : 0).First();
            var head = order > 0 ? ExpeditionRemnantView.LetterOf(order) + "  " : "";
            var why = droppedIds.Contains(r.E.Id) ? " · budget" : blockedIds.Contains(r.E.Id) ? " · unreachable (terrain)" : "";
            var tag = missed
                ? ExpMissedPrefix + (r.M.Fixed ? cur : ExpShort(r.BestName, r.BestCount)) + $" ({_priceBook.Format(r.ValueEx, r.M.Fixed ? r.CurName : r.BestName)})" + why
                : dec switch
                {
                    ExpeditionDecision.Ok => head + "✔ " + (propBest >= 0 ? $"{RuneNm(propBest)} → " : "") + cur + (r.M.Fixed ? " (fixed)" : ""),
                    ExpeditionDecision.Change => head + "⚠ choose: " + ExpShort(r.BestName, r.BestCount),
                    ExpeditionDecision.Reroll => head + $"↻ reroll: now {_priceBook.Format(r.ValueEx)} < {_priceBook.Format(rerollMaxEx)} (cost {_priceBook.Format(verisiumEx)})",
                    _ => "– " + cur + " · not in plan",
                };
            var det2 = new List<string>
            {
                "now: " + ExpFull(r.CurName, r.CurCount) + (r.CurEx > 0 ? $" ({_priceBook.Format(r.CurEx, r.CurName)})" : ""),
            };
            if (!r.BestIsCurrent && r.BestName.Length > 0)
                det2.Add("best: " + ExpFull(r.BestName, r.BestCount) + (r.BestEx > 0 ? $" ({_priceBook.Format(r.BestEx, r.BestName)})" : ""));
            if (r.M.RecipeRunes is { Count: > 0 } rr) det2.Add("runes: " + string.Join(", ", rr.Select(RuneT)));
            if (r.Prop.Count > 0) det2.Add("propagates: " + string.Join(" + ", r.Prop.Select(RuneT)) + (dupIds.Contains(r.E.Id) ? " !dup" : ""));
            det2.Add($"{r.M.HoleCount} holes"
                     + (r.M.Fixed ? " · fixed (Liquid Verisium)" : "")
                     + (dec == ExpeditionDecision.Reroll ? $" · ↻ best {_priceBook.Format(r.ValueEx)} < {_priceBook.Format(rerollMaxEx)} = {(aggressive ? cfg.RerollAggressiveCostMultiple : cfg.RerollCostMultiple):0.#}× cost {_priceBook.Format(verisiumEx)}{(verisiumLive > 0 ? "" : " (fallback)")}, no rune ≥{ExpeditionPlanner.TierLabel(cfg.RerollKeepTier)}" : "")
                     + (order == 0 && droppedIds.Contains(r.E.Id) ? " · over budget" : "")
                     + (order == 0 && blockedIds.Contains(r.E.Id) ? " · unreachable (terrain)" : "")
                     + (doneIds.Contains(r.E.Id) ? " · already covered" : ""));
            remViews.Add(new ExpeditionRemnantView(r.E.Grid, order, dec, tag, det2, doneIds.Contains(r.E.Id), missed));
        }
        var prefixN = _expPlanPlacedIds.Length;
        var steps = remainingSteps.Select(s => new ExpeditionStepView(prefixN + s.Number, s.Pos)).ToList();

        // chests by type and plan state (ordinary markers/relics still count for the planner but are never drawn)
        var chests = new List<ExpeditionChestView>();
        var chestPlanned = new Dictionary<ExpeditionTargetKind, int>();
        var chestDone = new Dictionary<ExpeditionTargetKind, int>();
        var chestMissed = new Dictionary<ExpeditionTargetKind, int>();
        var raresCovered = 0;
        foreach (var (_, t) in _expTargets.OrderBy(kv => kv.Key))
        {
            if (!t.Kind.IsChest()) continue;
            var state = 0;
            foreach (var p in placedOrdered) if (NumVec2.Distance(p, t.Pos) <= radius) { state = 2; break; }
            if (state == 0) foreach (var s in remainingSteps) if (NumVec2.Distance(s.Pos, t.Pos) <= radius) { state = 1; break; }
            chests.Add(new ExpeditionChestView(t.Pos, t.Kind, state));
            var dict = state == 2 ? chestDone : state == 1 ? chestPlanned : chestMissed;
            dict[t.Kind] = dict.GetValueOrDefault(t.Kind) + 1;
            if (state > 0 && t.Kind == ExpeditionTargetKind.CurrencyRare) raresCovered++;
        }
        static string Summ(Dictionary<ExpeditionTargetKind, int> d) =>
            string.Join(", ", d.OrderBy(kv => kv.Key).Select(kv => kv.Value > 1 ? $"{ExpKindName(kv.Key)} x{kv.Value}" : ExpKindName(kv.Key)));

        var rerollLabel = aggressive
            ? $"rerolls: aggressive (map ≥{_expMinRuneSlots} runes) {rerollUsed + rerollIds.Count}" + (rerollCap < 99 ? $"/{rerollCap}" : "")
            : $"rerolls: conservative {rerollUsed + rerollIds.Count}/{rerollCap}";
        var header = $"{ExpeditionPlanView.PhaseName(phase)} · Explosives {placedOrdered.Count + steps.Count}/{total}{(_expBudget.Read ? "" : " (assumed)")} · next: "
                     + (steps.Count > 0 ? $"#{steps[0].Number}" : "—") + $" · {raresCovered} rare{(raresCovered == 1 ? "" : "s")} covered"
                     + (spend ? " · " + rerollLabel : "");

        var ordered = remViews.OrderBy(v => v.Missed ? 0 : v.Order == 0 ? int.MaxValue : v.Order).ToList();
        var actions = ordered.Where(v => v.Missed || v.Decision is ExpeditionDecision.Change or ExpeditionDecision.Reroll).Select(v => v.Tag).ToList();
        if (actions.Count == 0 && remViews.Count > 0) actions.Add("✔ nothing to change in the Remnants");

        var lines = new List<string>
        {
            $"range {range:F0} · radius {radius:F0}" + (_expModsSeen && cfg.AutoMapMods ? " (map mods)" : "")
                + (hudLeft < 0 ? $" · HUD not read, assuming {budget}" : "") + (walk == null ? " · no terrain" : ""),
            (cfg.FreezeRoute ? $"route frozen · {matchedIdx.Count} placed on plan" : "re-planning live") + $" · last re-plan: {_expPlanReason}",
            !spend ? "rerolls: off, not spending Liquid Verisium" : rerollLabel + $" · ↻ when best < {_priceBook.Format(rerollMaxEx)} ({(aggressive ? cfg.RerollAggressiveCostMultiple : cfg.RerollCostMultiple):0.#}× Liquid Verisium {_priceBook.Format(verisiumEx)}"
                + (verisiumLive > 0 ? "" : " fallback") + $"), no rune ≥{ExpeditionPlanner.TierLabel(cfg.RerollKeepTier)}, ≥{cfg.RerollMinHoles} holes",
            "chest legend: ◆ gold = rare Currency · orange = Unique · violet = Runes · green = Maps · beige = Currency · grey = other",
        };
        if (chestPlanned.Count > 0) lines.Add("chests in plan: " + Summ(chestPlanned));
        if (chestDone.Count > 0) lines.Add("chests already covered: " + Summ(chestDone));
        if (chestMissed.Count > 0) lines.Add("chests missed: " + Summ(chestMissed));
        foreach (var v in ordered) lines.Add(v.Tag + "  |  " + string.Join(" · ", v.Details));
        if (plan.Dropped.Count > 0) lines.Add($"{plan.Dropped.Count} remnant(s) over budget");
        if (plan.Unreachable.Count > 0) lines.Add($"{plan.Unreachable.Count} remnant(s) unreachable (terrain)");
        if (plan.DuplicateProps.Count > 0)
            lines.Add("repeated propagation (!dup): " + string.Join(", ", plan.DuplicateProps.Select(d => RuneNm(d.Rune)).Distinct()));

        _expPlanRender = new ExpPlanRender(areaHash, new ExpeditionPlanView(phase, det, startPos, steps, remViews, chests, radius,
            header, actions, lines, cfg.ShowPanel, cfg.PanelFullList, cfg.ShowChests, cfg.ShowOnGround,
            Math.Clamp(cfg.NextCircles, 0, 5), cfg.DetailMaxDist, grand) { Way = steps.Count > 0 ? ExpeditionFuse.Path(startPos, steps[0].Grid, walk) : [] });
    }

    /// <summary>One map-mod UI scan's texts (see <see cref="Poe2Live.ScanExpeditionUi"/>): "% increased/reduced Explosive
    /// Placement Range / Radius" (summed) and "Remnants have at least N Rune slots" (→ aggressive reroll mode). Committed
    /// only from a scan that found any expedition text (so repeated scans can't double-count); logged ONCE per area as
    /// "[expedition] map mods: …" — the overlay has no mod-id read path for area mods, so the texts are what to confirm.</summary>
    private void ExpParseMapMods(IReadOnlyList<string> rawTexts)
    {
        _expModScans++;
        var texts = rawTexts.Select(raw => System.Text.RegularExpressions.Regex.Replace(raw, @"\[[^\]|]*\|([^\]]*)\]", "$1"))   // "[A|B]" → "B"
                            .Where(t => t.Any(char.IsDigit))   // a mod always has a number: the quest "The Grand Expedition" is not one
                            .Distinct().ToList();
        if (texts.Count == 0)
        {
            if (_expModScans >= 4) Console.WriteLine("[expedition] map mods: (no expedition mod text visible in 4 scans)");
            return;
        }
        float rangePct = 0f, radiusPct = 0f; var slots = 0;
        foreach (var t in texts)
        {
            var mm = ExpModRx.Match(t);
            if (mm.Success && float.TryParse(mm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct))
            {
                if (mm.Groups[2].Value.Equals("reduced", StringComparison.OrdinalIgnoreCase)) pct = -pct;
                if (mm.Groups[3].Value.StartsWith("Placement", StringComparison.OrdinalIgnoreCase)) rangePct += pct; else radiusPct += pct;
            }
            var rs = ExpRuneSlotRx.Match(t);
            if (rs.Success && int.TryParse(rs.Groups[1].Value, out var n)) slots = Math.Max(slots, n);
            else if (t.Contains("Remnant", StringComparison.OrdinalIgnoreCase) && t.Contains("Rune", StringComparison.OrdinalIgnoreCase)
                     && t.Contains("slot", StringComparison.OrdinalIgnoreCase)
                     && System.Text.RegularExpressions.Regex.Match(t, @"\d+") is { Success: true } d && int.TryParse(d.Value, out var n2))
                slots = Math.Max(slots, n2);   // looser fallback for an unexpected wording
        }
        _expModRangePct = rangePct; _expModRadiusPct = radiusPct; _expMinRuneSlots = slots; _expModsSeen = true;
        Console.WriteLine($"[expedition] map mods: {string.Join(" | ", texts)}");
        Console.WriteLine($"[expedition] map mods parsed: range {rangePct:+0;-0;0}%, radius {radiusPct:+0;-0;0}%, remnant min rune slots {(slots > 0 ? slots.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—")} → rerolls {(slots >= 5 ? "agressivo" : "conservador")}");
    }

    private void ExpMarkDetonated(string why)
    {
        if (_expDetonated) return;
        _expDetonated = true;
        Console.WriteLine($"[expedition] detonated ({why}) — planner hidden for this area" + (_settings.ExpeditionPlanner.HideAfterDetonation ? "" : " (hiding disabled)"));
    }

    /// <summary>A remnant as the planner view needs it: current recipe reward (+ex), the best priced reward of its offered set
    /// (<see cref="RuneMonolithCatalog.Offers"/>, level-gated — the same set + pricing v1's monolith markers use), the
    /// propagated runes + tiers, its planner value and the decision. Decision rules (thresholds in <see cref="ExpeditionPlannerSettings"/>):
    /// <list type="bullet">
    /// <item>Fixed (rerolled by Liquid Verisium, RuneStation +0x5C) → ✔ Ok: it can't be chosen or rerolled again.</item>
    /// <item>↻ Reroll CANDIDATE (expected-value rule — the soft per-map cap, cheapest-in-plan first, is applied by the
    /// caller): not fixed AND best priced offer &lt; <paramref name="rerollMaxEx"/> = RerollCostMultiple (2) × the Liquid
    /// Verisium price (live poe.ninja, else FallbackVerisiumEx ≈ 20 ex → 40 ex) AND no anchor / current-recipe / propagated
    /// rune of tier ≥ RerollKeepTier (S/SS worth keeping) AND holes ≥ RerollMinHoles (5 — a guideline: fewer holes = a
    /// smaller reward pool, so the reroll EV is lower; configurable). Rationale: a reroll stakes V (reward thrown away) + C
    /// (Verisium); with V &lt; 2C it pays off whenever an average rerolled reward is worth ≥ 3C (≈ 60 ex), which a 5+ hole
    /// remnant comfortably clears. On a map with the "Remnants have at least N Rune slots" mod (Fubgun: reroll
    /// aggressively) the multiple is RerollAggressiveCostMultiple (8 → ≈ 160 ex). Unpriced reward → never suggested.</item>
    /// <item>⚠ Change: the best offer isn't the current recipe and is worth &gt; current × (1 + ChangeMinGainPct/100) and
    /// at least <see cref="ExpChangeMinGainEx"/> more.</item>
    /// <item>else ✔ Ok. (The view turns any remnant outside the plan into grey Ignore.)</item>
    /// </list>
    /// "Best" is by price only — it ignores which rune the alternative recipe would propagate.</summary>
    private ExpRem ExpReadRemnant(Poe2Live.EntityDot e, Poe2Live.MonolithState m, int areaLevel, ExpeditionPlannerSettings cfg, double rerollMaxEx)
    {
        var cat = _monoCatalog;
        string curName = ""; var curCount = 0; double curEx = 0; RuneMonolithCatalog.Offer? curOffer = null;
        if (cat.TryRecipe(m.RecipeId, out var offer, out _))
        {
            curOffer = offer;
            curName = offer.Name.Length > 0 ? offer.Name : offer.Description;
            curCount = m.RecipeRewardCount > 0 ? m.RecipeRewardCount : offer.Count;
            curEx = ExpPrice(offer.Name, curCount, offer.IsGemLevel20);
        }
        else if (m.RecipeId.Length > 0) curName = m.RecipeId;

        // offered set — cached per remnant + anchor/holes/level (a reroll can change the anchor)
        var key = HashCode.Combine(m.AnchorIdx, m.AnchorPos, m.HoleCount, m.IsUnique, areaLevel);
        if (!_expOffers.TryGetValue(e.Id, out var oc) || oc.Key != key)
            _expOffers[e.Id] = oc = (key, cat.IsLoaded ? cat.Offers(m.AnchorIdx, m.AnchorPos, m.HoleCount, m.IsUnique, areaLevel) : new List<RuneMonolithCatalog.Offer>());
        string bestName = ""; var bestCount = 0; double bestEx = 0; var bestIsCur = false;
        foreach (var o in oc.Offers)
        {
            if (o.Name.Length == 0) continue;
            var ex = ExpPrice(o.Name, o.Count, o.IsGemLevel20);
            if (ex <= bestEx) continue;
            bestEx = ex; bestName = o.Name; bestCount = o.Count;
            bestIsCur = curOffer is { } c && c.Name == o.Name && c.Runes == o.Runes;
        }
        if (curEx >= bestEx && curName.Length > 0) { bestEx = curEx; bestName = curName; bestCount = curCount; bestIsCur = true; }

        var prop = m.PropagatedRunes();
        var propTiers = prop.Select(i => i >= 0 ? ExpeditionPlanner.RuneTier(cat.RuneName(i)) : 0).ToList();
        var maxTier = propTiers.Count > 0 ? propTiers.Max() : 0;
        if (m.RecipeRunes is { } rr) foreach (var i in rr) if (i >= 0) maxTier = Math.Max(maxTier, ExpeditionPlanner.RuneTier(cat.RuneName(i)));
        if (!m.IsUnique && m.AnchorIdx >= 0) maxTier = Math.Max(maxTier, ExpeditionPlanner.RuneTier(cat.RuneName(m.AnchorIdx)));

        var rerollCand = !m.Fixed && bestEx > 0 && m.HoleCount >= cfg.RerollMinHoles && maxTier < cfg.RerollKeepTier && bestEx < rerollMaxEx;
        ExpeditionDecision d;
        if (m.Fixed) d = ExpeditionDecision.Ok;
        else if (!bestIsCur && bestEx - curEx >= ExpChangeMinGainEx && bestEx > curEx * (1.0 + cfg.ChangeMinGainPct / 100.0)) d = ExpeditionDecision.Change;
        else d = ExpeditionDecision.Ok;
        var valueEx = m.Fixed ? curEx : bestEx;   // a fixed remnant's reward is locked; otherwise the user can pick the best
        return new ExpRem(e, m, prop, propTiers, curName, curCount, curEx, bestName, bestCount, bestEx, bestIsCur, d, valueEx, rerollCand);
    }

    /// <summary>Full-stack value in Exalted of an offered reward (poe.ninja; level-20 gems via the trade pricer only when the
    /// monolith feature already prices them, so the planner never starts trade lookups of its own). 0 = unpriced.</summary>
    private double ExpPrice(string name, int count, bool gem20)
    {
        if (name.Length == 0) return 0;
        var n = Math.Max(1, count);
        if (_priceBook.IsLoaded && _priceBook.TryByName(name) is { Exalted: > 0.0 } pr) return pr.Exalted * n;
        var mono = _settings.Monoliths;
        if (gem20 && mono.Enabled && mono.TradeGemPrices && _tradeGems.TryGet(name, out _) is { Found: true } t) return t.Exalted * n;
        return 0;
    }

    /// <summary>Short reward label for a map tag: "Divine Orb" ×2 → "Divine x2", "Orb of Annulment" → "Annulment".</summary>
    private static string ExpShort(string name, int count)
    {
        if (name.Length == 0) return "?";
        var s = name.StartsWith("Orb of ", StringComparison.Ordinal) ? name[7..]
              : name.EndsWith(" Orb", StringComparison.Ordinal) ? name[..^4] : name;
        if (s.Length > 20) s = s[..19] + "…";
        return count > 1 ? $"{s} x{count}" : s;
    }

    private static string ExpFull(string name, int count) => name.Length == 0 ? "?" : count > 1 ? $"{count}x {name}" : name;

    private static string ExpKindName(ExpeditionTargetKind k) => k switch
    {
        ExpeditionTargetKind.CurrencyRare => "Rare Currency",
        ExpeditionTargetKind.Unique => "Unique",
        ExpeditionTargetKind.Maps => "Maps",
        ExpeditionTargetKind.Runes => "Runes",
        ExpeditionTargetKind.Currency => "Currency",
        ExpeditionTargetKind.Relic => "Relic",
        _ => "Chest",
    };
}
