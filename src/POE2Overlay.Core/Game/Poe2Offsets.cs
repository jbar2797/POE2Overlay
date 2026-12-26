namespace POE2Overlay.Core.Game;

/// <summary>
/// PoE2 memory offsets — the going-forward source of truth, sourced from the GameHelper2
/// <c>GameOffsets/</c> dump and validated against the live client where marked ✓.
///
/// <para>This is separate from the legacy PoE1-shaped <see cref="KnownOffsets"/> (which the
/// overlay still references and which is being migrated). As each PoE2 structure is validated
/// here, the corresponding overlay reader is rechained to use it.</para>
///
/// Markers: ✓ = confirmed against live PoE2; (GH2) = from GameHelper2, not yet live-checked;
/// ✗ = transcribed from a third-party IDA dump (a private fork), NOT yet validated against our
/// live client and NOT yet wired into any read path. Validate via the Research probes before using
/// any ✗ offset — patch drift means these may be wrong for the current build.
/// </summary>
public static class Poe2
{
    /// <summary>The versions of the game this table was checked against (<see cref="ProcessHandle.Build"/>, printed by Research <c>--patch-check</c>). Only to
    /// say so in the panel and in the reports: the overlay checks every reading in any version. Steam, Epic and the standalone game are different builds.</summary>
    public static readonly string[] CheckedBuilds = ["6B2C9CCA-5406000"];

    /// <summary>Tile→world = 250, tile→grid = 23 ⇒ world/grid ratio ≈ 10.8696. ✓</summary>
    public const float WorldToGridRatio = 250f / 23f;

    /// <summary>Conservative network-bubble radius in grid units (GH2 uses 150). </summary>
    public const int NetworkBubbleGrid = 150;

    /// <summary>
    /// GameState root — found via the "Game States" AOB pattern (<see cref="AobPatterns"/>).
    /// Holds the array of game-state slots; one of them is InGameState.
    /// </summary>
    public static class GameState
    {
        public const int CurrentStatePtr = 0x10;  // 1.0 Steam: active-state vector, observed at login
        public const int States          = 0x50;  // 1.0 Steam: state interface pointers (first qword of each pair)
        public const int StateSlotStride = 0x10;   // each slot is StdTuple2D<IntPtr> (ptr + extra)
        public const int StateSlotCount  = 13;
    }

    /// <summary>
    /// InGameState interface. The active-state vector and the state array both store the
    /// interface pointer as the first qword of each entry.
    /// </summary>
    public static class InGameState
    {
        public const int AreaInstanceData = 0x290; // 1.0 Steam: area pointer on the state interface (+0x2A0 on its owner)
        public const int UiRoot           = 0x308; // 1.0 Steam candidate: in-game UI getter; validate map subtree
        public const int Camera           = 0x328; // 1.0 Steam candidate: camera controller; validate projection separately
        public const int WorldData        = 0x310; // (GH2-drift) → WorldData (area name + camera) — TBD
        public const int UiRootStructPtr  = 0x340; // (GH2-drift) reads 0 here — TBD
    }

    /// <summary>The controller's interface. It takes the place of the mouse and keyboard one in <see cref="InGameState.UiRoot"/> when the
    /// input changes. ✓ live 2026-12-24 (Research <c>--controller-ui</c>).</summary>
    public static class ControllerUi
    {
        public const string PanelsParent = "panels_parent";   // element name: holds the open windows, inside a child of the root
    }

    public static class UiRootStruct
    {
        public const int UiRootPtr = 0x5A8; // (GH2)
        public const int GameUiPtr = 0xBF0; // (GH2)
    }

    /// <summary>Per-area container for metadata, player, entity maps, and terrain.</summary>
    public static class AreaInstance
    {
        public const int AreaInfoPtr      = 0x0A8;  // 1.0 Steam (upstream): row pointer consumed by the area transition logger. Pre-1.0 fork: 0xA0.
        public const int LocalPlayers     = 0x5D0;  // 1.0 Steam (upstream): vector of local-player entities; first inline entry at +0x5E8. Pre-1.0 fork: LocalPlayer 0x5D8.
        public const int ServerDataPtr    = 0x5C8;  // 1.0 Steam (upstream): server-data accessors read this field. Pre-1.0 fork: 0x5B8.
        public const int AwakeEntities    = 0x750;  // 1.0 Steam (upstream) candidate: first entity-tree sentinel. Pre-1.0 fork: 0x718.
        public const int SleepingEntities = 0x760;  // 1.0 Steam (upstream) candidate: second entity-tree sentinel. Pre-1.0 fork: 0x728.
        public const int TerrainMetadata  = 0x940;  // 1.0 Steam (upstream): inline terrain constructor; grid vectors retain 0xD0..0x118. Pre-1.0 fork: 0x8F8.
        public const int CurrentAreaLevel = 0x0D0;  // ✓ live 2026-12-24: 80 in a map the game calls "Monster Level: 80". It was 0xCC, which reads 0 now. Pre-1.0 fork: 0xC4.
        public const int InstanceSequence = 0x8E0;  // 1.0 Steam (upstream): incrementing client counter copied by the area constructor
    }

    /// <summary>
    /// A WorldAreas.dat row, reached via <see cref="AreaInstance.AreaInfoPtr"/>. Both fields are raw
    /// (unaligned) pointers to NUL-terminated UTF-16 — they are NOT std::wstring. ✓ live 2026-09-05.
    /// <para>Before the 2026-09-05 league patch the reader assumed Name sat immediately after Code's
    /// terminator; the row now pads between them, so read Name through its own pointer.</para>
    /// </summary>
    public static class AreaInfo
    {
        public const int Code = 0x00; // ✓ → UTF-16 area code (e.g. "P3_3")
        public const int Name = 0x08; // ✓ → UTF-16 display name (e.g. "Glacial Tarn")
    }

    /// <summary>Entity StdMap conventions for the awake and sleeping maps.</summary>
    public static class EntityList
    {
        public const int StdMapSize = 0x10; // each StdMap is {Head ptr, int Size, pad} = 16 bytes
        /// <summary>Entity ids below this are real entities; above are visuals/decorations (GH2 filter). ✓ confirmed live.</summary>
        public const uint VisualIdThreshold = 0x40000000;
    }

    /// <summary>std::map node: Left/Parent/Right ptrs, Color, IsNil byte, then Data{Key,Value} @ +0x20.</summary>
    public static class StdMapNode
    {
        public const int Left   = 0x00;
        public const int Parent = 0x08;
        public const int Right  = 0x10;
        public const int IsNil  = 0x19; // bool
        public const int Data   = 0x20; // Key (EntityNodeKey: uint id + pad = 8 bytes), then Value (IntPtr EntityPtr)
        public const int KeyId  = 0x20; // uint entity id
        public const int ValueEntityPtr = 0x28; // IntPtr
    }

    /// <summary>An Entity object.</summary>
    public static class Entity
    {
        public const int EntityDetailsPtr = 0x08; // ✓ → EntityDetails
        public const int ComponentList    = 0x10; // ✓ StdVector of component pointers (8-byte elems)
        public const int Id               = 0x88; // ✓ uint. 2026-09-05: was 0x80 (which read 0 for the local player — that was the drift, not a quirk).
        public const int IsValid          = 0x8C; // ✓ byte. 2026-09-05: was 0x84.
    }

    public static class EntityDetails
    {
        public const int Name              = 0x08; // ✓ StdWString — metadata path (e.g. Metadata/Characters/<Class>/<Variant>)
        public const int ComponentLookUpPtr = 0x28; // ✓ → ComponentLookUp
    }

    /// <summary>ComponentLookUp: a StdBucket of (NamePtr, Index) at +0x28; index → ComponentList[index].</summary>
    public static class ComponentLookUp
    {
        public const int NameAndIndexBucket = 0x28; // ✓ StdBucket; its Data StdVector starts here
        public const int EntryStride        = 0x10; // ✓ {IntPtr NamePtr; int Index; int pad}
    }

    // ── Components (offsets from the component object base) ───────────────────

    /// <summary>Life — ✓ re-validated live 2026-06-04 after the patch (980/980 HP, 427 mana, 274 ES).
    /// The vital blocks slid (each grew ~8 bytes): Health 0x1A8→0x1B0, Mana 0x1F8→0x208, ES 0x230→0x248.
    /// The VitalStruct's internal layout (Max@+0x2C, Current@+0x30) was UNCHANGED — only these
    /// per-vital offsets moved. (Prior build: 442/442 HP, 271 mana, 186/186 ES at 0x1A8/0x1F8/0x230.)</summary>
    public static class Life
    {
        public const int Owner        = 0x008; // ComponentHeader.EntityPtr (back-pointer to entity)
        public const int Health       = 0x1B0; // ✓ VitalStruct (was 0x1A8 pre-patch)
        public const int Mana         = 0x208; // ✓ VitalStruct (was 0x1F8 pre-patch)
        public const int EnergyShield = 0x248; // ✓ VitalStruct (was 0x230 pre-patch)
    }

