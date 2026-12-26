// Every plain setting of the panel: pages, search and key binding are all built from this list.
// `path` is the JSON path in radar_settings.json. A row without `kind` is an on/off feature (its path is the
// FeatureToggles id). A feature registered in FeatureToggles.cs but missing here still shows up, under "New".
const num = (min, max, step = 1, unit) => ({ kind: 'num', min, max, step, unit });
const EX = 'ex';

export const PAGES = [
  { id: 'home', title: 'Home', icon: 'home', lead: 'The area you are in and what is turned on.' },
  {
    id: 'map', title: 'Map', icon: 'map', group: 1, lead: "What the radar draws over the game's map.", preview: true,
    sections: [
      { title: 'What shows up', rows: [
        { path: 'showTerrain', name: 'Terrain', help: 'Paints the ground you can walk on, even where you have not been yet.' },
        { path: 'gameIcons', name: 'Game icons', help: "Uses Path of Exile 2's own art. When off, the shapes from Icons and rules are used." },
        { path: 'mapOpacity', ...num(0.2, 1, 0.05, '×'), name: 'Map strength', help: 'Lower lets you see more of the game through the map.' },
        { path: 'mapClearCenter', name: 'See-through around me', help: 'The color of the ground fades out around your character, where the fight is. The walls stay.' },
        { path: 'hideMapOnScreens', name: 'Close under game screens', help: 'No map while the inventory, a vendor, the exchange or the pause menu is open.' },
        { path: 'gameIconScale', ...num(0.5, 2.5, 0.05, '×'), name: 'Game icon size' },
        { path: 'showIconLabels', name: 'Names next to the icons', help: "Each rule's text, such as Waypoint or Strongbox." },
        { path: 'showPlayerBlip', name: 'My position', help: 'The dot in the middle of the map, where your character is.' },
        { path: 'showNavPaths', name: 'Routes', help: 'The line to the destinations you picked, on the map and on the ground.' },
        { path: 'mapBossLandmarks', name: 'Boss arena', help: 'Marks the arena as soon as the map loads.' },
        { path: 'useCuratedLandmarks', name: 'Plain names for landmarks', help: "Uses the community's name (boss, exit, reward) instead of the game's code." },
        { path: 'styles.landmark.enabled', name: 'Landmarks without a rule', help: 'Also marks the landmarks that have no icon in Icons and rules.' },
        { path: 'rememberFinds', name: 'Mechanics from farther away', help: 'Breach, Abyss, supply chest, strongbox, shrine and rare chests: marked before the game does and kept after you walk away.' },
        { path: 'hideJunk', name: 'Hide clutter', help: 'Removes visual effects that the game lists as objects.' },
      ] },
      { title: 'Terrain color', rows: [
        { path: 'terrain.interiorColor', opacity: 'terrain.interiorOpacity', kind: 'tint', name: 'Ground' },
        { path: 'terrain.edgeColor', opacity: 'terrain.edgeOpacity', kind: 'tint', name: 'Walls', help: "The outline of rooms and corridors. It lies exactly over the game's own and has the same color, so the two look like one line." },
      ] },
      { title: 'When and how it draws', rows: [
        { path: 'alwaysShowOverlay', name: 'Show while the game is in the background', help: 'Handy to see the result while you change things here.' },
        { path: 'fpsCap', kind: 'select', cast: Number, name: 'Frames per second', help: 'Fewer frames are lighter on the game.',
          options: [[0, 'Same as the monitor'], [30, '30'], [60, '60'], [90, '90'], [120, '120'], [144, '144'], [165, '165'], [240, '240']] },
        { path: 'landmarkClusterGap', ...num(0, 64, 1, 'tiles'), name: 'Merge repeated landmarks', help: 'Equal landmarks within this distance become one. Higher means fewer marks on the map.' },
      ] },
      { title: "Alignment with the game's map", help: 'Only change this if the drawing is off from the map.', rows: [
        { path: 'scaleMul', ...num(0.1, 5, 0.01, '×'), name: 'Scale' },
        { path: 'offX', ...num(-2000, 2000, 1, 'px'), name: 'Move sideways' },
        { path: 'offY', ...num(-2000, 2000, 1, 'px'), name: 'Move up or down' },
      ] },
    ],
  },
  {
    id: 'monsters', title: 'Monsters', icon: 'monster', group: 1, lead: 'Who is marked on the map and the health bar above each one.', preview: true,
    sections: [
      { title: 'On the map', rows: [
        { path: 'showMonsters', name: 'Mark monsters', help: 'The icon and color of each one come from Icons and rules.' },
        { path: 'alwaysMarkRareUnique', name: 'Always mark rares and bosses', help: 'Even when no rule draws them. A hide rule still wins.' },
        { path: 'rememberRareUnique', name: 'Remember rares and bosses', help: 'Leaves a faded outline where you last saw one.' },
      ] },
      { title: 'Health bar', custom: 'hpbars', rows: [
        { path: 'hpBars.height', ...num(1, 30, 1, 'px'), name: 'Bar height' },
        { path: 'hpBars.offsetY', ...num(-200, 200, 1, 'px'), name: 'Distance from the monster', help: 'Negative goes up, positive goes down.' },
        { path: 'hpBars.offsetX', ...num(-200, 200, 1, 'px'), name: 'Move the bar sideways' },
      ] },
    ],
  },
  { id: 'rules', title: 'Icons and rules', icon: 'rules', group: 1, lead: 'The icon of each thing on the map. The first enabled rule that matches wins, from top to bottom.',
    tabs: [['rules', 'Rules'], ['hidden', 'Hidden']], keywords: 'color shape size icon hide strongbox shrine ritual breach essence chest npc' },
  { id: 'landmarks', title: 'Landmark names', icon: 'pin', group: 1, lead: 'The name shown on each fixed point of the map: boss, exit, reward.', keywords: 'landmark import export rename' },
  {
    id: 'atlas', title: 'Atlas', icon: 'atlas', group: 2, lead: 'What to highlight and where to draw routes on the Atlas.',
    tabs: [['maps', 'Maps'], ['items', 'Waystones and tablets'], ['appearance', 'Appearance'], ['colors', 'Color groups'], ['hideouts', 'Hideouts']],
    keywords: 'citadel tower boss highlight arrow route color group waystone tablet affix',
    sections: [
      { tab: 'items', title: 'Waystone and tablet guide', help: 'In the stash and the inventory. Star: may be worth money, check its price first. Check: ready and good. Plus: worth finishing with orbs. Red mark: good totals, but dangerous.', rows: [
        { path: 'mapItems.enabled', name: 'Waystone and tablet guide', help: 'Tells which ones to use, finish, sell or leave.' },
        // The ids are the farms of map_item_guide.json; a test compares the two lists.
        { path: 'mapItems.farm', kind: 'select', name: 'What I farm', help: 'Judges every waystone and tablet for it, and says what is missing. "Abyss Depths" is the one with 3 Abyss tablets.',
          options: [['', 'Everything'], ['abyss', 'Abyss Depths'], ['abyss-delirium', 'Abyss in Delirium cities'], ['abyss-city', 'Abyss in cities'], ['abyss-chests', 'Abyss chests'], ['breach', 'Breach rares'], ['hiveblood', 'Hiveblood and Wombgifts'], ['ritual', 'Ritual'], ['delirium', 'Delirium'],
            ['expedition', 'Expedition'], ['strongboxes', 'Buried strongboxes'], ['tablets', 'Tablet farming'], ['bosses', 'Citadels and bosses'], ['gold', 'Gold'], ['temple', 'Temple'], ['leveling', 'Leveling']] },
        // The ids are the dangers of map_item_guide.json; a test compares the two lists.
        { path: 'mapItems.avoid', kind: 'chips', name: "What my build can't run", help: 'A waystone with one of these is marked red and not recommended. It starts with the ones most players skip. With none picked, nothing counts as dangerous.',
          options: [['max-res', 'Lower maximum resistances'], ['recovery', 'Less recovery'], ['penetration', 'Monsters penetrate resistances'],
            ['temporal', 'Temporal Chains'], ['no-damage', 'No damage for 3 of every 10 seconds'], ['weakness', 'Elemental Weakness'],
            ['crit', 'Monster critical hits'], ['speed', 'Faster monsters'], ['damage', 'More monster damage'], ['chaos', 'Extra chaos damage'],
            ['fire', 'Extra fire damage'], ['cold', 'Extra cold damage'], ['lightning', 'Extra lightning damage'], ['marked', 'Marked for Death'],
            ['soul-eater', 'Soul-eating rares'], ['burning', 'Ignited ground'], ['shocked', 'Shocked ground'], ['chilled', 'Chilled ground'],
            ['mana-ground', 'Mana siphoning ground'], ['slower-skills', 'Slower with each skill used'], ['vines', 'Grasping Vines'], ['enfeeble', 'Enfeeble'],
            ['cooldown', 'Slower cooldowns'], ['flasks', 'Fewer flask charges'], ['poison', 'Poison'], ['bleeding', 'Bleeding'],
            ['armour-break', 'Armour break'], ['stun', 'Stun buildup'], ['monster-res', 'Monster elemental resistances'],
            ['curse-effect', 'Weaker curses on monsters']] },
        { path: 'mapItems.tabletAffixes', kind: 'select', cast: Number, name: 'Affixes my tablets can have', help: 'Two Atlas passives add one each: Environment of the Exceptional and Divine Power.',
          options: [[2, '2 (neither passive)'], [3, '3 (one of them)'], [4, '4 (both)']] },
        { path: 'mapItems.markTooltip', name: 'Marks on the tooltip', help: 'Green or gold on what is worth having, red on what is dangerous. A faint check only helps a little.' },
        { path: 'mapItems.showPanel', name: 'Verdict next to the tooltip', help: 'What it is good for or missing, and which orb to use next.' },
        { path: 'mapItems.showBadges', name: 'Marks on the items', help: 'In the corner of each one worth a look.' },
      ] },
      { tab: 'appearance', title: 'Routes', rows: [
        { path: 'atlasShowRoute', name: 'Draw routes', help: 'The F10 route and the automatic ones.' },
        { path: 'atlasAutoRoute', name: 'Automatic routes', help: 'Draws a route to every map marked with Route.' },
        { path: 'atlasNavNearestOnly', name: 'Only to the nearest of each', help: 'One route per marked map, to the one with the fewest steps. When off, it draws routes to all of them.' },
        { path: 'atlasRouteArrowSpacing', ...num(1.5, 18, 0.5, '×'), name: 'Space between route arrows' },
      ] },
      { tab: 'appearance', title: 'What stays visible', rows: [
        { path: 'atlasHideCompleted', name: 'Hide completed maps' },
        { path: 'atlasHideAccessible', name: 'Hide maps I can already open' },
        { path: 'atlasShowBiomeBorder', name: 'Biome color border' },
        { path: 'atlasShowContentIcons', name: 'Content icons', help: 'Breach, boss and others, above marked maps and maps under the fog.' },
        { path: 'atlasContentIconSize', ...num(12, 64, 1, 'px'), name: 'Content icon size' },
      ] },
      { tab: 'appearance', title: 'Maps under the fog', rows: [
        { path: 'atlasShowFogLabels', name: 'Names in the Atlas fog', help: 'Writes the map and its content before the fog clears.' },
        { path: 'atlasFogLabelRadius', ...num(0, 100, 1, 'steps'), name: 'How far', help: 'Counted from the maps you can already open. 0 means the whole fog.' },
      ] },
    ],
  },
  {
    id: 'temple', title: 'Temple', icon: 'temple', group: 2, lead: 'Tells you where to place each card when you open the Temple Console.', keywords: 'atziri temple console card room medallion architect incursion',
    sections: [
      { title: 'Temple guide', rows: [
        { path: 'temple.enabled', name: 'Temple guide', help: 'An arrow shows the next card or Medallion and the cell it goes on.' },
        { path: 'temple.showPanel', name: 'Panel with the reasons', help: 'Shows every step. When off, only the arrows stay.' },
        { path: 'temple.goal', kind: 'select', name: 'Temple goal', help: 'Currency Farm: rooms that give currency. Atziri Farm: the path to her. Leveling: rooms that give XP, in the campaign or the endgame.',
          options: [['Currency', 'Currency Farm'], ['Atziri', 'Atziri Farm'], ['Leveling', 'Leveling']] },
        { path: 'temple.fullTree', name: 'Full temple tree', help: 'Turn on if you have every Temple Point of the Atlas: rooms go up to IV.' },
      ] },
    ],
  },
  {
    id: 'expedition', title: 'Expedition', icon: 'expedition', group: 2, lead: 'Expedition planner, monoliths, essences and islands.',
    tabs: [['planner', 'Planner'], ['monoliths', 'Monoliths and essences'], ['islands', 'Islands']], keywords: 'rumour rumor boat logbook runeshape',
    sections: [
      { tab: 'planner', title: 'Planner', rows: [
        { path: 'expeditionPlanner.enabled', name: 'Plan the expedition', help: 'Tells you where to place each explosive and in what order.' },
        { path: 'expeditionPlanner.showPanel', name: 'Plan panel in the game' },
        { path: 'expeditionPlanner.panelFullList', name: 'Panel with the full list', help: 'When off, only the remnants that need a decision.' },
        { path: 'expeditionPlanner.showOnGround', name: 'Ground guide', help: 'With the map closed, shows the route and the next explosive.' },
        { path: 'expeditionPlanner.showChests', name: 'Chests by type', help: 'Each kind of reward in its own color.' },
        { path: 'expeditionPlanner.freezeRoute', name: 'Freeze the route', help: 'Keeps the plan while you place the explosives.' },
        { path: 'expeditionPlanner.hideAfterDetonation', name: 'Hide after the detonation' },
        { path: 'expeditionPlanner.useTerrain', name: 'Respect the terrain', help: 'Only suggests places you can walk to.' },
        { path: 'expeditionPlanner.autoMapMods', name: 'Read the map mods', help: "Adds the map's extra range and radius on its own." },
        { path: 'expeditionPlanner.replan', kind: 'action', label: 'Redo', name: 'Redo the plan now', help: 'Keeps the explosives you already placed.' },
        { path: 'expeditionPlanner.detailHold', kind: 'hold', name: 'Hold for details', help: 'While the key is down, shows everything about each remnant.' },
      ] },
      { tab: 'planner', title: 'What each chest is worth', help: 'The plan looks for the highest total. A chest of 10 is worth ten ordinary markers.', rows: [
        { path: 'expeditionPlanner.weights.currencyRare', ...num(0, 100, 0.5), swatch: '#ffd126', name: 'Rare Currency' },
        { path: 'expeditionPlanner.weights.unique', ...num(0, 100, 0.5), swatch: '#ff801a', name: 'Unique' },
        { path: 'expeditionPlanner.weights.runes', ...num(0, 100, 0.5), swatch: '#bf80ff', name: 'Runes' },
        { path: 'expeditionPlanner.weights.maps', ...num(0, 100, 0.5), swatch: '#8cf28c', name: 'Maps' },
        { path: 'expeditionPlanner.weights.currency', ...num(0, 100, 0.5), swatch: '#f2eba6', name: 'Common Currency' },
        { path: 'expeditionPlanner.weights.generic', ...num(0, 100, 0.5), swatch: '#cccccc', name: 'Other chests' },
        { path: 'expeditionPlanner.weights.relic', ...num(0, 100, 0.5), name: 'Relic' },
        { path: 'expeditionPlanner.weights.marker', ...num(0, 100, 0.5), name: 'Ordinary marker' },
      ] },
      { tab: 'planner', title: 'Remnants and rerolls', rows: [
        { path: 'expeditionPlanner.rerollInMaps', name: 'Spend Liquid Verisium in maps', help: 'Off, the expedition inside a map never suggests a reroll. For when you are not carrying any.' },
        { path: 'expeditionPlanner.rerollInGrand', name: 'Spend Liquid Verisium in a Grand Expedition', help: 'The same, on the islands.' },
        { path: 'expeditionPlanner.highValueDiv', ...num(0, 1000, 0.1, 'div'), name: 'Priority remnant from', help: 'Never leaves the plan to make room for a cheaper one.' },
        { path: 'expeditionPlanner.changeMinGainPct', ...num(0, 1000, 1, '%'), name: 'Suggest another reward', help: 'When another offer is worth at least this much more.' },
        { path: 'expeditionPlanner.rerollCostMultiple', ...num(0, 100, 0.5, '×'), name: 'Suggest a reroll below', help: 'How many times the price of Liquid Verisium the best reward must be worth.' },
        { path: 'expeditionPlanner.rerollMaxPerMap', ...num(0, 99), name: 'Rerolls per map' },
        { path: 'expeditionPlanner.rerollMinHoles', ...num(0, 12), name: 'Reroll only with this many holes' },
      ] },
      { tab: 'planner', title: 'Fine tuning', fold: true, help: 'The default values were measured in the game. Change one at a time.', rows: [
        { path: 'expeditionPlanner.baseRange', ...num(20, 1000), name: 'Range in a Grand Expedition', help: 'The longest step from one explosive to the next.' },
        { path: 'expeditionPlanner.baseRadius', ...num(5, 300), name: 'Blast radius in a Grand Expedition' },
        { path: 'expeditionPlanner.mapRange', ...num(20, 1000), name: 'Range in a map', help: 'The same, for the expedition inside a map. It grows on its own when the game accepts a longer step.' },
        { path: 'expeditionPlanner.mapRadius', ...num(5, 300), name: 'Blast radius in a map', help: 'Raise it if your Atlas passives make the blast larger than the circle drawn.' },
        { path: 'expeditionPlanner.extraRangePct', ...num(-90, 500, 1, '%'), name: 'Extra range', help: 'What comes from the logbook or the Atlas, not from the map.' },
        { path: 'expeditionPlanner.extraRadiusPct', ...num(-90, 500, 1, '%'), name: 'Extra radius' },
        { path: 'expeditionPlanner.defaultExplosives', ...num(0, 100), name: 'Explosives in a Grand Expedition', help: 'Used until the game shows the count, near the detonator.' },
        { path: 'expeditionPlanner.mapExplosives', ...num(0, 100), name: 'Explosives in a map', help: 'The same, for the expedition inside a map. The radar keeps the last count it saw in one.' },
        { path: 'expeditionPlanner.nextCircles', ...num(0, 5), name: 'Next blasts drawn' },
        { path: 'expeditionPlanner.detailMaxDist', ...num(0, 1000), name: 'Distance to open the details' },
        { path: 'expeditionPlanner.remnantWeightPerDiv', ...num(0, 1000, 0.5), name: 'Weight of 1 divine in a remnant' },
        { path: 'expeditionPlanner.replanChestMinWeight', ...num(0, 100, 0.5), name: 'New chest that changes the plan', help: 'Minimum weight to redo the frozen route.' },
        { path: 'expeditionPlanner.tierWeight', ...num(0, 5, 0.01), name: 'Rune tier weight' },
        { path: 'expeditionPlanner.overlapPenalty', ...num(0, 20, 0.1), name: 'Discount for overlapping blasts' },
        { path: 'expeditionPlanner.matchTolerance', ...num(5, 200), name: 'Tolerance for following the plan' },
        { path: 'expeditionPlanner.rerollKeepTier', ...num(1, 6), name: 'Rune tier that prevents a reroll', help: '4 is S, 5 is SS.' },
        { path: 'expeditionPlanner.rerollAggressiveCostMultiple', ...num(0, 100, 0.5, '×'), name: 'Reroll on maps with many holes' },
        { path: 'expeditionPlanner.rerollMaxPerMapAggressive', ...num(0, 99), name: 'Rerolls on that kind of map' },
        { path: 'expeditionPlanner.fallbackVerisiumEx', ...num(0, 10000, 1, EX), name: 'Liquid Verisium without a price' },
        { path: 'expeditionPlanner.fallbackExPerDiv', ...num(1, 100000, 1, EX), name: 'Divine without a price' },
      ] },
      { tab: 'monoliths', title: 'Monoliths', rows: [
        { path: 'monoliths.enabled', name: 'Monolith rewards', help: 'Shows what each one gives and what it is worth before you open it.' },
        { path: 'monoliths.showMapLabel', name: 'Value on the map' },
        { path: 'monoliths.showPanel', name: 'List panel in the game' },
        { path: 'monoliths.panelCollapsed', name: 'Panel collapsed', help: 'Same as clicking its title in the game.' },
        { path: 'monoliths.hideCollected', name: 'Hide collected ones' },
        { path: 'monoliths.tradeGemPrices', name: 'Level 20 gem prices from trade', help: 'Asks the official site, at most one search every 15 seconds.' },
        { path: 'monoliths.minValueEx', ...num(0, 100000, 1, EX), name: 'Hide below', help: 'Applies to the icon, the panel and the route. 0 shows them all.' },
        { path: 'monoliths.highlightMinEx', ...num(0, 100000, 1, EX), name: 'Highlight from' },
        { path: 'monoliths.minRewardEx', ...num(0, 100000, 0.5, EX), name: 'Smallest reward listed' },
      ] },
      { tab: 'monoliths', title: 'Essences', rows: [
        { path: 'essences.enabled', name: 'Essence crystals on the map', help: 'With the list of what is inside and its value.' },
        { path: 'essences.highlightRare', name: 'Circle the imprisoned rare' },
      ] },
      { tab: 'islands', title: 'Islands on the Atlas', rows: [
        { path: 'atlasShowRumours', name: 'Island rumours', help: 'Writes the rumour of each island before it is revealed.' },
        { path: 'atlasShowBoatLinks', name: 'Islands of each boat', help: 'A line from the boat to the islands it reveals.' },
      ] },
    ],
  },
  {
    id: 'prices', title: 'Prices', icon: 'price', group: 2, lead: 'What each thing is worth, from poe.ninja.',
    sections: [
      { title: 'General', custom: 'prices', rows: [
        { path: 'hoverPrice.priceUnit', kind: 'select', name: 'Price currency', help: 'Applies to every price the radar shows. With two currencies, it turns to divine from 1 divine up. A currency is never priced in itself: a Divine Orb shows its value in another one. F11 changes it in the game.',
          options: [['Auto', 'Exalted and Divine'], ['AutoChaos', 'Chaos and Divine'], ['Exalted', 'Exalted only'], ['Chaos', 'Chaos only'], ['Divine', 'Divine only']] },
        { path: 'groundItems.league', kind: 'text', name: 'League', help: "Blank uses your character's league." },
        { path: 'groundItems.minQuantity', ...num(0, 1000, 1, 'listings'), name: 'Mark as unsure below', help: 'A price with few listings gets a “?”. 0 never warns.' },
      ] },
      { title: 'Price check', rows: [
        { path: 'priceCheck.enabled', name: 'Price check', help: 'Point at an item and press F2: the radar reads it and searches the trade site. Check or uncheck the mods to compare by.' },
        { path: 'priceCheck.listing', kind: 'select', name: 'Listings to use', help: 'The listings behind the suggested price.',
          options: [['available', 'Buyout and online'], ['securable', 'Buyout only'], ['online', 'Online sellers'], ['any', 'Every listing']] },
        { path: 'priceCheck.accountName', kind: 'text', name: 'Your account name', help: 'With the number, as in Account#1234. Only used to leave your own listings out.' },
        { path: 'priceCheck.scale', ...num(0.7, 1.6, 0.05, '×'), name: 'Size of the price and regex windows' },
      ] },
      { title: 'Items on the ground', rows: [
        { path: 'groundItems.enabled', name: 'Prices on ground items', help: 'Turning it off also hides the Ritual and Runeforge prices.' },
        { path: 'groundItems.onlyOnHover', name: 'Only with the mouse on the item', help: 'The price of a drop appears when you point at it. Anything with a price shows it, whatever its value or type.' },
        { path: 'groundItems.anchorValuesToTags', name: "Price attached to the game's label" },
        { path: 'groundItems.uniqueMinEx', ...num(0, 100000, 0.1, EX), name: 'Unique from' },
        { path: 'groundItems.currencyMinEx', ...num(0, 100000, 0.1, EX), name: 'Currency from' },
        { path: 'groundItems.otherMinEx', ...num(0, 100000, 0.1, EX), name: 'Everything else from', help: 'Runes, essences, fragments and others.' },
        { path: 'groundItems.highlightMinEx', ...num(0, 100000, 1, EX), name: 'Highlight from' },
        { path: 'groundItems.categories', kind: 'chips', name: 'Types priced on the ground',
          options: [['Uniques', 'Uniques'], ['Currency', 'Currency'], ['Runes', 'Runes'], ['SoulCores', 'Soul Cores'], ['UncutGems', 'Uncut Gems'], ['Essences', 'Essences'], ['Fragments', 'Fragments'],
            ['Tablets', 'Tablets'], ['Delirium', 'Delirium'], ['Idols', 'Idols'], ['Abyss', 'Abyss'], ['Ritual', 'Ritual'], ['Breach', 'Breach'], ['Expedition', 'Expedition']] },
      ] },
      { title: 'With the mouse on an item', rows: [
        { path: 'hoverPrice.enabled', name: 'Price on hover', help: 'In the inventory, the stash, vendors and rewards.' },
        { path: 'hoverPrice.highlightMinEx', ...num(0, 100000, 1, EX), name: 'Highlight the hover price from' },
        { path: 'hoverPrice.suppressOnRitualTiles', name: 'No repeat in the Ritual window', help: 'Hides the hover price when the item already shows its own.' },
      ] },
      { title: 'Reward screens', rows: [
        { path: 'groundItems.showRitual', name: 'Ritual prices' },
        { path: 'groundItems.ritualGuide', name: 'Ritual guide', help: 'Suggests the next click with an arrow: take, defer, reroll or give the tribute to the king.' },
        { path: 'groundItems.showRuneforge', name: 'Runeforge prices' },
      ] },
      { title: 'Currency Exchange', rows: [
        { path: 'currencyExchange.enabled', name: 'Panel with the best rates', help: 'Shows up when you open the Currency Exchange.' },
        { path: 'currencyExchange.collapsed', name: 'Rates panel collapsed' },
        { path: 'currencyExchange.maxRows', ...num(1, 64), name: 'Rows on each side' },
      ] },
    ],
  },
  {
    id: 'market', title: 'Market scout', icon: 'scout', group: 2, lead: 'Repeats your searches on the trade site while the game is open, and tells you when something shows up at your price.',
    keywords: 'scout trade search alert monitor sniper buy item watch', tabs: [['searches', 'Searches'], ['alerts', 'Alerts']],
    sections: [
      { title: 'In the game', tab: 'alerts', rows: [
        { path: 'marketScout.showBox', name: 'Box over the game', help: 'On the left of the screen: what the scout is doing and what it found. It nearly vanishes when the mouse gets close.' },
        { path: 'marketScout.sound', name: 'Sound', help: 'Two soft notes when something shows up.' },
        { path: 'marketScout.volume', ...num(5, 100, 5, '%'), name: 'Volume' },
      ] },
      { title: 'Place and test', tab: 'alerts', custom: 'scout', help: 'The box starts on the left of the game, under the buffs.', rows: [] },
    ],
  },
  { id: 'regex', title: 'Regex', icon: 'search', group: 2, lead: 'Stash and vendor searches. Star the ones you want in the game: F6 opens the menu, you pick one and paste it with Ctrl+F, Ctrl+V.', keywords: 'regex search stash vendor maps waystone tablet relic' },
  { id: 'hotkeys', title: 'Hotkeys', icon: 'keys', group: 3, lead: 'A key to turn each feature on and off in the game.', keywords: 'shortcut hotkey key bind' },
  { id: 'diagnostics', title: 'Diagnostics', icon: 'diag', group: 3, lead: 'Record a problem and send it to the developers.', keywords: 'log bug error zip snapshot version update' },
];

