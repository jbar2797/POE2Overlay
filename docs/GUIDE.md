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

## Waystones and tablets

Open your stash or inventory. The ones worth a look have a mark in their corner:

- **Star:** other players may pay for it. Check its price (F2) before you use it.
- **Check:** finished and good to use.
- **Plus:** not finished, but worth finishing.
- **Red mark:** good totals, but it has something your build can't run.

Select one to read why, and which orb to use next.

**Waystones.** Every affix makes the map harder and pays a bonus for it, so no affix is good in itself. What counts is the totals: Monster Effectiveness, Monster Rarity, Item Rarity, Pack Size and Waystone Drop Chance. A total that is high enough is marked green, a dangerous affix red.

**Dangerous affixes.** The guide starts with the ones most players skip: lower maximum resistances, less recovery, monsters that penetrate resistances, Temporal Chains, and dealing no damage for 3 of every 10 seconds. Three or more affixes that make monsters hit harder count as dangerous together. Every build is different, so change the list under *What my build can't run*.

**Tablets** are judged by what they are for. A tablet is only good when it does a job in a way of farming, and the guide names it: "Good for Abyss Depths". If it falls short, it tells you why: "only 15 on Abyssal Depths, needs 16". A tablet that was already used is never marked for selling.

**Abyss** has four ways of farming, taken from guides by good players:

| What I farm | Tablets | Waystone |
| --- | --- | --- |
| Abyss Depths | 3 Abyss tablets, each with a 16% or higher chance for Abyssal Depths and 2 of these: more rares from Abysses, monster effectiveness, monster rarity, more rare monsters | Monster Effectiveness 20, Monster Rarity 20 |
| Abyss in Delirium cities | The unique tablet Unforeseen Consequences and 3 tablets of different kinds, none of them Abyss, each with an additional map modifier and more rare monsters | Monster Rarity 55 |
| Abyss in cities | Unforeseen Consequences, 1 Abyss tablet with Abyssal Depths, and 2 of other kinds with a Rogue Exile | Monster Effectiveness 29 |
| Abyss chests | 1 Abyss tablet with four additional Abysses and 2 with double pit rewards | Item Rarity 40 |

Abyss Depths is the cheapest to start with. It comes from [this video](https://www.youtube.com/watch?v=V5aldzG2DGE); the two city ones come from [this guide](https://maxroll.gg/poe2/currency/200-delirium-abyss-farming-strategy). The other kinds of tablets still go by a simple list of good affixes.

**Which orb is next:**

| You have | Use |
| --- | --- |
| A normal waystone | Orb of Alchemy, then Exalted Orbs |
| A normal tablet | Orb of Transmutation, then Orb of Augmentation |
| A magic one with affixes worth keeping | Regal Orb, then Exalted Orbs |
| Any other magic one | Orb of Alchemy: it replaces all its affixes |
| A good rare one with room left | Exalted Orbs, one at a time |
| A good rare waystone with one dangerous affix | Chaos Orb, but it swaps one at random |

A waystone is finished with 6 affixes, which also opens all three tablet slots. Below tier 11 the guide is happy with 4. A tablet holds 2, and one more for each of the Atlas passives *Environment of the Exceptional* and *Divine Power*: tell the guide how many yours can have.

**What I farm** (control panel, *Atlas*, *Waystones and tablets*) judges everything for one thing, like Abyss Depths or Ritual. Pick yours for the clearest answers. With *Everything*, a tablet is measured against every way of farming, and only a waystone well above what one of them needs gets a check. Farming starts at tier 15: anything lower is for climbing.

The lists follow what players looked for in December 2026, and prices change. To use your own, save a copy of [this file](../src/POE2Overlay.Core/Game/map_item_guide.json) as `map_item_guide.json` in the `config` folder next to the app and edit it. Changes work right away; if it has a mistake, the built-in one is used and the log says why.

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