    /// <summary>VitalStruct — ✓ (Max/Current confirmed). Reuse <see cref="VitalStruct"/> for reads.</summary>
    public static class Vital
    {
        public const int ReservedFlat = 0x10;
        public const int Regen        = 0x28;
        public const int Max          = 0x2C; // ✓
        public const int Current      = 0x30; // ✓
    }

    /// <summary>Render component.</summary>
    public static class Render
    {
        public const int CurrentWorldPosition = 0x138; // ✓ Vector3 (X,Y,Z); grid = XY / WorldToGridRatio
        public const int ModelBounds          = 0x144; // candidate (3 floats right after world pos)
    }

    /// <summary>Player component — character name + level. ✓ validated (name StdWString, level byte 27).</summary>
    public static class PlayerComponent
    {
        public const int Name  = 0x1B0; // ✓ StdWString
        public const int Level = 0x204; // ✓ byte (low byte of a u32 slot)
    }

    /// <summary>Camera controller offsets for Steam 1.0. The duplicate matrix was observed at login.</summary>
    public static class Camera
    {
        // The matrix is stored duplicated (two identical 0x40-byte copies back-to-back); the first
        // copy is at +0x1A0. Row-major Matrix4x4; screen = project(world * M). Validated visually.
        public const int WorldToScreenMatrix = 0x190;
        public const int Zoom = 0x510; // initialized to 1.0 and observed at login; check live zoom
    }

    /// <summary>MinimapIcon component — present on entities the game marks as map POIs (waypoints,
    /// checkpoints, league encounters…). <see cref="CompletedState"/> is an int the game flips when a
    /// repeatable encounter is finished: it then FADES the icon rather than removing it. ✓ validated
    /// live on an Expedition2Encounter — 0 while not-started/ready/active/looting, 1 after the reward
    /// was claimed. Read it live (don't cache the value): the component stays put; only the flag flips.</summary>
    public static class MinimapIcon
    {
        public const int CompletedState = 0x10; // ✓ int — 0 = active/shown, non-zero = completed/faded

        /// <summary>✓ (validated live 2026-12-19, Lush Isle) pointer to the entity's MinimapIcons.dat row; row
        /// <c>+0x00</c> → UTF-16 icon id. 0 on ordinary Expedition markers. Grand Expedition chests (all
        /// <c>Metadata/MiscellaneousObjects/Expedition/ExpeditionMarker</c>) carry RewardChestCurrencyRare /
        /// RewardChestUnique / RewardChestMaps / RewardChestRunes / RewardChestCurrency / RewardChestGeneric;
        /// remnants show Expedition2RemnantActive, the detonator ExpeditionDetonator, an ExpeditionRelic
        /// ExpeditionPOI. Static per entity → read once (<c>Poe2Live.ReadMinimapIconId</c>).</summary>
        public const int IconRow = 0x20;
    }

    /// <summary>StateMachine component — drives stateful devices. Its listener vector at
    /// <see cref="ListenerVec"/> registers the device's RuneStation (see <see cref="RuneStation"/>).</summary>
    public static class StateMachine
    {
        public const int ListenerVec = 0x20; // ✓ StdVector {first,last} of listener-node ptrs
        /// <summary>✓ live 2026-12-23 → int64 array, one per state in the order the .ot declares them. A breach has only
        /// encounter_state: 0 closed, 1 expanding, 2 enraged, 3 and 4 over (names from BrequelInitiator.ot). A ritual altar starts with
        /// current_state: 0 monsters around, 1 ready, 2 running, 3 over, 4 over and Favours opened; on RitualRuneInteractable the
        /// second is interaction_enabled, still 1 after the end only on the last altar, where the Favours are bought. The breach you defend
        /// (BrequelStabiliser.ot): interaction_state (0 can interact, 1 cannot), then bomb_defence: 0 inactive, 1 running, 2 succeeded, 3 failed.
        /// The expedition detonator: activated, light_colour, explosives_placed (✓ 0,0,0 live 2026-12-24 with nothing placed).</summary>
        public const int States = 0x160;
    }

    /// <summary>RuneStation — the heap object behind a runeshape-monolith device (the persistent
    /// <c>Metadata/MiscellaneousObjects/Expedition2/Expedition2Encounter</c> entity, the one carrying the
    /// MinimapIcon POI). NOT an entity/component: it's reached from the device via
    /// device→StateMachine→listener-vec → <c>station = *(node) − <see cref="ListenerSub"/></c>, verified by
    /// <c>*(station + <see cref="Owner"/>) == device</c>. Exposes the monolith's hole count + anchor rune
    /// WITHOUT opening the panel (and persists out of the network bubble → readable area-wide).
    /// ✓ validated live 2026-06-20 (Research <c>--monolith</c>): N=3, anchor rune index 12 ("Cyclonic").</summary>
    public static class RuneStation
    {
        public const int Owner       = 0x10; // ✓ → device entity (verification)
        public const int AnchorRef   = 0x28; // ✓ → Expedition2Runes row ptr (0 = no anchor → "unique" monolith)
        public const int AnchorHolder= 0x30; // ✓ → holder; (+0x28 → rune-table ptr; *ptr = per-area table base)
        public const int HoleCount   = 0x38; // ✓ int N — the authoritative recipe hole count ("slots")
        public const int AnchorPos   = 0x3c; // ✓ int — anchor hole index (0-based)
        public const int ListenerSub = 0xA0; // ✓ listener node ptr = station + 0xA0 (2026-06-25 patch shifted +0x08, was 0x98; re-validated live: N=4 Tidal @ hole 3)
        public const int RuneStride  = 0x7C; // ✓ Expedition2Runes row stride (anchorIdx = (rowPtr-base)/stride). 1.0 (2026-12-17): 0x68→0x7C (re-validated live: deltas 992/1736/3348/868 = Arcane 8 / Tidal 14 / Ward 27 / Adaptive 7). Row +0x00 = UTF-16 rune name (used as the primary decode; stride is the fallback)
        public const int RuneCount   = 34;   // ✓ Expedition2Runes rows 0..33
        // 1.0 Grand Expedition fields (✓ live 2026-12-19, Research --expedition-probe, 9 remnants + 2 Liquid Verisium rerolls):
        public const int Propagate   = 0x40; // ✓ StdVector<int32> {first,last} — 0-based hole indices whose runes propagate down the chain (1-2 entries)
        public const int FixedFlag   = 0x5C; // ✓ byte — 1 = rerolled by Liquid Verisium (reward locked, not choosable)
        public const int RecipeRef   = 0x60; // ✓ UNALIGNED ptr → Expedition2Recipes row of the current/selected (or rerolled) recipe
    }

    /// <summary>Expedition2Recipes.dat row (reached via <see cref="RuneStation.RecipeRef"/>). Packed dat row → fields are
    /// unaligned. ✓ live 2026-12-19: "4SlotRuneofReach1" [Earth·Electrocuting·Cold·Gasp], "3SlotBlacksmithsWhetstone6".</summary>
    public static class Expedition2Recipe
    {
        public const int Id          = 0x00; // ✓ → UTF-16 recipe id (matches expedition2_recipes.json "id")
        public const int RuneList    = 0x08; // ✓ dat list {u64 count, ptr} of 16-byte FKs (row ptr, file ptr) → Expedition2Runes rows, slot order
        public const int RuneKeyStride = 0x10;
        public const int RewardCount = 0x3C; // ✓ int reward stack count (live row bytes 2026-12-19: +0x20 size, +0x28 = 100, +0x2C/+0x34 reward FK, +0x3C count = 6 for "...Whetstone6"; the +0x44 noted earlier reads 0)
    }

