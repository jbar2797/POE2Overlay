# Changelog

What changed in each version, newest first. Downloads are on the [Releases](https://github.com/jbar2797/POE2Overlay/releases) page. Versions up to 0.26.0 were released by [Polatto/POE2Radar](https://github.com/Polatto/POE2Radar/releases), the project this one continues from.

## Unreleased

### Added

- **Automatic mana flask, off until you turn it on.** It presses your mana flask key when your mana drops below the percentage you choose, one drink at a time, and lets the life flask go first. It finds your key in the game's own options. You find it next to the life flask, on the page that is now called *Flasks*. Like the life flask, it presses a key in the game: that can get your account banned, so think before you turn it on. With a controller it is only an experiment, off by default.

## 0.32.0 (2026-12-25)

### Added

- **Automatic life flask, off until you turn it on.** It presses your life flask key when your life drops below the percentage you choose, and it watches how your life moves: when poison or bleeding is about to kill you, or another hit like the last one could, it drinks earlier, and again while the flask is still healing you. It keeps the last drink for danger. Drinking at your percentage is confirmed in play with mouse and keyboard; the danger part has only been tried in simulated fights so far, and no flask saves you from one hit larger than your life. It finds your key in the game's own options. You find it under *Life flask* in the control panel. With a controller it is only an experiment, off by default: the game shows its keyboard screens for a moment each time, and the drink is not confirmed to work yet. It replaces the auto-flask that 0.23.0 took out, and it is the only feature that presses a key in the game: that can get your account banned, so think before you turn it on.

## 0.31.1 (2026-12-25)

### Fixed

- **"The game was updated" no longer appears when it wasn't.** With the overlay already open, starting the game could make it show that message and stay off.

## 0.31.0 (2026-12-25)

### Added

- **Ready for game updates.** When a patch changes the game, the overlay checks that everything it reads still makes sense. What only moved, it finds again by itself. What it can't read, it leaves out instead of showing it wrong, and tells you once what is off. *Diagnostics* in the control panel has the full list.
- **It follows the game.** When the game closes, for an update or anything else, the overlay waits for it and starts again on its own. Before, you had to open it again.
- While something is broken it looks for a new version of the overlay every few minutes.

### Changed

- The start page now tells the login screen from a game update that the overlay can't read yet.
- One error no longer closes the overlay or leaves an old map standing still on the screen.

## 0.30.0 (2026-12-24)

### Added

- **F4 saves a problem report.** When something looks wrong, press F4 in the game: the overlay saves everything it knew at that moment, with a picture of the screen, in the `reports` folder next to the program. To send one, use *Diagnostics* in the control panel. The picture stays on your PC.

### Changed

- **The overlay is much smoother.** It is now drawn directly by the graphics card. In a map at 3440x1440 it went from about 45 frames per second to between 113 and 148.
- **Smaller labels next to the runes of an expedition on the map.** The text and its box now fit the size of the icons and cover less of the map.
- Less work for your processor when the overlay has nothing to show, and no more short stops when the ground of a map changes.
- If nothing shows over the game with your graphics card, turn off *Draw with the graphics card* under *Diagnostics*.

### Fixed

- **The Strider of the Pit has one dot and one health bar.** The game counts it as five monsters on the same spot, and all five were drawn.
- The area level was not read since a game patch, so the rewards expected from expeditions and monoliths could be wrong.

## 0.29.0 (2026-12-24)

### Changed

- **New name: POE2Overlay.** The program is now `POE2Overlay.exe`. Versions up to 0.28.1 can't update to this one by themselves: download it once, and copy your `config` folder next to it to keep your settings.
- A new README and a [guide](https://github.com/jbar2797/POE2Overlay/blob/main/docs/GUIDE.md) in plain words.

## 0.28.4 (2026-12-24)

### Fixed

- **Chests in the Abyssal Depths have the coffer icon.** They showed the icon of an Abyss pit.

## 0.28.3 (2026-12-24)

### Fixed

- **One outline on the map instead of two.** The radar drew the map flat while the game raises it with the ground, so the two drifted apart as you explored. The radar now follows the height of the ground, and its outline lies exactly over the game's, so the two look like one line. Icons and routes follow the ground too.
- The outline is smooth, thin and see-through, in the color of the game's own, and has the same width at any zoom. Colors you chose yourself stay.
- **An Abyss whose Depths are open no longer shows as unfinished.** It turns gray like the other finished ones.
- **No more shrines that are not there.** A shrine you had already used could come back on the map after a trip out of the area, or after opening the radar in the middle of a map.
- On some maps a straight line ran along the edge of the map. It is gone.

## 0.28.2 (2026-12-24)

### Changed

- **Icons on the map are about 30% smaller.** "Game icon size" on the Map page still makes them bigger or smaller, and 1× is now the smaller size.

## 0.28.1 (2026-12-24)

### Fixed

- **The "Selling guide" shows up at the Currency Exchange with a controller.** That window is a different one inside the game, so the guide now reads its two trade tables.
- Rates below one are written the readable way around: 1:24.75 instead of 0.04:1.

## 0.28.0 (2026-12-24)

### Changed

- **The map is much easier to see through.** The gray wash over the ground is almost gone, the walls are a thin pale line, and the terrain fades around your character. "Map strength" on the Radar page makes it fainter or stronger. Colors you picked yourself are kept.
- **Enemies show up from farther away**: about 290 grid cells instead of 210, as far as the game itself knows of them. The far ones are a little fainter.

### Fixed

- **The map closes under the game's screens**: character, stash, vendors, Currency Exchange and the pause menu.
- **Every Abyss coffer is a chest on the map.** Only the rare ones were. The others left the finished pit as the only marker.
- **With a controller, the item you have selected gets its price**, the price check (F2) reads it, and panels keep off its tooltip, like with the mouse.
- Opened chests leave the map.

## 0.27.1 (2026-12-24)

### Changed

- **This is a separate project now.** The radar looks for updates only in its own repository, and no longer tells about or installs versions of the project it was forked from.
- **A white ring marks the enemy you are aiming at** on the map.
- **Rares and bosses fade while they can't be hit** and light up again when they can.
- **The radar says when a game patch breaks the enemy dots**, and shows too many of them meanwhile instead of none.
- **A copy you built yourself is never replaced by an update.** It tells you about the new version and leaves your copy alone.
- **The Ritual guide sits on the left of the Favours window**, next to the rewards. It was on the right, over the name in the item tooltips.
- Health bars, Atlas marks and their labels now grow with the resolution like the rest of the overlay. They keep their size at 1080p.

### Fixed

- **A shrine leaves the map once it is used** and does not come back when you walk away. Routes no longer lead to it.
- **The "Selling guide" no longer shows up away from the Currency Exchange.** With a controller, a skill icon was taken for the exchange window.
- **Panels always fit on the screen**, at any resolution. They keep off the inventory, the stash and other game windows, off the HUD and off each other, and step aside while an item's tooltip is open.
- **The Atlas route to the Sacred Reservoir goes through the maps that open it.** The ones with essence streaming into it have to be finished first: they get a gold ring and their order (1/3, 2/3, 3/3), and the route covers what is left. Routes no longer pass through a map that is still locked.
- **Corrupted maps count as open or completed on the Atlas.** They were taken for closed, so routes went around them or started too far away, and "hide completed" kept showing them.
- **One feature that fails no longer freezes the map.** The rest goes on, the radar says which one stopped, and the log keeps the reason.
- The Shrine, Ritual, Breach and Essence icons go only on the mechanic itself, not on anything with that word in its name.
- **Enemy dots go away when the enemy dies.** Beyond portals, blood bursts and other effects that appear where monsters die were drawn as living monsters, so a dot stayed over the corpse.
- **A dot is always something you can kill.** Tornados, curse zones, tormented spirits and other effects the game counts as monsters no longer get one. Rares and bosses keep their icon while they can't be hit.
- **The shrine icon no longer follows you** after you take a shrine. It was drawn on the effect that carries the buff.
- **Any resolution and window shape.** In windows wider than 2.4:1 the game keeps its interface away from the sides, and the prices, guides and Atlas marks were drawn as if it did not. In windowed mode the title bar and borders moved everything. With Windows at 125% or 150% the overlay was stretched. It follows all of them now, also when you resize the game while playing.
- **Black bars.** When the game shows a picture narrower than its window, health bars, routes and drop names stay on the picture.
- The Atlas route key (F10) picks the map under the mouse also when the game is on a second monitor or in a window.
- **Controller mode.** The Atlas marks and routes, the Ritual prices, the Temple Console, the Currency Exchange, the Runeforge rewards and the ground prices looked for each window where the mouse and keyboard interface has it, and the controller interface has them elsewhere. The radar now finds them in both, also when you switch in the middle of a map.
- With a controller, *Only with the mouse on the item* no longer hides every ground price, and a mouse left over a Ritual reward no longer hides the other prices.

## 0.26.0 (2026-12-24)

### Added

- **The radar updates itself.** When it opens, it looks for a newer version here on GitHub, checks the file against the SHA-256 GitHub publishes, installs it and opens again. *Not now* puts it off. If a version comes out while you play, the radar says so in the game and the panel gets an *Update now* button. The version it replaced stays in the same folder as `POE2Radar.Overlay.previous.exe`, and opening that one is the way back. Turn it off under *Diagnostics*, *Update when the radar opens*. This is the last version you need to download by hand.
- **Market scout.** Tell it the item, the stats and the most you would pay, and it repeats the search on the trade site while the game is open. When something shows up at your price, a small box on the left of the game shows it with a soft sound, and *View on site* opens that listing. While it only scans, the mouse goes through the box, and it nearly vanishes when the cursor gets close. With the game in the background, Windows shows a notice instead. It never buys, has no login and sends nothing to the game. It leaves most of the trade site's limit to your price checks, and waits while PoE2 Round Radar is scanning on the same computer. The new *Market scout* page has the list, takes an import code or a trade site link, and brings the searches of PoE2 Round Radar the first time.
- **Minimum quality** in a scout search. *Corrupted only* starts it at 20, because a corrupted item can no longer gain quality.
- **You choose whether to spend Liquid Verisium**, with one switch for maps and one for Grand Expeditions, both on: *Expedition*, *Planner*. Off, the planner never suggests a reroll there.

### Changed

- **F3 opens the control panel**, instead of F12, which is the Steam screenshot key.
- **Clearer expedition markings.** Every explosive is a numbered spot, only the next one is filled and shows its blast, and arrows lead to it. Off the screen, an arrow at the edge points to it. The lines to the remnants step aside while you place, and come back after the detonation. Remnants are now called by letters (A, B, C), on the panel and on the ground, so they are not mistaken for the explosives.
- **The temple entrance** (the waygate to the Vaal Ruins) shows up by that name, with an icon of its own, and no longer starts a route by itself. Pick it in the destination list to draw one.
- **Removed: prices on the stash and the inventory** (F3). The price of the item under the mouse and the price check are still there.

### Fixed

- **The expedition inside a map is planned with its own number of explosives** (5, or what your Atlas passives give: the radar keeps the last count it saw). It was planned with the 15 of a Grand Expedition, and the panel called it one.
- **The route of the expedition inside a map uses its real range and blast**, both smaller than in a Grand Expedition, so the spots are where the game lets you place them. The range grows on its own if your Atlas passives allow longer steps. The arrows go around what you can't walk through, such as a bridge.
- **The expedition route follows what changes before you place the first explosive**: the real count of explosives, new chests and remnants, prices and your settings. It used to stay as first drawn.
- **Taking your explosives back no longer hides the plan.** The radar took it for a detonation.
- **The breach you defend** is marked like a breach, with the word *Defend*, stays on the map after you walk away and turns gray once it is over. It used to show as a small plain point.

## 0.25.0 (2026-12-24)

### Added

- **Price check.** Point at an item, in any window or on the ground, and press **F2**: the radar reads it from memory (nothing is copied, no key goes to the game) and searches the trade site. Check or uncheck the mods to compare by. When mods are left out, it says the price is probably low. Resistances are compared by their totals, so the single resistance lines start unchecked. A belt always starts with its charm slots checked.
- **Regex menu.** **F6** lists your starred stash searches and one search per map preset. Pick one and paste it with Ctrl+F, Ctrl+V. The new *Regex* page creates and saves them. If PoE2 Round Radar is installed, its searches are brought over the first time.
- **Prices on your currency.** With the stash or the inventory open, press **F3**: each currency shows what one unit is worth, and a strip under the window adds up the open tab and names what is worth most. F3 again, or closing the window, hides it. Labels start at 1 chaos and the outline at 10, both under *Prices*, *Stash and inventory*.
- **Ground prices only on hover**, off by default: *Prices*, *Only with the mouse on the item*.
- **Mechanics from farther away.** Breaches, Abyss pits, supply chests, strongboxes, shrines and rare chests show up on the map, faded, before the game marks them, and stay there after you walk away. Turn it off under *Map*, *Mechanics from farther away*.
- **Finished mechanics turn gray**: Breach, Abyss, Ritual and the supply chest. The last ritual, where you buy the Favours, turns red instead. Strongboxes, shrines and chests disappear once used.
- Every ritual, breach, Abyss pit and supply chest still to do is in the destination list, so you can draw a route to it.

### Changed

- **The route to the nearest landmark moved from F6 to F5.**
- **A currency is never priced in itself.** A Divine Orb shows its value in chaos (or in exalted, with *Exalted and Divine*), a Chaos Orb in divine and an Exalted Orb in chaos. Applies to every price: tooltip, ground, Ritual, Runeforge, Expedition and hideout rewards.
- **Atlas marks say which map it is.** With the whole *Citadel* category marked, every one read "Citadel". Now it reads The Iron Citadel, The Copper Citadel or The Stone Citadel. Same for towers, unique maps and the other categories.
- **The menu in the game is now only its icon**, so it stops covering the stash tabs. Rest the cursor on it to open the bar with the corner buttons, click to drop the list, and it opens and closes smoothly.

### Fixed

- **The Jade Isles are no longer marked as a Citadel**, nor are the two Enigma Chambers of the quest: the game's internal names for them contain "Citadel". The category is now only Iron, Copper and Stone. To keep the Jade Isles marked, mark them by name under *Atlas*.
- Abyss pits have their own rule. They were drawn small, as a plain point of interest.
- The Breach rule works again. The game calls the breach by another name, so it was drawn small, as a plain point of interest, and ignored the rule's icon and size.

## 0.24.0 (2026-12-23)

### Added

- **Choose which player hideouts to mark, by reward.** *Atlas*, *Hideouts* has a table with the currencies and the best uniques, what each one is worth now and the smallest amount you care about. Add any of the 1,249 rewards the game can offer, or turn off everything that is not in the table.
- **Highlighted hideouts.** A star in that table draws the hideout in gold, larger, with an arrow and a route to it. Mirror of Kalandra, Mageblood, Headhunter and Hinekora's Lock start highlighted.

### Changed

- **New name: PoE2 Round Radar Plus.** The repository, the exe, your settings and your hotkeys stay where they are, so updating is still just replacing the exe.
- **New look**, in the panel and over the game: darker, with a single light blue, a new title font and a new icon. The mark in the panel lights up while the radar is reading the game.
- Tabs and pages of the panel change smoothly. With reduced motion turned on in Windows, they only fade.
- The seventh route color and the Expedition rumour lines on the Atlas changed, so they are easy to tell from the new blue.
- The whole interface is in English now: the control panel, the temple and ritual guides, the Expedition planner, the tray menu and the notices in the game.
- Numbers use the English format (0.39 and 1,000), whatever the region of your Windows.

### Fixed

- **Works with the December 23 game patch.** Atlas routes and the owner and reward of player hideouts had stopped working.

## 0.23.0 (2026-12-23)

### Added

- **Control panel in its own window.** It opens with the radar, waits for the game and has a search for every setting. F12 or the tray icon brings it back. The old dashboard is still at `http://localhost:7777/classic`.
- **Ritual guide.** With the Favours window open, it suggests what to click next: take an item, defer it, reroll or give the tribute to the king. It reads the exact cost of each item from the game. Turn it off under *Preços*, *Guia do Ritual*.
- **Temple guide.** With the Temple Console open, it points at the next card or Medallion and the cell it goes on, and explains why. Pick a goal under *Templo*: Currency Farm, Atziri Farm or Leveling.
- **The game's own map icons.** The radar now draws the 848 icons that Path of Exile 2 uses. Each rule can keep its icon, pick another one or go back to a drawn shape.
- **Prices in chaos.** Choose Exalted and Divine, Chaos and Divine, or a single currency. F11 switches between them in the game.

### Changed

- Everything drawn over the game has a new look, with curved routes, and it scales with the height of the game window.
- The panel and most of the text over the game are now in Portuguese. Game terms stay in English.
- *Nearest only* in the Atlas draws one route for each map you track. Before, it drew a single route for all of them.
- In the Ritual window, pointing at an item hides the prices of the others, so they no longer cover the game's tooltip.
- The Vaal Ruins with the Temple Console no longer start a route to the waygate on their own. F6 still does it.
- The radar has no console window any more. Run it with `--console` to see the live log.

### Removed

- **Auto-flask.** Pressing keys in the game was too risky. The radar no longer sends any key or click to Path of Exile 2, and F8 does nothing now.

### Fixed

- Ritual prices count the whole stack. Before, a stack of 5 showed the price of 1.
- Websites open in your browser can no longer change the radar's settings.

## 0.22.0 and earlier

These versions have no written notes. The commits of each one are linked on the original project's [Releases](https://github.com/Polatto/POE2Radar/releases) page, and the *About this project* section of the [README](README.md) lists the main features.
