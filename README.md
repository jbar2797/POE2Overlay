# PoE2 Round Radar Plus

[![CI](https://github.com/jbar2797/POE2Overlay/actions/workflows/ci.yml/badge.svg)](https://github.com/jbar2797/POE2Overlay/actions/workflows/ci.yml)

An external, read-only **map/radar overlay for Path of Exile 2**.

It attaches to the PoE2 client, reads game state directly out of process memory (no injection, no
hooks), and draws a terrain + entity overlay on top of the game's map. It only shows
information: it never sends a key or a click to the game.

> ⚠️ **Use at your own risk.** This reads another process's memory, which may violate Path of Exile's
> Terms of Service and could put your account at risk. This is a personal/educational tool — you are responsible for how you use it.

## About this project

**PoE2 Round Radar Plus** is the name of the program since 0.24.0. The repository is POE2Overlay; the exe and the zip keep the name POE2Radar.

This is an independent project. It started from [Polatto/POE2Radar](https://github.com/Polatto/POE2Radar) 0.26.0, itself a fork of
[Sikaka/POE2Radar](https://github.com/Sikaka/POE2Radar), and keeps their history; credit for that work goes to its authors. It no
longer follows either of them: releases and the in-app update check are this repository's own. Everything stays read-only: nothing here
writes to game memory.

What changed in each version is in the [changelog](CHANGELOG.md).

- Built-in **Map Boss** marker: endgame maps mark their boss arena tile as soon as the map loads (toggle in the dashboard). It also covers the other endgame areas opened from the atlas, such as the Breachstone *Twisted Domain* and the Delirium, Abyss and Ritual pinnacle arenas, and it re-scans for a while if the tiles were not loaded yet.
- **Remember rares & bosses**: rare and unique monsters keep a dimmed outline marker at their last-known spot after they leave network range. A marker is cleared when the monster is seen dead, when you come back and it is gone, or when you change area. Remembered uniques can still be picked as nav targets. Dashboard switch *Remember rares & bosses*, setting `RememberRareUnique` (on by default).
- **Toggle any feature, from the dashboard or a hotkey**: the new dashboard *Hotkeys* tab lists every on/off feature (overlay visible, terrain, monsters, HP bars, nav paths, loot/hover/ritual/runeforge values, monoliths, atlas routes, fog labels, island rumours, boat → islands, player hideouts, …) with a live switch and a key box: click it and press a combo (Ctrl/Alt/Shift + key). In-game, the key flips the feature while PoE2 is focused and a short on-screen notice confirms it ("Fog labels: OFF"). Built-in keys (F2, F3, F5–F12) can't be reused; duplicate combos are flagged. Bindings are saved as `ToggleHotkeys` in `radar_settings.json`; API `GET/POST /api/features`. New master switch *Overlay visible* (`OverlayEnabled`) hides all drawing.
- **Market scout**: the panel's *Market scout* page keeps a list of trade site searches with the most you would pay for each. While the game is open it repeats them, one at a time and only with room to spare in the site's limit, and a small box in the game tells what showed up. It has no login, never buys and sends nothing to the game.
- **Terrain refresh**: the radar map now re-reads the walkable grid when it changes after load (a Breach expanding, doors opening, a grid still streaming in). Before, it was read once per area, so the map could stay incomplete.

Fixes and additions so far:

- **Island rumour filter** — dashboard Atlas → Expeditions → Rumours: tick which Expedition island rumours show (labels and boat → island lines); unticked ones are hidden.
- **Rumour arrows + island-aware map rules** — the ➤ toggle on a rumour rings every unrevealed island with that rumour and points an off-screen arrow at it (off by default). Expedition islands are told apart from same-named normal maps (by the island rumour on their EndgameMaps row): plain map-name rules now match normal maps only; target islands with `Island:<name>` (Maps table rows "… (island)") or the `Expedition Island` kind.

- **Offsets for the 2026-11-18 patch** — recovered and re-validated (`Game/Poe2Offsets.cs`),
  including the atlas node's EndgameMaps row and its rumour field.
- **Fogged atlas nodes** — labels the map/content of nodes still hidden under the atlas fog
  (dashboard toggle *Fog labels*).
- **Expedition island rumours** — shows each ocean island's rumour (e.g. "Somethin' fishy",
  "Cold as ice") on the atlas before it is revealed (dashboard toggle *Island rumours*).
- **Expedition boat → islands** — from each usable Expedition logbook boat on the atlas, draws a
  teal line to every unrevealed island it would reveal (the boat's 16×16 grid block), labelled with
  the island's rumour (dashboard toggle *Boat → islands*; boats are also listed in `/api/atlas`).
  Off-screen atlas node positions are unreliable (the game briefly overwrites them), so links are
  only drawn while the boat and the island are on screen, and are hidden near the screen edges.
- **Player hideouts** — finds other players' public hideouts on the atlas (the "Player Hideout"
  nodes from the 0.5.5 supporter-pack beacon) by their reward: each matching node gets a magenta
  ring with an "Owner · Reward" label (e.g. "Kinto#2375 · Chaos Orb"), also while fogged, plus an
  off-screen arrow. Dashboard Atlas tab: toggle *Player hideouts*, a *Hideout reward filter*
  (comma-separated, case-insensitive, matched against reward, reward id and owner, e.g.
  `divine, exalted`; empty = all) and a live table of every player hideout (`/api/atlas-hideouts`,
  also `playerHideouts` in `/api/atlas`). The hideout's mechanic modifier is not read yet.
- **Hideout reward table** — the panel's Atlas *Hideouts* tab picks which player hideouts are marked: one line per reward, with the smallest
  amount, today's value and a star that highlights it (gold, arrow and route). *Any other reward* covers what has no line. It replaces the
  text filter in the panel; a filter saved by an older version still applies until it is cleared.
- **Atlas nav fix** — the atlas graph was read once and went stale as the atlas grew, so routes to
  fogged targets were missing. The graph is now rebuilt whenever the edge vector changes, and the
  new `Game/AtlasNav.cs` does a multi-source BFS from every accessible node to **every** matching
  target (e.g. all fogged *Matriarch Halls*, not just a completed one). Nav rules also match the
  map Id. `/api/atlas` now reports `graphVersion` and the nav plan.
- **Research probes** (`POE2Radar.Research`): `--atlas-fogdump`, `--ui-strings-dump` /
  `--ui-strings-diff`, `--atlas-nav-debug "<tag>"` (explains why a target is or isn't routed) and
  `--boat-dump` (Expedition logbook boats — region action buttons and the 16×16 grid block each one
  reveals) and `--player-hideouts` (owner/reward of every public player hideout node).
- **Toggle all display rules** — one *All rules enabled* switch on the dashboard Rules tab turns every
  display rule on or off at once (saved like any rule edit).
- **Navigation respects the display rules** — an entity or landmark the rules hide (rule disabled, Hide
  rule, junk) is no longer an auto-path / F5 / nav-menu target, and an existing route to it is dropped
  as soon as its rule is turned off (e.g. disable the Breach rule → no more path to the Breach).
- **Atlas "Nearest only"** — Atlas tab toggle that auto-routes only to the nearest map (fewest hops) of each
  tracked rule, one route per rule, instead of to every match. The routed targets' rings and off-screen arrows are drawn
  larger with a white halo (arrow labelled "Route: …"); the other Nav targets are dimmed.
- **Temple guide** — with the Temple Console open, points at the next card or Medallion and the cell it goes on, and lists every
  step with the reason (dashboard *Temple* page). Three goals: most currency, reaching Atziri, or most experience. The board, cards and medallions are read from memory; the order is an estimate (nobody published what each
  room drops). Placing Restricted Rooms at the Architect's console gets advice only, not a cell.
- **Ritual guide** — with the Ritual Favours window open, suggests the next click: take, defer, reroll or give the tribute to
  the king. It uses the exact cost of each offer, the tribute and the rerolls left, all read from memory, and shows nothing when one
  of them can't be read (dashboard *Prices* page, *Ritual guide*).
- **Atlas sub-tabs** — the dashboard Atlas tab is split into *Maps*, *Expeditions* and *Player
  Hideouts* (the chosen sub-tab is remembered). The hideout table no longer jumps back to the top on
  its 3-second refresh (it only re-renders when the data changes and keeps scroll and focus).
- **Price unit** — *Price currency* (Exalted and Divine, Chaos and Divine, or only one of the three) in the dashboard *Prices* page,
  applied to every price chip (hover, loot tags, ground labels, ritual, runeforge). The pairs show
  div from 1 div up. **F11** in-game cycles the unit with a short on-screen notice
  (`hoverPrice.unitHotkey` in the config, 0 = off).
- **No duplicate Ritual value** — the hover price chip is hidden while hovering a Ritual tribute tile
  that already shows its own value chip (*Hide on Ritual tiles*, on by default).
- **Atlas fog radius** — *Fog radius (hops)* limits fog labels, island rumours and fogged content icons
  to fogged maps within N hops of a map you can run now (0 = every fogged map, the old behaviour).
- **Player hideout picker** — the *Player hideouts* toggle now fully controls hideout markers (ring,
  label, off-screen arrow and any route; a Nav/Arrow rule can't bring them back while it's off). The
  hideout table is only shown while the toggle is on and has a checkbox per hideout (plus all/none):
  unchecked hideouts get no ring, label, arrow or route. Picks are saved per owner; new hideouts start
  checked when they match the reward filter.
- **Always mark rares & bosses** — rare and unique monsters stay on the map even when no rule draws
  them (falling back to the Monster · Rare / Unique icon); uniques get a double boss ring, and a rare
  restyled by another rule (e.g. a mechanic rule) gets a ring. Settings → Radar Display toggle
  *Always mark rares & bosses* (on by default; a Hide rule still wins).

## Features

- **Map overlay** — when the in-game map is open, draws the walkable-terrain mask + entity dots,
  projected player-centered onto the game's map.
- **Entity radar** — alive enemies (red), NPCs, chests, area transitions, other players, and
  **POIs** (anything the game flags with a minimap icon) shown with a ring. Optional world-space
  **HP bars** over monsters.
- **Tile landmarks** — static features pulled from terrain tile data (boss arenas, area
  transitions, …), shown the moment you enter an area, with community-curated friendly names.
- **Atlas overlay** — on the open Atlas, highlights and labels nodes by content/map type, draws
  off-screen arrows to tracked maps, and auto-routes: shortest-hop route lines from where you are
  to every tracked tile, with hop counts. Track boss tiers (Deadly, Twinned, …), special maps
  (Citadels, Towers, Unique maps), and any content type; biome-coloured borders on tracked labels.
- **Loot values** — prices dropped items from poe.ninja and draws the value on the drop / its loot
  tag, including revealing what **unidentified uniques** are. Filter by category and value floor.
- **League reward values** — see what a reward is worth before you commit: value chips on every
  **Ritual** tribute-shop tile, a **Runeshape monolith's** best reward and rune count shown on the
  map *before* you open it, and prices on the **Runeforge** (Runeshape Combinations) panel.
- **Monster threat detection** — flags dangerous rare/magic monster mods and auras.
- **Navigation** — pick any landmark, POI, or entity as a destination and the overlay draws a
  smoothed A* route to it: on the in-game map when it's open, or as waypoints on the world ground
  when it's closed. Multi-select (each route its own color). Auto-nav patterns (e.g. the expedition
  encounter) re-acquire their target automatically in each new zone.
- **The game's own map icons** — whatever Path of Exile 2 marks on its map is drawn with the same art (848 icons), plus
  skulls for rares and bosses. Each display rule can keep it, pick another game icon or use a drawn shape. Turn it off or resize
  it under *Map*.
- **Customizable icons & display rules** — per-rule icon shape/color/size/opacity, editable live in
  the dashboard; drop your own `*.svg` into the `icons/` folder next to the exe to add or override
  any icon.
- **Updates itself**: when it opens, it installs the newest release of this repository (checked against the SHA-256 GitHub publishes) and opens again. While you play, it only tells you,
  and the panel has the button. Setting: *Diagnostics*, *Update when the radar opens*. The replaced version stays next to it as `POE2Radar.Overlay.previous.exe`.
- **Control panel** — its own app window (**F3** in-game, or the tray icon). It opens with the exe and
  waits for the game; closing it only hides it. The same page is served at `http://localhost:7777`, and
  the previous dashboard stays at `/classic`. `--no-panel` skips the window, `--console` shows the live
  log. Without the WebView2 runtime (built into Windows 11) it opens in the browser instead. It has a
  searchable list of every entity/landmark you can click to navigate to, plus settings tabs (radar
  display + icon styling, monster HP bars, atlas tracking, loot-value pricing/league, monster-mod
  rules). Served same-origin only; setting/navigation writes are loopback-gated.
  Read endpoints: `GET /state`, `/entities`, `/landmarks`, `/api/icons`.

## Download (no build required)

Grab the latest **`POE2Radar-vX.Y.Z-win-x64.zip`** from the
[Releases page](https://github.com/jbar2797/POE2Overlay/releases), unzip, and run `POE2Radar.Overlay.exe`
**as Administrator** (reading another process's memory requires it) with PoE2 already running.
The build is self-contained — no .NET install needed.

Notes:
- Windows SmartScreen may warn about an unsigned exe (expected for a community tool) — "More info →
  Run anyway".
- Antivirus may flag it because it reads game memory; that's
  inherent to what the tool does.

## Build from source

Requires the **.NET 10 SDK**, Windows x64.

```
dotnet build POE2Radar.slnx
# launch with PoE2 already running and you in a zone:
src\POE2Radar.Overlay\bin\Debug\net10.0-windows\POE2Radar.Overlay.exe
```

Reading another process generally requires running the overlay **as Administrator**.

To **exit**: right-click the **system-tray icon → Exit PoE2 Round Radar Plus**, or press **F9**.

Hotkeys: **F9** quits; **F3** opens the control panel; **F2** checks the price of the item under the mouse; **F6** opens the regex menu; **F5** routes to
the nearest landmark/POI and **F7** clears routes; **F10** (with the Atlas open) inspects the
hovered tile and sets a route start/end. All other settings live in the dashboard (no calibration
hotkeys, to avoid accidental presses).

To contribute, see [CONTRIBUTING.md](CONTRIBUTING.md).

## Diagnostics / reporting a bug

Every session is logged automatically to `logs\radar-<date>-<time>.log` next to the exe (timestamped
console output plus crash stack traces; the last 10 sessions are kept, 20 MB cap each).

To report a problem, open the control panel (**F3**) → **Diagnostics** tab:
1. While reproducing the issue, type what you see and press **Add note** (adds a marker to the log).
2. Press **Snapshot** at the problematic moment (saves the current state, atlas data, settings and
   attach health to `logs\snapshots\`).
3. Press **Export logs (.zip)** — the browser downloads `POE2Radar-diag-<version>-<time>.zip` (a copy is
   also saved in `exports\`). Send that zip to the developer.

The zip contains only the kept logs, snapshots, `config\radar_settings.json`, `config\display_rules.json`
and a `system-info.txt` (app/OS/.NET version, game process + window size) — no price or other caches.
Everything in it is **redacted**: your user-profile path becomes `%USERPROFILE%`, your Windows user name
`<user>`, the PC name `<machine>`, your character name `<character>`, and e-mail addresses `<email>`.

## Architecture

Three projects:

- `src/POE2Radar.Core` — memory plumbing (`OpenProcess` + `ReadProcessMemory`), the PoE2 offset
  table (`Game/Poe2Offsets.cs`), and the live read layer (`Game/Poe2Live.cs`).
- `src/POE2Radar.Overlay` — the radar `.exe`: attaches, AOB-resolves the game roots, runs the tick
  loop, renders the Direct2D overlay, and serves the API.
- `src/POE2Radar.Research` — dev-time offset discovery/validation tools (AOB scan, HP value-scan,
  entity/tile/UI probes, an area-change watcher). Never linked into the overlay binary.

## Offsets & patches

PoE2 memory offsets drift with game patches. Validated offsets live in `Game/Poe2Offsets.cs`
(each marked `✓` when confirmed live). After a patch that breaks reads, use the `POE2Radar.Research`
probes to re-discover them. There is no live oracle for PoE2, so validation is value-scan / manual.

## Credits

The price check and regex screens come from [PoE2 Round Radar](https://github.com/ThePoyer/poe2-round-radar) (MIT), which started from [Guia do Exilado](https://github.com/zahduk/guia-do-exilado) (MIT) and credits Exile-UI, Exiled Exchange 2, poe.re and ExileLens. Item tables come from [RePoE](https://repoe-fork.github.io/poe2/).

Memory-layout research and the AOB approach draw heavily on the open-source **GameHelper2** project
(its `GameOffsets` were the starting reference for PoE2's struct shapes). GameHelper2 is not
redistributed here; only independently re-validated offset values are recorded in this repo.

## License

MIT — see [LICENSE](LICENSE).