    /// <summary>"Monolith" component of the essence crystal entity (<c>Metadata/MiscellaneousObjects/Monolith</c>,
    /// carries a MinimapIcon). The imprisoned rare is a SEPARATE monster entity at the same grid position.
    /// All row pointers below are UNALIGNED (fine for RPM). ✓ validated live 2026-12-17 (game 1.0): 5 entries,
    /// e.g. Essences row → BaseItemTypes row → id "Metadata/Items/Currency/CurrencyGreaterEssenceAttack",
    /// name "Greater Essence of Battle"; monster "Metadata/Monsters/KaruiJadeSpearSpirit/KaruiJadeSpearSpiritFemale".</summary>
    public static class EssenceMonolith
    {
        public const string ComponentName = "Monolith";
        public const string EntityMetadata = "Metadata/MiscellaneousObjects/Monolith";
        public const int EssenceVec     = 0xC8; // ✓ StdVector {begin,end} of 0x10-byte entries
        public const int EntryStride    = 0x10; // ✓ entry +0x00 → Essences.dat row, +0x08 → dat file object
        public const int MonsterVariety = 0xE0; // ✓ → MonsterVarieties row; row +0x00 → UTF-16 monster metadata id
        public const int EssenceBaseItem = 0x00; // ✓ Essences row +0x00 → BaseItemTypes row
        public const int BaseItemId     = 0x00; // ✓ BaseItemTypes row +0x00 → UTF-16 metadata id
        public const int BaseItemName   = 0x20; // ✓ BaseItemTypes row +0x20 → UTF-16 display name
    }

    /// <summary>ObjectMagicProperties component — monster/chest rarity.</summary>
    public static class ObjectMagicProperties
    {
        // ✓ validated live across 21 monsters (values 0 and 2 seen). Enum: 0=Normal,1=Magic,2=Rare,3=Unique.
        public const int Rarity = 0x144;

        // ⚠ affix-mod vector (the rolled monster modifiers — auras/buffs like MonsterPhysicalDamageAura1).
        // std::vector at +0x168; element stride 0x20, record pointer at element+0x8, mod-id UTF-16 string
        // at record+0x0. Validated live 2026-06-11 across Magic/Rare/Unique (Research --mods); the seed
        // matched what the brute-force discovery found on every monster. NOT yet ✓-tier — one patch's
        // evidence — and patch-volatile, so the overlay reads it but Research --mods re-discovers on drift.
        // (+0x150 is the rarity/tier PLACEHOLDER vector — MonsterRare/Magic/Unique{N} filler — not affixes.)
        public const int Mods = 0x168;
        public const int ModElemStride = 0x20;
        public const int ModRecordPtr = 0x8;   // element + this → mod record pointer
        public const int ModIdString = 0x0;    // record + this → POINTER to the UTF-16 mod id (always deref, even when 0)
    }

    /// <summary>WorldItem component — wraps a dropped item on the ground. ⚠ validated live 2026-06-12
    /// (Research --item) on a dropped unique staff: the container entity is "Metadata/MiscellaneousObjects/
    /// WorldItem"; its WorldItem component +0x28 points to the actual item entity (its own
    /// EntityDetails/ComponentList, metadata "Metadata/Items/...").</summary>
    public static class WorldItemComponent
    {
        public const int ItemEntity = 0x28; // ⚠ → inner item entity
    }

    /// <summary>RenderItem component (on the inner item entity) — the item's 2D art. ⚠ validated live
    /// 2026-06-12: +0x28 is a pointer to the UTF-16 .dds resource path (e.g.
    /// "Art/2DItems/Weapons/.../Uniques/Earthbound.dds"). The basename ("Earthbound") is the price-lookup
    /// key — it matches poe2scout's IconUrl basename. NB: RenderItem also lists socketed-gem art at later
    /// offsets, so take the FIRST entry (the item's own art).</summary>
    public static class RenderItemComponent
    {
        public const int ResourcePath = 0x28; // ⚠ → UTF-16 .dds art path
    }

    /// <summary>Base component (on the inner item entity) — the item's BASE TYPE, including the rendered
    /// display name. ✓ validated live 2026-06-20 (Research --itemdump on a dropped Greater Orb of
    /// Augmentation): <c>Base +0x10</c> → a row whose <c>+0x30</c> is a pointer to the UTF-16 display name
    /// ("Greater Orb of Augmentation"); <c>Base +0x18</c> → the BaseItemTypes row (+0x00 internal id
    /// "CurrencyAddModToMagic2", +0x08 .dds art, +0x10 .ao). The display name is the price-lookup key for
    /// NON-uniques (currency/runes/essences/…), which the shared .dds art can't disambiguate across tiers.</summary>
    public static class BaseComponent
    {
        public const int NameRow        = 0x10; // → row carrying the rendered display name
        public const int RowDisplayName = 0x30; // row + this → UTF-16 display base-type name
        public const int Flags = 0xC7;          // byte; bit 0 = corrupted (⚠ one corrupted item in the 2026-12-24 check, 12 clean ones)
        public const byte CorruptedBit = 0x01; public const byte TwiceCorruptedBit = 0x40;   // the game's "Twice Corrupted": set on the one such item seen (a gem), clear on 51 others
    }

    /// <summary>Mods component (on items) — rarity lives at a DIFFERENT offset than ObjectMagicProperties.
    /// ⚠ validated live 2026-06-12 on a dropped unique (read 3 = Unique). Matches GameHelper2's
    /// ModsAndObjectMagicProperties (Rarity at the sub-struct's +0x94; for the item Mods component the
    /// sub-struct is at +0x00, so rarity = +0x94). Enum 0=Normal,1=Magic,2=Rare,3=Unique.</summary>
    public static class ModsComponent
    {
        public const int Rarity = 0x94;     // ✓ int (0=Normal,1=Magic,2=Rare,3=Unique)
        public const int Identified = 0x90; // ✓ int — 1 = identified, 0 = unidentified. Validated live
                                            // 2026-06-12 by diffing an identified unique (Earthbound=1) vs
                                            // an unidentified one (Keelhaul=0) on the ground.
        // Affix mod vectors — AllModsType (GH2) lives at the sub-struct's +0xA0, each a StdVector of
        // ModArrayStruct (stride 0x40). A record's ModsPtr (+0x28) → Mods.dat row whose first qword →
        // UTF-16 internal mod id ("UniqueGiantsBlood1"). ✓ validated live 2026-06-16 against the
        // identified unique gloves "Treefingers Riveted Mitts" (read UniqueGiantsBlood1 + 5 more) and
        // equipped rares/uniques (explicit + implicit ids matched the worn gear).
        public const int ImplicitMods = 0xA0; // ✓ StdVector<ModArrayStruct>
        public const int ExplicitMods = 0xB8; // ✓ StdVector<ModArrayStruct>
        public const int EnchantMods  = 0xD0; // ✓ StdVector<ModArrayStruct>
        public const int ModArrayStride = 0x40; // ✓ sizeof(ModArrayStruct)
        public const int ModRecordPtr   = 0x28; // ✓ element + this → Mods.dat row
        public const int ModRecordIdPtr = 0x00; // ✓ row's first qword → UTF-16 internal mod id
        // ✓ 2026-12-24 against a character import: levels on 12 of 12 items, origin on 36 of 36 modifiers.
        public const int ModOrigin = 0x38;      // byte in the record: 1 desecrated, 2 crafted, 8 fractured, 0 none
        public const int ItemLevel = 0x240;     // int
        public const int RequiredLevel = 0x244; // int, with the modifiers' own requirements
    }

    /// <summary>Stack component (on stackable items) — current stack count. ✓ validated live 2026-06-16
    /// (currency/gem stacks in the player inventory read their true counts; matches GH2 StackOffsets).</summary>
    public static class StackComponent
    {
        public const int Count = 0x18; // ✓ int — current stack size
    }

    /// <summary>✓ 2026-12-24: 12 of 12 items.</summary>
    public static class QualityComponent { public const int Value = 0x18; }
    /// <summary>The gem's own level, without levels from gear. ✓ 2026-12-24: 11 gems against a character import.</summary>
    public static class SkillGemComponent { public const int Level = 0x24; public const int LevelBonus = 0x34; }   // Bonus = "+1 Level from Corruption": 1 on the one corrupted gem seen (21 in the game), 0 on 16 others

    /// <summary>Player inventory chain. ✓ validated live 2026-06-16 (--inventory): every inventory
    /// (equipment + backpack + flasks + stash-style) resolved with correct box dimensions and items.
    /// Chain: AreaInstance +0x580 → ServerData; ServerData +0x48 → StdVector PlayerServerData, [0] →
    /// ServerDataStructure; ServerDataStructure +0x320 → StdVector PlayerInventories (InventoryArrayStruct,
    /// stride 0x18). Each InventoryArrayStruct: +0x00 int InventoryId (Inventories.dat index: 1=Main,
    /// 2=BodyArmour, 3=Weapon1, 5=Helm, 6=Amulet, 7/8=Rings, 9=Gloves, 10=Boots, 11=Belt, 12=Flask…),
    /// +0x08 ptr InventoryStruct, +0x10 ptr (= +0x08 − 0x10, the fingerprint invariant).</summary>
    public static class ServerData
    {
        public const int League = 0x22E0;  // ✓ Steam 1.0: std::wstring current league ("Early Access" checked live)
        public const int PlayerServerDataVec = 0x48;  // ✓ StdVector<IntPtr>; [0] → ServerDataStructure
        public const int PlayerInventoriesVec = 0x320; // ✓ (on ServerDataStructure) StdVector<InventoryArrayStruct>
        public const int InvArrayStride = 0x18;        // ✓ sizeof(InventoryArrayStruct)
        public const int InvArrayId     = 0x00;        // ✓ int InventoryName index
        public const int InvArrayPtr    = 0x08;        // ✓ → InventoryStruct
        public const int FlaskInventory = 12;          // ✓ InvArrayId of the belt: life flask, mana flask, then the charms
    }

