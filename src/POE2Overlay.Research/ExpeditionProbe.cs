using System.Text;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;

namespace POE2Overlay.Research;

/// <summary>
/// <c>--expedition-probe [--depth N]</c> — READ-ONLY (ReadProcessMemory only) Grand-Expedition remnant research.
/// For every <c>Expedition2Encounter</c> remnant: resolves its RuneStation (device → StateMachine listener vec →
/// station = *(node) − ListenerSub), prints the known fields (anchor rune, hole count, anchor pos, the +0x40
/// propagate StdVector&lt;int&gt;), a hex/int dump of station+0x00..0x120 with 1-hop pointer targets decoded
/// (Expedition2Runes row / BaseItemTypes row / UTF-16 / StdVector of rows), then a bounded recursive scan
/// (station + every component of the device) for ANY qword that points at an Expedition2Runes row or a
/// BaseItemTypes row — the hunt for the filled/fixed runes and fixed reward after a Liquid Verisium reroll.
/// For every <c>RuneEncounterController</c> / <c>ExpeditionRelic</c>: ObjectMagicProperties mod ids + Stats.
/// Program.cs helpers are injected through <see cref="Hooks"/> (same pattern as <see cref="SagaSnap"/>).
/// </summary>
internal static class ExpeditionProbe
{
    internal static class Hooks
    {
        public static Func<MemoryReader, nint, IEnumerable<(uint id, nint ent, string meta)>> WalkEntities = null!;
        public static Func<MemoryReader, nint, string, nint> ResolveComponent = null!;
        public static Func<MemoryReader, nint, List<(string name, nint addr)>> Components = null!;
        public static Func<MemoryReader, nint, System.Numerics.Vector2> EntityGrid = null!;
    }

    private const string EncounterMeta = "Metadata/MiscellaneousObjects/Expedition2/Expedition2Encounter";

    private static MemoryReader _r = null!;
    private static bool _brief;
    private static readonly Dictionary<nint, string> _runeRows = new();   // row addr → rune name
    private static readonly Dictionary<nint, string> _rowCache = new();   // ptr → decoded label ("" = nothing)

