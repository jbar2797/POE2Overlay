# POE2Overlay: Contributor Guide

**Name.** POE2Overlay everywhere: repository, exe, zip, namespaces, window classes, settings folder, User-Agents. The app project is
`POE2Overlay.App` (its exe is `POE2Overlay.exe`). Until 0.28.4 it was "PoE2 Round Radar Plus" / `POE2Radar`; those names stay only in the
changelog, the license and the credits. "PoE2 Round Radar", without Plus, is another project we build on (`docs/CREDITS.md`).

**Docs.** `README.md` is for players: short, plain, no technical words. Details for them go in `docs/GUIDE.md`, for developers in
`CONTRIBUTING.md` and here. Never promise that an account is safe. Settings shared by all projects are in `Directory.Build.props`.

External memory-reading **map/radar overlay for Path of Exile 2**. .NET 10, Windows, x64 only.
Reads game state out of process (no injection) and draws an overlay; one opt-in
feature, the automatic life flask, presses a key in the game. Forked from a PoE1 framework, since rewritten around the live PoE2 layout.

**Independent project.** The repository is `jbar2797/POE2Overlay`. It started as a fork of `Polatto/POE2Radar` and no longer follows it: releases,
update checks (`Updater.Repo`) and pull requests are this repository's own. Never point any of them at the original.

## Non-negotiable rules

**PoE2, not PoE1.** Offsets are PoE2-specific and drift with patches. Validated values live in
`Game/Poe2Offsets.cs` (marked `✓` when confirmed live); re-discover via the `POE2Overlay.Research` probes.

**Stay external.** Memory access via `OpenProcess` + `ReadProcessMemory`. **Never** inject into the
PoE2 process — no DLL injection, no function hooking, no packet manipulation.

**Input to the game: the life flask and the mana flask only.** The automatic life flask (`autoFlask.*`) presses one key with `SendInput`; the owner asked for it back on 2026-12-25, after it had
been removed on the 23rd, and for the mana flask (`autoManaFlask.*`) on the 26th. Both stay off by default, and `Input/KeyPress.cs` is called from `RadarApp.Flask.cs` and nowhere else. Nothing else sends a key, a click or a window
message to PoE2: any other automation is the owner's decision, never a side effect of a feature. Player texts must keep saying that they exist and that they can get an account banned.

**Offset discovery lives in Research.** The overlay just reads; reverse-engineering/probes live in
`POE2Overlay.Research`. When a patch breaks reads, run the Research probes, re-validate, commit.

**Three-pillar layout.** Exactly three projects ship or probe (plus `tests/POE2Overlay.Tests`, below):
- `src/POE2Overlay.Core` — memory plumbing + the PoE2 offset table + the live read layer. Read-side.
- `src/POE2Overlay.App` — tick loop, Direct2D overlay, HTTP API. The deliverable `.exe`.
- `src/POE2Overlay.Research` — dev-time discovery/validation tooling. Never linked into the overlay.

**Tests:** `dotnet test tests/POE2Overlay.Tests` (on Linux/WSL add `-p:EnableWindowsTargeting=true`). Pure logic, no game needed: what gets a dot, the
mechanic rules, `StepGuard`, `MonsterReadCheck`, the updater. A wrong or missing marker gets a case there, with the path seen live.

**What is an enemy.** A dot = something to kill: a health pool above 0 (`EntityDot.IsAlive`) and the game's own flag (`Poe2.Targetable`, `IsUnkillable`).
Effects live under `/Monsters/` too, so never treat "no health" as alive. `MonsterReadCheck` notices when a patch moves either reading and shows
everything meanwhile. In `WorldTick`, wrap every feature in `_steps.Run(name, work, reset)`: the map is published at the end of the pass.

## HWID spoofer

`src/POE2Overlay.Hwid` (`POE2Overlay.Hwid.exe`) randomizes every hardware ID PoE2's server reads
off this machine — BIOS + motherboard serials, disk serials, MachineGuid, adapter MACs — and backs
the originals up to `config/hwid_backup.json` first. Pure registry work: no game memory, no injection,
so it spoofs before the game starts. `--spoof` then launch the game, or `--launch` to do both,
`--restore` to undo. `docs/HWID.md` has the details.


## Architecture