    /// <summary>InventoryStruct — one grid inventory. ✓ validated live 2026-06-16. TotalBoxes (X,Y) at
    /// +0x150; ItemList (StdVector of InventoryItemStruct pointers, length = X·Y) at +0x170.</summary>
    public static class Inventory
    {
        public const int TotalBoxesX = 0x150; // ✓ int columns
        public const int TotalBoxesY = 0x154; // ✓ int rows
        public const int ItemListVec = 0x170; // ✓ StdVector<IntPtr→InventoryItemStruct>
        public const int ServerRequestCounter = 0x1E8; // (GH2) int
    }

    /// <summary>InventoryItemStruct — links a grid slot to an item entity. ✓ validated live 2026-06-16.
    /// Duplicate Item pointers across cells = a multi-cell item (de-dup by item address).</summary>
    public static class InventoryItem
    {
        public const int Item      = 0x00; // ✓ → item Entity (ItemBase/ComponentList; meta "Metadata/Items/…")
        public const int SlotStartX = 0x08; // ✓ int
        public const int SlotStartY = 0x0C; // ✓ int
        public const int SlotEndX   = 0x10; // ✓ int
        public const int SlotEndY   = 0x14; // ✓ int
    }

    /// <summary>Charges component of a flask or charm. ✓ live 2026-12-25 on a life and a mana flask (75 of 75, 10 for each use).</summary>
    public static class ChargesComponent { public const int Kind = 0x10; public const int Current = 0x18; public const int KindMax = 0x10; public const int KindPerUse = 0x18; }

    /// <summary>Buffs component: what is on an entity now. Vector of pointers; +0x08 of each → its BuffDefinitions row → UTF-16 id. ✓ live 2026-12-25 (11 on the player).</summary>
    public static class BuffsComponent { public const int Effects = 0x160; public const int EffectRow = 0x08; }

    /// <summary>Sockets component (on socketable items) — socketed runes/soul-cores/gems as item-entity
    /// pointers. ⚠ one observation 2026-06-16 (--itemdump on a rare body armour with 2 Lesser Life Runes):
    /// owner back-ptr at +0x08 (ComponentHeader.EntityPtr); the two socketed RuneLifeLesser entities read
    /// as consecutive inline pointers at +0x30 / +0x38. Whether that's a fixed inline array or a small-buffer
    /// StdVector — and the empty-socket representation — needs cross-validation on items with other socket
    /// counts (the lone +0x98 hit was likely an unrelated neighbour pointer).</summary>
    public static class SocketsComponent
    {
        public const int Owner          = 0x08; // ComponentHeader.EntityPtr
        public const int SocketedItems  = 0x30; // ✓ 2026-12-24: one pointer per socket (+0x30, +0x38, …), 0 = empty
        public const int Kinds          = 0x60; // ✓ 2026-12-24: StdVector<byte>, one byte per socket
    }

    /// <summary>Stats / LocalStats component — aggregated stat (key,value) pairs. ⚠ observed 2026-06-16.
    /// A StatArrayStruct is {int statIndex; int value}; the vector of them was found at +0x20 on an item's
    /// LocalStats component (read [131 = 18] = +18 local Energy Shield on the body armour). statIndex maps
    /// 1:1 to GameHelper2's GameStats enum (value = Stats.dat row index + 1, e.g. 131 = local_energy_shield),
    /// and that enum's ordering MATCHES our live build — so statIndex → stat-id string is solved via a ported
    /// GameStats table. NB: only LOCAL stats live on an item; global mods (life/resist) only aggregate onto
    /// the character's Stats component once equipped. GH2 chain for the character Stats component:
    /// +0x160 → StatsStructInternal, Stats StdVector @ +0xF8 (StatArrayStruct stride 0x08).</summary>
    public static class StatsComponent
    {
        public const int StatArrayStride = 0x08; // ✓ {int statIndex; int value}
        // ⚠ item LocalStats: a {key,value} StdVector observed at component +0x20 (one entry). Character
        // Stats: StatsChangedByItemsPtr @ +0x160 → StatsStructInternal; its Stats vec @ +0xF8 (GH2).
        public const int ItemLocalStatsVec = 0x20;  // ⚠ (one observation)
        public const int StatsChangedByItemsPtr = 0x160; // (GH2) → StatsStructInternal
        public const int StatsStructStatsVec     = 0xF8;  // (GH2) StdVector<StatArrayStruct>
    }

    /// <summary>Chest component. ✓ OpenState @ +0x168 — the offset is stable, but the 2026-06-06 patch
    /// INVERTED its polarity: now 0 = closed/openable, non-zero = opened/used (was 1=closed/0=opened,
    /// per the 2026-06-03 read). Re-validated live by diffing a rare chest closed-vs-opened (+0x168
    /// flipped 0→1). The fork's extra sub-offsets did NOT survive validation on our build.</summary>
    public static class ChestComponent
    {
        public const int OpenState       = 0x168; // ✓ 0 = closed/openable, non-zero = opened/used (polarity flipped 2026-06-06)
        // ⚠ INVALID on our build (live 2026-06-03, G3_3): 0x20/0x21/0x25 read 184/7/127 — identical
        // across a magic AND a normal chest, sitting inside pointer bytes (component header). The
        // fork's IDA offsets drifted; the real Locked/Large flags need rediscovery (--validate).
        public const int OpeningDestroys = 0x20;  // ⚠ INVALID — pointer-field garbage; do not use
        public const int Large           = 0x21;  // ⚠ INVALID — pointer-field garbage; do not use
        public const int Locked          = 0x25;  // ⚠ INVALID — pointer-field garbage; do not use
    }

    /// <summary>Monster component (name confirmed live: "Monster"). ⚠ The fork's IsBoss did NOT
    /// validate: a Unique boss ("Mighty Silverfist", QuadrillaBoss) still read 0 at +0x27 because the
    /// byte is the high byte of a pointer at +0x20 (2026-06-03). Use Rarity == Unique (✓ validated) to
    /// flag bosses/uniques instead — IsBoss here is both wrong and redundant.</summary>
    public static class MonsterComponent
    {
        public const int IsBoss = 0x27; // ⚠ INVALID — pointer high-byte, 0 even for a Unique boss; use Rarity
    }

    /// <summary>Targetable component. ✓ live 2026-12-24 over 1981 hostile monsters: 1 on everything the player could hit (corpses too),
    /// on closed chests (0 once opened) and on shrines; 0 on daemons, tormented spirits and pets. Pure effects may have no component.</summary>
    public static class Targetable
    {
        public const int IsTargetable       = 0x69; // ✓ byte bool
        public const int IsTargetedByPlayer = 0x6B; // ✓ byte bool: 1 only on what the player is aiming at
    }

    /// <summary>Pathfinding component (name confirmed live: "Pathfinding"). BaseSpeed PLAUSIBLE —
    /// read varying values ~1183–1338 across monsters (2026-06-03), looks like a real per-monster int,
    /// but the "speed / 0 ⇒ immobile" semantics are unconfirmed. Flying suspect (read 4/5, not a bool).</summary>
    public static class PathfindingComponent
    {
        public const int BaseSpeed = 0xEC; // ✗ int — plausible (varies per monster); semantics unconfirmed
        public const int Flying    = 0xE5; // ⚠ suspect — read 4/5, not a clean bool
    }

    /// <summary>AreaTransition component. ✗ IDA-sourced, NOT yet validated (no transitions in the
    /// validation sample). Validate via <c>--validate</c> near a zone exit before use.</summary>
    public static class AreaTransitionComponent
    {
        public const int GracePeriod   = 0x18; // ✗ float — unvalidated
        public const int TeleportDelay = 0x1C; // ✗ float — unvalidated
    }

    /// <summary>Positioned component.</summary>
    public static class Positioned
    {
        // ✓ validated live: player (friendly) = 0x01, hostile MastodonBoss = 0x00.
        // GameHelper2 rule: IsFriendly = (Reaction & 0x7F) == 1.
        public const int Reaction = 0x1E0;

