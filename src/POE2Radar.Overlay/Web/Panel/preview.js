// The sample map: a small made-up room drawn with the user's real colors, icons, rules and HP bars, so a change
// can be judged here before going back to the game. Sizes match the overlay (1 px here = 1 px there, times SCALE).
import { h, svg, shape, gameIconSvg } from './dom.js';
import { store, value, isOn, ruleIcon } from './store.js';
import { live } from './controls.js';
import { HP_BARS } from './settings.js';

const PLAN = [
  '....................',
  '..#######...........',
  '..#######....#####..',
  '..################..',
  '..#######....#####..',
  '..#######....#####..',
  '.....##.............',
  '.....##......######.',
  '.....##......######.',
  '..#################.',
  '..##########.######.',
  '..#####......######.',
  '..#####.............',
  '....................',
];
const W = 11, H = 8.6, SCALE = 1.5;
const at = (x, y) => [(x - y) * W, (x + y) * H];
const floor = (x, y) => PLAN[y]?.[x] === '#';

const ME = [5, 4];
const mob = (rarity, x, y, extra) => ({ category: 'Monster', rarity, x, y, metadata: 'Metadata/Monsters/Sample', ...extra });
const THINGS = [
  mob('Normal', 3, 3), mob('Normal', 4, 2), mob('Normal', 7, 5), mob('Normal', 8, 9), mob('Normal', 9, 10), mob('Normal', 14, 4),
  mob('Magic', 7, 3), mob('Magic', 10, 9), mob('Rare', 5, 10), mob('Rare', 15, 2, { remembered: true }), mob('Unique', 16, 9),
  { category: 'Chest', rarity: 'Rare', x: 3, y: 11, metadata: 'Metadata/Chests/Sample' },
  { category: 'Transition', rarity: 'NonMonster', x: 17, y: 5, metadata: 'Metadata/MiscellaneousObjects/AreaTransition' },
];
const ROUTE = [ME, [5, 8], [6.5, 9], [14.5, 9]];

