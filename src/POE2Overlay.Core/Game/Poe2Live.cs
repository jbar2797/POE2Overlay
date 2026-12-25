namespace POE2Overlay.Core.Game;

/// <summary>
/// Live PoE2 game-state reader for the radar overlay. Resolves the top-level chain each tick
/// (GameState → InGameState → AreaInstance) and exposes the player position, the entity list,
/// the walkable terrain grid, and the large-map UI state — all via offsets validated live and
/// recorded in <see cref="Poe2"/> / resources/community-offsets.md.
///
/// <para>Construct once with the AOB-resolved GameState pointer slot (see Bootstrap). Call
/// <see cref="TryResolve"/> at the start of each tick; everything else takes the resolved
/// AreaInstance / InGameState.</para>
/// </summary>
public sealed partial class Poe2Live
{
    private readonly MemoryReader _reader;
    private readonly nint _gameStateSlot;
    private readonly GameUi _ui;

    // Per-entity frozen data, keyed by entity object address (stable within an area).
    private readonly Dictionary<nint, nint> _renderAddr = new();   // entity → Render component
    private readonly Dictionary<nint, nint> _lifeAddr = new();     // entity → Life component (0 = none)
    private readonly Dictionary<nint, int> _lifeMiss = new();      // entity → world passes without a Life component (paces the retries)
    private readonly Dictionary<nint, nint> _targetAddr = new();   // entity → Targetable component (0 = none)
    private readonly Dictionary<nint, int> _targetMiss = new();    // entity → world passes without one (paces the retries)
    /// <summary>Whether the monster readings still make sense (a patch may have moved them).</summary>
    public MonsterReadCheck MonsterReads { get; } = new();
    private readonly Dictionary<nint, nint> _posAddr = new();      // entity → Positioned component (0 = none)
    private readonly Dictionary<nint, nint> _ompAddr = new();      // entity → ObjectMagicProperties (0 = none)
    private readonly Dictionary<nint, nint> _chestAddr = new();    // entity → Chest component (0 = none)
    private readonly Dictionary<nint, EntityCategory> _category = new();
    private readonly Dictionary<nint, string> _meta = new();
    private readonly Dictionary<nint, nint> _iconAddr = new();     // entity → MinimapIcon component (0 = none); game POI
    private readonly Dictionary<nint, string> _iconId = new();     // entity → MinimapIcons.dat row id ("" = none; static per spawn; cached)
    private readonly Dictionary<nint, int> _iconIdMiss = new();    // entity → empty icon-id reads so far (re-tried a few times before caching "")
    private readonly Dictionary<nint, Rarity> _rarity = new();     // entity → rarity (static per spawn; cached)
    private readonly Dictionary<nint, string[]> _mods = new();     // entity → affix mod ids (static per spawn; cached; empty = no mods)
    private readonly Dictionary<nint, (Rarity rarity, string? art, bool identified, string? name)> _itemIdent = new(); // WorldItem entity → dropped-item identity (static; cached)
    private readonly Dictionary<nint, uint> _idAt = new();         // entity address → last-seen std::map key id (recycle guard)
    // Bounds the number of NEW (uncached) monster mod reads per Entities() pass so walking into a large
    // pack can't stall the world tick. Cached monsters cost nothing; new ones fill over a few ticks.
    private int _modReadBudget;
    private const int ModReadBudgetPerPass = 16;
    private readonly byte[] _modVecBuf = new byte[24]; // one StdVector (First/Last/End)
    // Same budgeting for the (cheap, read-once) dropped-item identity reads.
    private int _itemReadBudget;
    private const int ItemReadBudgetPerPass = 12;
    private nint _entCacheKey;   // AreaInstance address the entity caches were built for

    // Reused across Entities() calls (tick thread only) to avoid per-tick allocations. The std::map
    // walk reads each 48-byte node in ONE ReadProcessMemory (fields are contiguous), not 5 syscalls.
    private readonly Queue<nint> _entQueue = new();
    private readonly HashSet<nint> _entVisited = new();
    private readonly byte[] _nodeBuf = new byte[0x30];
    // Reused camera-matrix buffers (read every render frame).
    private readonly byte[] _camBytes = new byte[64];
    private readonly float[] _camMatrix = new float[16];

    public Poe2Live(MemoryReader reader, nint gameStateSlot)
    {
        _reader = reader;
        _gameStateSlot = gameStateSlot;
        _ui = new GameUi(reader);
    }

    /// <summary>The UI tree as this reader sees it, for the other readers of the same thread.</summary>
    public GameUi Ui => _ui;

    /// <summary>Whether the game is showing its controller interface.</summary>
    public nint UiRoot(nint inGameState) => _ui.Root(inGameState);
    public bool ControllerMode(nint inGameState) => _ui.Resolve(inGameState).Controller;

    public enum EntityCategory { Player, Monster, Npc, Chest, Transition, Object, Other }

    /// <summary>Monster rarity from ObjectMagicProperties.Rarity. NonMonster = not applicable.</summary>
    public enum Rarity { Normal = 0, Magic = 1, Rare = 2, Unique = 3, NonMonster = -1 }

    public readonly record struct EntityDot(
        uint Id, nint Address, System.Numerics.Vector2 Grid, Vector3 World, EntityCategory Category, string Metadata,
        int HpCur, int HpMax, bool Poi, byte Reaction, Rarity Rarity, bool Opened, bool IconComplete = false,
        IReadOnlyList<string>? Mods = null, string? ItemArt = null, bool ItemIdentified = true, string? ItemName = null,
        string IconId = "", bool Done = false, bool Targetable = true, bool Aimed = false)
    {
        // Targetable (positional): the game lets the player aim at it. Read for monsters and shrines only; true when it can't be told.
        // Aimed (positional): the monster the player is aiming at right now.
        // Done (positional): a fixed mechanic (SeenMemory.Fixed) already played. Those never set Opened / IconComplete: that hides
        // the marker, and this one stays, in gray.
        // IconId (positional): the MinimapIcons.dat id of the icon the game shows for it (ReadMinimapIconId); "" = none.
        // ItemName (positional): a dropped item's rendered BASE-TYPE display name (Base +0x10 → +0x30),
        // e.g. "Greater Orb of Augmentation". The price key for NON-uniques (currency/runes/essences),
        // where one .dds art is shared across tiers so art can't disambiguate. Null for non-items / unread.
        // ItemIdentified (positional): for a dropped unique, whether the game has identified it (Mods+0x90).
        // Drives the loot overlay's unique rule — unID → reveal the resolved name; ID → value only. Defaults
        // true so non-item / non-unique entities are never treated as "unidentified".
        /// <summary>The monster's affix mod ids (auras/buffs), never null. Empty for non-monsters,
        /// unrolled monsters, or before the budgeted mod read has filled this entity in.</summary>
        public IReadOnlyList<string> ModList => Mods ?? Array.Empty<string>();
        // ItemArt (positional): for a dropped-item (WorldItem) entity, the basename of its 2D art (.dds),
        // e.g. "Earthbound" — the price-lookup key (matches poe2scout IconUrl basename). Null for non-items
        // / not-yet-read. When set, Rarity carries the dropped item's rarity (Unique=3) for gating.

        /// <summary>Monsters are "alive" only with positive HP; other entities without a health pool are always shown. A monster
        /// WITHOUT a pool is an effect filed under /Monsters/ (BeyondPortal, BloodBurstObject, volatile spawners…), never a target:
        /// they appear where monsters die and stay for minutes, so counting them as alive left dots over the corpses (✓ live 2026-12-24).</summary>
        public bool IsAlive => HpMax > 0 ? HpCur > 0 : Category != EntityCategory.Monster;
        public bool HasLife => HpMax > 0;
        /// <summary>A hostile normal/magic "monster" the player can't hit: a tornado, a curse zone, a spirit. Rares and bosses don't count:
        /// they keep their marker through the phases in which they can't be hit.</summary>
        public bool IsUnkillable => Category == EntityCategory.Monster && !Targetable && !IsFriendly
            && Rarity is not (Rarity.Rare or Rarity.Unique);
        /// <summary>GameHelper2 rule: friendly when (Reaction &amp; 0x7F) == 1.</summary>
        public bool IsFriendly => (Reaction & 0x7F) == 1;
        public float HpFraction => HpMax > 0 ? Math.Clamp((float)HpCur / HpMax, 0f, 1f) : 1f;
    }

    public readonly record struct MapUi(bool IsVisible, float ShiftX, float ShiftY, float Zoom);

    /// <summary>A static tile-based landmark: a notable terrain feature and its grid centroid.
    /// <paramref name="CuratedName"/> is an optional curated friendly label (null when none matches);
    /// <paramref name="Name"/> is the derived-from-path fallback.</summary>
    public readonly record struct Landmark(string Name, string Path, System.Numerics.Vector2 Center, int TileCount, string? CuratedName = null)
    {
        /// <summary>Stable per-CLUSTER identity for nav selection. A tile path can now yield several
        /// landmarks (one per spatial cluster — e.g. each stair-up section of a multi-level dungeon),
        /// so the path alone is ambiguous; qualify it with the integer centroid, which is stable per
        /// area (tiles are static terrain).</summary>
        public string Key => $"{Path}@{(int)Center.X},{(int)Center.Y}";
    }

    /// <summary>The unpacked walkable grid. <see cref="Signature"/> is a hash of the packed bytes it was read
    /// from (same function as <see cref="TerrainSignature"/>) so a caller can cheaply detect the grid
    /// changing after load and re-read it.</summary>
    public sealed record TerrainData(byte[] Walkable, int Width, int Height)
    {
        public ulong Signature { get; init; }

        /// <summary>Height of the ground per cell, in <see cref="GroundHeight.Unit"/>s; null when it can't be read (the map is then drawn flat).</summary>
        public short[]? Height16 { get; init; }

        /// <summary>The outline of the walkable ground (<see cref="Pathfinding.MapOutline"/>), worked out by whoever read the terrain.</summary>
        public IReadOnlyList<System.Numerics.Vector2[]> Outline { get; init; } = [];