        // ✓ validated live (presence buff on/off sweep, Research --presence): the presence
        // area-of-effect scalar. Float, defaults to 1.0; a "+20% Presence AoE" buff drove it to
        // 1.0 from a ~0.92 base (≈ √1.2 radius scaling), and it tracked the buff on→off→on with
        // nothing else moving. Effective presence radius = base radius × this scalar.
        public const int PresenceAoeScale = 0x2A0;
    }

    /// <summary>
    /// TerrainStruct. Prior live sample: TotalTiles (54,48) → 2592 tiles
    /// (matches TileDetails count); walkable grid 685584 bytes; BytesPerRow 621 → cellsPerRow 1242;
    /// grid 1242×1104 = (54×23)×(48×23). PoE2 has FOUR grid layers (0xD0/0xE8/0x100/0x118), so
    /// BytesPerRow sits at 0x130 — not GH2's 0x100.
    /// </summary>
    public static class Terrain
    {
        public const int TotalTiles        = 0x18;  // ✓ StdTuple2D<long> (tilesX, tilesY)
        public const int TileDetailsPtr    = 0x28;  // ✓ StdVector of TileStructure (0x38 bytes)
        public const int GridWalkableData  = 0xD0;  // ✓ StdVector — packed walkable grid bytes
        public const int GridLandscapeData = 0xE8;  // ✓ StdVector
        public const int GridLayer3        = 0x100; // ✓ StdVector (extra PoE2 layer)
        public const int GridLayer4        = 0x118; // ✓ StdVector (extra PoE2 layer)
        public const int BytesPerRow       = 0x130; // ✓ int (621 live) — cellsPerRow = ×2
        public const int TileGridCells     = 23;    // tile = 23×23 grid cells
    }

    /// <summary>One entry in Terrain.TileDetailsPtr (0x38 bytes). ✓ validated (TgtPath gives tile names).</summary>
    public const int TileStructureSize = 0x38;
    public static class TileStructure
    {
        public const int SubTileDetailsPtr = 0x00; // ✓ → StdVector of height data (GroundHeight), 2026-12-24
        public const int TgtFilePtr        = 0x08; // ✓ → TgtFileStruct
        public const int TileHeight        = 0x30; // ✓ short, in GroundHeight units
        public const int RotationSelector  = 0x36; // ✓ byte, 0-3 turned, 4-7 mirrored (GroundHeight.Turned)
    }

    public static class TgtFileStruct
    {
        public const int TgtPath = 0x08; // ✓ StdWString — full tile .tdt path (e.g. .../Feature/arena_01.tdt)
    }

    // ── Map UI — GH2, not yet live-checked ──
    public static class ImportantUi
    {
        public const int MapParentPtr = 0x738; // (GH2) from UiRoot/GameUi
    }

    public static class MapParent
    {
        public const int LargeMapPtr = 0x50; // (GH2)
        public const int MiniMapPtr  = 0x58; // (GH2)
    }

    /// <summary>
    /// Large and corner map elements carry the same DefaultShift signature (0,-20).
    /// </summary>
    public static class MapUiElement
    {
        public const int Shift        = 0x350; // ✓ StdTuple2D<float>. 2026-09-05 league patch shifted -0x18 (was 0x368).
        public const int DefaultShift = 0x358; // ✓ StdTuple2D<float> (0,-20). 2026-09-05 league patch shifted -0x18 (was 0x370).
        public const int Zoom         = 0x394; // Steam 1.0: tracks the Map Zoom slider (0.5 to 1.5).
    }

    /// <summary>UiElement base — ✓ validated live (GH2's offsets drifted: Self 0x30→0x8, Flags 0x1B8→0x180).
    /// Parent/Position/Size from the 2026-06-07 community offset dump (resources/additional offsets.txt);
    /// Position + Size confirmed live on the atlas-node class (size = 40×40 icons, positions vary per node).</summary>
    public static class UiElement
    {
        public const int Self           = 0x08;  // ✓ self pointer
        public const int Children       = 0x10;  // ✓ StdVector begin (child UiElement ptrs); End @ +0x18
        public const int ChildrenEnd    = 0x18;  // ✓ StdVector end
        public const int PositionModifier = 0x108; // StdTuple2D<float>; added to parent pos when Flags bit 0x0A set. 2026-09-05: was 0xF0 (moved +0x18, NOT the -0x18 the neighbouring fields took — do not infer it).
        public const int Parent         = 0xB8;  // ✓ (community) parent UiElement; true UI root = *(UiRoot+0xB8). UNCHANGED by the 2026-09-05 league patch — verified 270/270 by --ui-parentscan (child round-trips through the candidate's Children vector). The class did NOT shift uniformly: Self/Children/Parent held still while Flags moved -0x18 and Text -0x30, so verify each field, never apply one blanket shift.
        public const int RelativePos    = 0x100; // ✓ StdTuple2D<float> position relative to parent (varies per atlas node). 2026-09-05 league patch: -0x18 (was 0x118).
        public const int LocalScaleMul  = 0x118; // float local scale multiplier (also the atlas zoom on node elements). 2026-09-05 league patch: -0x18 (was 0x130).
        public const int Flags          = 0x168; // ✓ uint; IsVisibleLocal = bit 0x0B. 2026-09-05 league patch: -0x18 (was 0x180); re-confirmed live by map-toggle diff 0x00502EF1↔0x005026F1 (--map-watch).
        public const int FlagVisibleBit = 0x0B;  // ✓ visible bit (set when shown)
        public const int FlagModifyPosBit = 0x0A; // when set, PositionModifier (+0x108) is added to the parent pos
        public const int ScaleIndex     = 0x172; // byte; selects which axis scale(s) apply (1=v1,2=v2,3=v1×v2). root=3. 2026-09-05 league patch: -0x18 (was 0x18A).
        public const int Text           = 0x358; // ✓ Steam 1.0: std::wstring verified on quest, HUD and ground-loot elements
        public const int SizeW          = 0x270; // ✓ float unscaled width  (atlas node = 40). 2026-09-05 league patch: -0x18 (was 0x288).
        public const int SizeH          = 0x274; // ✓ float unscaled height (atlas node = 40). 2026-09-05 league patch: -0x18 (was 0x28C).
        public const int Name           = 0x98;  // ✓ 1.0: inline std::wstring element name ("HUDRight", "expedition_hud_display") — Research --ui-strings-dump 2026-12-19
        // Full visibility is hierarchical: an element is shown iff its own bit 0x0B AND every
        // ancestor's bit are set. Walk Parent (+0xB8) up to the root.
        // Screen geometry (GH2 UiElementBaseFuncs, see UiLayout for the side margin): v1 = (winW - 2*margin)/2560, v2 = winH/1600 (BaseResolution
        // 2560×1600). ScaleValue(ScaleIndex, LocalScaleMul): idx1→(v1,v1) idx2→(v2,v2) idx3→(v1,v2),
        // else (mul,mul). screenPos = unscaledParentChainPos × ScaleValue; screenSize = UnscaledSize × ScaleValue.
        public const double BaseResW = 2560.0;
        public const double BaseResH = 1600.0;
    }

    /// <summary>"Runeshape Combinations" reward panel (rune-crafting league mechanic). The panel is found
    /// by a UI-FLAGS-FINGERPRINT walk with backtracking from GameUi (= <see cref="InGameState.UiRoot"/>,
    /// the UiRootStruct the game treats as a UiElement) — child indices drift per patch/restart, the Flags
    /// "role" bits don't. Each fingerprint is matched with the visible bit (0x800) masked out; step 0
    /// (window-container) must be VISIBLE = panel open. Validated live 2026-06-14 (Research --runeforge);
    /// re-validate per patch (the probe prints GameUi child flags on resolve-fail for re-fingerprinting).</summary>
    public static class Runeforge
    {
        // window-container (gate) → … → recipes-container. (visible bit masked out before compare.)
        public static readonly uint[] PanelFlagFingerprints =
            { 0x00462EF1, 0x00502EF3, 0x00502EF7, 0x00542EF1, 0x00502EF1 };
        public const int GateStep = 0;       // the window-container; its visible bit gates panel-open
        public const int ViewportStep = 2;   // this hop's element holds the scroll offset (+0x120)
        public const int ScrollOffset = 0x108; // StdTuple2D<float> viewport scroll offset. 2026-09-05 league patch: -0x18 (was 0x120).
        public const int NameWString = UiElement.Text;  // visible row's kid[0]: inline std::wstring "<count>x <name>" — always the generic Text field; keep it derived so it can't drift apart from it.
    }

