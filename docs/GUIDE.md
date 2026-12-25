# Guide

Everything here can be turned on, off or changed in the control panel (**F3**).

## On the map

- **Layout:** the whole map's walkable ground, drawn over the game's own map.
- **Markers:** enemies, chests, shrines, exits and league content, with the game's own icons. Finished content turns gray.
- **Rares and bosses:** they stay marked at the last place you saw them.
- **Routes:** pick a place in the control panel, or press **F5** for the nearest one. With the map closed, the route is drawn on the ground.
- **Your own icons:** drop an `.svg` file into the `icons` folder next to the app.

## Loot and prices

- **Drops:** uniques, currency and more show their value, including unidentified uniques. Set the smallest value you care about.
- **Rewards:** prices on Ritual rewards, Runeshape monoliths and the Runeforge.
- **Price check (F2):** searches the trade site for the item under your mouse.
- **Selling guide:** help with rates at the Currency Exchange.
- **Market scout:** repeats your trade searches while you play and tells you when something shows up. It never buys anything.
- **Currency:** press **F11** to switch between exalted, divine and chaos.

## Atlas

- **Routes:** the shortest way to the maps and bosses you track.
- **Hidden maps:** names and content of maps still under the fog, and the rumours of Expedition islands.
- **Player hideouts:** choose the rewards you want, and the hideouts that have them are marked.
- **F10** over a map shows its details and sets the start or end of a route.

## Guides

- **Temple:** which card to place next, and where.
- **Ritual:** whether to take, defer or reroll.
- **Expedition:** where to place each explosive.

These are suggestions based on estimates, not guarantees.

## Keys

| Key | What it does |
| --- | --- |
| F2 | Price check |
| F3 | Control panel |
| F4 | Save a problem report |
| F5 / F7 | Route to the nearest place / clear routes |
| F6 | Regex menu |
| F9 | Close the app |
| F10 | Inspect a map on the Atlas |
| F11 | Change the currency prices are shown in |

Set your own on the control panel's hotkeys page. Built-in keys can't be reused.

## Updates

POE2Overlay updates when you open it. If a new version comes out while you play, it only tells you. The version it replaced stays next to it as `POE2Overlay.previous.exe`, in case you want to go back. You can turn this off under *Diagnostics*.

## Problems

- **It doesn't find the game:** run it as administrator.
- **No control panel window:** open <http://localhost:7777> in your browser.
- **Your antivirus complains:** the app reads the game's memory, which some antivirus programs flag.
- **Something is missing after a game update:** the overlay finds many things again by itself. What it can't read stays off until its next version, and it tells you so once in the game. The list is under *Diagnostics*, *After a game update*. If it hides something that works, turn off *Hide what a game update broke* there.
- **The game closed or restarted:** leave the overlay open. It waits in the taskbar and starts again with the game.

## Report a problem

1. When something looks wrong in the game, press **F4**. It saves what the overlay knew at that moment.
2. Open the control panel (**F3**), go to **Diagnostics** and press **Download reports**.
3. [Open an issue](https://github.com/jbar2797/POE2Overlay/issues/new/choose), say what happened and attach the zip.

Each report also has a picture of your screen. It stays on your PC, in the `reports` folder next to the program: look at it first, and attach it yourself if it helps.

Your Windows user name, computer name, character name and e-mail addresses are removed from the zip. Issues are public, so look through it before you attach it.
