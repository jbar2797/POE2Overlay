import { h, norm, empty } from '../dom.js';
import { store, value } from '../store.js';
import { PAGES, ROWS } from '../settings.js';
import { live, toggle, keyButton, featureName } from '../controls.js';
import { vkName, builtinName } from '../keys.js';

export default function keys() {
  const fixed = h('div', { class: 'fixed-keys' }), list = h('div', { class: 'key-list' });
  let words = '', only = false, sig = '';
  live(() => fixed.replaceChildren(...store.builtins.map(b => h('p', {}, h('kbd', {}, vkName(b.vk)), builtinName(b)))));

  const draw = force => {
    const all = [...store.features.values()], bound = all.filter(f => f.binding).map(f => f.id);
    const next = JSON.stringify([words, only, all.map(f => f.id), only && bound]);
    if (!force && next === sig) return;   // the rows themselves update live
    sig = next;
    const shown = all.filter(f => (!only || f.binding) && norm(featureName(f.id) + ' ' + f.name).includes(words));
    const groups = PAGES.map(p => [p.title, shown.filter(f => ROWS.find(r => r.path === f.id)?.page === p.id)]).concat([['New', shown.filter(f => !ROWS.some(r => r.path === f.id))]]);
    list.replaceChildren(...(shown.length ? groups.filter(g => g[1].length).map(([title, fs]) => h('section', { class: 'section' }, h('h2', {}, title), fs.map(f => {
      const warn = h('p', { class: 'warn', role: 'alert', hidden: true });
      return h('div', { class: 'row keys-row', 'data-path': f.id }, h('div', { class: 'what' }, h('p', { class: 'name' }, featureName(f.id)), warn),
        h('div', { class: 'ctl' }, keyButton(f.id, t => { warn.textContent = t; warn.hidden = !t; }), f.action || f.hold ? null : toggle(f.id, featureName(f.id))));
    }))) : [empty(only ? 'No feature has a key yet.' : 'No feature with that name.')]));
  };
  live(() => draw());
  const filter = h('button', { type: 'button', class: 'chip', 'aria-pressed': 'false', onclick: () => { only = !only; filter.setAttribute('aria-pressed', String(only)); draw(true); } }, 'Only those with a key');
  return h('div', { class: 'column' },
    h('section', { class: 'section' }, h('h2', {}, 'Fixed keys'), fixed),
    h('div', { class: 'toolbar' }, h('input', { type: 'search', placeholder: 'Filter features', 'aria-label': 'Filter features', oninput: e => { words = norm(e.target.value); draw(true); } }), filter), list);
}