/** Shown in the sidebar on every page. */
export const MASTER = { path: 'overlayEnabled', name: 'Overlay in the game', help: 'When off, nothing is drawn over the game.' };
/** Bars have their own table on the Monstros page. */
export const HP_BARS = [['Normal', 'normal'], ['Magic', 'magic'], ['Rare', 'rare'], ['Unique', 'unique']]
  .map(([r, css]) => ({ rarity: r, css, path: `hpBar${r}`, name: `Health bar: ${r}`, width: `hpBars.width${r}`, border: `hpBars.border${r}`, color: `hpBars.borderColor${r}` }));
/** On the home page. */
export const QUICK = ['showTerrain', 'showMonsters', 'showNavPaths', 'mapBossLandmarks', 'groundItems.enabled', 'hoverPrice.enabled',
  'expeditionPlanner.enabled', 'monoliths.enabled', 'atlasAutoRoute', 'atlasShowFogLabels'];

/** Flat index: every row with the page and tab it lives on. */
export const ROWS = [
  ...PAGES.flatMap(p => (p.sections || []).flatMap(s => s.rows.map(r => ({ ...r, page: p.id, tab: s.tab, section: s.title })))),
  ...HP_BARS.map(b => ({ path: b.path, name: b.name, page: 'monsters', section: 'Health bar' })),
  { path: 'atlasShowPlayerHideouts', name: 'Mark player hideouts', page: 'atlas', tab: 'hideouts', section: 'Hideouts' },
  { path: 'atlasHideoutOthers', name: 'Any other reward', help: 'Divine, Chaos, Mageblood, currency and unique rewards of a hideout', page: 'atlas', tab: 'hideouts', section: 'Hideouts' },
  { path: 'gpuDrawing', name: 'Draw with the graphics card', help: 'Smoother. Turn it off only if nothing shows over the game, then open the radar again.', page: 'diagnostics' },
  { path: 'hideWrongReadings', name: 'Hide what a game update broke', help: 'Off, the overlay shows everything it reads, even when it looks wrong.', page: 'diagnostics' },
  { path: 'autoUpdate', name: 'Update when the radar opens', help: 'Off, it only tells you when there is a new version.', page: 'diagnostics' },
  { path: 'marketScout.enabled', name: 'Market scout', help: 'Off, it stops asking the trade site. Your searches stay.', page: 'market', tab: 'searches' },
  { path: 'regexMenu.enabled', name: 'Regex menu in the game', help: 'F6 lists your starred searches. Picking one copies it.', page: 'regex' },
  { ...MASTER, page: 'home' },
];
export const rowOf = path => ROWS.find(r => r.path === path);
/** Page that receives a feature the panel doesn't know yet, by its FeatureToggles group. */
export const GROUP_PAGE = { Overlay: 'map', Radar: 'map', Map: 'map', Monsters: 'monsters', Prices: 'prices', Expeditions: 'expedition', Atlas: 'atlas', Hideouts: 'atlas', Temple: 'temple' };