    /// <summary>The world Entity currently under the cursor — monsters, NPCs, doodads, ground items
    /// included; <c>0</c> when nothing (or only UI) is hovered. A 3-hop pointer chain off InGameState
    /// (community, documented for v0.5.4): <c>host = *(InGameState + <see cref="HostFromInGameState"/>)</c>
    /// → <c>sub = *(host + <see cref="SubFromHost"/>)</c> → <c>entity = *(sub + <see cref="EntityFromSub"/>)</c>.
    /// Verified live 2026-06-29 (Research <c>--mouseover --hunt</c>: of 504 candidate offset combos this was
    /// the ONLY one whose resolved entity tracks the cursor) — still correct post-2026-06-25 patch (no shift).
    /// Cheap ground-truth for "what is the user pointing at", invaluable for mapping entities/elements.</summary>
    public static class MouseOver
    {
        public const int HostFromInGameState = 0x310; // ✓ → host object. 2026-09-05 league patch shifted +0x10 (was 0x300 — note the NEW UiRoot is 0x300, so a stale value here silently walks the UI root instead).
        public const int SubFromHost         = 0x3F0; // ✓ → sub object
        public const int EntityFromSub       = 0xA8;  // ✓ → hovered Entity (0 when nothing/UI hovered)
    }

    /// <summary>The Currency Exchange panel (Kalguur market). The panel is a UI element — a direct child of
    /// GameUi (<c>InGameState+0x300</c>) — holding TWO inline <c>std::vector</c> headers (begin/end/cap) that
    /// each point to a heap array of stock entries. Cross-referenced 1:1 from the PoE1 ExileApi
    /// <c>CurrencyExchangePanel</c> (PoE1 offsets 0x430/0x448; PoE2 shifted to 0x478/0x490) and validated live
    /// 2026-06-29 (Research <c>--exchange-panel3</c>): Exalted-want/Chaos-have @ 50:1 → offered[0] Get=50 Give=1.
    /// The panel is resolved STRUCTURALLY (scan GameUi's visible children for one with valid stock vectors at
    /// both offsets) rather than by index — self-healing across patches. Stock vectors update their begin/end
    /// in place as orders fill, so read them LIVE. See <see cref="Poe2CurrencyExchange"/>.</summary>
    public static class CurrencyExchange
    {
        public const int WantedStockVec  = 0x478; // ✓ StdVector<StockEntry> — the "I Want" side
        public const int OfferedStockVec = 0x490; // ✓ StdVector<StockEntry> — the "I Have" / offered side
        // StockEntry (stride 0x10): the ratio is Get/Give (derived, not stored). Last entry {0,0,n} = "< rest".
        public const int EntryStride      = 0x10;
        public const int EntryGet         = 0x0; // u16 — amount received
        public const int EntryGive        = 0x2; // u16 — amount given
        public const int EntryListedCount = 0x8; // i32 — listed stock at this order/bucket
        // The "I Have" quantity the user is selling = the Text of the panel's Nth direct child (the count
        // input). ✓ live 2026-06-29 (Research --exchange-qty --have 1689 → panel.Children[8].Text="1689").
        public const int HaveQtyChildIndex = 8;
    }

    /// <summary>The world-anchored "items on the ground" label layer (the <c>ItemsOnGroundLabelElement</c>
    /// in ExileApi terms). Its CHILDREN are the per-item loot tags (one text element per on-ground item);
    /// a tag's first line of <see cref="UiElement.Text"/> IS the item name (the PriceBook key). Located by
    /// the same FLAGS-FINGERPRINT walk-with-backtracking as <see cref="Runeforge"/> (child indices drift
    /// per patch, the Flags "role" bits don't): from GameUi (<c>InGameState+0x300</c>) descend
    /// child{<see cref="ContainerFlagFingerprints"/>[0]} → child[0]{[1]} → child[0]{[2]} = the container.
    /// The visible bit (0x800) is masked on both sides of every compare. Confining the loot-tag scan to
    /// THIS subtree (instead of the whole UI tree) is what stops value chips landing on unrelated UI panels
    /// whose text happens to match a priced item name. Validated live 2026-06-29 (Research <c>--lootstruct</c>
    /// / <c>--lootmap</c>); re-fingerprint per patch if it stops resolving.</summary>
    public static class GroundLabels
    {
        // GameUi → [overlay layer] → [sub-layer] → [labels container]. (visible bit masked before compare.)
        public static readonly uint[] ContainerFlagFingerprints =
            { 0x00542EF3, 0x00402EF3, 0x00502EF1 };
    }

    /// <summary>Ritual Favours window, a UiRoot child found by the names of its buttons (<c>Poe2Live.ReadRitual</c>). Its reward TILES are
    /// item-slot UiElements (same element as the flask bar) that also point to what the item costs. ✓ live 2026-12-23 (Research
    /// <c>--ritual-watch</c>, <c>--ritual-cost</c>): 7 of 7 costs, one checked on its tooltip, before, during and after a defer.</summary>
    public static class Ritual
    {
        public const int TileSlotItem = 0x4E0; // ✓ 2026-12-13 PoE2 1.0 (--hover-diag: 4/4 flask-bar slots → FourFlaskLife9/Mana9/Charm9/Charm3; unchanged by 1.0). 2026-11-18 patch -0x18 (was 0x4F8); item-slot UiElement → reward item Entity (also the flask-bar slot field)
        public const int TileCost = 0x6C8;     // → { int now; u16 now; u16 full price; byte tribute covers it }
        public const int CostNow = 0x04, CostFull = 0x06;   // now = the fee (a tenth) while the hourglass is on
        public const ushort CostDeferred = 0xFFFF;          // already deferred: no cost any more
        public const string DeferButton = "layby_pay_button", KingButton = "tribute_button";   // element names
    }

    /// <summary>Temple Console (Incursion 2) panel, a UiRoot child found by shape (<c>Poe2Live.ReadTemple</c>). ✓ live 2026-12-23
    /// (Research <c>--temple-fields</c>): 23 rooms, tiers, links and power checked against the screen. A room is its row in
    /// Incursion2Rooms (<see cref="TempleRoom"/>); link bits are 1 W, 2 N, 4 E, 8 S (<see cref="TempleSide"/>).</summary>
    public static class Temple
    {
        public const int BoardChild = 5, CardsChild = 9, MedallionsChild = 11;   // children of the panel; [7] = Atziri's room "(9, 4)"
        public const int CellA = 0x4FC, CellB = 0x500;   // the "(a, b)" of the cell's name; a = 0 on the entrance side
        public const int CellRoom = 0x506;    // byte room, +1 byte links (bit 4 also set on some rooms, meaning unknown), +2 byte tier
        public const int CellExtra = 0x509;   // byte: links to rooms that act on this one; on a Path, the ones opened on a closed side
        public const int CellPower = 0x50D;   // byte: Generators feeding the cell
        public const int CardRoom = 0x521;    // card element: byte room, +1 byte the Path's exits
        public const int MedallionArtFrom = 0x410, MedallionArtTo = 0x600;   // image refs (+8 → path) that name the medallion
    }

    /// <summary>Atlas map-node UiElement (a subclass with its own vtable; ~1200+ instances live in the
    /// open Atlas). Fields from the 2026-06-07 community dump; structurally confirmed live: biome
    /// (+0x32E) spread 0..12, per-node positions (UiElement.RelativePos), 40×40 size, scale (+0x130) =
    /// the atlas zoom. (+0x300 is a map-TYPE id shared by same-type nodes — NOT unique per node.)
    ///
    /// <para><b>PROJECTION (✓ live, pan + zoom):</b> a node's on-screen position is
    /// <c>screen = (UIscale × zoom) × relPos + offset</c>, where relPos = +0x118 (read live; the game
    /// rewrites it on PAN so pan is free), zoom = +0x130 (read live; ~0.85 max zoom-out → larger zoomed
    /// in), UIscale = winH/1600, offset ≈ factor×½icon ≈ (15,13) @ 1080p/zoom-0.85. NOT a perspective
    /// homography. The overlay derives the WHOLE projection live from the window height + live zoom
    /// (RadarApp.AtlasProjection) — resolution-correct with no calibration. <b>Recovery after a patch:</b> run
    /// <c>POE2Overlay.Research --atlas-probe</c> (Atlas map open) — it re-locates the class + canvas,
    /// validates every offset, and prints the derived projection. Only the node-class vtable drifts.
    /// See resources/atlas-research-notes.md "FULLY SOLVED".</para></summary>
    /// <summary>Fields on the WorldAreas row referenced directly by a live Atlas node.</summary>
    public static class AtlasMapRow
    {
        public const int WorldAreaId = 0x00;
        public const int WorldAreaName = 0x08;
        /// <summary>Fork: on the EndgameMaps.dat row reached via <see cref="AtlasNode.EndgameMapRow"/> (rows are
        /// 0xF1 bytes, packed/unaligned): +0xE3 → UTF-16 Expedition "island rumour" (e.g. "Warm but risky..." on
        /// ExpeditionLogBook_Prairie). Null/empty for normal maps. ✓ live 2026-11-25 (pre-1.0, --atlas-rumours).</summary>
        public const int Rumour = 0xE3; // ✓ 2026-12-13 PoE2 1.0 (--atlas-islands core path: 25/25 islands carry a rumour, 0 false positives over 1208 nodes; e.g. "Endless cliffs...")
    }