/** Same rounding as OverlayRenderer.Stroke: each corner is cut by a curve. */
function smooth(p, bend = 28) {
  const toward = (a, b, d) => { const l = Math.hypot(b[0] - a[0], b[1] - a[1]) || 1, k = Math.min(d, l / 2) / l; return [a[0] + (b[0] - a[0]) * k, a[1] + (b[1] - a[1]) * k]; };
  return `M${p[0]}` + p.slice(1, -1).map((c, i) => `L${toward(c, p[i], bend)}Q${c} ${toward(c, p[i + 2], bend)}`).join('') + `L${p.at(-1)}`;
}
const term = (t, s) => /[*?]/.test(t)
  ? new RegExp('^' + t.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*').replace(/\?/g, '.') + '$', 'i').test(s)
  : s.toLowerCase().includes(t.toLowerCase());
/** Same order as DisplayRules.Resolve: the first enabled rule that matches wins. */
export function resolve(e, rules = store.rules) {
  return rules.find(r => r.enabled
    && (!r.categories?.length || r.categories.includes(e.category))
    && (!r.match?.length || r.match.some(t => term(t, e.metadata)))
    && !r.mods?.length
    && (!r.rarity || r.rarity === e.rarity)
    && (!r.reaction || r.reaction === 'Hostile') && (!r.life || r.life === 'Alive')
    && (!r.chest || r.chest === 'Unopened') && (!r.poi || r.poi === 'No') && (!r.encounter || r.encounter === 'Active'));
}

function mapSvg() {
  const g = [];
  if (isOn('showTerrain')) {
    const cells = [], walls = [];
    PLAN.forEach((line, y) => [...line].forEach((c, x) => {
      if (c !== '#') return;
      const a = at(x, y), b = at(x + 1, y), d = at(x + 1, y + 1), e = at(x, y + 1);
      cells.push(`M${a}L${b}L${d}L${e}Z`);
      if (!floor(x, y - 1)) walls.push(`M${a}L${b}`);
      if (!floor(x + 1, y)) walls.push(`M${b}L${d}`);
      if (!floor(x, y + 1)) walls.push(`M${e}L${d}`);
      if (!floor(x - 1, y)) walls.push(`M${a}L${e}`);
    }));
    g.push(svg('path', { d: cells.join(''), fill: value('terrain.interiorColor'), 'fill-opacity': value('terrain.interiorOpacity') }),
      svg('path', { d: walls.join(''), stroke: '#0e1114', 'stroke-opacity': value('terrain.edgeOpacity'), 'stroke-width': 4.4, 'stroke-linecap': 'round' }),   // like TerrainLayer: a dark edge under the line
      svg('path', { d: walls.join(''), stroke: value('terrain.edgeColor'), 'stroke-opacity': value('terrain.edgeOpacity'), 'stroke-width': 2, 'stroke-linecap': 'round' }));
  }
  const boss = isOn('mapBossLandmarks');
  if (isOn('showNavPaths')) g.push(svg('path', { d: smooth(ROUTE.map(([x, y]) => at(x + 0.5, y + 0.5))), fill: 'none', stroke: '#6fc1d6', 'stroke-width': 2.4, 'stroke-linejoin': 'round' }));
  const mark = (e, r, dim) => {
    const art = store.rules.includes(r) ? ruleIcon(r) : isOn('gameIcons') && { Rare: 'RareMonsterAlive', Unique: 'UniqueMonsterAlive' }[e.rarity];
    if (art) {   // sizes follow OverlayRenderer.IconSide / DrawBadge
      const [x, y] = at(e.x + 0.5, e.y + 0.5), skull = /^(Rare|Unique)MonsterAlive$/.test(art);
      const side = (10 + r.size * 1.9) * (value('gameIconScale') ?? 1) * (art === 'UniqueMonsterAlive' ? 1.25 : 1), alpha = dim ? 0.5 : r.opacity ?? 1;
      return svg('g', {}, !skull && svg('circle', { cx: x, cy: y, r: side * 0.58, fill: '#0e1114', 'fill-opacity': 0.82 * alpha, stroke: '#38424a' }), gameIconSvg(art, x, y, side, alpha));
    }
    const [x, y] = at(e.x + 0.5, e.y + 0.5), s = r.size * SCALE;
    const pic = shape(r.shape, dim ? 'none' : r.color, { x: x - s, y: y - s, width: s * 2, height: s * 2, opacity: dim ? 0.6 : r.opacity });
    if (dim) pic?.querySelectorAll('path').forEach(p => { p.setAttribute('stroke', r.color); p.setAttribute('stroke-width', '2.4'); });
    return pic;
  };
  for (const e of THINGS) {
    const monster = e.category === 'Monster', top = e.rarity === 'Rare' || e.rarity === 'Unique';
    if (monster && !isOn('showMonsters')) continue;
    if (e.remembered && !isOn('rememberRareUnique')) continue;
    let r = resolve(e);
    if (r?.hide) continue;
    if (!r && monster && top && isOn('alwaysMarkRareUnique')) r = value(`styles.monster${e.rarity}`);
    if (!r) continue;
    g.push(mark(e, r, e.remembered));
    if (e.rarity === 'Unique' && isOn('alwaysMarkRareUnique') && !(store.rules.includes(r) ? ruleIcon(r) : isOn('gameIcons'))) {
      const [x, y] = at(e.x + 0.5, e.y + 0.5);
      for (const k of [1.35, 1.7]) g.push(svg('circle', { cx: x, cy: y, r: r.size * SCALE * k, fill: 'none', stroke: r.color, 'stroke-width': 1.2 }));
    }
  }
  if (boss) { const [x, y] = at(16.5, 9.5); g.push(svg('text', { x, y: y + 34, class: 'pv-label', 'text-anchor': 'middle' }, document.createTextNode('Boss Arena'))); }
  if (isOn('showPlayerBlip')) { const [x, y] = at(ME[0] + 0.5, ME[1] + 0.5); g.push(svg('circle', { cx: x, cy: y, r: 5, fill: '#6fc1d6', stroke: '#07171d', 'stroke-width': 1.5 })); }
  return svg('svg', { viewBox: '-126 14 330 266', role: 'img', 'aria-label': 'Sample map with the current settings' }, g);
}

function barsSvg() {
  const g = [], y = 62;
  HP_BARS.forEach((b, i) => {
    const cx = 48 + i * 82;
    g.push(svg('circle', { cx, cy: y, r: 9, fill: '#38424a' }), svg('text', { x: cx, y: y + 28, 'text-anchor': 'middle', class: 'pv-name' }, document.createTextNode(b.rarity)));
    if (!isOn(b.path)) return;
    const r = resolve(mob(b.rarity, 0, 0)), w = value(b.width), bh = value('hpBars.height'), line = value(b.border);
    const x = cx - w / 2 + value('hpBars.offsetX'), top = y + value('hpBars.offsetY');
    g.push(svg('rect', { x, y: top, width: w, height: bh, fill: 'rgb(13 13 13 / 78%)' }),
      svg('rect', { x, y: top, width: w * (0.95 - i * 0.12), height: bh, fill: (r && !r.hide && r.color) || value(`styles.monster${b.rarity}.color`) || '#ff3333' }));
    if (line > 0) g.push(svg('rect', { x, y: top, width: w, height: bh, fill: 'none', stroke: value(b.color), 'stroke-width': line }));
  });
  return svg('svg', { viewBox: '0 0 342 104', role: 'img', 'aria-label': 'Sample health bars, at real size' }, g);
}

/** The sample panel; redraws on every setting change. */
export function sample({ bars = false } = {}) {
  const map = h('div', { class: 'pv-map' }), bar = bars && h('div', { class: 'pv-bars' });
  const note = h('p', { class: 'help' });
  let sig = '';
  live(() => {
    const next = JSON.stringify([store.settings.terrain, store.settings.hpBars, store.settings.gameIconScale, store.rules, store.auto, store.icons.size, [...store.features.values()].map(f => f.enabled)]);
    if (next === sig) return;
    sig = next;
    map.replaceChildren(mapSvg());
    if (bar) bar.replaceChildren(barsSvg());
    const off = !isOn('overlayEnabled');
    note.textContent = off ? 'The overlay is off: none of this shows up in the game.' : 'A made-up room, with your real colors, icons and rules.';
    note.classList.toggle('attention', off);
  });
  return h('aside', { class: 'sample' }, h('h2', {}, 'Sample'), map, bar, note);
}
