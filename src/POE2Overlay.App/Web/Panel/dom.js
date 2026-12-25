import { ICONS } from './icons.js';
import { store } from './store.js';

/** Element builder. Text always goes in as text nodes, so names read from the game can't inject markup. */
export function h(tag, props = {}, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props)) {
    if (v == null || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'class') el.className = v;
    else if (k === 'style') Object.entries(v).forEach(([p, x]) => el.style.setProperty(p, x));
    else if (k in el && typeof v !== 'string') el[k] = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  el.append(...kids.flat(9).filter(x => x != null && x !== false));
  return el;
}
export function svg(tag, attrs = {}, ...kids) {
  const el = document.createElementNS('http://www.w3.org/2000/svg', tag);
  for (const [k, v] of Object.entries(attrs)) if (v != null) el.setAttribute(k, v);
  el.append(...kids.flat(9).filter(Boolean));
  return el;
}
export const icon = name => svg('svg', { viewBox: '0 0 24 24', class: 'ico', 'aria-hidden': 'true' },
  (ICONS[name] || []).map(([t, a]) => svg(t, a)));

/** A radar icon (the shapes the overlay draws), from the live library. */
export function shape(name, color, attrs = {}) {
  const d = store.icons.get((name || '').toLowerCase()) || store.icons.get('circle');
  if (!d) return null;
  return svg('svg', { viewBox: d.viewBox, class: 'shape', 'aria-hidden': 'true', ...attrs },
    d.paths.map(p => svg('path', { d: p, fill: color || 'currentColor' })));
}

/** One of the game's map icons, cut from the sheet. Fills its box. */
export function gameIcon(name) {
  const { columns, names, at } = store.gameIcons, i = at.get(name) ?? -1, rows = Math.ceil(names.length / columns);
  if (i < 0) return null;
  return h('span', { class: 'game-icon', 'aria-hidden': 'true', style: { 'background-size': `${columns * 100}% ${rows * 100}%`,
    'background-position': `${i % columns / (columns - 1) * 100}% ${Math.floor(i / columns) / (rows - 1) * 100}%` } });
}
/** The same icon inside an SVG, centred at x, y. */
export function gameIconSvg(name, x, y, side, opacity = 1) {
  const { columns, names, at } = store.gameIcons, i = at.get(name) ?? -1;
  if (i < 0) return null;
  return svg('svg', { x: x - side / 2, y: y - side / 2, width: side, height: side, viewBox: `${i % columns * 64} ${Math.floor(i / columns) * 64} 64 64`, opacity },
    svg('image', { href: '/api/game-icons.png', width: columns * 64, height: Math.ceil(names.length / columns) * 64 }));
}

const toastBox = () => document.getElementById('toast');
let toastTimer;
/** Short message; with `undo`, offers to take the action back. */
export function toast(text, undo) {
  const box = toastBox();
  box.replaceChildren(h('span', {}, text), undo && h('button', { class: 'btn small', onclick: () => { box.classList.remove('on'); undo(); } }, icon('undo'), 'Undo'));
  box.classList.add('on');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => box.classList.remove('on'), undo ? 8000 : 4000);
}

/** Rebuild `box` only when `sig` changes, keeping its scroll: lists fed by polling must not jump. */
export function redraw(box, sig, build) {
  if (box._sig === sig) return;
  box._sig = sig;
  const top = box.scrollTop;
  box.replaceChildren(...[build()].flat(9).filter(Boolean));
  box.scrollTop = top;
}
export const empty = (text, ...more) => h('div', { class: 'empty' }, h('p', {}, text), more);
export const norm = s => (s || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase();