    public static class AtlasNode
    {
        public const int WorldArea   = 0x320; // WorldAreas row pointer (1.0 upstream; pre-1.0 fork read it at 0x300)
        public const int Content     = 0x338; // optional EndgameMapAtlas row pointer (pre-1.0: 0x310)
        public const int GridPos     = 0x348; // signed (X,Y), verified against all 584 live graph edges (pre-1.0: 0x320)
        // ✓ live 2026-12-24 (all 610 nodes against the pin model the game draws): bits 0-1 = progress (1/2 available, 3 completed), 0x04 = CORRUPTED
        // (not "locked"), 0x08 = corruption nexus, 0x10 = has content. Compare progress with StateProgressMask: 5 = available, 7 = completed.
        public const byte StateProgressMask = 0x03;
        public const int State       = 0x357; // low nibble, verified against the Atlas map preview (pre-1.0: nodeData status = el+0x32F). Fork bits on the full byte: 0x04 locked, 0x10 has content.
        public const int Biome       = 0x356;
        public const int MapNodeId   = 0x358; // node index, which can repeat across regions
        public const int Current     = 0x35C; // set on the Atlas node showing the player marker
        // ── Fork-only node fields (not covered by upstream) ──
        public const int EndgameMapRow = 0x310; // ✓ 2026-12-13 PoE2 1.0 (--atlas-fork-fields: 400/400 nodes, ***row = node WorldArea id). Was 0x2F0 pre-1.0 (+0x20). — ptr → this node's EndgameMaps.dat row; row +AtlasMapRow.Rumour → island rumour
        /// <summary>✓ live 2026-11-25 (pre-1.0, Research --boat-dump fog diff) — u16 sequential REVEAL id: 0xFFFF = never
        /// revealed (fogged Expedition island / unexplored node); set to the next id when the node is revealed.
        /// Fog-radius "peeks" keep 0xFFFF.</summary>
        public const int RevealId    = 0x368; // ? 2026-12-13 1.0 CANDIDATE — two u16 fields fit (+0x368: 1197×0xFFFF / 11 ids; +0x36C: 1188×0xFFFF / 20 ids). Re-confirm by sailing a boat (the block's nodes must get ids) with --atlas-fork-fields before/after. Was 0x33E pre-1.0.
        public const ushort RevealIdNone = 0xFFFF;
        /// <summary>✓ live 2026-12-17 (1.0, Research --atlas-snap/--atlas-snapdiff around a TOWER reveal): byte 0 → 1 on exactly the
        /// 49 nodes the tower uncovered (same nodes whose UiElement visible bit +0x169 bit3 turned on); untouched elsewhere.
        /// Replaces <see cref="RevealId"/> (+0x368 stayed 0xFFFF on revealed nodes on 1.0) as the source of AtlasNodeLive.Revealed.</summary>
        public const int RevealedFlag = 0x363;
        public const int ContentVec  = 0x350; // (community) StdVector begin (content list); End @ +0x358

        // ── Player Hideout nodes (0.5.5 "Archon of Corruption" supporter-pack beacon) ──────────────────
        // Identified by the content tag "Player Hideout" (el+0x2F0 → *(+0) → UTF-16 "PlayerAtlasHideout";
        // el+0x300 → +0 = the hideout area id, e.g. "HideoutSummit"). Plain claimable hideouts carry the tag
        // "Hideout" instead and have none of the fields below. Only read for "Player Hideout" nodes.
        public const string PlayerHideoutTag = "Player Hideout";
        /// <summary>✓ live 2026-11-27 — inline MSVC <c>std::wstring</c> owner "Name#1234": 16-byte SSO buffer /
        /// heap ptr, +0x10 size, +0x18 capacity (capacity ≥ 8 ⇒ heap ptr). Size seen as chars+1 — read
        /// <c>size</c> chars and cut at the first NUL.</summary>
        public const int PlayerHideoutOwner  = 0x3E0; // ✓ 2026-12-23 patch: 0x3D8→0x3E0 (+0x08), one node read. 1.0 (2026-12-17, --player-hideouts / --atlas-hideout-hunt): 0x3B0→0x3D8 (+0x28). Stored lowercase ("durzogavin#0793"); the game UI capitalizes it
        /// <summary>✓ live 2026-11-27 — pointer (NOT 8-aligned) to the reward row of a .dat table (row stride
        /// 0x4B; pre-1.0 el+0x3D8 = the dat table object — on 1.0 presumably +0x400, not checked). See <see cref="HideoutRewardRowId"/> / <see cref="HideoutRewardRowText"/>.</summary>
        public const int PlayerHideoutReward = 0x400; // ✓ 2026-12-23 patch: 0x3F8→0x400 (+0x08), one node read. 1.0 (2026-12-17): 0x3D0→0x3F8 (+0x28); row +0x00 "CurrencyRerollRarex1", +0x1E "Chaos Orb"
        /// <summary>✓ live 2026-11-27 — reward row +0x00 → UTF-16 reward id ("CurrencyAddModToRarex20", "UniqueBelt").</summary>
        public const int HideoutRewardRowId   = 0x00;
        /// <summary>✓ live 2026-11-27 — reward row +0x1E → UTF-16 display text ("20x Exalted Orb", "Divine Orb").
        /// (Inferred from one row, re-verified by Research <c>--player-hideouts</c>; falls back to the id.)</summary>
        public const int HideoutRewardRowText = 0x1E;

        /// <summary>Alternate node-DATA model (GameHelper2): <c>*(*(node+0x10)+0x20)</c> → a struct with
        /// biome <c>+0x2CE</c> / status byte <c>+0x2CF</c> (bit0 accessible, bit1 completed) / mapId at
        /// <c>+0x2A0</c> (ptr→ptr→ptr→UTF-16 "MapXxx"). Validated live 2026-06-08 (biome matches the
        /// element's own <see cref="Biome"/> 200/200). POE2Overlay reads biome/mapId DIRECTLY off the
        /// element (<see cref="Biome"/>, <see cref="MapNodeId"/> + the +0x300 EndgameMaps row), so this
        /// deeper model is an alternate source, not required.</summary>
        public const int DataStorage = 0x10;   // *(node+0x10) → storage
        public const int DataModel   = 0x20;   // *(storage+0x20) → nodeData
        public const int DataBiome   = 0x2CE;  // u8 within nodeData
        public const int DataStatus  = 0x2CF;  // ✓ live 2026-11-25 — 2026-11-18 patch moved it back to 0x2CF (= element +0x32F; nodeData = el+0x60).
                                               // Low bits: bit0 accessible (1), bit1 completed (3), bit2 locked (4); bit 0x10 = has content.
                                               // Before 11-18: 0x2BC — u8 within nodeData: bit0 accessible, bit1 completed, bit2 locked.
                                               // 2026-09-05: was 0x2CF, which now reads a CONSTANT — so every node reported
                                               // Completed=true and `atlasHideCompleted` hid the entire atlas. Re-found by
                                               // --atlas-gridscan's status sweep: {1 x177 accessible, 3 x70 completed, 4 x153 locked}.
        public const int DataStatusCorruptedBit  = 0x04; // ✓ live 2026-12-24 — status bit2 = corrupted (was read as "locked"; those nodes use Corrupted_pin_*.ao)
        public const int DataStatusHasContentBit = 0x10; // ✓ live 2026-11-25 — status bit set on nodes carrying content (badge/headline)
        public const int DataMapId   = 0x290;  // ✓ live 2026-09-05 — ptr chain → UTF-16 "MapXxx" (the ROLLED map). 2026-09-05: was 0x2A0.  // ptr chain → UTF-16 "MapXxx"
    }