        /// <summary>How far, in cells along X and along Y, the ground's height moves a point on the map. Smooth between cells.</summary>
        public float Lift(System.Numerics.Vector2 p)
        {
            if (Height16 is not { } high || !(p.X >= 0f && p.Y >= 0f && p.X < Width && p.Y < Height)) return 0f;
            float x = Math.Clamp(p.X - 0.5f, 0f, Width - 1), y = Math.Clamp(p.Y - 0.5f, 0f, Height - 1);
            int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, Width - 1), y1 = Math.Min(y0 + 1, Height - 1);
            float fx = x - x0, fy = y - y0;
            var top = high[y0 * Width + x0] * (1f - fx) + high[y0 * Width + x1] * fx;
            var low = high[y1 * Width + x0] * (1f - fx) + high[y1 * Width + x1] * fx;
            return (top * (1f - fy) + low * fy) * GroundHeight.UnitInCells * 0.5f;
        }
    }

    /// <summary>Resolve the in-game chain. Returns false during loading / character select.</summary>
    public bool TryResolve(out nint inGameState, out nint areaInstance, out nint localPlayer)
    {
        inGameState = areaInstance = localPlayer = 0;
        var gameState = Ptr(_gameStateSlot);
        if (gameState == 0) return false;

        // InGameState = first element of the CurrentStatePtr StdVector; fall back to States[].
        var candidates = new List<nint>(Poe2.GameState.StateSlotCount + 1);
        var vecFirst = Ptr(gameState + Poe2.GameState.CurrentStatePtr);
        if (vecFirst != 0) candidates.Add(Ptr(vecFirst));
        for (var i = 0; i < Poe2.GameState.StateSlotCount; i++)
            candidates.Add(Ptr(gameState + Poe2.GameState.States + (nint)(i * Poe2.GameState.StateSlotStride)));

        foreach (var igs in candidates)
        {
            if (igs == 0) continue;
            var ai = Ptr(igs + Poe2.InGameState.AreaInstanceData);
            if (ai == 0) continue;
            var lp = ResolveLocalPlayer(ai);
            if (lp == 0) continue;
            inGameState = igs; areaInstance = ai; localPlayer = lp;
            return true;
        }
        return false;
    }

    private nint ResolveLocalPlayer(nint area)
    {
        if (!_reader.TryReadStruct<StdVector>(area + Poe2.AreaInstance.LocalPlayers, out var players) ||
            players.First == 0 || players.End < players.Last)
            return 0;
        var bytes = (long)players.Last - (long)players.First;
        if (bytes is < 8 or > 32 || bytes % 8 != 0) return 0;
        for (var address = players.First; address < players.Last; address += 8)
        {
            var player = Ptr(address);
            if (player != 0 && ReadMetadata(player).StartsWith("Metadata/Characters/", StringComparison.Ordinal))
                return player;
        }
        return 0;
    }

    /// <summary>
    /// Session-local area identity for snapshot and route state. The API retains its areaHash field
    /// name while the 1.0 server-side hash is being qualified.
    /// </summary>
    public uint AreaHash(nint areaInstance)
    {
        return _reader.TryReadStruct<ulong>(areaInstance + Poe2.AreaInstance.InstanceSequence, out var sequence)
            ? unchecked((uint)sequence + 1)
            : 0;
    }

    /// <summary>Monster/area level (validated live: 27, 32).</summary>
    public int AreaLevel(nint areaInstance)
    {
        _reader.TryReadStruct<byte>(areaInstance + Poe2.AreaInstance.CurrentAreaLevel, out var l);
        return l;
    }

    private string _areaCode = ""; private nint _areaCodeFor = -1;

    /// <summary>Area code identifier (e.g. "G1_town"). Cached per area.</summary>
    public string AreaCode(nint areaInstance)
    {
        if (areaInstance == _areaCodeFor) return _areaCode;
        _areaCodeFor = areaInstance;
        var info = Ptr(areaInstance + Poe2.AreaInstance.AreaInfoPtr);
        var s = Ptr(info + Poe2.AreaInfo.Code);
        _areaCode = s == 0 ? "" : _reader.ReadStringUtf16(s, 64);
        return _areaCode;
    }

    private string _areaName = ""; private nint _areaNameFor = -1;

    /// <summary>Area display name (e.g. "Glacial Tarn"). Cached per area.</summary>
    public string AreaName(nint areaInstance)
    {
        if (areaInstance == _areaNameFor) return _areaName;
        _areaNameFor = areaInstance;
        var info = Ptr(areaInstance + Poe2.AreaInstance.AreaInfoPtr);
        var s = Ptr(info + Poe2.AreaInfo.Name);
        _areaName = s == 0 ? "" : _reader.ReadStringUtf16(s, 64);
        return _areaName;
    }

    private string _league = ""; private nint _leagueFor = -1;

    /// <summary>Current league name from ServerData, cached after a successful read in each area.</summary>
    public string LeagueName(nint areaInstance)
    {
        if (areaInstance == _leagueFor) return _league;
        var serverData = Ptr(areaInstance + Poe2.AreaInstance.ServerDataPtr);
        _league = serverData == 0 ? "" : ReadStdWString(serverData + Poe2.ServerData.League);
        if (_league.Length != 0) _leagueFor = areaInstance;
        return _league;
    }

    private nint _plPlayer, _plPlayerFor;
    private nint PlayerComp(nint localPlayer)
    {
        if (localPlayer != _plPlayerFor) { _plPlayerFor = localPlayer; _plPlayer = ResolveComponent(localPlayer, "Player"); }
        return _plPlayer;
    }

    /// <summary>Local character name (validated via StdWString @ Player+0x1B0).</summary>
    public string PlayerName(nint localPlayer)
    {
        var c = PlayerComp(localPlayer);
        return c == 0 ? "" : ReadStdWString(c + Poe2.PlayerComponent.Name);
    }

    /// <summary>Local character level (byte @ Player+0x204).</summary>
    public int PlayerLevel(nint localPlayer)
    {
        var c = PlayerComp(localPlayer);
        return c != 0 && _reader.TryReadStruct<byte>(c + Poe2.PlayerComponent.Level, out var b) ? b : 0;
    }

    /// <summary>Player grid position (from the Render component's world position ÷ grid ratio).</summary>
    public System.Numerics.Vector2? PlayerGrid(nint localPlayer) => EntityGrid(localPlayer);

    /// <summary>Player world position (the Render component's CurrentWorldPosition, incl. Z). RENDER-RATE
    /// safe — resolves + caches the player's Render component on demand (same path as <see cref="PlayerGrid"/>),
    /// so the render thread can anchor the guidance line at the player's live feet without the local player
    /// needing to be in the (world-rate) entity list.</summary>
    public Vector3? PlayerWorld(nint localPlayer) => EntityWorld(localPlayer);

    public readonly record struct Vitals(int HpCur, int HpUnreserved, int ManaCur, int ManaUnreserved,
        int EsCur, int EsUnreserved)
    {
        public float HpPct   => HpUnreserved   > 0 ? 100f * HpCur   / HpUnreserved   : 100f;
        public float ManaPct => ManaUnreserved > 0 ? 100f * ManaCur / ManaUnreserved : 100f;
        // ES% is 100 when there is no ES pool (Max 0, or the offset couldn't be confirmed) so a
        // build without a shield never looks like it lost one.
        public float EsPct   => EsUnreserved   > 0 ? 100f * EsCur   / EsUnreserved   : 100f;
        public bool  HasEs   => EsUnreserved > 0;
    }

    private nint _plLife, _plLifeFor;

    // Self-healing vital offsets. Components are resolved by NAME (robust across patches), but the
    // VitalStruct offsets WITHIN the Life component slide between patches (e.g. 2026-06-04: Health
    // 0x1A8→0x1B0, Mana 0x1F8→0x208, ES 0x230→0x248 — each by a different small amount). We validate
    // each configured offset against a live Life component once; if it doesn't read a valid pool we
    // re-anchor it (see ResolveVitalOffset) so a minor layout shift degrades gracefully (vitals +
    // HP bars keep working) instead of silently reading 0. The same offsets back the monster HP reads
    // (identical component layout). Logged loudly so the table still gets updated.
    //
    // Health and ES BOTH self-heal; Mana is best-effort (never gated on).
    // _esOffKnown gates the ES read: if ES can't be confirmed near its offset we suppress the read
    // entirely (→ ES% reads 100) rather than risk reading a decoy.
    private int _healthOff = Poe2.Life.Health, _manaOff = Poe2.Life.Mana, _esOff = Poe2.Life.EnergyShield;
    private bool _esOffKnown = true;
    private bool _vitalOffsetsResolved;

    // Stricter than VitalStruct.LooksValid: ReservedFraction is reservation in basis-points, so a real
    // pool keeps it in [0, 10000]. The Life component is littered with decoy structs that pass the
    // loose check but carry out-of-range/garbage ReservedFraction — this filters most of them out.
    private static bool LooksLikeRealPool(in VitalStruct v)
        => v.LooksValid() && v.ReservedFraction >= 0 && v.ReservedFraction <= 10000;

    // Resolve one pool's offset within the Life component, healing small drift. Returns the configured
    // offset if it still reads a valid pool (the normal case); otherwise searches a TIGHT window
    // anchored on the configured offset and returns the valid pool nearest to it, or -1 if none. The
    // window is deliberately narrow so the distant decoy VitalStructs (verified live to sit well away
    // from each real pool) stay out of reach — we heal a slide, we don't hunt blindly.
    private int ResolveVitalOffset(nint lifeComp, int configured)
    {
        if (_reader.TryReadStruct<VitalStruct>(lifeComp + configured, out var v) && v.LooksValid())
            return configured;
        int best = -1, bestDist = int.MaxValue;
        for (var off = Math.Max(0x80, configured - 0x18); off <= configured + 0x30; off += 4)
        {
            if (_reader.TryReadStruct<VitalStruct>(lifeComp + off, out var c) && LooksLikeRealPool(c))
            {
                var d = Math.Abs(off - configured);
                if (d < bestDist) { bestDist = d; best = off; }
            }
        }
        return best;
    }

    private void EnsureVitalOffsets(nint lifeComp)
    {
        if (_vitalOffsetsResolved || lifeComp == 0) return;

        // Health is safety-critical and reliably the FIRST valid pool, so it gets an extra fallback:
        // if it won't anchor near its configured offset, take the first valid pool in the component.
        var health = ResolveVitalOffset(lifeComp, Poe2.Life.Health);
        if (health < 0)
        {
            for (var off = 0x80; off <= 0x400; off += 4)
                if (_reader.TryReadStruct<VitalStruct>(lifeComp + off, out var v) && LooksLikeRealPool(v)) { health = off; break; }
            if (health < 0) return; // not in-game yet / unreadable — retry next call (don't latch)
        }

        _vitalOffsetsResolved = true;
        _healthOff = health;
        if (_healthOff != Poe2.Life.Health)
            Console.WriteLine($"Poe2Live: Life Health offset appears to have drifted — auto-relocated " +
                $"0x{Poe2.Life.Health:X}->0x{_healthOff:X} (vitals + HP bars keep working). Update " +
                $"Poe2.Life + re-validate (Research --vitals).");

        // ES self-heals the same way; if it can't be confirmed we suppress the read (safe: ES% → 100).
        var es = ResolveVitalOffset(lifeComp, Poe2.Life.EnergyShield);
        _esOffKnown = es >= 0;
        if (es >= 0)
        {
            _esOff = es;
            if (_esOff != Poe2.Life.EnergyShield)
                Console.WriteLine($"Poe2Live: Life EnergyShield offset appears to have drifted — auto-relocated " +
                    $"0x{Poe2.Life.EnergyShield:X}->0x{_esOff:X} (still read correctly). Update Poe2.Life + re-validate (Research --vitals).");
        }
        else
        {
            Console.WriteLine($"Poe2Live: Life EnergyShield offset (0x{Poe2.Life.EnergyShield:X}) couldn't be confirmed — " +
                "not read (shown as full) until the table is updated (Research --vitals).");
        }

        // Mana: best-effort relocation only. If it
        // drifts past the window it keeps the configured offset (reads 0 → mana% 100).
        var mana = ResolveVitalOffset(lifeComp, Poe2.Life.Mana);
        if (mana >= 0) _manaOff = mana;
    }

    /// <summary>
    /// Local player HP/mana as current vs. *unreserved* max (auras reserve part of the pool, so
    /// raw Max would understate the real % full). Returns null
    /// when the Life component / vitals can't be read plausibly (Max &lt;= 0) — the caller MUST treat
    /// that as "unknown" rather than assuming full/empty.
    /// </summary>
    public Vitals? PlayerVitals(nint localPlayer)
    {
        if (localPlayer != _plLifeFor) { _plLifeFor = localPlayer; _plLife = ResolveComponent(localPlayer, "Life"); }
        if (_plLife == 0) return null;
        EnsureVitalOffsets(_plLife);
        if (!_reader.TryReadStruct<VitalStruct>(_plLife + _healthOff, out var hp) || hp.Max <= 0) return null;
        _reader.TryReadStruct<VitalStruct>(_plLife + _manaOff, out var mana);
        VitalStruct es = default; // suppressed (stays 0 → ES% 100) when the offset isn't confirmed
        if (_esOffKnown) _reader.TryReadStruct<VitalStruct>(_plLife + _esOff, out es);
        return new Vitals(hp.Current, Unreserved(hp), mana.Current, Unreserved(mana), es.Current, Unreserved(es));
    }

    private static int Unreserved(VitalStruct v)
    {
        var reserved = (int)Math.Ceiling(v.ReservedFraction / 10000f * v.Max) + v.ReservedFlat;
        return Math.Max(0, v.Max - reserved);
    }

    /// <summary>
    /// Walk the awake-entity std::map and project each to a grid dot with a category. Visuals /
    /// decorations (id ≥ 0x40000000) are skipped. Render addresses + categories are cached per
    /// entity for the area's lifetime; the per-tick cost is then ~1 pointer read per entity.
    /// </summary>
    public List<EntityDot> Entities(nint areaInstance, nint localPlayer = 0)
    {
        if (areaInstance != _entCacheKey)
        {
            _renderAddr.Clear(); _lifeAddr.Clear(); _lifeMiss.Clear(); _targetAddr.Clear(); _targetMiss.Clear(); _posAddr.Clear(); _ompAddr.Clear(); _chestAddr.Clear();
            _category.Clear(); _meta.Clear(); _iconAddr.Clear(); _iconId.Clear(); _iconIdMiss.Clear(); _rarity.Clear(); _mods.Clear(); _itemIdent.Clear(); _idAt.Clear(); _ritualShop = null;
            MonsterReads.NewArea();
            _entCacheKey = areaInstance;
        }

        var dots = new List<EntityDot>(256);
        WalkEntities(areaInstance + ResolveAwakeOffset(areaInstance, localPlayer), dots, findsOnly: false);
        return dots;
    }

    /// <summary>The fixed mechanics, shrines, chests and monsters in the SLEEPING map: what the game already knows but has not switched on, plus
    /// what was left behind. It reaches some 290 grid cells, the awake map 210; the game is told of nothing beyond (✓ live 2026-12-24). Call after <see cref="Entities"/> (shared caches).</summary>
    public List<EntityDot> SleepingFinds(nint areaInstance)
    {
        var dots = new List<EntityDot>();
        if (areaInstance == _entCacheKey)
            WalkEntities(areaInstance + AwakeOffset + (Poe2.AreaInstance.SleepingEntities - Poe2.AreaInstance.AwakeEntities), dots, findsOnly: true);
        return dots;
    }

    /// <summary>Everything in the sleeping map, for the Research probes. Call after <see cref="Entities"/> (shared caches).</summary>
    public List<EntityDot> SleepingAll(nint areaInstance)
    {
        var dots = new List<EntityDot>();
        if (areaInstance == _entCacheKey)
            WalkEntities(areaInstance + AwakeOffset + (Poe2.AreaInstance.SleepingEntities - Poe2.AreaInstance.AwakeEntities), dots, findsOnly: false);
        return dots;
    }

    public string CurrentIcon(nint entity) => IconNow(entity);

    private void WalkEntities(nint map, List<EntityDot> dots, bool findsOnly)
    {
        var head = Ptr(map);
        _reader.TryReadStruct<int>(map + 8, out var size);
        if (head == 0 || size <= 0 || size > 100000) return;

        var root = Ptr(head + Poe2.StdMapNode.Parent);
        _entQueue.Clear(); _entQueue.Enqueue(root);
        _entVisited.Clear();
        if (!findsOnly) { _modReadBudget = ModReadBudgetPerPass; _itemReadBudget = ItemReadBudgetPerPass; }
        while (_entQueue.Count > 0 && _entVisited.Count < 200000)
        {
            var node = _entQueue.Dequeue();
            if (node == 0 || node == head || !_entVisited.Add(node)) continue;

            // One read for the whole node — Left/Right/IsNil/KeyId/ValueEntityPtr are contiguous in
            // 48 bytes, so this replaces 5 separate ReadProcessMemory syscalls per node with one.
            if (_reader.TryReadBytes(node, _nodeBuf) < _nodeBuf.Length) continue;
            if (_nodeBuf[Poe2.StdMapNode.IsNil] != 0) continue; // sentinel/nil — don't traverse its children

            var id = BitConverter.ToUInt32(_nodeBuf, Poe2.StdMapNode.KeyId);
            var entity = (nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.ValueEntityPtr);
            _entQueue.Enqueue((nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.Left));
            _entQueue.Enqueue((nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.Right));

            if (entity == 0 || id >= Poe2.EntityList.VisualIdThreshold) continue;

            // Recycle guard: entity object addresses are reused within an area as things die/spawn.
            // The std::map key id is the stable per-entity identity (monotonic, never reused in an
            // area), so if THIS address now carries a different id than we cached it under, the prior
            // occupant is gone — evict its frozen component addresses/category/rarity/icon so we don't
            // read a freed/reused Life or Render (stale HP bars over corpses, POIs flickering at stale
            // positions). Re-resolves fresh below.
            if (_idAt.TryGetValue(entity, out var prevId) && prevId != id) EvictEntity(entity);
            _idAt[entity] = id;

            if (findsOnly && Categorize(entity) is not (EntityCategory.Chest or EntityCategory.Monster) && _meta.GetValueOrDefault(entity, "") is var path && !SeenMemory.IsFindPath(path) && !SeenMemory.IsDepths(path)) continue;

            var world = EntityWorld(entity);
            if (world is not { } wv) continue;
            var g = new System.Numerics.Vector2(wv.X / Poe2.WorldToGridRatio, wv.Y / Poe2.WorldToGridRatio);
            if (findsOnly && wv.X == 0f && wv.Y == 0f) continue;   // still being set up: it gets its place a moment later

            var cat = Categorize(entity);
            int hpCur = 0, hpMax = 0;
            var rarity = Rarity.NonMonster;
            var opened = false;
            if (cat is EntityCategory.Monster or EntityCategory.Player) (hpCur, hpMax) = ReadHp(entity);
            if (cat is EntityCategory.Monster or EntityCategory.Chest) rarity = ReadRarity(entity);
            if (cat == EntityCategory.Chest) opened = ReadChestOpened(entity);
            var mods = cat == EntityCategory.Monster ? ReadMods(entity) : null;
            var meta = _meta.GetValueOrDefault(entity, "");
            // Dropped items (WorldItem containers, categorized Other) carry a price-lookup identity: art
            // basename + rarity, read once off the inner item entity. Rarity then reflects the item.
            string? itemArt = null, itemName = null;
            var itemIdentified = true;
            if (cat == EntityCategory.Other && meta.Contains("WorldItem", StringComparison.Ordinal))
                (rarity, itemArt, itemIdentified, itemName) = ReadItemIdentity(entity);

            var (poi, iconComplete) = ReadIcon(entity);
            var iconId = poi ? ReadMinimapIconId(entity) : "";
            var done = ReadMechanic(entity, meta, g, ref opened, ref iconComplete, ref iconId);
            var reaction = ReadReaction(entity);
            var targetable = true; var aimed = false;
            if (cat == EntityCategory.Monster)
            {
                var flag = ReadTargetable(entity, out var hasFlag, out aimed);
                if (!findsOnly && (reaction & 0x7F) != 1) MonsterReads.Observe(id, flag, hpCur, hpMax);
                // Not trusted (never read 1 yet, or a patch moved it): show the effects too rather than hide every enemy.
                if (MonsterReads.FlagTrusted) targetable = flag ?? hasFlag;
                if (MonsterReads.HealthBroken && flag == true) hpCur = hpMax = 1;
            }
            else if (SeenMemory.IsDepths(meta)) targetable = ReadTargetable(entity, out _, out _) == true;     // open or not: only a clear yes counts
            else if (MonsterReads.FlagTrusted && SeenMemory.IsShrine(meta)) targetable = ReadTargetable(entity, out _, out _) ?? true;
            dots.Add(new EntityDot(id, entity, g, wv, cat, meta, hpCur, hpMax,
                poi, reaction, rarity, opened, iconComplete, mods, itemArt, itemIdentified, itemName,
                iconId, done, targetable, aimed && MonsterReads.FlagTrusted));
        }
    }

    private System.Numerics.Vector2? _ritualShop;   // the finished altar that still sells Favours (only readable near it; kept for the area)

    /// <summary>Reads whether a fixed mechanic is over, from the signal each one has (✓ live 2026-12-24), and gives it the icon of its
    /// kind. The icon's own completed flag is no use here: it goes back to 0 when the entity falls asleep.</summary>
    private bool ReadMechanic(nint entity, string meta, System.Numerics.Vector2 g, ref bool opened, ref bool iconComplete, ref string iconId)
    {
        bool done;
        switch (SeenMemory.Fixed(meta))
        {
            case FixedMechanic.Breach: done = State(entity, 0) is 3 or 4; iconId = "Breach"; break;
            case FixedMechanic.BreachDefence: done = State(entity, 1) is 2 or 3; iconId = "Breach"; break;
            case FixedMechanic.Abyss: done = IconNow(entity).EndsWith("Inactive", StringComparison.Ordinal); iconId = "AbyssPitActive"; break;
            case FixedMechanic.Supply: done = opened; iconId = "ConquerorsEncounter"; break;
            case FixedMechanic.Ritual:
                done = State(entity, 0) >= 3; iconId = "RitualRune";
                if (done && _ritualShop is { } shop && System.Numerics.Vector2.DistanceSquared(shop, g) < 25f) { done = false; iconId = "RitualRuneFinished"; }
                break;
            default:
                if (meta.Contains(SeenMemory.RitualShopPath, StringComparison.OrdinalIgnoreCase) && State(entity, 0) >= 3 && State(entity, 1) == 1) _ritualShop = g;
                else if (SeenMemory.IsShrine(meta)) iconComplete |= IconNow(entity).EndsWith("Inactive", StringComparison.Ordinal);
                return false;
        }
        opened = iconComplete = false;
        return done;
    }

    /// <summary>One of the entity's <see cref="Poe2.StateMachine.States"/>, or -1 when it can't be read.</summary>
    private long State(nint entity, int index)
    {
        var sm = ResolveComponent(entity, "StateMachine");
        var states = sm == 0 ? 0 : Ptr(sm + Poe2.StateMachine.States);
        return states != 0 && _reader.TryReadStruct<long>(states + index * 8, out var s) && s is >= 0 and < 16 ? s : -1;
    }

    /// <summary>The icon shown right now. <see cref="ReadMinimapIconId"/> keeps the first one it saw, and some entities swap theirs.</summary>
    private string IconNow(nint entity)
    {
        var icon = ResolveComponent(entity, "MinimapIcon");
        var row = icon == 0 ? 0 : Ptr(icon + Poe2.MinimapIcon.IconRow);
        var id = row == 0 ? 0 : Ptr(row);
        try { return id == 0 ? "" : _reader.ReadStringUtf16(id, 64); } catch { return ""; }
    }

    /// <summary>Drop every frozen per-entity cache entry for an address whose occupant has changed
    /// (the std::map key id no longer matches). Forces a fresh component re-resolve next read.</summary>
    private void EvictEntity(nint entity)
    {
        _renderAddr.Remove(entity); _lifeAddr.Remove(entity); _lifeMiss.Remove(entity); _targetAddr.Remove(entity); _targetMiss.Remove(entity); _posAddr.Remove(entity);
        _ompAddr.Remove(entity); _chestAddr.Remove(entity); _category.Remove(entity);
        _meta.Remove(entity); _iconAddr.Remove(entity); _iconId.Remove(entity); _iconIdMiss.Remove(entity); _rarity.Remove(entity); _mods.Remove(entity); _itemIdent.Remove(entity);
    }

    /// <summary>
    /// The entity's POI state from its MinimapIcon component:
    /// <list type="bullet">
    /// <item><c>poi</c> — the game marks it as a map POI (component present).</item>
    /// <item><c>complete</c> — the game has FADED the icon because its encounter is finished
    ///   (CompletedState != 0). The component stays put once resolved, so we cache only its ADDRESS
    ///   and read the flag live every tick (it flips, e.g. on claiming an expedition reward).</item>
    /// </list>
    /// </summary>
    private (bool poi, bool complete) ReadIcon(nint entity)
    {
        if (!_iconAddr.TryGetValue(entity, out var icon))
        {
            icon = ResolveComponent(entity, "MinimapIcon");
            _iconAddr[entity] = icon; // cache even if 0, to avoid re-walking non-POI entities
        }
        if (icon == 0) return (false, false);
        var complete = _reader.TryReadStruct<int>(icon + Poe2.MinimapIcon.CompletedState, out var s) && s != 0;
        return (true, complete);
    }

    /// <summary>Whether the expedition's detonator was used: its state "activated" (first of the three ExpeditionDetonator.ot declares: activated,
    /// light_colour, explosives_placed). Null when it can't be read. Explosives that vanish are no signal: the player may have taken them back
    /// (seen 2026-12-24: that hid the plan of an expedition still to be done).</summary>
    public bool? DetonatorUsed(nint detonator) => detonator == 0 ? null : State(detonator, 0) switch { < 0 => null, 0 => false, _ => true };

    private const int IconIdMissRetries = 4;   // empty reads before an entity is cached as "no icon id"

    /// <summary>The entity's MinimapIcons.dat row id (MinimapIcon <see cref="Poe2.MinimapIcon.IconRow"/> → row
    /// <c>+0x00</c> → UTF-16), e.g. "RewardChestCurrencyRare" on a Grand Expedition chest marker; "" when the entity
    /// has no MinimapIcon or its row pointer is 0 (ordinary Expedition markers). ✓ live 2026-12-19. The id is static
    /// per spawn → cached per entity (an empty read is retried <see cref="IconIdMissRetries"/> times first, in case the
    /// component wasn't initialised yet). World-thread reader only (shares the per-entity caches).</summary>
    public string ReadMinimapIconId(nint entity)
    {
        if (entity == 0) return "";
        if (_iconId.TryGetValue(entity, out var cached)) return cached;
        if (!_iconAddr.TryGetValue(entity, out var icon))
        {
            icon = ResolveComponent(entity, "MinimapIcon");
            _iconAddr[entity] = icon;
        }
        var id = "";
        if (icon != 0)
        {
            var row = Ptr(icon + Poe2.MinimapIcon.IconRow);
            var idPtr = row != 0 ? Ptr(row) : 0;
            if (idPtr != 0)
            {
                try { id = _reader.ReadStringUtf16(idPtr, 64); } catch { id = ""; }
                if (id.Length == 0 || id.Any(c => c < 0x20 || c > 0x7E)) id = "";   // ids are plain ASCII
            }
        }
        if (id.Length > 0 || icon == 0) { _iconId[entity] = id; _iconIdMiss.Remove(entity); return id; }
        var miss = _iconIdMiss.GetValueOrDefault(entity) + 1;
        if (miss >= IconIdMissRetries) { _iconId[entity] = ""; _iconIdMiss.Remove(entity); }
        else _iconIdMiss[entity] = miss;
        return "";
    }

    /// <summary>The live state of a runeshape-monolith device (the persistent Expedition2Encounter POI
    /// entity), read off the device → StateMachine → RuneStation chain (see <see cref="Poe2.RuneStation"/>).
    /// <paramref name="Resolved"/> false means the station chain didn't resolve (e.g. transient read, or the
    /// device isn't a monolith). Feeds <see cref="RuneMonolithCatalog.Offers"/> to compute the rewards the
    /// monolith will offer WITHOUT opening its panel. Persists out of the network bubble → readable
    /// area-wide. <paramref name="Collected"/> = the MinimapIcon completed flag (reward already claimed).</summary>
    /// <para>1.0 Grand Expedition extras (all optional, defaulted when the station's recipe can't be read):
    /// <paramref name="Propagate"/> = 0-based hole indices whose runes propagate down the detonation chain
    /// (RuneStation +0x40); <paramref name="Fixed"/> = rerolled by Liquid Verisium, reward locked (+0x5C);
    /// <paramref name="RecipeId"/> / <paramref name="RecipeRunes"/> / <paramref name="RecipeRewardCount"/> = the
    /// current/selected Expedition2Recipes row (+0x60) — its id, rune indices in slot order (decoded from the row's
    /// rune FK list, -1 = unknown rune) and reward count. Memory reflects a reroll's result BEFORE the game UI does
    /// (and the anchor at +0x28 can change with it).</para>
    public readonly record struct MonolithState(
        bool Resolved, int HoleCount, int AnchorIdx, int AnchorPos, bool IsUnique, bool Collected,
        IReadOnlyList<int>? Propagate = null, bool Fixed = false, string RecipeId = "",
        IReadOnlyList<int>? RecipeRunes = null, int RecipeRewardCount = 0)
    {
        /// <summary>The rune indices that propagate: the recipe's rune at each Propagate hole (falls back to the
        /// anchor rune when the propagating hole is the anchor and the recipe is unknown). -1 entries = unknown.</summary>
        public IReadOnlyList<int> PropagatedRunes()
        {
            if (Propagate is not { Count: > 0 } pr) return Array.Empty<int>();
            var res = new List<int>(pr.Count);
            foreach (var h in pr)
            {
                if (RecipeRunes is { } rr && h >= 0 && h < rr.Count && rr[h] >= 0) res.Add(rr[h]);
                else if (h == AnchorPos && AnchorIdx >= 0) res.Add(AnchorIdx);
                else res.Add(-1);
            }
            return res;
        }
    }

    /// <summary>Resolve a monolith device's hole count + anchor rune. Stateless per call (no caching — the
    /// station ptr is stable per area but cheap to re-walk, and the caller throttles at world rate).</summary>
    public MonolithState ReadMonolith(nint device)
    {
        var st = ReadMonolithCore(device, out var station);
        if (!st.Resolved || station == 0) return st;
        st = st with
        {
            Propagate = ReadIntVec(station + Poe2.RuneStation.Propagate, 16),
            Fixed = _reader.TryReadStruct<byte>(station + Poe2.RuneStation.FixedFlag, out var fx) && fx == 1,
        };
        if (ReadRecipe(Ptr(station + Poe2.RuneStation.RecipeRef)) is { } rec)
            st = st with { RecipeId = rec.Id, RecipeRunes = rec.Runes, RecipeRewardCount = rec.Count };
        return st;
    }

    private sealed record RecipeRow(string Id, IReadOnlyList<int> Runes, int Count);
    private readonly Dictionary<nint, RecipeRow> _recipeRows = new();   // Expedition2Recipes row ptr → decoded (static dat data)
    private readonly Dictionary<nint, int> _runeRowIdx = new();         // Expedition2Runes row ptr → catalog rune index

    /// <summary>Decode an Expedition2Recipes row: +0x00 → UTF-16 id, +0x08 dat list {u64 count, ptr} of 16-byte rune
    /// FKs (row +0x00 → UTF-16 rune name), +0x44 reward count. Cached by row ptr (dat rows are static; the cache is
    /// re-validated by the id string so a reallocated table can't serve a stale row).</summary>
    private RecipeRow? ReadRecipe(nint row)
    {
        if (row == 0) return null;
        var idPtr = Ptr(row + Poe2.Expedition2Recipe.Id);
        if (idPtr == 0) return null;
        string id;
        try { id = _reader.ReadStringUtf16(idPtr, 64); } catch { return null; }
        if (id.Length < 3) return null;
        if (_recipeRows.TryGetValue(row, out var cached) && cached.Id == id) return cached;

        _reader.TryReadStruct<long>(row + Poe2.Expedition2Recipe.RuneList, out var cnt);
        var lp = Ptr(row + Poe2.Expedition2Recipe.RuneList + 8);
        var runes = new List<int>();
        if (lp != 0 && cnt is > 0 and <= 16)
            for (var i = 0; i < cnt; i++)
            {
                var rr = Ptr(lp + i * Poe2.Expedition2Recipe.RuneKeyStride);
                if (rr == 0) { runes.Add(-1); continue; }
                if (!_runeRowIdx.TryGetValue(rr, out var ri))
                {
                    var np = Ptr(rr);
                    string nm;
                    try { nm = np == 0 ? "" : _reader.ReadStringUtf16(np, 32); } catch { nm = ""; }
                    ri = RuneMonolithCatalog.Instance.RuneIndex(nm);
                    if (ri >= 0) _runeRowIdx[rr] = ri;
                }
                runes.Add(ri);
            }
        _reader.TryReadStruct<int>(row + Poe2.Expedition2Recipe.RewardCount, out var count);
        // Fall back to the offline catalog's rune list when the live FK decode failed.
        if ((runes.Count == 0 || runes.Contains(-1)) && RuneMonolithCatalog.Instance.TryRecipe(id, out _, out var catRunes) && catRunes.Count > 0)
            runes = catRunes.ToList();
        var rec = new RecipeRow(id, runes, count is > 0 and < 10000 ? count : 0);
        if (_recipeRows.Count > 4096) _recipeRows.Clear();
        _recipeRows[row] = rec;
        return rec;
    }

    private List<int> ReadIntVec(nint a, int maxCount)
    {
        var res = new List<int>();
        var f = Ptr(a); var l = Ptr(a + 8);
        var span = (long)l - f;
        if (f == 0 || span <= 0 || span % 4 != 0 || span / 4 > maxCount) return res;
        for (long i = 0; i < span / 4; i++)
            if (_reader.TryReadStruct<int>(f + (nint)(i * 4), out var v)) res.Add(v);
        return res;
    }

    private MonolithState ReadMonolithCore(nint device, out nint station)
    {
        station = 0;
        var (_, collected) = ReadIcon(device);
        var fail = new MonolithState(false, 0, -1, -1, false, collected);

        var sm = ResolveComponent(device, "StateMachine");
        if (sm == 0) return fail;
        var first = Ptr(sm + Poe2.StateMachine.ListenerVec);
        if (first == 0 || !_reader.TryReadStruct<nint>(sm + Poe2.StateMachine.ListenerVec + 8, out var last)) return fail;
        var n = ((long)last - first) / 8;
        if (n is <= 0 or > 256) return fail;

        for (long i = 0; i < n; i++)
        {
            var node = Ptr(first + (nint)(i * 8));
            if (node == 0) continue;
            var sub = Ptr(node);                                   // = station + ListenerSub
            if (sub == 0) continue;
            var cand = sub - Poe2.RuneStation.ListenerSub;
            if (Ptr(cand + Poe2.RuneStation.Owner) == device) { station = cand; break; }
        }
        if (station == 0) return fail;

        if (!_reader.TryReadStruct<int>(station + Poe2.RuneStation.HoleCount, out var holes) || holes is <= 0 or > 16)
            return fail;
        _reader.TryReadStruct<int>(station + Poe2.RuneStation.AnchorPos, out var pos);

        var rowPtr = Ptr(station + Poe2.RuneStation.AnchorRef);
        if (rowPtr == 0) return new MonolithState(true, holes, -1, -1, true, collected); // anchor-less → "unique"

        // Primary decode: the Expedition2Runes row's first field is its UTF-16 name ("Tidal") → catalog
        // index by name. Immune to row-stride drift (1.0 changed it 0x68→0x7C silently).
        var namePtr = Ptr(rowPtr);
        if (namePtr != 0)
        {
            string name;
            try { name = _reader.ReadStringUtf16(namePtr, 32); } catch { name = string.Empty; }
            var byName = RuneMonolithCatalog.Instance.RuneIndex(name);
            if (byName >= 0) return new MonolithState(true, holes, byName, pos, false, collected);
        }

        // Fallback: anchor rune index = (rowPtr − tableBase)/RuneStride; tableBase is per-area (deref holder+0x28).
        var holder = Ptr(station + Poe2.RuneStation.AnchorHolder);
        var p1 = Ptr(holder + 0x28);
        if (p1 == 0 || !_reader.TryReadStruct<long>(p1, out var tableBase) || tableBase == 0)
            return new MonolithState(true, holes, -1, pos, false, collected); // station ok, anchor decode failed
        var delta = (long)rowPtr - tableBase;
        var idx = (delta >= 0 && delta % Poe2.RuneStation.RuneStride == 0)
            ? (int)(delta / Poe2.RuneStation.RuneStride) : -1;
        if (idx < 0 || idx >= Poe2.RuneStation.RuneCount) idx = -1;
        return new MonolithState(true, holes, idx, pos, false, collected);
    }

    /// <summary>The essences held by an essence crystal + the imprisoned monster's metadata id.</summary>
    public sealed record EssenceInfo(IReadOnlyList<(string Id, string Name)> Essences, string Monster);

    private readonly Dictionary<nint, (nint comp, nint area)> _essComp = new();
    private readonly Dictionary<nint, string> _essRowName = new();

    /// <summary>Read an essence crystal's (entity metadata "…/MiscellaneousObjects/Monolith") held essences. Component
    /// address cached per entity; the BaseItemTypes row names cached per row (static). Returns null when the
    /// component is missing; an empty Essences list when the crystal was released (vector emptied).</summary>
    public EssenceInfo? ReadEssenceMonolith(nint entity, nint areaInstance)
    {
        if (!_essComp.TryGetValue(entity, out var c) || c.area != areaInstance)
        {
            c = (ResolveComponent(entity, Poe2.EssenceMonolith.ComponentName), areaInstance);
            _essComp[entity] = c;
        }
        if (c.comp == 0) return null;

        var list = new List<(string, string)>();
        if (_reader.TryReadStruct<StdVector>(c.comp + Poe2.EssenceMonolith.EssenceVec, out var v))
        {
            var n = ((long)v.Last - (long)v.First) / Poe2.EssenceMonolith.EntryStride;
            if (v.First != 0 && n is > 0 and <= 32)
                for (long i = 0; i < n; i++)
                {
                    var row = Ptr(v.First + (nint)(i * Poe2.EssenceMonolith.EntryStride));
                    if (row == 0) continue;
                    var bi = Ptr(row + Poe2.EssenceMonolith.EssenceBaseItem);
                    if (bi == 0) continue;
                    if (!_essRowName.TryGetValue(bi, out var packed))
                    {
                        string id = "", name = "";
                        try
                        {
                            var ip = Ptr(bi + Poe2.EssenceMonolith.BaseItemId);
                            var np = Ptr(bi + Poe2.EssenceMonolith.BaseItemName);
                            if (ip != 0) id = _reader.ReadStringUtf16(ip, 160);
                            if (np != 0) name = _reader.ReadStringUtf16(np, 96);
                        }
                        catch { }
                        packed = id + "\n" + name;
                        if (name.Length > 0) _essRowName[bi] = packed;   // don't cache failed reads
                    }
                    var parts = packed.Split('\n');
                    if (parts[1].Length > 0) list.Add((parts[0], parts[1]));
                }
        }

        var monster = "";
        var mv = Ptr(c.comp + Poe2.EssenceMonolith.MonsterVariety);
        if (mv != 0)
        {
            var mp = Ptr(mv);
            if (mp != 0) try { monster = _reader.ReadStringUtf16(mp, 200); } catch { }
        }
        return new EssenceInfo(list, monster);
    }

    private Rarity ReadRarity(nint entity)
    {
        // Rarity is fixed at spawn — read it once per entity and cache the value (not just the addr).
        if (_rarity.TryGetValue(entity, out var cached)) return cached;
        if (!_ompAddr.TryGetValue(entity, out var omp))
        {
            omp = ResolveComponent(entity, "ObjectMagicProperties");
            _ompAddr[entity] = omp;
        }
        if (omp == 0) { _rarity[entity] = Rarity.Normal; return Rarity.Normal; }
        if (!_reader.TryReadStruct<int>(omp + Poe2.ObjectMagicProperties.Rarity, out var r))
            return Rarity.Normal; // transient read failure — don't poison the cache
        var rarity = r is >= 0 and <= 3 ? (Rarity)r : Rarity.Normal;
        _rarity[entity] = rarity;
        return rarity;
    }

    /// <summary>
    /// The monster's affix mod ids (auras/buffs) from ObjectMagicProperties+Mods. Like rarity, mods are
    /// fixed at spawn, so the result is cached per entity (even when empty) and read at most once. New
    /// (uncached) reads are bounded by <see cref="_modReadBudget"/> per pass so a fresh pack fills over a
    /// few world ticks rather than stalling one. Reads ONLY the rolled-affix vector (+0x168); the +0x150
    /// rarity-placeholder filler (MonsterRare/Magic/Unique{N}) is intentionally excluded.
    /// </summary>
    private string[]? ReadMods(nint entity)
    {
        if (_mods.TryGetValue(entity, out var cached)) return cached.Length == 0 ? null : cached;
        if (_modReadBudget <= 0) return null;                  // out of budget this pass — retry next tick (don't cache)

        if (!_ompAddr.TryGetValue(entity, out var omp))
        {
            omp = ResolveComponent(entity, "ObjectMagicProperties");
            _ompAddr[entity] = omp;
        }
        if (omp == 0) { _mods[entity] = Array.Empty<string>(); return null; }
        _modReadBudget--;

        // StdVector at omp+Mods: [First, Last, End]. Element stride ModElemStride; each element holds a
        // record pointer at +ModRecordPtr; the record's +ModIdString is a UTF-16 mod-id string.
        if (_reader.TryReadBytes(omp + Poe2.ObjectMagicProperties.Mods, _modVecBuf) < _modVecBuf.Length)
            return null; // transient read failure — leave uncached, retry next tick
        var first = (nint)BitConverter.ToInt64(_modVecBuf, 0);
        var last = (nint)BitConverter.ToInt64(_modVecBuf, 8);
        var len = (long)last - first;
        const int stride = Poe2.ObjectMagicProperties.ModElemStride;
        if (first == 0 || len <= 0 || len > 0x4000 || len % stride != 0)
        {
            _mods[entity] = Array.Empty<string>(); return null; // no/garbage affix vector — cache as empty
        }
        var n = (int)(len / stride);
        if (n > 100) { _mods[entity] = Array.Empty<string>(); return null; }

        var list = new List<string>(n);
        for (var i = 0; i < n; i++)
        {
            var rec = Ptr(first + (nint)(i * stride + Poe2.ObjectMagicProperties.ModRecordPtr));
            if (rec == 0) continue;
            // record's +ModIdString qword is a POINTER to the UTF-16 mod id (not the string inline) — must
            // deref even when the offset is 0 (Ptr(rec+0) = *rec). Skipping this deref read the record
            // pointer's own bytes as text → garbage → every monster cached as "no mods".
            var idPtr = Ptr(rec + Poe2.ObjectMagicProperties.ModIdString);
            if (idPtr == 0) continue;
            var s = _reader.ReadStringUtf16(idPtr, 64);
            if (LooksLikeModId(s) && !list.Contains(s)) list.Add(s);
        }
        var arr = list.Count == 0 ? Array.Empty<string>() : list.ToArray();
        _mods[entity] = arr;
        return arr.Length == 0 ? null : arr;
    }

    /// <summary>
    /// Resolve a dropped item's identity for price lookup: unwrap the WorldItem container → inner item
    /// entity, read its rarity (Mods+0x94) and 2D-art basename (RenderItem+0x28 → UTF-16 .dds path). Like
    /// other item facts these are fixed once dropped, so the result is cached per entity and read at most
    /// once; new reads are bounded per pass by <see cref="_itemReadBudget"/>. Returns (rarity, artBasename);
    /// artBasename is null when the item can't be resolved.
    /// </summary>
    private (Rarity, string?, bool, string?) ReadItemIdentity(nint entity)
    {
        if (_itemIdent.TryGetValue(entity, out var cached)) return cached;
        if (_itemReadBudget <= 0) return (Rarity.NonMonster, null, true, null);   // out of budget — retry next tick (don't cache)

        var wi = ResolveComponent(entity, "WorldItem");
        var item = wi == 0 ? 0 : Ptr(wi + Poe2.WorldItemComponent.ItemEntity);
        if (item == 0) { var v = (Rarity.NonMonster, (string?)null, true, (string?)null); _itemIdent[entity] = v; return v; }
        _itemReadBudget--;

        var result0 = ReadIdentityFromItem(item);
        _itemIdent[entity] = result0;
        return result0;
    }

    /// <summary>Read an item ENTITY's identity directly (rarity/art/identified/base-type name) — the shared
    /// core of <see cref="ReadItemIdentity"/> without the WorldItem unwrap or per-entity cache, for callers
    /// (ritual shop, inventory) that already hold the item entity. See the field notes inline.</summary>
    private (Rarity, string?, bool, string?) ReadIdentityFromItem(nint item)
    {
        // Rarity (+0x94) + Identified (+0x90) from the item's Mods component (distinct from monster
        // ObjectMagicProperties+0x144). Identified defaults true (non-uniques / no Mods comp aren't "unID").
        var rarity = Rarity.NonMonster;
        var identified = true;
        var modsComp = ResolveComponent(item, "Mods");
        if (modsComp != 0)
        {
            if (_reader.TryReadStruct<int>(modsComp + Poe2.ModsComponent.Rarity, out var r) && r is >= 0 and <= 3)
                rarity = (Rarity)r;
            if (_reader.TryReadStruct<int>(modsComp + Poe2.ModsComponent.Identified, out var idf))
                identified = idf != 0;
        }

        // 2D-art .dds path → basename (the price key). RenderItem+0x28 is a pointer to the UTF-16 path.
        string? art = null;
        var renderItem = ResolveComponent(item, "RenderItem");
        if (renderItem != 0)
        {
            var pathPtr = Ptr(renderItem + Poe2.RenderItemComponent.ResourcePath);
            if (pathPtr != 0)
            {
                var full = _reader.ReadStringUtf16(pathPtr, 128);
                art = ArtBasename(full);
            }
        }

        // Rendered base-type display NAME (Base +0x10 → row +0x30 → UTF-16). The price key for NON-uniques:
        // currency/runes/essences TIERS share one .dds art (Orb/Greater/Perfect → "CurrencyAddModToMagic"),
        // so only the exact name (e.g. "Greater Orb of Augmentation") disambiguates them.
        string? name = null;
        var baseComp = ResolveComponent(item, "Base");
        if (baseComp != 0)
        {
            var nameRow = Ptr(baseComp + Poe2.BaseComponent.NameRow);
            var namePtr = nameRow == 0 ? 0 : Ptr(nameRow + Poe2.BaseComponent.RowDisplayName);
            if (namePtr != 0) { var s = _reader.ReadStringUtf16(namePtr, 64); if (!string.IsNullOrWhiteSpace(s)) name = s.Trim(); }
        }

        return (rarity, art, identified, name);
    }

    /// <summary>"Art/2DItems/Weapons/.../Uniques/Earthbound.dds" → "Earthbound" (last path segment, no
    /// extension). Returns null for empty/garbage so callers can ignore it.</summary>
    private static string? ArtBasename(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var slash = path.LastIndexOf('/');
        var start = slash >= 0 ? slash + 1 : 0;
        var dot = path.LastIndexOf('.');
        var end = dot > start ? dot : path.Length;
        if (end <= start) return null;
        var name = path[start..end];
        return name.Length >= 2 ? name : null;
    }

    /// <summary>A GGG mod id is a non-trivial identifier: letters/digits/underscore only, has a letter.</summary>
    private static bool LooksLikeModId(string s)
    {
        if (s.Length is < 3 or > 64) return false;
        var hasLetter = false;
        foreach (var c in s)
        {
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')) { hasLetter = true; continue; }
            if (c is (>= '0' and <= '9') or '_') continue;
            return false;
        }
        return hasLetter;
    }

    private byte ReadReaction(nint entity)
    {
        if (!_posAddr.TryGetValue(entity, out var pos))
        {
            pos = ResolveComponent(entity, "Positioned");
            _posAddr[entity] = pos;
        }
        if (pos == 0) return 0;
        return _reader.TryReadStruct<byte>(pos + Poe2.Positioned.Reaction, out var b) ? b : (byte)0;
    }

    private const int RetryFast = 8, RetryEvery = 32;   // passes: every one at first, then about once a second

    /// <summary>A component address, cached once found. "None" is never final: a monster read while it is still being set up would stay
    /// hidden for the whole area. Real effects never get the component, so the lookup is paced.</summary>
    private nint RetriedComponent(nint entity, string name, Dictionary<nint, nint> found, Dictionary<nint, int> misses)
    {
        if (found.TryGetValue(entity, out var comp) && comp != 0) return comp;
        var miss = misses.GetValueOrDefault(entity);
        if (miss < RetryFast || miss % RetryEvery == 0) comp = ResolveComponent(entity, name);
        found[entity] = comp;
        if (comp == 0) misses[entity] = miss + 1; else misses.Remove(entity);
        return comp;
    }

    /// <summary>Whether the player can aim at a monster; null when it can't be told. <paramref name="hasFlag"/> false = it has no such
    /// component, which is an effect (curse zones).</summary>
    private bool? ReadTargetable(nint entity, out bool hasFlag, out bool aimed)
    {
        var comp = RetriedComponent(entity, "Targetable", _targetAddr, _targetMiss);
        hasFlag = comp != 0; aimed = false;
        // The two flags are 2 bytes apart: one read for both.
        if (!hasFlag || !_reader.TryReadStruct<int>(comp + Poe2.Targetable.IsTargetable, out var bytes) || (bytes & 0xFF) > 1) return null;
        aimed = ((bytes >> ((Poe2.Targetable.IsTargetedByPlayer - Poe2.Targetable.IsTargetable) * 8)) & 0xFF) == 1;
        return (bytes & 0xFF) == 1;
    }

    private (int cur, int max) ReadHp(nint entity)
    {
        var life = RetriedComponent(entity, "Life", _lifeAddr, _lifeMiss);
        if (life == 0) return (0, 0);
        // Use the (possibly auto-relocated) Health offset so monster HP bars survive the same vital-
        // block drift the player vitals do. _healthOff == Poe2.Life.Health unless drift was detected.
        if (!_reader.TryReadStruct<VitalStruct>(life + _healthOff, out var v)) return (0, 0);
        return (v.Current, v.Max);
    }

    private List<Landmark>? _landmarks;
    private nint _landmarksKey = -1;

    /// <summary>Optional Overlay-supplied matcher: given a tile path, returns a friendly label (possibly
    /// empty) when the user wants that tile surfaced as a landmark, or null to ignore it. Lets users add
    /// their own landmark/tile patterns at runtime on top of the built-in keyword filter + curated list.
    /// Set by RadarApp; call <see cref="InvalidateLandmarks"/> after the pattern set changes so the
    /// per-area scan cache rebuilds.</summary>
    public Func<string, string?>? CustomLandmarkMatch { get; set; }

    /// <summary>Optional Overlay-supplied curated-label lookup: (areaCode, tilePath) → friendly label,
    /// or null. Lets a user-editable overlay sit on top of the baked-in <see cref="CustomLandmarkData"/>
    /// (the "Landmarks" tab). When unset, the baked data is used directly. Call <see cref="InvalidateLandmarks"/>
    /// after edits so the per-area scan rebuilds.</summary>
    public Func<string, string, string?>? CuratedLookup { get; set; }

    /// <summary>Resolve a tile's curated label: the injected user overlay if wired, else the baked list.</summary>
    private string? Curated(string areaCode, string tilePath)
        => CuratedLookup is { } f ? f(areaCode, tilePath) : CustomLandmarkData.TryMatch(areaCode, tilePath);

    /// <summary>Max gap (in TILES, Chebyshev) between cells still treated as one landmark cluster.
    /// Larger merges nearby copies of a reusable tile into fewer markers; smaller splits them. Set by
    /// the Overlay from <c>RadarSettings.LandmarkClusterGap</c>; call <see cref="InvalidateLandmarks"/>
    /// after changing it so the per-area scan rebuilds. Clamped to a sane range when used.</summary>
    public int LandmarkClusterGap { get; set; } = 2;

    /// <summary>Built-in "Map Boss" landmark for endgame maps: marks the largest tile cluster whose path
    /// contains "boss" (fallback "arena") under /Maps/. Call <see cref="InvalidateLandmarks"/> after changing.</summary>
    public bool MapBossLandmarks { get; set; } = true;

    /// <summary>Drop the cached per-area landmark scan so the next <see cref="Landmarks"/> call rebuilds
    /// it (e.g. after the user edits the custom landmark patterns from the dashboard).</summary>
    public void InvalidateLandmarks() => _landmarksKey = -1;

    private List<string>? _tilePaths;
    private nint _tilePathsKey = -1;

    /// <summary>
    /// All DISTINCT terrain-tile paths in the area (sorted), scanned once per area and cached. This is
    /// the full vocabulary of tile names — what the dashboard's add-rule picker browses so a tile rule
    /// can target any tile, not just the ones already surfaced as landmarks.
    /// </summary>
    public IReadOnlyList<string> TilePaths(nint areaInstance)
    {
        var terrain = areaInstance + ResolveTerrainOffset(areaInstance);
        if (areaInstance == _tilePathsKey && _tilePaths is not null) return _tilePaths;
        if (!TryTileTable(terrain, out _, out var first, out var count)) return Array.Empty<string>();
        _tilePaths = ScanTilePaths(first, count);
        _tilePathsKey = areaInstance;
        return _tilePaths;
    }

    private bool TryTileTable(nint terrain, out long tilesX, out nint first, out long count)
    {
        count = 0;
        first = Ptr(terrain + Poe2.Terrain.TileDetailsPtr);
        if (!_reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles, out tilesX) || tilesX <= 0 ||
            first == 0 || !_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.TileDetailsPtr + 8, out var last))
            return false;
        var bytes = (long)last - (long)first;
        count = bytes / Poe2.TileStructureSize;
        return bytes % Poe2.TileStructureSize == 0 && count is > 0 and <= 1_000_000;
    }

    private List<string> ScanTilePaths(nint first, long count)
    {
        // Distinct by TgtFilePtr (one read per tile type — dozens, not per tile), collect the paths.
        var seenPtr = new HashSet<nint>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (long i = 0; i < count; i++)
        {
            var tgt = Ptr(first + (nint)(i * Poe2.TileStructureSize) + Poe2.TileStructure.TgtFilePtr);
            if (tgt == 0 || !seenPtr.Add(tgt)) continue;
            var p = ReadStdWString(tgt + Poe2.TgtFileStruct.TgtPath);
            if (!string.IsNullOrEmpty(p)) paths.Add(p);
        }
        var result = paths.ToList();
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    /// Static tile-based landmarks for the area (boss arenas, treasure, waypoints, mechanics…).
    /// Scans the terrain tile grid once per area (cached): each tile's TgtPath, grouped by path
    /// for "interesting" features, with the grid centroid of each group. This is the pre-explored
    /// "X is over here" layer — terrain-feature granularity, not a per-monster spawn table.
    /// </summary>
    public IReadOnlyList<Landmark> Landmarks(nint areaInstance)
    {
        var terrain = areaInstance + ResolveTerrainOffset(areaInstance);
        if (areaInstance == _landmarksKey && _landmarks is not null) return _landmarks;
        if (!TryTileTable(terrain, out var tilesX, out var first, out var count)) return Array.Empty<Landmark>();
        _landmarks = ScanLandmarks(AreaCode(areaInstance), tilesX, first, count);
        _landmarksKey = areaInstance;
        return _landmarks;
    }

    private List<Landmark> ScanLandmarks(string areaCode, long tilesX, nint first, long count)
    {
        var result = new List<Landmark>();

        // Collect each kept path's tile cells (in tile-index space) so we can CLUSTER them spatially
        // rather than average every instance into one centroid. A reusable tile (e.g. a "stairs up"
        // wall piece) recurs in several disjoint spots — multi-level dungeons have multiple stair-up /
        // stair-down sections connecting layers — and averaging them lands a marker in the dead space
        // between, pointing at nothing. Clustering yields one landmark per actual spot. Cache path by
        // TgtFilePtr so we read each distinct tile type's StdWString once (dozens), not per tile.
        var pathCache = new Dictionary<nint, string?>();
        var cellsByPath = new Dictionary<string, List<(int tx, int ty)>>();
        var isMapCode = areaCode.StartsWith("Map", StringComparison.OrdinalIgnoreCase);
        var bossActive = MapBossLandmarks && IsBossLandmarkArea(areaCode);
        // Map-boss candidate tiles (not already kept): 1 = "boss" under /Maps/, 2 = "arena" under /Maps/,
        // 3 = "boss" anywhere else (Breachstone "Twisted Domain", Delirium/Abyss/Ritual pinnacle arenas…
        // whose tiles live under league folders, not /Maps/). Cached per TgtFile.
        var bossPaths = new Dictionary<nint, string>();
        var bossKind = new Dictionary<nint, int>();
        var bossCells = new Dictionary<string, List<(int tx, int ty)>>();
        var arenaCells = new Dictionary<string, List<(int tx, int ty)>>();
        var otherBossCells = new Dictionary<string, List<(int tx, int ty)>>();

        for (long i = 0; i < count; i++)
        {
            var tile = first + (nint)(i * Poe2.TileStructureSize);
            var tgtFile = Ptr(tile + Poe2.TileStructure.TgtFilePtr);
            if (tgtFile == 0) continue;
            if (!pathCache.TryGetValue(tgtFile, out var path))
            {
                var p = ReadStdWString(tgtFile + Poe2.TgtFileStruct.TgtPath);
                // Surface a tile as a landmark ONLY if the curated community list names it for this area
                // OR a user "Tile" display rule matches it (CustomLandmarkMatch). The old generic keyword
                // sweep was removed — it surfaced decorative terrain (e.g. every "...Vault_Door..." tile)
                // as noise; users now opt into any tile via Tile rules + the dashboard picker.
                var keep = Curated(areaCode, p) != null
                           || CustomLandmarkMatch?.Invoke(p) != null;
                path = keep ? p : null;
                pathCache[tgtFile] = path;
                if (bossActive && path is null && !string.IsNullOrEmpty(p))
                {
                    var underMaps = p.Contains("/Maps/", StringComparison.OrdinalIgnoreCase);
                    var hasBoss = p.Contains("boss", StringComparison.OrdinalIgnoreCase);
                    var kind = underMaps
                        ? (hasBoss ? 1 : p.Contains("arena", StringComparison.OrdinalIgnoreCase) ? 2 : 0)
                        : hasBoss ? 3 : 0;
                    if (kind != 0) { bossKind[tgtFile] = kind; bossPaths[tgtFile] = p; }
                }
            }
            if (path is null)
            {
                if (bossKind.TryGetValue(tgtFile, out var k))
                {
                    var d = k == 1 ? bossCells : k == 3 ? otherBossCells : arenaCells;
                    var bp = bossPaths[tgtFile];
                    (d.TryGetValue(bp, out var bc) ? bc : d[bp] = new()).Add(((int)(i % tilesX), (int)(i / tilesX)));
                }
                continue;
            }
            (cellsByPath.TryGetValue(path, out var cells) ? cells : cellsByPath[path] = new())
                .Add(((int)(i % tilesX), (int)(i / tilesX)));
        }

        var cell = Poe2.Terrain.TileGridCells;
        foreach (var (path, cells) in cellsByPath)
        {
            var name = LandmarkName(path);
            // Curated label wins; else a non-empty user label; else null (derived name shows). Same
            // for every cluster of this path (they're the same feature type in different spots).
            var curated = Curated(areaCode, path) ?? NonEmpty(CustomLandmarkMatch?.Invoke(path));
            foreach (var cluster in ClusterTiles(cells, Math.Clamp(LandmarkClusterGap, 0, 64)))
            {
                double sx = 0, sy = 0;
                foreach (var (tx, ty) in cluster) { sx += tx; sy += ty; }
                var center = new System.Numerics.Vector2(
                    (float)(sx / cluster.Count * cell), (float)(sy / cluster.Count * cell));
                result.Add(new Landmark(name, path, center, cluster.Count, curated));
            }
        }

        // Exactly ONE "Map Boss" landmark: largest cluster across all candidate paths. Priority: "boss"
        // under /Maps/ first; then regular Map* areas fall back to a /Maps/ "arena", then "boss" anywhere;
        // non-Map endgame areas (tiles under league folders) prefer any "boss" tile over a /Maps/ arena.
        var cand = bossCells.Count > 0 ? bossCells
                 : isMapCode ? (arenaCells.Count > 0 ? arenaCells : otherBossCells)
                 : (otherBossCells.Count > 0 ? otherBossCells : arenaCells);
        if (bossActive && cand.Count > 0)
        {
            string? bestPath = null; List<(int tx, int ty)>? best = null;
            foreach (var (bpath, bcells) in cand)
                foreach (var cl in ClusterTiles(bcells, Math.Clamp(LandmarkClusterGap, 0, 64)))
                    if (best is null || cl.Count > best.Count) { best = cl; bestPath = bpath; }
            if (best is not null && bestPath is not null)
            {
                double sx = 0, sy = 0;
                foreach (var (tx, ty) in best) { sx += tx; sy += ty; }
                var center = new System.Numerics.Vector2(
                    (float)(sx / best.Count * cell), (float)(sy / best.Count * cell));
                result.Add(new Landmark(LandmarkName(bestPath), bestPath, center, best.Count, "Map Boss"));
            }
        }
        return result;
    }

    /// <summary>
    /// Whether the built-in "Map Boss" landmark applies to <paramref name="areaCode"/>: every endgame
    /// <c>Map*</c> area (as before), plus the other ENDGAME instances opened from the atlas — the
    /// Breachstone "Twisted Domain" (<c>BreachDomain_*</c>), Delirium/Abyss/Ritual/Expedition/Trial pinnacle
    /// and sub-areas — identified via the embedded WorldAreas table as act 10 and not a town. Hideouts,
    /// claimable map hideouts, the Atlas itself and anything not in the table stay excluded; campaign zones
    /// are act 1–6, so they never get a boss guess.
    /// </summary>
    public static bool IsBossLandmarkArea(string areaCode)
    {
        if (string.IsNullOrEmpty(areaCode)) return false;
        if (areaCode.Contains("Hideout", StringComparison.OrdinalIgnoreCase)
            || areaCode.Contains("_Claimable", StringComparison.OrdinalIgnoreCase)
            || areaCode.StartsWith("TN_", StringComparison.OrdinalIgnoreCase)) return false;
        if (areaCode.StartsWith("Map", StringComparison.OrdinalIgnoreCase)
            || areaCode.StartsWith("BreachDomain", StringComparison.OrdinalIgnoreCase)) return true;
        return ZoneGuide.Shared.Area(areaCode) is { Act: 10, Town: false, Level: > 0 };
    }

    /// <summary>
    /// Group same-path tile cells into spatially-disjoint clusters: two cells join when within a
    /// Chebyshev gap of <c>≤ gap</c> tiles (gap=2 bridges a one-tile hole inside a feature while
    /// keeping well-separated copies apart; larger merges more, 0 = only directly-touching cells).
    /// Plain BFS over a cell set — O(tiles) for the small kept-path counts, so a tile type that recurs
    /// across the map yields one cluster per location instead of a single meaningless average.
    /// </summary>
    private static List<List<(int tx, int ty)>> ClusterTiles(List<(int tx, int ty)> cells, int gap)
    {
        var set = new HashSet<(int, int)>(cells);
        var visited = new HashSet<(int, int)>();
        var clusters = new List<List<(int tx, int ty)>>();
        var queue = new Queue<(int, int)>();
        foreach (var start in cells)
        {
            if (!visited.Add(start)) continue;
            var cluster = new List<(int tx, int ty)>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var (cx, cy) = queue.Dequeue();
                cluster.Add((cx, cy));
                for (var dx = -gap; dx <= gap; dx++)
                    for (var dy = -gap; dy <= gap; dy++)
                    {
                        var nb = (cx + dx, cy + dy);
                        if (set.Contains(nb) && visited.Add(nb)) queue.Enqueue(nb);
                    }
            }
            clusters.Add(cluster);
        }
        return clusters;
    }

    /// <summary>Null for null/empty, else the string — so an empty user label means "surface but use the
    /// path-derived name" rather than showing a blank curated label.</summary>
    private static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string LandmarkName(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        return name.EndsWith(".tdt", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary>Read the packed walkable grid (one nibble per cell, 2 cells/byte) into a flat 0/1 array.</summary>
    public TerrainData? Terrain(nint areaInstance)
    {
        var terrain = areaInstance + ResolveTerrainOffset(areaInstance);
        var first = Ptr(terrain + Poe2.Terrain.GridWalkableData);
        if (!_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.GridWalkableData + 8, out var last) || last == 0) return null;
        if (!_reader.TryReadStruct<int>(terrain + Poe2.Terrain.BytesPerRow, out var bytesPerRow) || bytesPerRow <= 0 || bytesPerRow > 65536) return null;
        var totalBytes = (long)last - (long)first;
        if (first == 0 || totalBytes <= 0 || totalBytes > 64 * 1024 * 1024 || totalBytes % bytesPerRow != 0) return null;

        var rows = (int)(totalBytes / bytesPerRow);
        var width = bytesPerRow * 2;
        if (rows <= 0 || rows > 65536) return null;

        var raw = new byte[totalBytes];
        if (_reader.TryReadBytes(first, raw) != raw.Length) return null;

        var walk = new byte[width * rows];
        for (var y = 0; y < rows; y++)
        {
            var rowBase = (long)y * bytesPerRow;
            for (var x = 0; x < width; x++)
            {
                var b = raw[rowBase + (x >> 1)];
                var nibble = (x & 1) == 0 ? (b & 0x0F) : (b >> 4);
                walk[y * width + x] = (byte)(nibble != 0 ? 1 : 0);
            }
        }
        // Two cells share a byte: with an odd number of columns the last one is filler, marked walkable from top to bottom.
        if (TryTileTable(terrain, out var tiles, out _, out _) && width - tiles * GroundHeight.Side == 1)
            for (var y = 0; y < rows; y++) walk[y * width + width - 1] = 0;
        var data = new TerrainData(walk, width, rows) { Signature = HashTerrain(raw, raw.Length, bytesPerRow), Height16 = GroundHeights(terrain, width, rows) };
        return data with { Outline = Pathfinding.MapOutline.Trace(data) };
    }

    /// <summary>The height of every cell (<see cref="GroundHeight"/>), or null when the tiles don't match the grid.</summary>
    private short[]? GroundHeights(nint terrain, int width, int rows)
    {
        const int side = GroundHeight.Side;
        if (!TryTileTable(terrain, out var tilesX, out var first, out var count) || count % tilesX != 0) return null;
        var tilesY = count / tilesX;
        // The grid may be a cell wider than its tiles: two cells share a byte.
        if (width - tilesX * side is < 0 or >= side || rows - tilesY * side is < 0 or >= side) return null;
        var tiles = new byte[count * Poe2.TileStructureSize];
        if (_reader.TryReadBytes(first, tiles) != tiles.Length) return null;
        var kinds = new Dictionary<long, byte[]>(); var high = new short[width * rows];
        for (var i = 0; i < count; i++)
        {
            var at = i * Poe2.TileStructureSize; var kind = BitConverter.ToInt64(tiles, at + Poe2.TileStructure.SubTileDetailsPtr);
            if (!kinds.TryGetValue(kind, out var data))
            {
                data = [];
                if (Ptr((nint)kind) is var from && from != 0 && _reader.TryReadStruct<nint>((nint)kind + 8, out var to) && (long)to - from is > 0 and <= 0x1000 and var n)
                {
                    data = new byte[n];
                    if (_reader.TryReadBytes(from, data) != data.Length) data = [];
                }
                kinds[kind] = data;
            }
            int level = BitConverter.ToInt16(tiles, at + Poe2.TileStructure.TileHeight), turn = tiles[at + Poe2.TileStructure.RotationSelector];
            if (level == 0 && data.Length == 0) continue;
            int left = (int)(i % tilesX) * side, top = (int)(i / tilesX) * side;
            for (var y = 0; y < side; y++)
                for (var x = 0; x < side; x++)
                    high[(top + y) * width + left + x] = (short)(level + GroundHeight.Value(data, GroundHeight.Turned(turn, x, y)));
        }
        return high;
    }

    private byte[] _sigBuf = Array.Empty<byte>();

    /// <summary>
    /// Cheap change-detector for the walkable grid: reads the PACKED bytes (no unpack/allocation after the
    /// first call — the buffer is reused) and hashes them with the same function <see cref="Terrain"/> stamps
    /// into <see cref="TerrainData.Signature"/>. Returns 0 when the grid can't be read (zone loading). The grid
    /// is NOT static for every area: a Breach expanding (the Breachstone "Twisted Domain" opens its arena as
    /// the breach grows), scripted doors/bridges and partially-streamed grids at load all rewrite it after the
    /// first read, so the overlay polls this and re-bakes when it changes.
    /// </summary>
    public ulong TerrainSignature(nint areaInstance)
    {
        var terrain = areaInstance + Poe2.AreaInstance.TerrainMetadata;
        var first = Ptr(terrain + Poe2.Terrain.GridWalkableData);
        if (!_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.GridWalkableData + 8, out var last) || last == 0) return 0;
        if (!_reader.TryReadStruct<int>(terrain + Poe2.Terrain.BytesPerRow, out var bytesPerRow) || bytesPerRow <= 0 || bytesPerRow > 65536) return 0;
        var totalBytes = (long)last - (long)first;
        if (first == 0 || totalBytes <= 0 || totalBytes > 64 * 1024 * 1024) return 0;
        if (_sigBuf.Length < totalBytes) _sigBuf = new byte[totalBytes];
        var span = _sigBuf.AsSpan(0, (int)totalBytes);
        if (_reader.TryReadBytes(first, span) != span.Length) return 0;
        return HashTerrain(_sigBuf, (int)totalBytes, bytesPerRow);
    }

    /// <summary>FNV-style 64-bit mix over the packed grid (8 bytes at a time) + its length/stride; never 0.</summary>
    private static ulong HashTerrain(byte[] data, int length, int bytesPerRow)
    {
        ulong h = 1469598103934665603UL ^ (ulong)length ^ ((ulong)bytesPerRow << 40);
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data.AsSpan(0, length));
        foreach (var w in words) h = (h ^ w) * 1099511628211UL;
        for (var i = words.Length * 8; i < length; i++) h = (h ^ data[i]) * 1099511628211UL;
        return h == 0 ? 1 : h;
    }

    private readonly List<nint> _mapEls = new();
    private readonly HashSet<nint> _everHidden = new();  // elements observed with visible-bit clear
    private readonly HashSet<nint> _everVisible = new(); // elements observed with visible-bit set
    private nint _mapCacheKey = -1;
    private nint _mapCacheRoot;

    /// <summary>
    /// The map elements are discovered once per area. The map is open when an element that has been
    /// observed both visible and hidden is currently visible. Read its live projection fields, or
    /// use the first map element and visible-element count until a toggle has been observed.
    /// </summary>
    public MapUi ReadMap(nint inGameState, nint areaInstance)
    {
        var root = _ui.Root(inGameState);
        if (areaInstance != _mapCacheKey || root != _mapCacheRoot)
        {
            _mapCacheKey = areaInstance;
            _mapCacheRoot = root;
            _mapEls.Clear();
            _everHidden.Clear();
            _everVisible.Clear();
            _retryMapRootsAt = 0;
        }
        if (_mapEls.Count == 0 && Environment.TickCount64 >= _retryMapRootsAt)
        {
            _retryMapRootsAt = Environment.TickCount64 + 2000;
            DiscoverMapElements(inGameState);
        }

        var visibleCount = 0;
        var any = false; MapUi anyUi = default;
        var sawToggler = false; var togglerVisible = false; var haveTogglerUi = false; MapUi togglerUi = default;
        foreach (var el in _mapEls)
        {
            if (!TryReadMapElement(el, out var vis, out var sx, out var sy, out var zoom)) continue;
            var ui = new MapUi(vis, sx, sy, zoom);
            if (vis) { _everVisible.Add(el); visibleCount++; } else _everHidden.Add(el);
            if (!any) { any = true; anyUi = ui; }

            // A genuine toggler has been seen in BOTH states; permanently-on/off elements never qualify.
            if (_everVisible.Contains(el) && _everHidden.Contains(el))
            {
                sawToggler = true;
                if (vis) togglerVisible = true;
                if (vis || !haveTogglerUi) { togglerUi = ui; haveTogglerUi = true; }
            }
        }
        if (!any)
        {
            _mapEls.Clear();
            _everHidden.Clear();
            _everVisible.Clear();
            return default;
        }

        // No toggle observed yet this area: the open minimap lights up one element beyond the
        // always-on baseline, so >=2 visible ≈ open. Superseded as soon as a real toggle is seen.
        var projection = haveTogglerUi ? togglerUi : anyUi;
        return projection with { IsVisible = sawToggler ? togglerVisible : visibleCount >= 2 };
    }

    private void DiscoverMapElements(nint inGameState)
    {
        MapRootOffset = Poe2.InGameState.UiRoot;
        ScanMapTree(Ptr(inGameState + MapRootOffset), 30000);
        if (_mapEls.Count != 0) return;

        // Nearby in-game UI interfaces. A self pointer plus two map elements in
        // the same subtree guards against mistaking unrelated UI for the map.
        for (var offset = 0x2C0; offset <= 0x360; offset += 8)
        {
            if (offset == Poe2.InGameState.UiRoot) continue;
            var root = Ptr(inGameState + offset);
            if (root == 0 || Ptr(root + Poe2.UiElement.Self) != root) continue;
            ScanMapTree(root, 3000);
            if (_mapEls.Count >= 2)
            {
                MapRootOffset = offset;
                return;
            }
            _mapEls.Clear();
        }
    }

    private void ScanMapTree(nint uiRoot, int limit)
    {
        if (uiRoot == 0) return;
        var queue = new Queue<nint>(); queue.Enqueue(uiRoot);
        var visited = new HashSet<nint>();
        var body = new byte[Poe2.MapUiElement.Zoom + 8];
        while (queue.Count > 0 && visited.Count < limit)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;

            var first = Ptr(el + Poe2.UiElement.Children);
            if (first != 0 && _reader.TryReadStruct<nint>(el + Poe2.UiElement.Children + 8, out var lastC))
            {
                var n = ((long)lastC - (long)first) / 8;
                if (n is > 0 and <= 8192)
                    for (long k = 0; k < n; k++) queue.Enqueue(Ptr(first + (nint)(k * 8)));
            }

            if (_reader.TryReadBytes(el, body) < body.Length) continue;
            if (BitConverter.ToSingle(body, Poe2.MapUiElement.DefaultShift) != 0f) continue;
            if (BitConverter.ToSingle(body, Poe2.MapUiElement.DefaultShift + 4) != -20f) continue;
            var zoom = BitConverter.ToSingle(body, Poe2.MapUiElement.Zoom);
            if (!float.IsFinite(zoom) || zoom is <= 0.05f or >= 8f) continue;
            _mapEls.Add(el);
        }
    }

    private bool TryReadMapElement(nint el, out bool visible, out float shiftX, out float shiftY, out float zoom)
    {
        visible = false; shiftX = shiftY = zoom = 0;
        if (!_reader.TryReadStruct<float>(el + Poe2.MapUiElement.DefaultShift + 4, out var dsy) || dsy != -20f) return false;
        _reader.TryReadStruct<float>(el + Poe2.MapUiElement.Shift, out shiftX);
        _reader.TryReadStruct<float>(el + Poe2.MapUiElement.Shift + 4, out shiftY);
        if (!_reader.TryReadStruct<float>(el + Poe2.MapUiElement.Zoom, out zoom)
            || !float.IsFinite(zoom) || zoom is <= 0.05f or >= 8f) return false;
        visible = IsVisible(el);
        return true;
    }

    /// <summary>Element's own visibility bit (0x0B of Flags). Note: full visibility is hierarchical.</summary>
    public bool IsVisible(nint element)
    {
        if (!_reader.TryReadStruct<uint>(element + Poe2.UiElement.Flags, out var flags)) return false;
        return (flags & (1u << Poe2.UiElement.FlagVisibleBit)) != 0;
    }

    // ── UiElement screen geometry (GameHelper UiElementBase port; shared with Poe2Runeforge) ──────────

    /// <summary>Screen-space rect (pixels) of ANY UiElement, via the GameHelper UiElementBase math:
    /// parent-chain unscaled position × resolution scale. Same geometry as <see cref="Poe2Runeforge"/>
    /// (sans its scroll viewport). <paramref name="winW"/>/<paramref name="winH"/> are the current game
    /// window size. Returns false on a read failure, a degenerate (≤1 px) rect, or when the element's own
    /// visibility bit is clear (so a render-thread caller can read live tag rects and a stale/closed tag
    /// just drops out). <paramref name="rescale"/> converts between the scales of a parent and its child: needed for the controller's windows
    /// (✓ live 2026-12-24 at 3440x1440), wrong for loot tags. Touches no per-entity cache → safe to call from a separate reader stack per frame.</summary>
    public bool TryUiElementRect(nint el, float winW, float winH, out float x, out float y, out float w, out float h,
        string? requireFirstLine = null, bool rescale = false)
    {
        x = y = w = h = 0f;
        if (el == 0) return false;
        if (!_reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags)) return false;
        if ((flags & (1u << Poe2.UiElement.FlagVisibleBit)) == 0) return false;   // not (locally) visible
        // Stale-address guard: a loot-tag element captured at world rate can be freed/recycled before this
        // frame. Require the element to STILL show the matched first-line text; a recycled element holding
        // unrelated UI fails this and drops out (no garbage rect → no jitter). Caller passes the matched text.
        if (requireFirstLine is { Length: > 0 })
        {
            var t = ReadStdWString(el + Poe2.UiElement.Text);
            var nl = t.IndexOf('\n');
            if (!string.Equals((nl >= 0 ? t[..nl] : t).Trim(), requireFirstLine, StringComparison.Ordinal)) return false;
        }
        if (!_reader.TryReadStruct<byte>(el + Poe2.UiElement.ScaleIndex, out var idx)) return false;
        _reader.TryReadStruct<float>(el + Poe2.UiElement.LocalScaleMul, out var mul);
        // Size as ONE atomic 8-byte read (W,H contiguous at 0x288/0x28C) — never split into two reads, or a
        // mid-update read tears W from one frame and H from another.
        _reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.SizeW, out var sz);
        var ui = UiLayout.Read(_reader, winW, winH);
        var (sw, sh) = ui.Scale(idx, mul);
        if (sw <= 0f || sh <= 0f) return false;
        var (px, py) = UiUnscaledPos(el, 0, ui, rescale);
        if (!float.IsFinite(px) || !float.IsFinite(py)) return false;
        x = ui.Margin + px * sw; y = py * sh; w = sz.X * sw; h = sz.Y * sh;
        return w > 1f && h > 1f;
    }

    /// <summary>The screen rectangles of the visible interface elements tall enough to be a window. Hundreds of reads: a few times a second. World thread.</summary>
    public List<(nint El, float X, float Y, float W, float H)> TallElements(nint inGameState, float winW, float winH)
    {
        var found = new List<(nint El, float X, float Y, float W, float H)>(); var controller = _ui.Resolve(inGameState).Controller;
        foreach (var el in _ui.Candidates(inGameState))
            if (_reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var tall) && tall >= 600f    // of 1600: one read rules out nearly all of them
                && TryUiElementRect(el, winW, winH, out var x, out var y, out var w, out var h, rescale: controller)) found.Add((el, x, y, w, h));
        return found;
    }

    /// <summary>A UiElement's RelativePos (canvas/parent-relative position) as ONE atomic 8-byte read,
    /// VALIDATED. Used by the render thread to re-read atlas node positions per frame so the overlay tracks
    /// pan smoothly. Returns false — so the caller falls back to the last baked position — when the element
    /// is stale/freed/recycled (its Self pointer no longer matches: atlas nodes scrolled far off-screen can
    /// be virtualized, and reading the freed slot yields garbage that projected to streaking lines) or when
    /// the value is non-finite / implausibly large.</summary>
    public bool TryRelPos(nint el, out float x, out float y)
    {
        x = y = 0f;
        if (el == 0) return false;
        // Liveness guard: a real UiElement's Self (+0x08) points back at itself; a recycled/freed slot won't.
        if (!_reader.TryReadStruct<nint>(el + Poe2.UiElement.Self, out var self) || self != el) return false;
        if (!_reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.RelativePos, out var v)) return false;
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || MathF.Abs(v.X) > 200000f || MathF.Abs(v.Y) > 200000f) return false;
        x = v.X; y = v.Y; return true;
    }

    /// <summary>Parent-chain accumulated UNSCALED position: relPos + parent position, plus this element's
    /// PositionModifier when its flag <c>0x0A</c> is set. SIMPLE add (no cross-scale rescale) — this is the
    /// form validated for loot tags by Research <c>--lootcursor</c>. (The runeforge panel's
    /// <see cref="Poe2Runeforge"/> keeps a rescale branch, but its rows share their parents' scale so it
    /// never fires; loot tags DO cross scale indices, where the rescale mis-positioned them.)</summary>
    private (float x, float y) UiUnscaledPos(nint el, int depth, in UiLayout ui, bool rescale)
    {
        // RelativePos as ONE atomic 8-byte read (X,Y contiguous). Splitting it into two float reads tears
        // X from one frame and Y from the next while the game is repositioning a world-anchored loot label
        // as the player moves — which is exactly what made the chips jitter in motion. Same idiom as the
        // HP-bar Vector3 world read.
        _reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.RelativePos, out var rel);
        var parent = Ptr(el + Poe2.UiElement.Parent);
        if (parent == 0 || depth >= 64) return (rel.X, rel.Y);

        var (ppx, ppy) = UiUnscaledPos(parent, depth + 1, ui, rescale);

        if (_reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags)
            && (flags & (1u << Poe2.UiElement.FlagModifyPosBit)) != 0)
        {
            _reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.PositionModifier, out var mod);
            ppx += mod.X; ppy += mod.Y;
        }
        if (rescale)
        {
            var (pw, ph) = ScaleOf(parent, ui); var (w, h) = ScaleOf(el, ui);
            if (w > 0f && h > 0f) { ppx *= pw / w; ppy *= ph / h; }
        }
        return (ppx + rel.X, ppy + rel.Y);

        (float w, float h) ScaleOf(nint e, in UiLayout layout)
        {
            _reader.TryReadStruct<byte>(e + Poe2.UiElement.ScaleIndex, out var idx);
            _reader.TryReadStruct<float>(e + Poe2.UiElement.LocalScaleMul, out var mul);
            return layout.Scale(idx, mul);
        }
    }

    /// <summary>The item Entity held by an item-slot tile (+0x4F8), or 0 when empty / not an item element
    /// (validated by requiring a RenderItem component).</summary>
    private nint TileItem(nint tile)
    {
        if (tile == 0) return 0;
        var item = Ptr(tile + Poe2.Ritual.TileSlotItem);
        return item != 0 && ResolveComponent(item, "RenderItem") != 0 ? item : 0;
    }

    /// <summary>For the Research probes: is this element an item-slot tile holding an item?</summary>
    public bool IsItemTile(nint el) => TileItem(el) != 0;

    private bool ChildSpan(nint el, out nint first, out long n)
    {
        first = Ptr(el + Poe2.UiElement.Children); n = 0;
        if (first == 0) return false;
        if (!_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return false;
        n = ((long)last - (long)first) / 8;
        return n is > 0 and <= 4000;
    }

    /// <summary>BFS the world-anchored ground-label layer (the <c>ItemsOnGroundLabelElement</c>, resolved by
    /// <see cref="ResolveGroundLabelContainer"/>) for VISIBLE, text-bearing elements and return each one's
    /// address + the FIRST LINE of its text. <b>Scoped to that container's subtree</b> — NOT the whole UI
    /// tree — so a value chip can only land on a real on-ground loot tag, never on an unrelated panel
    /// (stash/vendor/reward) whose text happens to match a priced item name. Invisible subtrees are PRUNED.
    /// The caller matches each first line to a priced item by NAME (a loot tag's text IS the item name, so no
    /// item-entity link is needed) and reads the live rect via <see cref="TryUiElementRect"/>. Empty when not
    /// in game or no items are on the ground. Bounded by <paramref name="maxNodes"/>. Allocates a fresh
    /// list/queue/set per call → meant to run THROTTLED on the world thread, not per frame.</summary>
    public List<(nint El, string Text)> ScanLootLabels(nint inGameState, int maxNodes = 20000)
    {
        var result = new List<(nint, string)>();
        var container = ResolveGroundLabelContainer(inGameState);
        if (container == 0) return result;
        const uint visBit = 1u << Poe2.UiElement.FlagVisibleBit;

        var queue = new Queue<nint>(); queue.Enqueue(container);
        var visited = new HashSet<nint>();
        while (queue.Count > 0 && visited.Count < maxNodes)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            var visible = _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) && (flags & visBit) != 0;
            if (!visible && el != container) continue;   // prune the invisible subtree (container always descended)

            var first = Ptr(el + Poe2.UiElement.Children);
            if (first != 0 && _reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last))
            {
                var n = ((long)last - (long)first) / 8;
                if (n is > 0 and <= 8192)
                    for (long k = 0; k < n; k++) queue.Enqueue(Ptr(first + (nint)(k * 8)));
            }

            var text = ReadStdWString(el + Poe2.UiElement.Text);
            if (text.Length < 2) continue;
            var nl = text.IndexOf('\n');
            var firstLine = (nl >= 0 ? text[..nl] : text).Trim();
            if (firstLine.Length >= 2) result.Add((el, firstLine));
        }
        return result;
    }

    /// <summary>Identity + slot box for the item under the cursor in ANY item UI (inventory, stash, vendor).
    /// <see cref="Item"/> is the item entity; <see cref="Rarity"/>/<see cref="Art"/>/<see cref="Identified"/>/
    /// <see cref="Name"/> are its price identity (uniques key off Art, everything else off the base Name),
    /// <see cref="Stack"/> is the stack size (1 when not a stack). <see cref="BoxX"/>..<see cref="BoxH"/> are
    /// the hovered item SLOT's screen rect — the overlay anchors its price chip to the icon. (We anchor to the
    /// item, not the game tooltip: the tooltip is hosted behind invisible containers whose rect math we can't
    /// reproduce reliably, so it mislocated the chip. The slot rect is computed by the same projection as every
    /// other UI element and is dependable.)</summary>
    public readonly record struct HoveredItem(nint Item, Rarity Rarity, string? Art, bool Identified,
        string? Name, int Stack, float BoxX, float BoxY, float BoxW, float BoxH);

    /// <summary>Read the item currently under the cursor in an item UI (inventory/stash/vendor/reward): the
    /// innermost VISIBLE UiElement whose screen rect holds the cursor and that carries an item entity at
    /// +0x4F8 (<see cref="Poe2Offsets.Ritual.TileSlotItem"/> — the universal item-slot field). Reads its
    /// identity (<see cref="ReadIdentityFromItem"/>) + stack count and returns the slot's screen rect for the
    /// overlay to anchor a price chip to. Returns null when nothing item-like is hovered. One pruned visible-
    /// tree walk (invisible subtrees skipped; per element just a +0x4F8 read, rects only for item slots) —
    /// meant to run THROTTLED on the world thread. <paramref name="curX"/>/<paramref name="curY"/> are
    /// overlay-client pixels (TryUiElementRect space).</summary>
    public HoveredItem? ReadHoveredItem(nint inGameState, float winW, float winH, float curX, float curY, int maxNodes = 40000)
    {
        var (uiRoot, controller) = _ui.Resolve(inGameState);
        if (uiRoot == 0) return null;
        const uint visBit = 1u << Poe2.UiElement.FlagVisibleBit;

        nint bestEl = 0, bestItem = 0; var bestArea = float.MaxValue;

        var queue = new Queue<nint>(); queue.Enqueue(uiRoot);
        var visited = new HashSet<nint>();
        while (queue.Count > 0 && visited.Count < maxNodes)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            var visible = _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) && (flags & visBit) != 0;
            if (!visible && el != uiRoot) continue;   // prune invisible subtree
            if (ChildSpan(el, out var f, out var nn))
                for (long k = 0; k < nn; k++) queue.Enqueue(Ptr(f + (nint)(k * 8)));
            if (el == uiRoot) continue;

            // Item slot? (+0x4F8 → item entity, validated by a RenderItem component.) Keep the SMALLEST
            // cursor-containing slot (the innermost — grids nest the slot inside panel elements).
            var it = Ptr(el + Poe2.Ritual.TileSlotItem);
            if (it != 0 && ResolveComponent(it, "RenderItem") != 0
                && TryUiElementRect(el, winW, winH, out var rx, out var ry, out var rw, out var rh, rescale: controller)
                && curX >= rx && curX <= rx + rw && curY >= ry && curY <= ry + rh)
            {
                var area = rw * rh;
                if (area < bestArea) { bestArea = area; bestEl = el; bestItem = it; }
            }
        }

        if (bestItem == 0) return null;
        var (rarity, art, identified, name) = ReadIdentityFromItem(bestItem);
        var stackComp = ResolveComponent(bestItem, "Stack");
        var stack = 0; if (stackComp != 0) _reader.TryReadStruct<int>(stackComp + Poe2.StackComponent.Count, out stack);

        TryUiElementRect(bestEl, winW, winH, out var bx, out var by, out var bw, out var bh, rescale: controller);
        return new HoveredItem(bestItem, rarity, art, identified, name, stack, bx, by, bw, bh);
    }

    /// <summary>The world Entity currently under the cursor (monsters/NPCs/doodads/ground items included), or
    /// 0 when nothing — or only UI — is hovered. Resolves the community hover chain off InGameState (three
    /// pointer hops, see <see cref="Poe2Offsets.MouseOver"/>); validated live 2026-06-29. Cheap enough for the
    /// render loop. Pair with <see cref="ReadItemIdentity"/> / component reads to identify whatever's hovered.</summary>
    public nint MouseOverEntity(nint inGameState)
    {
        if (inGameState == 0) return 0;
        var host = Ptr(inGameState + Poe2.MouseOver.HostFromInGameState);
        if (host == 0) return 0;
        var sub = Ptr(host + Poe2.MouseOver.SubFromHost);
        if (sub == 0) return 0;
        return Ptr(sub + Poe2.MouseOver.EntityFromSub);
    }

    /// <summary>Resolve the world-anchored ground-label container (the <c>ItemsOnGroundLabelElement</c>) by a
    /// FLAGS-FINGERPRINT walk with backtracking from GameUi (<c>InGameState+0x300</c>), mirroring
    /// <see cref="Poe2Runeforge"/>'s panel resolution — child indices drift per patch, the Flags "role" bits
    /// don't, so each hop matches <c>(flags &amp; ~visibleBit) == fingerprint</c> and keeps whichever branch
    /// bottoms out at the labels container. The container persists per area but its children populate/empty
    /// as items drop/are looted, so a fresh walk every (throttled) scan self-heals. Returns 0 when the path
    /// can't be matched (not in game / layout changed). See <see cref="Poe2Offsets.GroundLabels"/>.</summary>
    public nint ResolveGroundLabelContainer(nint inGameState)
    {
        var controller = _ui.Resolve(inGameState).Controller;
        // Starting from any depth, the flags alone could match another window: with a controller the container must show text.
        return _ui.Find("ground labels", inGameState, host => WalkGroundLabels(host, 0) is var c && (!controller || ShowsText(c)) ? c : 0);
    }

    private bool ShowsText(nint el)
    {
        if (el == 0 || !ChildSpan(el, out var first, out var n)) return false;
        for (long i = 0; i < n; i++)
            if (Ptr(first + (nint)(i * 8)) is var c && UiVisible(c) && ReadStdWString(c + Poe2.UiElement.Text).Length >= 2) return true;
        return false;
    }

    private nint WalkGroundLabels(nint parent, int step)
    {
        var fps = Poe2.GroundLabels.ContainerFlagFingerprints;
        const uint visibleMask = 1u << Poe2.UiElement.FlagVisibleBit;
        if (step == fps.Length) return parent;             // matched the full fingerprint path → container
        if (!ChildSpan(parent, out var first, out var n)) return 0;
        var target = fps[step] & ~visibleMask;
        for (long i = 0; i < n; i++)
        {
            var child = Ptr(first + (nint)(i * 8));
            if (child == 0) continue;
            if (!_reader.TryReadStruct<uint>(child + Poe2.UiElement.Flags, out var flags)) continue;
            if ((flags & ~visibleMask) != target) continue;
            var deeper = WalkGroundLabels(child, step + 1);
            if (deeper != 0) return deeper;
        }
        return 0;
    }

    // ── internals ───────────────────────────────────────────────────────────

    /// <summary>RENDER-RATE live read of one already-known monster's world position + HP, reusing the
    /// component addresses cached by the last <see cref="Entities"/> walk (no component re-resolve, no map
    /// re-enumeration). This is what lets HP bars track a moving monster smoothly at the full frame rate
    /// while the expensive entity enumeration stays at world rate. Two tiny reads (12-byte position, 8-byte
    /// vital). Returns false if the entity isn't in the current area's cache or the position read fails.</summary>
    public bool TryLiveBar(nint entity, out Vector3 world, out int hpCur, out int hpMax)
    {
        world = default; hpCur = 0; hpMax = 0;
        if (!_renderAddr.TryGetValue(entity, out var render) || render == 0) return false;
        if (!_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out world)) return false;
        if (_lifeAddr.TryGetValue(entity, out var life) && life != 0
            && _reader.TryReadStruct<VitalStruct>(life + _healthOff, out var v)) { hpCur = v.Current; hpMax = v.Max; }
        return true;
    }

    /// <summary>The Render + Life component addresses cached for <paramref name="entity"/> by the most
    /// recent <see cref="Entities"/> walk (0 when not resolved). Lets the world thread CAPTURE these into
    /// an HP-bar spec so the RENDER thread can read the bar's live pos/HP via <see cref="TryLiveBarAt"/>
    /// on its OWN reader stack — no shared per-entity cache between threads. Returns false if no Render.</summary>
    public bool TryBarComponents(nint entity, out nint render, out nint life)
    {
        render = _renderAddr.GetValueOrDefault(entity);
        life = _lifeAddr.GetValueOrDefault(entity);
        return render != 0;
    }

    /// <summary>RENDER-RATE bar read from EXPLICIT component addresses (captured off the world thread's
    /// <see cref="Entities"/> walk via <see cref="TryBarComponents"/>), using THIS instance's reader +
    /// resolved Health offset. Touches no per-entity cache, so a render-thread <see cref="Poe2Live"/> can
    /// drive HP bars without sharing state with the world-thread instance. <paramref name="render"/> must
    /// be non-zero. Returns false on a failed position read.</summary>
    public bool TryLiveBarAt(nint render, nint life, out Vector3 world, out int hpCur, out int hpMax)
    {
        world = default; hpCur = 0; hpMax = 0;
        if (render == 0 || !_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out world)) return false;
        if (life != 0 && _reader.TryReadStruct<VitalStruct>(life + _healthOff, out var v)) { hpCur = v.Current; hpMax = v.Max; }
        return true;
    }

    private Vector3? EntityWorld(nint entity)
    {
        if (!_renderAddr.TryGetValue(entity, out var render))
        {
            render = ResolveComponent(entity, "Render");
            _renderAddr[entity] = render; // cache even if 0, to avoid re-walking
        }
        if (render == 0) return null;
        if (!_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out var w)) return null;
        return w;
    }

    private System.Numerics.Vector2? EntityGrid(nint entity)
        => EntityWorld(entity) is { } w ? new System.Numerics.Vector2(w.X / Poe2.WorldToGridRatio, w.Y / Poe2.WorldToGridRatio) : null;

    /// <summary>Chest opened state. The 2026-06-06 patch INVERTED this flag: Chest +0x168 is now 0
    /// while closed/openable and non-zero once opened/used (was the reverse). Validated live by diffing
    /// one rare chest closed-vs-opened — only +0x168 flipped (0→1; loot/interaction pointers nulled).
    /// A read failure returns not-opened (i.e. shows the chest): for chests, over-showing is far safer
    /// than silently hiding a real one — which is exactly the bug this flip caused.</summary>
    private bool ReadChestOpened(nint entity)
    {
        if (!_chestAddr.TryGetValue(entity, out var c)) { c = ResolveComponent(entity, "Chest"); _chestAddr[entity] = c; }
        if (c == 0) return false;
        return _reader.TryReadStruct<byte>(c + Poe2.ChestComponent.OpenState, out var b) && b != 0;
    }

    /// <summary>WorldToScreen matrix (16 floats, row-major). Null if unavailable.</summary>
    public float[]? CameraMatrix(nint inGameState)
    {
        var cam = Ptr(inGameState + Poe2.InGameState.Camera);
        if (cam == 0) return null;
        // Reuse the buffers — this runs every render frame; the result is consumed synchronously.
        if (_reader.TryReadBytes(cam + Poe2.Camera.WorldToScreenMatrix, _camBytes) != 64) return null;
        System.Buffer.BlockCopy(_camBytes, 0, _camMatrix, 0, 64);
        return _camMatrix;
    }

    private EntityCategory Categorize(nint entity)
    {
        if (_category.TryGetValue(entity, out var c)) return c;
        var meta = ReadMetadata(entity);
        _meta[entity] = meta;
        c = CategoryOf(meta);
        _category[entity] = c;
        return c;
    }

    /// <summary>What an entity is, by its metadata path alone.</summary>
    public static EntityCategory CategoryOf(string meta) => meta switch
        {
            // NPCs FIRST: friendly NPCs (Alva, vendors…) live under "Metadata/Monsters/NPC/…", so the
            // "/NPC/" check must precede "/Monsters/" or they'd be miscategorized as combat monsters
            // (and a Unique-rarity NPC would draw the enemy unique star). "/NPC/" is the NPC marker.
            _ when meta.Contains("/NPC/", StringComparison.Ordinal)         => EntityCategory.Npc,
            // Real combat monsters only — exclude on-death/aura effect carriers (MonsterMods),
            // player/ally summons, and invisible effect daemons. Those clutter the map and aren't
            // fight targets. (Friendly/hostile is applied at draw time via Positioned.Reaction.)
            _ when meta.Contains("/Monsters/", StringComparison.Ordinal) && IsNonCombat(meta) => EntityCategory.Other,
            _ when meta.Contains("/Monsters/", StringComparison.Ordinal)   => EntityCategory.Monster,
            _ when meta.Contains("/Characters/", StringComparison.Ordinal)  => EntityCategory.Player,
            // Real chests only — exclude breakable props (urns/vases/pots/etc.) under /Chests/.
            _ when meta.Contains("/Chests", StringComparison.Ordinal) && IsBreakableProp(meta) => EntityCategory.Other,
            _ when meta.Contains("/Chests", StringComparison.Ordinal)       => EntityCategory.Chest,
            _ when meta.Contains("Transition", StringComparison.Ordinal)    => EntityCategory.Transition,
            _ when meta.Contains("/Terrain/", StringComparison.Ordinal)     => EntityCategory.Object,
            _                                                              => EntityCategory.Other,
        };

    /// <summary>True for "/Chests/" entities that are destructible scenery (urns, vases, pots…) not loot chests.</summary>
    private static bool IsBreakableProp(string meta) =>
        meta.Contains("Urn", StringComparison.Ordinal) ||
        meta.Contains("Vase", StringComparison.Ordinal) ||
        meta.Contains("Pot", StringComparison.Ordinal) ||
        meta.Contains("Jar", StringComparison.Ordinal) ||
        meta.Contains("Sack", StringComparison.Ordinal) ||
        meta.Contains("Barrel", StringComparison.Ordinal) ||
        meta.Contains("Crate", StringComparison.Ordinal) ||
        meta.Contains("Debris", StringComparison.Ordinal) ||
        meta.Contains("Rubble", StringComparison.Ordinal) ||
        meta.Contains("Basket", StringComparison.Ordinal) ||
        meta.Contains("Coffin", StringComparison.Ordinal);

    /// <summary>True for "/Monsters/" entities that aren't real fight targets (effects / summons).</summary>
    private static bool IsNonCombat(string meta) =>
        meta.Contains("MonsterMods", StringComparison.Ordinal) ||
        meta.Contains("Tornado", StringComparison.OrdinalIgnoreCase) ||   // SandGolemancerTornado has a health pool (✓ live 2026-12-24)
        meta.Contains("Summoned", StringComparison.Ordinal) ||
        meta.Contains("/Daemon/", StringComparison.Ordinal) ||
        meta.Contains("Invisible", StringComparison.Ordinal);

    /// <summary>Resolve a component address by name via EntityDetails → ComponentLookUp (StdBucket) → ComponentList.</summary>
    private nint ResolveComponent(nint entity, string name)
    {
        var details = Ptr(entity + Poe2.Entity.EntityDetailsPtr);
        if (details == 0) return 0;
        var lookup = Ptr(details + Poe2.EntityDetails.ComponentLookUpPtr);
        if (lookup == 0) return 0;
        if (!_reader.TryReadStruct<StdVector>(entity + Poe2.Entity.ComponentList, out var compList)) return 0;
        var compCount = ((long)compList.Last - (long)compList.First) / 8;
        if (compCount is <= 0 or > 256) return 0;

        var bFirst = Ptr(lookup + Poe2.ComponentLookUp.NameAndIndexBucket);
        if (!_reader.TryReadStruct<nint>(lookup + Poe2.ComponentLookUp.NameAndIndexBucket + 8, out var bLast)) return 0;
        var entries = ((long)bLast - (long)bFirst) / Poe2.ComponentLookUp.EntryStride;
        if (bFirst == 0 || entries is <= 0 or > 256) return 0;

        for (long i = 0; i < entries; i++)
        {
            var e = bFirst + (nint)(i * Poe2.ComponentLookUp.EntryStride);
            var namePtr = Ptr(e);
            if (!_reader.TryReadStruct<int>(e + 8, out var index)) continue;
            if (index < 0 || index >= compCount) continue;
            if (_reader.ReadStringUtf8(namePtr, 32) != name) continue;
            return Ptr(compList.First + (nint)(index * 8));
        }
        return 0;
    }

    // ── Grand Expedition HUD ────────────────────────────────────────────────────────────────────────
    public const string ExpeditionHudName = "expedition_hud_display";

    /// <summary>Result of <see cref="ScanExpeditionUi"/>: the HUD "expedition_hud_display" element (0 = not found) and
    /// every visible UI text mentioning "Explosive", "Remnant", "Verisium" or "Expedition" (the map-mod lines, e.g. "44%
    /// increased [ContainsExpedition|Expedition] Explosive Placement Range", "All Verisium Remnants have at least 6 Rune
    /// slots" — the latter's exact wording is UNVERIFIED). The map mods are only available as these UI texts (no mod-id
    /// read path exists for area/logbook mods yet).</summary>
    public readonly record struct ExpeditionUiScan(nint HudElement, IReadOnlyList<string> ExplosiveTexts);

    /// <summary>One visible-pruned BFS over the UI tree (same shape as <see cref="ReadRitualRewards"/>) that finds the
    /// explosive-counter HUD element BY NAME (UiElement +0x98 — child indices drift) and collects the map-mod texts that
    /// mention explosives. Moderately expensive (thousands of nodes) → the caller throttles it and caches the element;
    /// read the count each tick with <see cref="ReadExpeditionExplosivesLeft"/>.</summary>
    public ExpeditionUiScan ScanExpeditionUi(nint inGameState, bool wantTexts)
    {
        var texts = new List<string>();
        var uiRoot = _ui.Root(inGameState);
        if (uiRoot == 0) return new ExpeditionUiScan(0, texts);
        const uint visBit = 1u << Poe2.UiElement.FlagVisibleBit;
        nint hud = 0;
        var queue = new Queue<nint>(); queue.Enqueue(uiRoot);
        var visited = new HashSet<nint>();
        while (queue.Count > 0 && visited.Count < 25000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            var visible = _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags) && (flags & visBit) != 0;
            if (!visible && el != uiRoot) continue;
            if (ChildSpan(el, out var f, out var nn))
                for (long k = 0; k < nn; k++) queue.Enqueue(Ptr(f + (nint)(k * 8)));
            if (hud == 0 && ReadStdWString(el + Poe2.UiElement.Name) == ExpeditionHudName) hud = el;
            if (wantTexts)
            {
                var t = ReadStdWString(el + Poe2.UiElement.Text);
                if (t.Length is >= 10 and <= 400 && !texts.Contains(t)
                    && (t.Contains("Explosive", StringComparison.OrdinalIgnoreCase) || t.Contains("Remnant", StringComparison.OrdinalIgnoreCase)
                        || t.Contains("Verisium", StringComparison.OrdinalIgnoreCase) || t.Contains("Expedition", StringComparison.OrdinalIgnoreCase)))
                    texts.Add(t);
            }
            else if (hud != 0) break;
        }
        return new ExpeditionUiScan(hud, texts);
    }

    /// <summary>Explosives remaining, read from the cached HUD element's subtree (first short all-digit text, e.g. "13").
    /// Returns -1 when the element no longer carries the HUD name (stale after a zone change) or no number was found.</summary>
    public int ReadExpeditionExplosivesLeft(nint hudElement)
    {
        if (hudElement == 0 || ReadStdWString(hudElement + Poe2.UiElement.Name) != ExpeditionHudName) return -1;
        var stack = new Stack<(nint el, int depth)>(); stack.Push((hudElement, 0));
        var seen = 0;
        while (stack.Count > 0 && seen++ < 96)
        {
            var (el, d) = stack.Pop();
            if (el == 0) continue;
            if (el != hudElement)
            {
                var t = ReadStdWString(el + Poe2.UiElement.Text);
                if (t.Length is > 0 and <= 3 && t.All(char.IsDigit) && int.TryParse(t, out var n)) return n;
            }
            if (d < 6 && ChildSpan(el, out var f, out var nn))
                for (var k = nn - 1; k >= 0; k--) stack.Push((Ptr(f + (nint)(k * 8)), d + 1));
        }
        return -1;
    }

    /// <summary>Read an entity's metadata path: EntityDetails(+0x08) → name StdWString(+0x08).</summary>
    private string ReadMetadata(nint entity)
    {
        var details = Ptr(entity + Poe2.Entity.EntityDetailsPtr);
        if (details == 0) return string.Empty;
        return ReadStdWString(details + Poe2.EntityDetails.Name);
    }

    private string ReadStdWString(nint addr)
    {
        if (!_reader.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 1024) return string.Empty;
        if (len < 8) return _reader.ReadStringUtf16(addr, len);
        var ptr = Ptr(addr);
        return ptr == 0 ? string.Empty : _reader.ReadStringUtf16(ptr, len);
    }

    /// <summary>Safe pointer read: 0 on failure or implausible (non-user-mode) value.</summary>
    private nint Ptr(nint addr)
    {
        if (!_reader.TryReadStruct<nint>(addr, out var p)) return 0;
        var u = (ulong)p;
        return (u < 0x10000 || u > 0x7FFFFFFFFFFF) ? 0 : p;
    }
}
