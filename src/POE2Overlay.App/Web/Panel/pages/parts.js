import { h } from '../dom.js';
import { store, get } from '../store.js';
import { HP_BARS } from '../settings.js';
import { toggle, number, color, live, onLeave } from '../controls.js';

/** One line per rarity: on/off, width, border. */
export function hpBars() {
  return h('div', { class: 'grid-table bars', role: 'table', 'aria-label': 'Health bar by rarity' },
    h('div', { role: 'row', class: 'head' }, ['Rarity', 'Show', 'Width', 'Border', 'Color'].map(t => h('span', { role: 'columnheader' }, t))),
    HP_BARS.map(b => h('div', { role: 'row', 'data-path': b.path },
      h('span', { role: 'cell', class: b.css }, b.rarity),
      h('span', { role: 'cell' }, toggle(b.path, b.name)),
      h('span', { role: 'cell' }, number(b.width, { min: 4, max: 400, unit: 'px', label: `Bar width: ${b.rarity}` })),
      h('span', { role: 'cell' }, number(b.border, { min: 0, max: 20, step: 0.5, unit: 'px', label: `Bar border: ${b.rarity}` })),
      h('span', { role: 'cell' }, color(b.color, `Border color: ${b.rarity}`)))));
}

/** What an automatic flask is doing right now. */
const flaskStatus = key => () => {
  const p = h('p', { class: 'status-line', role: 'status' });
  live(() => { const t = store.state?.[key] || 'Off'; if (p.textContent !== t) p.textContent = t; p.dataset.on = /^(Ready|Life is low|Mana is low)/.test(t) ? 'yes' : t === 'Off' ? 'off' : ''; });
  return p;
};
export const flask = flaskStatus('flask'), manaFlask = flaskStatus('manaFlask');

/** Where the prices come from and whether they have loaded. */
export function prices() {
  const chaos = d => d.exPerChaos > 0 && d.exPerChaos !== 1 ? ` or ${(d.exPerDivine / d.exPerChaos).toLocaleString('en-US', { maximumFractionDigits: 1 })} chaos` : '';   // 1 = no rate yet
  const p = h('p', { class: 'status-line', role: 'status' }, 'Reading the prices');
  const load = async () => {
    if (document.hidden) return;
    try {
      const d = await get('/api/prices');
      store.league = d.league || '';
      p.dataset.on = d.loaded ? 'yes' : 'idle';
      p.textContent = d.loaded ? `${d.count.toLocaleString('en-US')} prices from the ${d.league} league${d.exPerDivine > 0 ? `. 1 divine is worth ${Math.round(d.exPerDivine).toLocaleString('en-US')} ex${chaos(d)}` : ''}`
        : 'The prices have not loaded yet. They come from poe.ninja after you enter the game.';
    } catch { p.dataset.on = 'off'; p.textContent = 'No answer from the radar.'; }
  };
  load();
  const t = setInterval(load, 3000);
  onLeave(() => clearInterval(t));
  live(() => {});
  return p;
}
