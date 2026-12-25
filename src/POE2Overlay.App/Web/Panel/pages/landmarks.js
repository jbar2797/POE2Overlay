import { h, icon, empty, toast, norm } from '../dom.js';
import { store, get, post, write } from '../store.js';
import { live } from '../controls.js';

const SOURCE = { user: 'Yours', baked: 'Built in' };

export default function landmarks() {
  let entries = null, words = '', here = true, shownFor;
  const list = h('div', { class: 'scroll' });
  const area = () => store.state?.areaCode || '';
  const send = async body => { const r = await write(() => post('/api/landmarks', body)); if (r) entries = r.entries; draw(); return r; };
  function draw() {
    if (!entries) return;
    const top = list.scrollTop; shownFor = area();
    const rows = entries.filter(e => (!here || e.area === '*' || e.area === area()) && norm(`${e.area} ${e.pattern} ${e.label}`).includes(words));
    list.replaceChildren(...(rows.length ? rows.slice(0, 300).map(line) : [empty(here ? (area() ? 'No names for this area yet.' : 'You are not in an area.') : 'Nothing with that text.', here && h('button', { type: 'button', class: 'btn', onclick: () => only.click() }, 'See all areas'))]),
      ...(rows.length > 300 ? [h('p', { class: 'help pad' }, `Showing 300 of ${rows.length}. Filter to find the rest.`)] : []));
    list.scrollTop = top;
  }
  const line = e => {
    const key = { area: e.area, pattern: e.pattern };
    const act = e.suppressed ? ['Show', () => send({ remove: key })]
      : e.source === 'user' ? ['Delete', () => send({ remove: key }).then(ok => ok && toast(`“${e.label}” deleted.`, () => send({ set: { ...key, label: e.label } })))]
        : ['Hide', () => send({ set: { ...key, label: null } })];
    return h('div', { class: 'lm' + (e.suppressed ? ' off' : '') },
      h('input', { type: 'text', 'aria-label': `Name of ${e.pattern}`, value: e.label || '', placeholder: e.suppressed ? 'Hidden' : 'No name', onchange: ev => send({ set: { ...key, label: ev.target.value.trim() } }) }),
      h('div', { class: 'grow' }, h('p', { class: 'help path', title: e.pattern }, e.pattern), h('p', { class: 'help' }, `${e.area === '*' ? 'All areas' : e.area}, ${(e.suppressed ? 'hidden' : SOURCE[e.source] || e.source).toLowerCase()}`)),
      h('button', { type: 'button', class: 'btn small', onclick: act[1] }, act[0]));
  };
  get('/api/landmarks').then(d => { entries = d.entries; draw(); }, () => list.replaceChildren(empty('Could not read the names.')));
  live(() => { if (here && entries && area() !== shownFor) draw(); });

  const only = h('button', { type: 'button', class: 'chip', 'aria-pressed': 'true', onclick: () => { here = !here; only.setAttribute('aria-pressed', String(here)); draw(); } }, icon('check'), 'This area only');
  const file = h('input', { type: 'file', accept: '.json,application/json', hidden: true, onchange: async () => {
    try { const data = JSON.parse(await file.files[0].text()); if (await send({ import: data })) toast('List imported.'); } catch { toast('That file is not a list of radar names.'); }
    file.value = '';
  } });
  const fArea = h('input', { type: 'text', name: 'area', required: true, value: area(), placeholder: 'G1_4 or *' }), fPat = h('input', { type: 'text', name: 'pattern', required: true, spellcheck: 'false' }), fLabel = h('input', { type: 'text', name: 'label', required: true });
  return h('div', { class: 'stack' },
    h('div', { class: 'toolbar' }, h('input', { type: 'search', placeholder: 'Filter by name, area or code', 'aria-label': 'Filter names', oninput: e => { words = norm(e.target.value); draw(); } }), only,
      h('span', { class: 'push' }), h('button', { type: 'button', class: 'btn', onclick: () => file.click() }, icon('upload'), 'Import'), h('a', { class: 'btn', href: '/api/landmarks?export=1', download: 'CustomLandmarks.json' }, icon('download'), 'Export'), file),
    list,
    h('form', { class: 'toolbar foot add', onsubmit: async e => { e.preventDefault(); if (await send({ set: { area: fArea.value.trim(), pattern: fPat.value.trim(), label: fLabel.value.trim() } })) { fPat.value = ''; fLabel.value = ''; } } },
      h('label', { class: 'block' }, 'Area', fArea), h('label', { class: 'block grow' }, 'Landmark code', fPat), h('label', { class: 'block grow' }, 'Name', fLabel), h('button', { class: 'btn' }, icon('plus'), 'Add')));
}