    public static int Run(ProcessHandle process, MemoryReader reader, int depth, bool brief = false)
    {
        _brief = brief;
        _r = reader;
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, reader, pat).Distinct())
                if (new Poe2Live(reader, s).TryResolve(out _, out _, out _)) { slot = s; break; }
        if (slot == 0) { Console.Error.WriteLine("Could not lock GameState slot (in game?)."); return 1; }
        var live = new Poe2Live(reader, slot);
        if (!live.TryResolve(out var igs, out var ai, out _)) { Console.Error.WriteLine("Could not resolve area."); return 1; }
        reader.TryReadStruct<byte>(ai + Poe2.AreaInstance.CurrentAreaLevel, out var areaLevel);
        var cat = RuneMonolithCatalog.Instance;

        var ents = Hooks.WalkEntities(reader, ai).ToList();
        var encounters = ents.Where(e => e.meta.StartsWith(EncounterMeta, StringComparison.Ordinal)).OrderBy(e => e.id).ToList();
        var controllers = ents.Where(e => e.meta.Contains("RuneEncounterController", StringComparison.Ordinal)
                                       || e.meta.Contains("ExpeditionRelic", StringComparison.Ordinal)).OrderBy(e => e.id).ToList();
        Console.WriteLine($"EXPEDITION-PROBE area level {areaLevel}: {encounters.Count} Expedition2Encounter, {controllers.Count} controller/relic entities");

        // Pass 1: resolve stations + seed the Expedition2Runes row table from the anchor rows.
        var stations = new List<(uint id, nint ent, nint st)>();
        foreach (var (id, ent, _) in encounters)
        {
            var st = FindStation(ent);
            stations.Add((id, ent, st));
            if (st == 0) continue;
            var row = P(st + Poe2.RuneStation.AnchorRef);
            var nm = RowName(row);
            var idx = cat.RuneIndex(nm);
            if (row == 0 || idx < 0 || _runeRows.Count > 0) continue;
            var b = row - idx * Poe2.RuneStation.RuneStride;
            for (var k = 0; k < Poe2.RuneStation.RuneCount; k++)
            {
                var rr = b + k * Poe2.RuneStation.RuneStride;
                var n2 = RowName(rr);
                if (cat.RuneIndex(n2) >= 0) _runeRows[rr] = n2;
            }
            Console.WriteLine($"Expedition2Runes table base 0x{b:X} (stride 0x{Poe2.RuneStation.RuneStride:X}): {_runeRows.Count}/{Poe2.RuneStation.RuneCount} rows named");
        }

        foreach (var (id, ent, st) in stations)
        {
            var g = Hooks.EntityGrid(reader, ent);
            Console.WriteLine($"\n================ Expedition2Encounter id={id} ent=0x{ent:X} grid=({g.X:F0},{g.Y:F0})");
            Console.WriteLine("  comps: " + string.Join(", ", Hooks.Components(reader, ent).Select(c => $"{c.name}@0x{c.addr:X}")));
            if (st == 0) { Console.WriteLine("  (RuneStation not resolved)"); continue; }
            var anchor = RowName(P(st + Poe2.RuneStation.AnchorRef));
            reader.TryReadStruct<int>(st + Poe2.RuneStation.HoleCount, out var holes);
            reader.TryReadStruct<int>(st + Poe2.RuneStation.AnchorPos, out var apos);
            var prop = ReadIntVec(st + 0x40);
            Console.WriteLine($"  station=0x{st:X} holes={holes} anchor={(anchor == "" ? "-" : anchor)}@{apos} (slot {apos + 1})  " +
                              $"propagate(+0x40)=[{string.Join(",", prop)}] (slots {string.Join(",", prop.Select(p => p + 1))})");
            // +0x58 int (=2 seen everywhere), +0x5C..+0x5F flag bytes, +0x60 → Expedition2Recipes row (UNALIGNED).
            var fl = new byte[4]; reader.TryReadBytes(st + 0x5C, fl);
            reader.TryReadStruct<int>(st + 0x58, out var f58);
            var recRow = P(st + 0x60);
            var recId = RowName(recRow);
            Console.WriteLine($"  +0x58={f58} flags(+0x5C..5F)=[{string.Join(",", fl)}]  recipe(+0x60)={recId}  {DescribeRecipe(recId)}");
            // What the overlay's Core reader (Poe2Live.ReadMonolith) now returns for this remnant.
            var m = live.ReadMonolith(ent);
            var pr = m.PropagatedRunes();
            Console.WriteLine($"  ReadMonolith: resolved={m.Resolved} holes={m.HoleCount} anchor={(m.AnchorIdx >= 0 ? cat.RuneName(m.AnchorIdx) : "-")}@{m.AnchorPos} " +
                              $"recipe={m.RecipeId} [{string.Join("·", (m.RecipeRunes ?? Array.Empty<int>()).Select(cat.RuneName))}] x{m.RecipeRewardCount} " +
                              $"{(m.Fixed ? "FIXED" : "choosable")} propagate=[{string.Join(",", m.Propagate ?? Array.Empty<int>())}] → " +
                              $"{string.Join(",", pr.Select(i => i >= 0 ? $"{cat.RuneName(i)}({ExpeditionPlanner.TierLabel(ExpeditionPlanner.RuneTier(cat.RuneName(i)))})" : "?"))} collected={m.Collected}");
            if (_brief) continue;
            DumpRecipeRow(recRow);
            DumpStruct(st, 0x120, "  st");
            Console.WriteLine($"  -- recursive rune/item-row reference scan (depth {depth}) --");
            var seen = new HashSet<nint>();
            ScanRefs(st, 0x200, depth, "st", seen);
            foreach (var (name, addr) in Hooks.Components(reader, ent))
                if (addr != 0) ScanRefs(addr, 0x300, depth, name, seen);
        }

        RunPlan(reader, live, ents, stations, igs);
        if (_brief) return 0;

        foreach (var (id, ent, meta) in controllers)
        {
            var g = Hooks.EntityGrid(reader, ent);
            Console.WriteLine($"\n================ id={id} ent=0x{ent:X} grid=({g.X:F0},{g.Y:F0}) {meta}");
            var comps = Hooks.Components(reader, ent);
            Console.WriteLine("  comps: " + string.Join(", ", comps.Select(c => $"{c.name}@0x{c.addr:X}")));
            var omp = Hooks.ResolveComponent(reader, ent, "ObjectMagicProperties");
            if (omp != 0)
            {
                reader.TryReadStruct<int>(omp + Poe2.ObjectMagicProperties.Rarity, out var rar);
                Console.WriteLine($"  OMP rarity={rar} mods(+0x{Poe2.ObjectMagicProperties.Mods:X}): {string.Join(" | ", ReadOmpMods(omp, Poe2.ObjectMagicProperties.Mods))}");
                Console.WriteLine($"  OMP placeholder(+0x150): {string.Join(" | ", ReadOmpMods(omp, 0x150))}");
            }
            var stats = Hooks.ResolveComponent(reader, ent, "Stats");
            if (stats != 0) DumpStatsVecs(stats);
            Console.WriteLine($"  -- rune/item-row reference scan (depth {depth}) --");
            var seen = new HashSet<nint>();
            foreach (var (name, addr) in comps)
                if (addr != 0) ScanRefs(addr, 0x300, depth, name, seen);
        }
        return 0;
    }

    /// <summary>Feed the live area into <see cref="ExpeditionPlanner"/> exactly like the overlay does (detonator, placed
    /// explosives in entity-id order, remnants with propagated runes, markers + relics in the current bubble, HUD count)
    /// and print the plan — validates the planner inputs + the HUD/map-mod reads without opening the overlay.</summary>
    private static void RunPlan(MemoryReader reader, Poe2Live live, List<(uint id, nint ent, string meta)> ents,
                                List<(uint id, nint ent, nint st)> stations, nint igs)
    {
        var cat = RuneMonolithCatalog.Instance;
        Console.WriteLine("\n================ PLANNER INPUTS");
        var det = ents.Where(e => e.meta.Contains("Expedition/ExpeditionDetonator", StringComparison.Ordinal)).ToList();
        var expl = ents.Where(e => e.meta.Contains("Expedition/ExpeditionExplosive", StringComparison.Ordinal)
                                && !e.meta.Contains("Fuse", StringComparison.Ordinal)).OrderBy(e => e.id).ToList();
        var markers = ents.Where(e => e.meta.Contains("Expedition/ExpeditionMarker", StringComparison.Ordinal)).ToList();
        var relics = ents.Where(e => e.meta.Contains("Expedition/ExpeditionRelic", StringComparison.Ordinal)).ToList();
        if (det.Count == 0) { Console.WriteLine("  no ExpeditionDetonator in range → planner idle"); return; }
        var dpos = Hooks.EntityGrid(reader, det[0].ent);
        Console.WriteLine($"  detonator id={det[0].id} grid=({dpos.X:F0},{dpos.Y:F0})");
        var placed = new List<System.Numerics.Vector2>();
        foreach (var e in expl)
        {
            var g = Hooks.EntityGrid(reader, e.ent); placed.Add(g);
            Console.WriteLine($"  explosive id={e.id} grid=({g.X:F0},{g.Y:F0}) step={(placed.Count > 1 ? System.Numerics.Vector2.Distance(placed[^2], g) : System.Numerics.Vector2.Distance(dpos, g)):F1}");
        }
        Console.WriteLine($"  markers={markers.Count} relics={relics.Count}");

        var scan = live.ScanExpeditionUi(igs, wantTexts: true);
        var left = live.ReadExpeditionExplosivesLeft(scan.HudElement);
        Console.WriteLine($"  HUD element=0x{scan.HudElement:X} explosivesLeft={left}");
        foreach (var t in scan.ExplosiveTexts) Console.WriteLine($"  map-mod text: {t}");

        var rem = new List<ExpeditionPlanner.Remnant>();
        foreach (var (id, ent, st) in stations)
        {
            if (st == 0) continue;
            var m = live.ReadMonolith(ent);
            if (!m.Resolved || m.Collected) continue;
            var pr = m.PropagatedRunes();
            rem.Add(new ExpeditionPlanner.Remnant(id, Hooks.EntityGrid(reader, ent), pr,
                pr.Select(i => i >= 0 ? ExpeditionPlanner.RuneTier(cat.RuneName(i)) : 0).ToList(), m.HoleCount));
        }
        // chest markers by MinimapIcons.dat id (MinimapIcon +0x20 → row → UTF-16), weighted like the overlay's defaults
        static float ChestWeight(string icon) => icon switch
        {
            "RewardChestCurrencyRare" => 10f, "RewardChestUnique" => 6f, "RewardChestRunes" => 4f, "RewardChestMaps" => 4f,
            "RewardChestCurrency" => 2f, _ when icon.StartsWith("RewardChest", StringComparison.Ordinal) => 1.5f, _ => 1f,
        };
        var icons = markers.Select(e => live.ReadMinimapIconId(e.ent)).ToList();
        foreach (var g in icons.Where(i => i.Length > 0).GroupBy(i => i)) Console.WriteLine($"  chest icon {g.Key} x{g.Count()}");
        var targets = markers.Select((e, i) => new ExpeditionPlanner.Target(e.id, Hooks.EntityGrid(reader, e.ent), ChestWeight(icons[i])))
            .Concat(relics.Select(e => new ExpeditionPlanner.Target(e.id, Hooks.EntityGrid(reader, e.ent), 2f))).ToList();
        var budget = left >= 0 ? left : Math.Max(0, 15 - placed.Count);
        float range = 107f * 1.44f, radius = 33f;   // this test map: +44% placement range
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var plan = ExpeditionPlanner.Compute(new ExpeditionPlanner.Input(dpos, placed, rem, targets, budget, range, radius));
        sw.Stop();
        Console.WriteLine($"================ PLAN (range {range:F0}, radius {radius:F0}, budget {budget}) in {sw.Elapsed.TotalMilliseconds:F1} ms");
        Console.WriteLine($"  start=({plan.Start.X:F0},{plan.Start.Y:F0}) used={plan.Used} left={plan.Left} targets +{plan.TargetsCovered} (already {plan.TargetsAlready}) / {plan.TargetsTotal}");
        Console.WriteLine($"  already covered: [{string.Join(",", plan.AlreadyCovered)}]  order: [{string.Join(",", plan.Order)}]  dropped: [{string.Join(",", plan.Dropped)}]");
        Console.WriteLine($"  weighted value +{plan.WeightCovered:F1}  improve moves {plan.ImproveMoves}  (no terrain in the probe)");
        foreach (var (id, ru) in plan.DuplicateProps) Console.WriteLine($"  ⚠ duplicate propagation: #{id} repeats {cat.RuneName(ru)}");
        var prev = plan.Start;
        foreach (var s in plan.Steps)
        {
            Console.WriteLine($"  #{s.Number} ({s.Pos.X:F0},{s.Pos.Y:F0}) step={System.Numerics.Vector2.Distance(prev, s.Pos):F1} targets={s.Targets} remnants=[{string.Join(",", s.Remnants)}]");
            prev = s.Pos;
        }
    }

    // ── station resolve (mirrors Poe2Live.ReadMonolith) ─────────────────────────────────────────
    private static nint FindStation(nint device)
    {
        var sm = Hooks.ResolveComponent(_r, device, "StateMachine");
        if (sm == 0) return 0;
        var first = P(sm + Poe2.StateMachine.ListenerVec);
        var last = P(sm + Poe2.StateMachine.ListenerVec + 8);
        var n = ((long)last - first) / 8;
        if (first == 0 || n is <= 0 or > 256) return 0;
        for (long i = 0; i < n; i++)
        {
            var node = P(first + (nint)(i * 8));
            var sub = node == 0 ? 0 : P(node);
            if (sub == 0) continue;
            var cand = sub - Poe2.RuneStation.ListenerSub;
            if (P(cand + Poe2.RuneStation.Owner) == device) return cand;
        }
        return 0;
    }

    // ── decoding helpers ─────────────────────────────────────────────────────────────────────────
    private static nint P(nint a)
    {
        if (!_r.TryReadStruct<nint>(a, out var p)) return 0;
        var u = (ulong)p;
        return u < 0x10000 || u > 0x7FFFFFFFFFFF ? 0 : p;
    }

    private static string RowName(nint row)
    {
        if (row == 0) return "";
        var np = P(row);
        if (np == 0) return "";
        try { return _r.ReadStringUtf16(np, 32); } catch { return ""; }
    }

    private static string Utf16At(nint a, int max = 80)
    {
        try
        {
            var s = _r.ReadStringUtf16(a, max);
            return s.Length >= 3 && s.All(c => c >= 0x20 && c < 0x7F) ? s : "";
        }
        catch { return ""; }
    }

    /// <summary>Label a pointer target: Expedition2Runes row, BaseItemTypes-ish row (+0 → "Metadata/..."),
    /// a row whose first qword → printable UTF-16, or a raw UTF-16 string. "" when nothing recognisable.</summary>
    private static string Label(nint p)
    {
        if (p == 0) return "";
        if (_rowCache.TryGetValue(p, out var c)) return c;
        string lab = "";
        if (_runeRows.TryGetValue(p, out var rn)) lab = $"RUNE[{RuneMonolithCatalog.Instance.RuneIndex(rn)}] {rn}";
        else
        {
            var s0 = Utf16At(P(p), 120);
            if (s0.Length > 0)
            {
                if (RuneMonolithCatalog.Instance.RuneIndex(s0) >= 0) lab = $"RUNE-ROW? {s0}";
                else if (s0.StartsWith("Metadata/", StringComparison.Ordinal))
                {
                    var disp = Utf16At(P(p + 0x20), 80);
                    lab = $"ROW→\"{s0}\"" + (disp.Length > 0 ? $" name=\"{disp}\"" : "");
                }
                else lab = $"ROW→\"{s0}\"";
            }
            else
            {
                var s = Utf16At(p, 80);
                if (s.Length > 0) lab = $"str \"{s}\"";
            }
        }
        _rowCache[p] = lab;
        return lab;
    }

    private static List<int> ReadIntVec(nint a)
    {
        var res = new List<int>();
        var f = P(a); var l = P(a + 8);
        var span = (long)l - f;
        if (f == 0 || span <= 0 || span % 4 != 0 || span > 0x100) return res;
        for (long i = 0; i < span / 4; i++)
            if (_r.TryReadStruct<int>(f + (nint)(i * 4), out var v)) res.Add(v);
        return res;
    }

    private static void DumpStruct(nint baseAddr, int len, string tag)
    {
        var buf = new byte[len];
        if (_r.TryReadBytes(baseAddr, buf) < len) { Console.WriteLine($"{tag}: read failed"); return; }
        for (var off = 0; off < len; off += 8)
        {
            var q = BitConverter.ToInt64(buf, off);
            var i0 = BitConverter.ToInt32(buf, off); var i1 = BitConverter.ToInt32(buf, off + 4);
            var f0 = BitConverter.ToSingle(buf, off); var f1 = BitConverter.ToSingle(buf, off + 4);
            var line = new StringBuilder($"{tag}+0x{off:X3}  {q:X16}  i=({i0},{i1})");
            if (Math.Abs(f0) is > 0.001f and < 1e6f || Math.Abs(f1) is > 0.001f and < 1e6f) line.Append($" f=({f0:G5},{f1:G5})");
            var u = (ulong)q;
            if (u >= 0x10000 && u <= 0x7FFFFFFFFFFF)
            {
                var p = (nint)q;
                var lab = Label(p);
                if (lab.Length > 0) line.Append($"  → {lab}");
                // StdVector {first,last} starting here?
                if (off + 16 <= len)
                {
                    var l2 = (nint)BitConverter.ToInt64(buf, off + 8);
                    var span = (long)l2 - (long)p;
                    if (span > 0 && span <= 0x400)
                    {
                        line.Append($"  vec?[{span}B]");
                        if (span % 8 == 0)
                        {
                            var labs = new List<string>();
                            for (long k = 0; k < Math.Min(span / 8, 16); k++)
                            {
                                var e = P(p + (nint)(k * 8));
                                var el = Label(e);
                                labs.Add(el.Length > 0 ? el : $"0x{e:X}");
                            }
                            line.Append(" q:{" + string.Join(" | ", labs) + "}");
                        }
                        if (span % 4 == 0 && span <= 0x40)
                        {
                            var ints = new List<int>();
                            for (long k = 0; k < span / 4; k++) if (_r.TryReadStruct<int>(p + (nint)(k * 4), out var iv)) ints.Add(iv);
                            line.Append(" i:{" + string.Join(",", ints) + "}");
                        }
                    }
                }
                // 1-hop: what's inside the target (first 0x40 as ints + recognised rows)
                if (lab.Length == 0)
                {
                    var tb = new byte[0x40];
                    if (_r.TryReadBytes(p, tb) == tb.Length)
                    {
                        var inner = new List<string>();
                        for (var k = 0; k < 0x40; k += 8)
                        {
                            var iq = (nint)BitConverter.ToInt64(tb, k);
                            var il = Label(iq);
                            if (il.Length > 0) inner.Add($"+{k:X}:{il}");
                        }
                        line.Append($"  [tgt i32: {string.Join(",", Enumerable.Range(0, 8).Select(k => BitConverter.ToInt32(tb, k * 4)))}]");
                        if (inner.Count > 0) line.Append(" {" + string.Join(" ; ", inner) + "}");
                    }
                }
            }
            Console.WriteLine(line.ToString());
        }
    }

    /// <summary>Bounded recursive scan: report every qword (8-aligned) under <paramref name="a"/> that points to
    /// an Expedition2Runes row or a "Metadata/" row; follow other pointers up to <paramref name="depth"/> hops.</summary>
    private static void ScanRefs(nint a, int len, int depth, string path, HashSet<nint> seen)
    {
        if (a == 0 || !seen.Add(a) || seen.Count > 6000) return;
        var buf = new byte[len];
        var got = _r.TryReadBytes(a, buf);
        if (got < 8) return;
        var rows = new List<(int off, nint p)>();
        for (var off = 0; off + 8 <= got; off += 8)
        {
            var p = (nint)BitConverter.ToInt64(buf, off);
            var u = (ulong)p;
            if (u < 0x10000 || u > 0x7FFFFFFFFFFF) continue;
            var lab = Label(p);
            if (lab.StartsWith("RUNE", StringComparison.Ordinal) || lab.StartsWith("ROW→\"Metadata/", StringComparison.Ordinal))
                Console.WriteLine($"    {path}+0x{off:X}  (0x{a + off:X}) → 0x{p:X} {lab}");
            else if (depth > 0 && lab.Length == 0) rows.Add((off, p));
        }
        if (depth > 0)
            foreach (var (off, p) in rows) ScanRefs(p, 0x100, depth - 1, $"{path}+0x{off:X}>", seen);
    }

    // ── Expedition2Recipes decode (offline catalog by recipe id + raw row bytes) ─────────────────
    private static Dictionary<string, System.Text.Json.JsonElement>? _recipesById;

    private static string DescribeRecipe(string id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        if (_recipesById is null)
        {
            _recipesById = new();
            try
            {
                var asm = typeof(RuneMonolithCatalog).Assembly;
                var rn = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains("expedition2_recipes", StringComparison.Ordinal));
                using var s = rn is null ? null : asm.GetManifestResourceStream(rn);
                if (s is not null)
                {
                    var doc = System.Text.Json.JsonDocument.Parse(s);
                    foreach (var r in doc.RootElement.GetProperty("recipes").EnumerateArray())
                        if (r.TryGetProperty("id", out var ide) && ide.GetString() is { } k) _recipesById[k] = r.Clone();
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"recipe json: {ex.Message}"); }
        }
        if (!_recipesById.TryGetValue(id, out var rec)) return "(not in catalog)";
        var runes = string.Join(" · ", rec.GetProperty("runes").EnumerateArray().Select(x => x.GetString()));
        var name = rec.TryGetProperty("reward", out var rw) && rw.ValueKind == System.Text.Json.JsonValueKind.Object
            ? rw.GetProperty("name").GetString() : "";
        var desc = rec.TryGetProperty("description", out var de) ? de.GetString() : "";
        return $"→ catalog row {rec.GetProperty("row").GetInt32()}: [{runes}] = {rec.GetProperty("rewardCount").GetInt32()}x {(string.IsNullOrEmpty(name) ? desc : name)}";
    }

    /// <summary>Raw Expedition2Recipes row: print the bytes and any byte-offset qword that is a rune row or a
    /// (count, ptr) foreign-key list of rune rows (dat rows are packed → unaligned fields).</summary>
    private static void DumpRecipeRow(nint row)
    {
        if (row == 0) return;
        var buf = new byte[0x80];
        if (_r.TryReadBytes(row, buf) < buf.Length) return;
        Console.WriteLine($"  recipe row 0x{row:X}: {Convert.ToHexString(buf, 0, 0x50)}");
        for (var k = 0; k + 16 <= buf.Length; k++)
        {
            var q = (nint)BitConverter.ToInt64(buf, k);
            if (_runeRows.TryGetValue(q, out var rn)) { Console.WriteLine($"    row+0x{k:X}: RUNE {rn}"); continue; }
            // dat list = { long count; ptr data }
            var cnt = BitConverter.ToInt64(buf, k);
            var dp = (nint)BitConverter.ToInt64(buf, k + 8);
            if (cnt is >= 1 and <= 8 && (ulong)dp is > 0x10000 and < 0x7FFFFFFFFFFF)
            {
                var names = new List<string>();
                for (var j = 0; j < cnt; j++)
                {
                    // try 16-byte foreign keys (row ptr, file ptr) and 8-byte ones
                    var e16 = P(dp + j * 16); var e8 = P(dp + j * 8);
                    if (_runeRows.TryGetValue(e16, out var a)) names.Add(a + "/16");
                    else if (_runeRows.TryGetValue(e8, out var b)) names.Add(b + "/8");
                }
                if (names.Count > 0) Console.WriteLine($"    row+0x{k:X}: list[{cnt}] → {string.Join(" · ", names)}");
                else if (cnt <= 8)
                {
                    var ints = new List<int>();
                    for (var j = 0; j < cnt; j++) if (_r.TryReadStruct<int>(dp + j * 4, out var iv)) ints.Add(iv);
                    if (ints.Count == cnt && ints.All(x => x is >= 0 and < 34) && cnt >= 3)
                        Console.WriteLine($"    row+0x{k:X}: int list[{cnt}] {{{string.Join(",", ints)}}} = {string.Join(" · ", ints.Select(RuneMonolithCatalog.Instance.RuneName))}");
                }
            }
        }
    }

    private static List<string> ReadOmpMods(nint omp, int vecOff)
    {
        var res = new List<string>();
        var f = P(omp + vecOff); var l = P(omp + vecOff + 8);
        var span = (long)l - f;
        // 1.0: the OMP mod vector is a ModArrayStruct vector (stride 0x40, Mods.dat row at +0x28, values
        // StdVector<int> at +0x00) like item Mods — the old 0x20/+0x8 reading yields "? | id | ? | id".
        var stride = span % 0x40 == 0 ? 0x40 : Poe2.ObjectMagicProperties.ModElemStride;
        var recOff = stride == 0x40 ? 0x28 : Poe2.ObjectMagicProperties.ModRecordPtr;
        if (f == 0 || span <= 0 || span % stride != 0 || span > 0x2000) return res;
        for (long i = 0; i < span / stride; i++)
        {
            var el = f + (nint)(i * stride);
            var rec = P(el + recOff);
            var id = rec == 0 ? "" : Utf16At(P(rec + Poe2.ObjectMagicProperties.ModIdString), 96);
            // values: element +0x00 StdVector<int> (like item ModArrayStruct) — best effort
            var vals = ReadIntVec(el);
            res.Add(id.Length == 0 ? "?" : vals.Count > 0 ? $"{id} [{string.Join(",", vals)}]" : id);
        }
        return res;
    }

    /// <summary>Stats component: print every plausible StdVector of (int statId, int value) pairs in its first 0x100.</summary>
    private static void DumpStatsVecs(nint stats)
    {
        for (var off = 0; off < 0x100; off += 8)
        {
            var f = P(stats + off); var l = P(stats + off + 8);
            var span = (long)l - f;
            if (f == 0 || span <= 0 || span % 8 != 0 || span > 0x800) continue;
            var pairs = new List<string>();
            for (long k = 0; k < Math.Min(span / 8, 40); k++)
                if (_r.TryReadStruct<int>(f + (nint)(k * 8), out var sid) && _r.TryReadStruct<int>(f + (nint)(k * 8 + 4), out var sv))
                    pairs.Add($"{sid}={sv}");
            Console.WriteLine($"  Stats+0x{off:X} vec[{span / 8}]: {string.Join(" ", pairs)}");
        }
    }
}