    /// <summary>Atlas node CONTENT BADGES (the icons stacked on a node: "Deadly Map Boss", "Great Beast", "Corruption", …).
    /// Container = node[i][0] where node[i] is the node child named "content_stack_layout" — usually node[0], but nodes
    /// that also show a waystone/progress widget have that at node[0] and the badge stack at node[1] (✓ 2026-12-13 1.0,
    /// --atlas-node-strings: Canyon n.1.0.{0,1} = Great Beast / Corruption; Sealed Vault n.0.0.0 = Deadly Map Boss).
    /// Each container child is one badge. Whole badge block moved -0x20 on 1.0 (pre-1.0: display +0x2E8, desc +0x308).</summary>
    public static class AtlasBadge
    {
        public const int DisplayStr = 0x2C8; // ✓ 2026-12-13 1.0 — ptr → UTF-16 display name: plain "Great Beast" or tagged "[DeadlyMapBoss|Deadly Map Boss]"
        public const int DescStr    = 0x2E8; // ✓ 2026-12-13 1.0 — ptr → UTF-16 "[Code|Display]"-tagged description ("Slay the [GreatBeast|Great Beast] to earn [HildasFavour|Hilda's Favour]")
        public const int ContentRow = 0x308; // ✓ 2026-12-13 1.0 — ptr → content .dat row; row+0 → UTF-16 id ("HildaHuntBoss", "DeadlyMapBoss", "Corrupted")
        public const int MaxStackChildren = 8; // node children scanned for the badge stack
    }

    /// <summary>Atlas "region action button" (✓ live 2026-11-25, Research <c>--boat-dump</c>) — the Expedition
    /// logbook BOAT ("Uncharted Waters", kind "Ocean") and its Ritual/Breach/Tower siblings. Direct children of
    /// the atlas node canvas (vtable mod+0x30F8918 on 2026-11-25; POE2Overlay detects the class STRUCTURALLY via
    /// the <see cref="KindRow"/> string, so only the field offsets matter). Visibility = UiElement Flags bit 0x0B;
    /// hidden buttons have relPos (0,0). <para><b>Boat → islands:</b> no pointer link — the atlas is tiled into
    /// 16×16 grid blocks (<c>block = (gx &gt;&gt; 4, gy &gt;&gt; 4)</c>, arithmetic shift). A boat reveals every atlas node
    /// in its block; its grid is one of the block's edge nodes (4 buttons per ocean block, one per edge).
    /// Sailing a block destroys all 4 buttons (canvas child count changes).</para></summary>
    public static class AtlasRegionButton
    {
        public const nint VtableRva = 0x30F8918; // reference only (2026-11-25); detection is structural
        public const int KindRow    = 0x308;     // ptr → EndgameRegionActionButtons.dat row; row+0x00 → UTF-16 "Ocean"/"Forest"/"Breach"/"Tower"
        public const int GridPos    = 0x318;     // int x, y — grid of the node the button sits on (same space as AtlasNode.GridPos)
        public const int Kind       = 0x320;     // int enum: 0 Breach, 1 Forest, 2 Ocean (Expedition boat), 3 Tower
        public const int KindOcean  = 2;
        public const int BlockShift = 4;         // 16×16 grid blocks
    }

    /// <summary>Atlas CONNECTION GRAPH (✓ live 2026-06-08, GameHelper2-sourced). The node canvas (the
    /// parent holding the most node-class children — POE2Overlay's detected <c>_nodeCanvas</c>) carries a
    /// <c>StdVector</c> of edges at <c>+0x5A8</c>. Each edge is 20 bytes: <c>{ int unknown; StdTuple2D&lt;int&gt;
    /// source; StdTuple2D&lt;int&gt; target }</c> — source @ +0x04, target @ +0x0C, both in node grid
    /// coords (<see cref="AtlasNode.GridPos"/>). Live: 291 edges, 100% endpoints on real grid positions,
    /// avg degree 2.9 / max 5 (a real sparse atlas graph). This is what enables "route from the player's
    /// current node to a target node in the fewest hops" (A* over the graph, per GH2's FindShortestPathAStar).
    /// Re-discover after a patch with <c>POE2Overlay.Research --atlas-graph</c>.</summary>
    public static class AtlasGraph
    {
        // ✓ 2026-12-17: 0x5F8 (begin@+0x5F8, end@+0x600, cap@+0x608). Live 845 loaded nodes: 1260 edges, 100% (2520/2520)
        // endpoints == loaded node GridPos, avg degree 2.99. The old 0x5E8 was misaligned (+0x5E0 is a 68-byte
        // neighbour-list vector; +0x5E8 read its end/cap pair) and +0x5C8 (20280 B) matches only 16.7%.
        // ✓ 2026-12-23 patch (Steam build 27615557): 0x5F8→0x648 (+0x50). 2692 edges for 1844 nodes, sampled endpoints 100% on node GridPos.
        // Same patch: PlayerHideoutOwner/Reward +0x08. The other AtlasNode fields did not move.
        public const int ConnectionsVec = 0x648; // canvas StdVector<edge> (begin,end,cap)
        public const int EdgeStride     = 20;
        public const int EdgeSourceOff  = 0x04;  // StdTuple2D<int>
        public const int EdgeTargetOff  = 0x0C;  // StdTuple2D<int>

        /// <summary>Current-location ("player icon") marker: the SINGLE non-node UiElement in the atlas
        /// UI subtree whose <c>+0x300</c> field points at a node-class element. That target node is the map
        /// the player is currently in (✓ live 2026-06-08 — held even while standing in a hideout). The
        /// accessor is structural, not vtable-keyed (the marker's class drifts per patch), so it's found by
        /// "the lone non-node element whose +0x300 ∈ node set". <c>currentNode = *(marker + 0x300)</c>, then
        /// read the node's <see cref="AtlasNode.GridPos"/>. Re-discover with <c>--atlas-marker</c>.</summary>
        public const int CurrentMarkerNodePtr = 0x2E8; // ✓ live 2026-09-05. 2026-09-05: was 0x300.
    }

    /// <summary>The 3D pin of an Atlas node, and the BEAMS that stream from a map to the locked map it helps open (sandstorm of the
    /// Sacred Reservoir, blood of the Vaal Vault, maelstrom of The Jade Isles). ✓ live 2026-12-24, 29/29 beams (Research <c>--atlas-links</c>).
    /// A beam is a model attached to the pin of the SOURCE map; it goes away when that map is done. Its direction is the exact grid
    /// difference, so target = source grid + direction.</summary>
    public static class AtlasPin
    {
        public const int NodeTable = 0x618;       // canvas StdVector, one 24-byte entry per node: +0x08 node element, +0x10 pin
        public const int EntryStride = 24, EntryElement = 0x08, EntryPin = 0x10;
        public const int PinEntity = 0x08;        // pin (a transform component) → its entity (Entity.EntityDetailsPtr +8 → model path)
        public const int Attachments = 0x180;     // on the entity's FIRST component: StdVector of attached models, +0 = child entity
        public const int AttachmentStride = 0xB0;
        public const int DirectionX = 0x48, DirectionY = 0x4C;   // on the child's transform component (same vtable as the pin); NEGATED grid difference
        public const string BeamFolder = "/EndGame_World_Map/", BeamFile = "/direction_beam.ao";   // ".../EndGame_World_Map/<kind>/direction_beam.ao"
    }

    /// <summary>The World screen, including the Endgame tab, is a persistent UiRoot child.
    /// Its visibility gates Atlas reads. Validate with <c>--atlas-gates</c> while opening and closing the screen.</summary>
    public static class AtlasPanel
    {
        public const int UiRootChildIndex = 22; // ✓ 2026-12-13 hotfix build (module 0x53DA000): World panel = UiRoot child 22 (21 children; 0 → 6 = Endgame canvas, 931 children). Was 23 on the 1.0 launch build. Poe2Atlas resolves it structurally (±UiRootChildSearch) so a ±1 drift self-heals.
        public const int UiRootChildSearch = 3; // fork: search window around UiRootChildIndex for the World panel
        public const int ExpectedChildCount = 21; // Steam 1.0, World panel open
        public const int MapViewChildIndex = 0;
        public const int EndgameCanvasChildIndex = 6; // ✓ 2026-12-13 World child path 0.6, hidden on campaign tabs
    }

    /// <summary>World hover tracker (community, 2026-06-07): <c>*(UiRoot+0x7D8)+0x630</c>; hovered entity
    /// at +0x18. Singletons share vtable (image+0x2D707D8). The capture anchor for "what am I pointing at".</summary>
    public static class HoverTracker
    {
        public const int FromUiRoot   = 0x7D8; // *(UiRoot + 0x7D8) → tracker container
        public const int WorldTracker = 0x630; // + 0x630 → world hover tracker
        public const int HoveredEntity = 0x18; // + 0x18 → hovered entity/element
    }
}