**Entry point:** `src/POE2Overlay.App/Program.cs` — attach (`ProcessHandle.AttachToPoE`) →
`GameFinder.Look` (AOB scan for the GameState pointer, or the program's data without it; validated by a working chain)
→ `RadarApp.Run`.

**Core read layer:**
- `MemoryReader.cs`, `ProcessHandle.cs`, `Native/` — Win32 + typed reads. `AttachToPoE` lists the
  PoE2 client process names.
- `Game/Poe2Offsets.cs` — **single source of truth for all PoE2 offsets** (validated + GameHelper2-
  sourced; markers `✓` = confirmed live).
- `Game/Poe2Live.cs` — the live reader: resolves GameState → InGameState → AreaInstance →
  LocalPlayer each tick; reads player vitals, walks the entity std::maps into categorized dots
  (rarity, reaction/hostility, POI via MinimapIcon, HP), reads the walkable terrain grid, the map
  UI element (visibility/shift/zoom), tile landmarks, and area/character info. Caches per-entity
  component addresses; cache key is the AreaInstance address (invalidates on zone change).
- `Game/GameUi.cs` — **the UI tree with either input**: the game rebuilds it when the player changes between mouse and controller, in the same
  slot (`InGameState.UiRoot`). With a controller the windows are not children of the root: they sit several levels below, inside elements named
  `panels_parent` (that name is how `Resolve` tells the two apart; ✓ live 2026-12-24). Find a window with `FindPanel` / `Find`, never by a child
  of the root, and pass `rescale: true` to `TryUiElementRect` for what is in one (parent and child scale differently off 16:10). There is no mouse in
  controller mode: whatever depends on the cursor needs a fallback (`RadarApp._controllerMode`). Check with Research `--controller-ui`.
  Atlas and Ritual confirmed live; the Temple, Exchange and Runeforge windows not yet.
- `Game/Poe2Live.Screen.cs` — **what covers the world**: `ScreenOpen` (pause menu = one more active game state; any window with a controller hides the element named `HUD`; ✓ live
  2026-12-24; the map's own visible bit stays on under both) and `TryControllerFocus`, the slot the controller has selected: **the controller's mouse cursor**. Whatever reads
  the cursor asks it first. With the mouse a window is told by its size and by not having been there always (`RadarApp.UpdateGameWindows`). `GameScreen` tells the renderer.
- `Game/UiLayout.cs` — **interface units to pixels, for any window**: scale per axis plus the empty side margin the game leaves when the window is wider
  than 2.4:1 (read live, `AobPatterns.UiMargin`; ✓ 2026-12-24, 88 at 3424x1353). Every UI position goes through it; the 3D world does NOT have the margin
  (`Overlay/WorldProjection.cs`). The window is its client area in real pixels (`OverlayNative.GetClientArea`, `app.manifest`). Drawn sizes are for 1080p:
  use `pen.U(..)` / `pen.S`, never a bare pixel count.
- `Game/GameStructs.cs` — blittable structs (`StdVector`, `Vector2/3`, `VitalStruct`).
- `Game/AobScanner.cs` + `AobPatterns.cs` — pattern scan for the GameState global slot.
- `Game/LifeValidator.cs` — value-scan to find the Life component by HP (Research `--hp`).
- `Game/ItemModTranslator.cs` — renders item mods (internal mod id + rolled values read from memory) to
  the game's English stat lines (e.g. `IncreasedLife5 [67]` → "+67 to maximum Life"). Two embedded RePoE
  PoE2 tables (`poe2_mod_stats.json` mod→stat-ids, `poe2_stat_descriptions.json` GGG stat descriptions),
  regenerated per patch via `resources/poe2-data/regenerate.py`. Validate with `--inventory --itemmods`.
- `Pathfinding/MapProjection.cs` + `GridConstants.cs` — isometric grid→screen projection and the
  grid↔world scale (250/23 ≈ 10.87).

**Overlay** (`src/POE2Overlay.App/`):
- `RadarApp.cs` (the two loops and what they share; one `RadarApp.<Feature>.cs` for each feature: Atlas, Expedition, Flask, GameWindows, Input, Labels, Monoliths, Navigation, Report, Terrain) — **two threads** (the render thread is never blocked by the heavy walk):
  - *Render loop* (`Tick`, ~`FpsCap` Hz): fast per-frame reads on its OWN reader stack (`_liveRender`) —
    live player/vitals/camera/map + HP-bar live pos — then draws from the lock-free
    published snapshots. Publishes `RadarState` for the API.
  - *World loop* (`WorldLoop`→`WorldTick`, ~30 Hz, own thread + reader `_live`): the heavy entity/terrain/
    landmark walk + mod catalog + HP-bar specs + item labels + atlas update + nav/route maintenance.
    Publishes an immutable `WorldSnapshot` (+ a separate `AtlasRender` bundle) the render thread reads
    lock-free (volatile reference swap, same idiom as `_state`).
  - Three INDEPENDENT reader stacks over the one `ProcessHandle` (RPM is concurrency-safe; the per-instance
    buffers/caches are NOT): `_live` (world), `_liveRender` (render), `_liveApi` (HTTP/tile scans). `_atlas`
    is internally locked, so it's shared. HP-bar live reads carry the mob's Render/Life component addresses
    in the spec (`Poe2Live.TryBarComponents`/`TryLiveBarAt`) so the render thread reads them with no shared
    cache. The render thread gates drawing of snapshot data on `snap.AreaHash == liveAreaHash` (zone-load
    guard). `/state` exposes `worldMs`/`renderMs` timers.
- `Overlay/OverlayWindow.cs` — the transparent window over the game. How a frame gets on the screen is `Overlay/OverlaySurface.cs`: `GpuSurface` (Direct3D 11 + DirectComposition,
  the frame never leaves the graphics card) or `MemorySurface` (`UpdateLayeredWindow`, copies the whole window every frame). In a map with the game at 92 % of the card: 113 to 148 fps against 45 (✓ live
  2026-12-24). The second is the fallback: setting `gpuDrawing`, no DirectComposition, or a driver that limits background programs (NVIDIA's "Background Application Max Frame Rate"; `HeldBack`).
  A swap chain is slower here, don't go back to one. When the card is reset `Generation` changes and the renderer drops all it made (`Release`): **whatever is made from the render target goes there.**
  `FramePacer.cs` keeps the pace with a precise timer, 30 Hz with nothing on screen. Never wait with a busy loop. The window is drawn only when PoE2 is focused.
  `Overlay/OverlayRenderer.cs` — Direct2D: terrain bitmap + entity dots + landmark
  markers + world-space HP bars + player blip + HUD. Drawn only when PoE2 is focused. Icon
  shape/color/opacity/size per item, metadata-matched "mechanic" overrides, and HP-bar geometry are
  config-driven via `RadarSettings.Styles` / `.HpBars` (defaults mirror the old hardcoded look) and
  editable live in the Console Settings tab. HP-bar rarity is signaled by scaling border weight.
  Icon *shapes* are named SVGs from `Overlay/IconLibrary.cs` — built-in set materialized to an
  `icons/` folder next to the exe on first run (sibling of `config/`); any `*.svg` dropped there
  (single/multi `<path>`) overrides a built-in or adds a new icon. `Overlay/SvgPath.cs` parses each
  path `d` (M/L/H/V/C/S/Q/T/Z + A→cubic) into figures the renderer normalizes (viewBox→unit) and
  caches as an `ID2D1PathGeometry` per name.
- `Overlay/OverlayPen.cs` — **the look of everything drawn over the game**: `Skin` (the panel's palette) and `OverlayPen` (embedded
  fonts from `Assets/Fonts`, measured text, `Plate`, `Chip`, `Chevron`). Sizes are written for 1080p through `U()` and scale with the
  window height. New panel or tag: use these, never a raw color or a width guessed from the character count.
  The look is shared with PoE2 Round Radar: near-black, one light blue (action, selection, focus), Jost for titles, Fira Sans Condensed for
  text. The palette lives in two places that must match: `Skin` here and `:root` in `Web/Panel/style.css`. Copies that can't import it:
  `WaitingPage.cs`, `PanelWindow.Background`, `Web/Panel/preview.js`, `ROUTE` in `pages/home.js`, the value colors in `RadarApp.cs`.
  The mark is drawn in `OverlayPen.Mark`, `index.html` (small drawing) and `WaitingPage.cs` (large drawing); `radar.ico` and `icon.svg` are the icon.
- `Overlay/PanelLayout.cs` — **where panels go** (pure logic, tested at 17 screen sizes): whole on the screen, off the game's windows (`RadarApp._gameWindows`), the HUD and
  each other. A new panel asks `OverlayRenderer.Settle` (always there) or `Place` + `Claim` (next to a game window); a tag next to a row uses `Beside`. Never clamp by hand.
- `Overlay/GameIcons.cs` — the game's own map icons (848, `Assets/GameIcons`, rebuilt after a patch by
  `tools/game-icons/regenerate.py` from the installed game). `EntityDot.IconId` (the MinimapIcons.dat id) picks the exact art; the
  `Terms` table covers what the game leaves unmarked; `DisplayRule.Icon` overrides it (null = automatic, a name, or "none" = the
  rule's drawn shape). Settings `gameIcons`, `gameIconScale`, `showIconLabels`. Markers draw through `OverlayRenderer.DrawMark`.
- Temple guide (`temple.*` settings): `Core/Game/Poe2Live.Temple.cs` reads the console (`Poe2Offsets.Temple`; returns null, never a
  guess, when the layout doesn't match), `TempleRules.cs` / `TemplePlanner.cs` / `TempleRoute.cs` are pure logic ported from the
  PoE2 Round Radar overlay (same tie-breaking order: keep it when editing), `RadarApp.UpdateTemple` plans on a worker task,
  `Overlay/TempleGuide.cs` writes the text and `OverlayRenderer.DrawTemple` draws. After a patch run Research `--temple-fields --span 0`
  with the console open: it prints the board and compares our rules (links, tiers, power) with the game's own values.
  `--ui-visible` dumps only what is on screen, to find where a new window lives.
- Ritual guide (`groundItems.ritualGuide`): `Core/Game/Poe2Live.Ritual.cs` reads the Favours window by its buttons' element names (tribute, rerolls, exact
  cost of each offer, deferred ones, hourglass on), `RitualPlanner.cs` is the rule (pure logic), `RadarApp.UpdateRitualRewards` prices and plans,
  `Overlay/RitualGuide.cs` writes the text. Probes with the window open: Research `--ritual-shop` (what we read), `--ritual-cost N` (finds the cost field again
  from one known cost), `--ritual-watch --out dir` (records every change).
- `Core/Game/Poe2Live.Terrain.cs` — the ground: `ReadTerrain` (quick, reader's thread) and `BuildTerrain` (60 to 110 ms, on a worker: `RadarApp.UpdateTerrain`). The game rewrites the grid all the time; only a new `Shape` counts as a change.
- `Core/Game/MonsterParts.cs` — a monster that is several entities on one spot (Strider of the Pit: 5) gets one dot and one bar.
- `Overlay/TerrainLayer.cs` — the outline and the wash of the ground on the large map, painted on a sheet larger than the window that moves with the player. The outline must fall on the
  game's own (3 to 4 px wide at 1440p, about #9898CC: ours has the same color, so they read as one line), so it needs the height of the ground: `Core/Game/GroundHeight.cs` (tile height + sub-tile data, 8 turns; ✓ live 2026-12-24) and `Core/Pathfinding/MapOutline.cs` (where
  the line goes), both worked out in `Poe2Live.Terrain`. Every marker goes through `OverlayRenderer.Project`, which adds the height. Two outlines on the map after a patch = check with Research `--terrain-heights`.
- `Web/ApiServer.cs` — read-only HTTP API on `localhost:7777` (`/state`, `/entities`, `/landmarks`,
  `/api/icons` — the icon library for the dashboard's SVG-preview shape pickers).
- `Overlay/PanelWindow.cs` — the control panel's window: raw Win32 + WebView2 (Core only, no WinForms/WPF) on its own
  STA thread. `Program.cs` opens it first and waits for the game (`WaitingPage.cs`); the X hides it once the radar runs.
  The exe is `WinExe`: use `--console` for live output, `--no-panel` for the old exit-if-no-game behaviour.
- `Web/Panel/` — the control panel (plain HTML/CSS/ES modules, no build step), embedded and served by `Web/PanelAssets.cs`.
  **`settings.js` lists every setting** (page, section, name, help, limits): rows, search and key binding come from it. A
  feature registered in `FeatureToggles.cs` but not listed there shows up by itself under "New"; a new number needs a
  row in `settings.js` plus the usual `/api/settings` support. All UI text is in English, in the panel and over the game (numbers too: `Program.cs` sets the invariant culture). Set
  `POE2OVERLAY_PANEL_DIR` to this folder to edit without rebuilding (Ctrl+R reloads). `/classic` = old `DashboardHtml.cs`.
- Fixed mechanics (`rememberFinds`): `Core/Game/SeenMemory.cs` says what they are (Breach, the breach you defend, Abyss, Ritual, supply chest) and remembers them out of range (pure logic);
  `Poe2Live.ReadMechanic` reads the "finished" signal of each and `Poe2Live.SleepingFinds` the entity map the game has not switched on yet. Finished = `EntityDot.Done`, drawn in gray.
- Currency Exchange with a controller (✓ live 2026-12-24, Research `--exchange-watch`): another window, without the two order vectors. `Poe2CurrencyExchange.ReadTables` reads the text of its
  tables; the ratio is "bought : sold" and the stock is in what each listing gives. Amounts and ratios only, 5 rows a side.
- How far the game knows (✓ live 2026-12-24, Research `--play-watch`): awake entities to ~210 grid cells, asleep ones to ~290, nothing beyond, and an empty list when a map loads. Enemies
  and mechanics can't be marked earlier than that; no tile gives an Abyss away. `--play-watch --out dir` records screens, order books and entities while playing.
- Abyssal Depths: the pit they open from keeps its unfinished icon; `SeenMemory.WatchDepths` marks it finished when the ladder next to it (`AbyssSubAreaTransition`, there from the start but hidden) can be aimed at. From the game's .ot files, not confirmed live yet.
- Shepherd of the Pit (`Cocoons2Abyss` + `Cocoons2Abyss_legs_inherit*`, also the Infested Cadaver) is two monsters in the game's data, body and legs, each with its own health multiplier: two health bars over it are right.
- Shrines: a used one keeps the active icon and only loses the aim flag, asleep too (✓ live 2026-12-24): `SeenMemory.IsSpentShrine`, never drawn. `SeenMemory.WatchShrines` also decides that one was used (icon, aim flag, gone next to the player, its effect on the player) and keeps it off the map for the area.
- Price check and regex menu (`priceCheck.*`, `regexMenu.*`): `Tools/ToolsHub.cs` ties it all, `Tools/ToolWindows.cs` has the WebView2 pop-ups over the game (own thread), `Tools/TradeSite.cs`
  the trade site with its limits (every request passes the 36-per-5-minutes gate: more earns a 10-minute block). `Core/Game/Poe2Live.Item.cs` reads the whole item and `ItemText.cs` writes it like the game's
  Ctrl+Alt+C, from `poe2_items.json` (after a patch: `python tools/item-data/regenerate.py`). The screens in `Web/Tools` are BUILT from https://github.com/ThePoyer/poe2-round-radar
  (`python tools/round-radar/update.py <app folder> --build`): never edit them by hand. Picking a regex only copies it: no key goes to the game.
- Automatic life flask (`autoFlask.*`, off by default): `Core/Game/LifeFlask.cs` decides (pure logic, tested): only with the game in front, in an area, alive, no game screen open and life read for certain
  (`PatchWatch.Wrong(Reading.Life)`, whatever `hideWrongReadings` says). `RadarApp.Flask.cs` runs it on the render loop, `Input/KeyPress.cs` presses. `/state.flask` = what it is doing, `[flask]` lines in the log = each press.
  It can't tell that the chat is open. The key is the game's own: `GameKeys.cs` reads it from `poe2_production_Config.ini` (with a controller the game uses `[WASD_ACTION_KEYS]`, whatever the mouse mode is).
  `Poe2Live.Flask.cs` reads the flask's charges, cost, whether a part heals at once and whether its effect is on the player (`Buffs`; ✓ live 2026-12-25). `LifeTrend.cs` = how life moves: the drain over 0.8 s and the
  largest hit of the last 2.5 s. Two reasons to drink: life under the line with nothing healing, or **danger** (life runs out in seconds, the next hit could kill, very low and falling), which drinks again during a heal
  (the line: ✓ live 2026-12-25, 20 of 20 presses with the keyboard; danger: only in the made-up fights so far).
  **Changing a number or a rule: `LifeFlaskFightTests` fights made-up fights; compare the 1,500 random ones before and after.** Every press is checked (effect there or charges gone) and tried again when it did nothing.
  **With a controller** (`autoFlask.withController`, off by default): the game drops every keyboard action in that mode but weapon swap, highlight, chat, map, screenshot, item descriptions and portal scroll. A flask key
  nobody took makes it change to its keyboard screens (✓ live 2026-12-25: after 50 ms, for 0.9 s). Its code replays the action there, but the one live press was not drunk, so the key is pressed again once those screens are
  up (not confirmed live yet). It needs the game's `auto_input_method_switching`. There is no way without that change: a virtual controller is another device, which the game offers to player 2, and
  `auto_logout_on_controller_disconnect` can end the session when it goes.
- Automatic mana flask (`autoManaFlask.*`, off by default): `Core/Game/ManaFlask.cs` decides (pure logic, tested): one line, one drink at a time, never without having read the flask, and the life flask goes first. The rest is
  shared with the life flask (`RadarApp.Flask.cs`, `GameKeys.ManaFor`, `Poe2Live.ReadManaFlask`); `/state.manaFlask` = what it is doing. The effect's name `flask_effect_mana` is not confirmed live: until it has been seen, a wait of 3 s
  after each drink takes its place. Not tried in the game yet, with either input.
- Market scout (`marketScout.*`, list in `scout.json`): `Tools/MarketScout.cs` is the engine (pure logic: clock, site and disk come from outside), a port of PoE2 Round Radar's `motor.cjs`: **keep the numbers of both equal**.
  `ScoutCode.cs` reads the import code and the site's links (outside input: only known keys go through), `ScoutDesk.cs` ties it to the site, the disk and the alerts (`/tools-api/scout/…`), `ToolWindows.Scout.cs` is the box over the game,
  `ScoutSound.cs` the sound. Its JSON names are Portuguese because the screens and the saved list are PoE2 Round Radar's. Two rules: it only asks with room to spare (`TradeSite.Slack`), and a 429 stops it for 10 minutes at least.
- Updates (`autoUpdate`): `Updater.cs` checks, downloads, verifies and swaps the exe; `Program.cs` does it before anything starts and `StartNewVersion` opens the new one (`--updated --after <pid>`);
  `RadarApp.WatchForUpdatesAsync` tells about a version that comes out later and `POST /api/update` is the button. It needs a release with `POE2Overlay-vX.Y.Z-win-x64.zip` holding `POE2Overlay.exe`, whose
  own version is the tag's: **renaming the repository, the zip or the exe leaves every user stuck on the old version.** Only the release workflow passes `-p:ReleaseBuild=true`: without it a build never replaces itself (`Updater.IsRelease`).
- Built-in keys: `FeatureToggles.BuiltInHotkeys`. Never F12 (Steam screenshot) or F8 (the game's own).
- Ground prices on hover (`groundItems.onlyOnHover`): `Overlay/GroundHover.cs`.
- Prices: every price on screen goes through `Pricing/PriceBook.Format(ex, item)`. Pass the item's name: a currency is never measured in itself.
- Hideout reward table (`atlasHideoutRewards`, `atlasHideoutOthers`): `Core/Game/HideoutRewards.cs` is the rule (pure logic, `Pick` = hidden / shown / star),
  `Web/hideout_rewards.json` the list of rewards the panel offers, read from the game's reward table (vector at `*(*(node+0x408)+0x28)`, stride
  0x4B, 1290 rows on 2026-12-23). A starred hideout is an `AtlasMark.Star` and an `always` goal of `AtlasNav.Solve`.
- `Config/FeatureToggles.cs` — **registry of every on/off feature** (id = settings JSON path, name, group,
  getter/setter): drives the dashboard Hotkeys tab, `GET/POST /api/features` and the user toggle hotkeys
  (`RadarSettings.ToggleHotkeys`, polled in `RadarApp.HandleToggleHotkeys`). **Register every new bool
  setting there** (or add it to `NotFeatures` if it's a one-shot/debug flag); unregistered ones are logged at startup.
  One-shot actions (e.g. `expeditionPlanner.replan`) register with `IsAction: true` — bindable like a toggle, fire `Set(true)`.
- **After a game patch** (`Core/Game`): offsets that can be found again live in `GameLayout` (`Field`; one per game process, shared by all readers: never read those constants of `Poe2` directly).
  `GameFinder` = the way to the character, `Poe2Live.Health.cs` = one check per `Reading` and the searches, `PatchWatch` = when a reading counts as wrong (pure logic: right once = right for the session, because offsets
  can't change while the game runs). `RadarApp.Patch.cs` turns off what is wrong (`Off(Reading.X)`, setting `hideWrongReadings`) and tells the player; the words are in `Diagnostics/PatchNotes.cs`. A search may only
  accept a certain answer: none or two = leave it. **A new kind of reading gets a `Reading`, a check that a wrong value can't pass by chance, and its words.** Nothing found is remembered between starts.
  A version in `Poe2.CheckedBuilds` is never searched, hidden or called updated (`GameFinder.Known`, `RadarApp.Saw`): there, what looks wrong is a game still opening or loading. Add the new version after each patch.
  Try it without a patch: `POE2OVERLAY_PRETEND_PATCH=Terrain,Camera,AreaLevel` (names of `Field` = looked for 0x18 off, of `Reading` = can't be read). Tests: `PatchTests`, with a made-up game in memory.
  The game closing ends `RadarApp` (`GameClosed`) and `Program.cs` starts the program again (`--minimized` when its window was hidden).
- **A problem the player reports: look in `publish/reports/` first** (next to the exe; the last folder is the newest, 20 are kept). F4 in the game (`reportHotkey`) or the panel's Diagnostics page saves one:
  `summary.txt` (read this one first: area, speed of every part, and for each thing near the player what the map did with it, by which rule, and what the game says), `report.json` (everything, asleep entities,
  raw states, components, open windows, settings and rules), `log.txt` and `screen.png`. `RadarApp.Report.cs` fills it from each loop, `OverlayRenderer.Explain` tells why a marker is there or not: **a new reason to
  skip a marker in `DrawMap` needs its `Say(..)`**. `Diagnostics/BugReport.cs` writes it. The picture can show names and chat, so it never goes into the exported zip.
- `Diagnostics/RadarLog.cs` — tees Console.Out/Error into `logs\radar-<session>.log` (timestamp + thread
  tag, redacted, 20 MB cap, last 10 sessions) + crash hooks; notes and the zip export (`/api/diag/{status,note,report,export}`). Redacts profile path, user/machine
  name, character name, e-mails. An `[area]` line per area tells how fast the last one ran; a `[slow]` line names the parts of a world pass over 60 ms.
- `Diagnostics/Timings.cs` — time per part, average and worst, for the area and the last half minute. `StepGuard.Run` feeds it: new work in the world loop is timed by being a step.

**Research** (`src/POE2Overlay.Research/Program.cs`) — **post-patch recovery starts here**:
`--patch-check` first, in a map (every check of the overlay itself and what moved; when all is right add the printed version to `Poe2.CheckedBuilds`; `--simulate` proves that the searches still work), then
`--recover [--deep]` (relaxed AOB + structural GameState validation, then brute-forces
InGameState→AreaInstance→LocalPlayer and prints the block shift), `--verify-fields` (re-locates the
fields that DON'T move with that block — AreaInfo, area level/hash, entity maps, terrain, UiRoot,
Camera — each by shape, marking which committed offsets still match), and `--map-watch` (toggle-diff
to re-pin the UiElement visibility bit). Run those three in order when `--patch-check` leaves something wrong.
⚠ These hunts must NOT require 8-byte-aligned pointers: PoE2 stores raw pointers into string blobs
and mid-buffer (WorldAreas row strings, terrain StdVector end pointers), so an alignment filter
silently hides the very fields you are looking for.

Other probes: `--hp` (value-scan), `--vitals`
(dump the local player's Life component — what the configured Health/Mana/ES offsets read + every
valid VitalStruct in the component; the per-patch re-validation for the displayed pools), `--chain`,
`--entity`, `--find`/`--find-entities`/`--find-terrain`/`--find-map`, `--tiles`, `--rarity`,
`--info`, `--inventory` (player inventory + item structure: lists every inventory with box dims, dumps
each item's slot/rarity/identified/art/stack/components, `--inv N` for one inventory by id, `--itemmods`
for explicit/implicit mod ids + rolled values; self-validates the drift-prone vec hops) + `--itemdump
<hexItemAddr>` (deep single-item probe: Mods rarity/identified + per-affix id/value + Mods.dat row scan,
LocalStats statIndex→value, Sockets contents), `--watch` (area-change logger),
`--dump`, `--player-hideouts` (public player-hideout owner/reward per atlas node), `--presence` (walk-stable before/after diff to
find a buffed scalar), `--devtree` (browser-based live memory/UI/entity explorer at
`localhost:7778` — `DevTree/DevTreeServer.cs` + `DevTreeHtml.cs`; the PoE2 stand-in for ExileApi's
DevTree), and `--atlas-probe` (one-shot ATLAS PROJECTION recovery/validation — run with the Atlas map
open after a patch: re-locates the node class + canvas, validates every offset (PASS/⚠DRIFT), and prints
the derived projection + paste-ready offsets; the `--atlas-{xform,canvas,nodes2,readnodes,corr}` probes
remain for deep re-discovery), and `--atlas-graph` (validates the node GRAPH — per-node grid coords
`AtlasNode.GridPos +0x320` + the connection-edge `StdVector` `AtlasGraph.ConnectionsVec` on the canvas
`+0x5A8`; brute-scans for both so it self-heals on drift — the basis for node-to-node atlas pathfinding).

**Atlas overlay projection** (✓ live, pan + zoom): atlas nodes are UiElements; a node's screen pos is
`screen = (UIscale × zoom) × relPos + offset` — relPos `+0x118` (read live; PAN is baked in), zoom =
node/canvas scale `+0x130` (read live), UIscale = winH/1600, offset = the `UiLayout` margin. NOT a
perspective homography. Calibration is a scale+translate RANSAC fit (`AtlasHomography`); the linear part
is rescaled by liveZoom/calibZoom each frame. See `resources/atlas-research-notes.md` "FULLY SOLVED".

## Key facts (validated live; re-verify per patch)

- Chain: AOB "Game States" → GameState → InGameState (active state) → `AreaInstance @ +0x2A0` →
  `LocalPlayer @ +0x5D0`. **The AOB pattern must NOT pin the trailing jnz displacement** — the
  2026-09-05 league patch shifted it and killed the scan outright. Match `48 39 2D ?? ?? ?? ?? 0F 85`
  only; that leaves ~3 candidate slots which `GameFinder` disambiguates by validating the chain.
- AreaInstance: AreaInfo `+0x98` (→ WorldAreas row: Code `+0x00`, Name `+0x08`, both raw UTF-16
  pointers), AreaLevel `+0xD0` (✓ live 2026-12-24), AreaHash `+0x114`, AwakeEntities std::map `+0x6F0` / Sleeping `+0x700`,
  TerrainStruct `+0x8D0` (inline, not a pointer; walkable `+0xD0`, BytesPerRow `+0x130`).
  The entity-map/player/terrain/ServerData block shifted +0x10 in the 2026-09-05 league patch, but the
  **header moved the other way (-0x08)** — do not assume one uniform shift. `+0xA0` still holds a valid
  pointer, but to the WorldAreas.dat *file object*, not the row, so a stale AreaInfo offset fails
  silently rather than nulling out.
- Entity: Details `+0x08`, ComponentList `+0x10`; component map via ComponentLookUp StdBucket.
  Rarity = ObjectMagicProperties `+0x144`; hostility = Positioned.Reaction `+0x1E0` (friendly = bit
  pattern `(b&0x7F)==1`); grid = Render world `+0x138` / 10.87; Life HP `+0x1A8` / Mana `+0x1F8` / ES
  `+0x230`; Player name `+0x1B0`, level `+0x204`.
- Map UI: UiRoot `InGameState +0x300`; Camera `+0x378`; MouseOver host `+0x310`. UiElement Self `+0x08`,
  Children `+0x10` (both UNCHANGED), but **everything after Children shifted -0x18** in the 2026-09-05
  league patch: Flags `+0x168` (visible = bit `0x0B`), RelativePos `+0x100`, LocalScaleMul `+0x118`,
  SizeW/H `+0x270`/`+0x274`, Text `+0x378`. MapUiElement Shift `+0x350`, DefaultShift `+0x358`
  (= (0,-20)), Zoom `+0x390`. Re-pin the visibility bit with `--map-watch` (toggle-diff) rather than by
  eye: the map elements are the only ones whose DefaultShift is exactly (0,-20).
- Inventory (✓ live, Research `--inventory`): `AreaInstance +0x5B0` → ServerData → `+0x48` PlayerServerData
  vec `[0]` → ServerDataStructure → `+0x320` PlayerInventories vec (InventoryArrayStruct stride `0x18`:
  `+0x00` id, `+0x08` → InventoryStruct, `+0x10` = ptr−0x10 fingerprint). ServerData `+0x2160` =
  std::wstring **current league name** (✓ live 2026-09-05, Research `--league`) — verbatim
  poe.ninja/poe2scout `Value` incl. the "HC " prefix (e.g. "HC Runes of Aldur"), so it auto-detects the
  HC vs SC price league. InventoryStruct: TotalBoxes(X,Y)
  `+0x150`, ItemList vec(ptr→InventoryItemStruct, len X·Y) `+0x170`. InventoryItemStruct: Item entity
  `+0x00`, Slot `+0x08`. Item = Entity; Mods rarity `+0x94`/identified `+0x90`, affix vecs Implicit `+0xA0`/
  Explicit `+0xB8`/Enchant `+0xD0` (ModArrayStruct stride `0x40`, `+0x28` → Mods.dat row → first qword →
  UTF-16 internal mod id); Stack count `+0x18`; RenderItem art `+0x28`.
- Atlas maps that must be finished first (✓ live 2026-12-24, Research `--atlas-links`): the "essence" streaming into a locked map is a
  `direction_beam.ao` model attached to the pin of each SOURCE map (`Poe2Offsets.AtlasPin`); target = source grid + the beam's direction, exact.
  It disappears when that map is done. `AtlasNav.Needs` asks for ALL of them only for kind "Sandstorm" (Sacred Reservoir, three tethers); for the
  Vaal Vault and The Jade Isles guides say one linked map holds the key, so those only stop routes going THROUGH the locked map.
  Node state: bits 0-1 are the progress, 0x04 is CORRUPTED (5 = available, 7 = completed) — always go through `Poe2Atlas.Progress`.
- Player hideout atlas nodes (✓ live 2026-11-27, Research `--player-hideouts`): content tag
  "Player Hideout" (plain claimable hideouts are tagged "Hideout" — excluded). Node `+0x3B0` = inline
  MSVC std::wstring owner "Name#1234" (+0x10 size, +0x18 cap; cap ≥ 8 ⇒ heap ptr); `+0x3D0` = UNALIGNED
  ptr to a reward .dat row (stride 0x4B): row `+0x00` → UTF-16 id ("CurrencyModValuesx1"), `+0x1E` →
  UTF-16 display ("Divine Orb"). Read only for "Player Hideout" nodes (`Poe2Atlas.ReadPlayerHideout`);
  reward rows cached by row ptr. Hideout mechanic modifier not decoded yet.
- Grand Expedition (✓ live 2026-12-19, Research `--expedition-probe [--brief]`): RuneStation `+0x40` StdVector<int32>
  propagate hole indices, `+0x5C` byte fixed (Liquid Verisium reroll), `+0x60` unaligned ptr → Expedition2Recipes row
  (`+0x00` UTF-16 id, `+0x08` {u64 count, ptr} of 16-byte rune FKs, `+0x3C` reward count) — all in `Poe2Live.ReadMonolith`.
  Explosives-left = text under the UI element NAMED `expedition_hud_display` (UiElement `+0x98` = name wstring).
  Chests (✓ live 2026-12-19): every chest is an `ExpeditionMarker`; MinimapIcon `+0x20` → MinimapIcons.dat row, row `+0x00` →
  UTF-16 id (`RewardChestCurrencyRare/Unique/Maps/Runes/Currency/Generic`; ordinary markers have row 0) — `Poe2Live.ReadMinimapIconId`.
  Planner v2 = `Game/ExpeditionPlanner.cs` (pure logic: weighted targets, overlap penalty, bounded local search, terrain via a
  `Func<int,int,bool>` walkability predicate — walkable placement + fuse path ≤ range) + `RadarApp.UpdateExpeditionPlanner`
  (feature `expeditionPlanner.enabled`). Objective (v2.2) = Σ remnant value + Σ chest/marker weight: remnant value = best
  offered reward in div × `RemnantWeightPerDiv` (20) + rune tier + 1; ≥ `HighValueDiv` (1 div) = PRIORITY (dropped for budget
  only when nothing cheaper can go; cheap remnants are traded for chests only if the alternative is worth more); an
  uncovered high-value remnant is shown red "⚠ off route: …" (panel top + map). Replans log WHICH input component changed
  (remnants/recipes/fixed/propagate/values/chests/markers/detonator/range/budget/settings/terrain). First plan waits for
  settled inputs (≥1.5 s, terrain loaded or 4 s, same state twice); Preparation re-plans on any change but recipes, debounced
  (2 checks); Placement is FROZEN — only deviation / chain illegal / explosive removed (2 missed checks) / NEW remnant / NEW
  chest of weight ≥ `ReplanChestMinWeight` / area change / the `expeditionPlanner.replan` ACTION (`Feature.IsAction`).
  Targets are never dropped before detonation; remnants keep their last good read. Rerolls (EV rule): ↻ when best reward <
  `RerollCostMultiple` (2) × Liquid Verisium price (live, else 20 ex), no S/SS, ≥5 holes; soft cap 4/map; map mod "Remnants
  have at least N Rune slots" (UI text, wording unverified — logged as `[expedition] map mods:`) → aggressive (×8, no cap).
  In a map: range 90 (`MapRange`, learned upward) and blast 26 (`MapRadius`), measured 2026-12-24 without passives; 107/33 are the Grand Expedition's. Arrows follow `ExpeditionFuse.Path`.
  Two kinds (`ExpeditionBudget`): a Grand Expedition (area code "ExpeditionLogBook_*", ~15 explosives) and the one inside a map (5, plus Atlas passives; ✓ live 2026-12-24). The HUD count only
  exists near the detonator, so until then the total is assumed. What changed since the plan = `ExpeditionInputs` (never hand a `HashCode` to a lambda: it is a struct, and until 2026-12-24 nothing ever re-planned).
  Unverified: blasts through walls
  (assumed yes, `ExpeditionPlanner.BlastIgnoresWalls`), fuse bend rules (modelled as walkable path length ≤ range).
  UX (v2.1): phases Preparation (0 placed) / Placement / Detonated (the detonator's own state
  "activated", `Poe2Live.DetonatorUsed`. Explosives that vanish are no signal: they may have been taken back; replan action shows the plan again; `HideAfterDetonation`). Large map: faint route, only the NEXT explosive highlighted (+ blast
  circles on the next `NextCircles`), chests = type-coloured dots (rare currency = gold diamond), one decision tag per
  remnant (`RadarApp.ExpReadRemnant`: ✔ ok/fixed, ⚠ choose best-priced offer, ↻ reroll heuristic, grey = not in plan);
  details only for the nearest remnant or while the `expeditionPlanner.detailHold` HOLD feature (`Feature.IsHold`) is
  down. Map closed: `ShowOnGround` minimal layer (route, next point, rare chests) via the camera matrix — the overlay
  never draws on the corner minimap. Panel = top line + remnants needing action; header click / `panelFullList` = full
  list (also `/state.expeditionPlan` + dashboard "Grand Expedition" card).
- **Still TBD:** camera world→screen matrix (for world-space nameplates). (Area Name is solved — see
  AreaInfo `+0x08` above.)

## Branches and CI

Work goes on a branch and reaches `main` through a pull request. `.github/workflows/ci.yml` builds the whole solution and runs the tests on each one.

## Releasing

**The GitHub release build is triggered ONLY by pushing a `v*` tag** — NOT by pushing to `main`
(`.github/workflows/release.yml`: `on: push: tags: ["v*"]`). A version bump + commit + push to `main`
will NOT build or publish anything on its own. To cut a release:
1. Bump `<Version>` in `src/POE2Overlay.App/POE2Overlay.App.csproj` and commit.
2. Push the branch, then create a **lightweight** tag matching the version and push it:
   `git tag v0.15.3 && git push origin v0.15.3` (lightweight = points straight at the commit, the
   existing convention; the workflow re-derives the baked-in `Version` from the tag name).
The workflow stops unless the tag, `<Version>` and a `## X.Y.Z (date)` section of `CHANGELOG.md` match; that section becomes the release notes.
It runs `publish.ps1 -Release`: a self-contained single-file win-x64 exe, zipped, and creates/updates the
GitHub Release. **Don't push a release tag unless asked** — tagging is what ships a build to users.

## Dependencies
- `Microsoft.Web.WebView2` (control-panel window; Core assembly only).
- `Vortice.Direct2D1` (overlay rendering), `Vortice.Direct3D11` and `Vortice.DirectComposition` (showing it): the same version for the three. Targets `net10.0-windows`, x64.
