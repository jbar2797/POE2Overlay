import { h, icon, shape, gameIcon, empty, toast, norm } from '../dom.js';
import { store, get, post, write, saveRules, ruleIcon, isOn } from '../store.js';
import { live } from '../controls.js';

const TYPES = { Monster: 'Monster', Chest: 'Chest', Npc: 'NPC', Object: 'Object', Other: 'Other', Transition: 'Exit', Player: 'Player', Tile: 'Landmark' };
const CONDITIONS = [
  ['rarity', 'Rarity', { Normal: 'Normal', Magic: 'Magic', Rare: 'Rare', Unique: 'Unique' }],
  ['reaction', 'Side', { Hostile: 'Enemy', Friendly: 'Friendly' }],
  ['life', 'Life', { Alive: 'Alive', Dead: 'Dead' }],
  ['chest', 'Chest', { Opened: 'Opened', Unopened: 'Closed' }],
  ['poi', 'Game icon', { Yes: 'Yes', No: 'No' }],
  ['encounter', 'Event', { Active: 'In progress', Complete: 'Finished' }],
];
const summary = r => [r.categories?.length ? r.categories.map(c => TYPES[c] || c).join(' or ') : 'Anything',
  ...CONDITIONS.map(([k, , names]) => r[k] && names[r[k]]), r.match?.length && `with “${r.match.join('”, “')}”`, r.mods?.length && `mod ${r.mods.join(', ')}`].filter(Boolean).join(', ');
const terms = s => s.split(',').map(x => x.trim()).filter(Boolean);

let current = null;   // the rule being edited (object identity survives reordering)

export function rules() {
  if (!store.rules.includes(current)) current = store.rules.find(r => !r.hide) || store.rules[0] || null;
  let words = '';
  const list = h('div', { class: 'scroll rule-list', role: 'listbox', 'aria-label': 'Rules, from the one that wins first to the last' });
  const editor = h('div', { class: 'scroll editor' });
  const save = () => saveRules([...store.rules]);
  const pick = r => { current = r; drawList(); drawEditor(); };

  const mark = r => r.hide ? icon('eyeOff') : gameIcon(ruleIcon(r)) || shape(r.shape, r.color);
  function drawList() {
    const top = list.scrollTop, shown = store.rules.filter(r => norm(`${r.name} ${summary(r)}`).includes(words));
    list.replaceChildren(...(shown.length ? shown.map(r => {
      const on = h('input', { type: 'checkbox', class: 'switch small', role: 'switch', checked: r.enabled, 'aria-label': `Turn on the rule ${r.name}`, onclick: e => e.stopPropagation(), onchange: e => { r.enabled = e.target.checked; item.classList.toggle('off', !r.enabled); save(); } });
      const item = h('div', { class: 'rule' + (r.enabled ? '' : ' off') + (r === current ? ' on' : '') },
        h('button', { type: 'button', class: 'pick', role: 'option', 'aria-selected': String(r === current), onclick: () => pick(r) }, h('span', { class: 'mark' }, mark(r)),
          h('span', { class: 'grow' }, h('span', { class: 'name' }, r.name || 'No name'), h('span', { class: 'help' }, summary(r)))), on);
      return item;
    }) : [empty('No rule with that name.')]));
    list.scrollTop = top;
    all.textContent = store.rules.every(r => r.enabled) ? 'Turn all off' : 'Turn all on';
  }

  function drawEditor() {
    const r = current;
    if (!r) { editor.replaceChildren(empty('Pick a rule on the left or create a new one.')); return; }
    const edit = (k, v) => { r[k] = v; save(); drawList(); };
    const field = (label, control, help) => h('label', { class: 'block' }, h('span', {}, label), control, help && h('span', { class: 'help' }, help));
    const big = h('span', { class: 'big' }, mark(r));
    const redrawMark = () => big.replaceChildren(mark(r));
    const move = step => { const i = store.rules.indexOf(r), j = i + step; if (j < 0 || j >= store.rules.length) return; const a = [...store.rules]; a.splice(i, 1); a.splice(j, 0, r); saveRules(a); drawList(); drawEditor(); list.querySelector('.rule.on')?.scrollIntoView({ block: 'nearest' }); };
    const remove = () => { const a = [...store.rules], i = a.indexOf(r); a.splice(i, 1); saveRules(a); pick(a[i] || a[i - 1] || null); toast(`Rule “${r.name}” deleted.`, () => { const b = [...store.rules]; b.splice(i, 0, r); saveRules(b); pick(r); }); };
    const i = store.rules.indexOf(r);

    // Where the picture comes from: the game's own icon (automatic or picked) or a drawn shape.
    const SOURCES = [[null, 'Same as the game'], ['pick', 'Another game icon'], ['none', 'Drawn shape']];
    const source = h('div', { class: 'chips', role: 'group', 'aria-label': 'Art' }), note = h('p', { class: 'help' });
    const query = h('input', { type: 'search', placeholder: 'Search by name: boss, chest, breach', 'aria-label': 'Search game icons', oninput: () => drawPicker() });
    const grid = h('div', { class: 'game-icons', role: 'group', 'aria-label': 'Game icons' }), found = h('p', { class: 'help' });
    const picker = h('div', { class: 'picker' }, query, grid, found);
    let picking = !!r.icon && r.icon !== 'none';
    const SHOW = 60;
    const drawPicker = () => {
      const words = norm(query.value), all = store.gameIcons.names.filter(n => norm(n).includes(words) && !/(Inactive|Deactivated|Deactive|Dead)$/i.test(n));
      const first = r.icon && !words ? [r.icon, ...all.filter(n => n !== r.icon)] : all;
      grid.replaceChildren(...first.slice(0, SHOW).map(n => h('button', { type: 'button', title: n, 'aria-label': n, 'aria-pressed': String(n === r.icon), onclick: () => { edit('icon', n); drawLook(); } }, gameIcon(n))));
      found.textContent = !all.length ? 'No icon with that name.' : all.length > SHOW ? `Showing ${SHOW} of ${all.length}. Search to find the others.` : '';
    };
    const drawLook = () => {
      const now = picking ? 'pick' : r.icon === 'none' ? 'none' : null, art = ruleIcon(r);
      source.replaceChildren(...SOURCES.map(([k, name]) => h('button', { type: 'button', class: 'chip', 'aria-pressed': String(k === now), onclick: () => { picking = k === 'pick'; if (!picking) edit('icon', k); drawLook(); } }, icon('check'), name)));
      picker.hidden = !picking; if (picking) drawPicker();
      shapes.hidden = picking ? !!r.icon : !!art;
      note.textContent = !isOn('gameIcons') ? 'Game icons are turned off under Map: the drawn shape is used for now.'
        : now === null && !art ? 'The game has no icon for this rule, so the shape below is used.' : '';
      if (!isOn('gameIcons')) shapes.hidden = false;
      redrawMark();
    };
    const look = h('fieldset', { class: 'look', disabled: r.hide }, h('legend', {}, 'Appearance'), source, note, picker,
      h('div', { class: 'shapes', role: 'group', 'aria-label': 'Shape' }, [...store.icons.values()].map(d => {
        const b = h('button', { type: 'button', title: d.name, 'aria-label': d.name, 'aria-pressed': String(d.name.toLowerCase() === (r.shape || '').toLowerCase()), onclick: () => { b.parentNode.querySelectorAll('[aria-pressed=true]').forEach(x => x.setAttribute('aria-pressed', 'false')); b.setAttribute('aria-pressed', 'true'); edit('shape', d.name); redrawMark(); } }, shape(d.name));
        return b;
      })),
      h('div', { class: 'fields' },
        field('Color of the shape and the health bar', h('input', { type: 'color', value: (r.color || '#ffffff').toLowerCase(), oninput: e => { r.color = e.target.value; redrawMark(); }, onchange: e => edit('color', e.target.value) })),
        field('Size', h('input', { type: 'number', min: '0.5', max: '40', step: '0.5', value: String(r.size), onchange: e => { const v = e.target.valueAsNumber; if (v >= 0.5) edit('size', Math.min(40, v)); else e.target.value = r.size; } })),
        field('Opacity', h('span', { class: 'slider' }, h('input', { type: 'range', min: '0', max: '100', 'aria-label': 'Opacity', value: String(Math.round((r.opacity ?? 1) * 100)), oninput: e => { e.target.nextSibling.value = e.target.value + '%'; }, onchange: e => edit('opacity', e.target.value / 100) }), h('output', {}, `${Math.round((r.opacity ?? 1) * 100)}%`))),
        field('Text next to the icon', h('input', { type: 'text', value: r.label || '', placeholder: 'None', onchange: e => edit('label', e.target.value.trim() || null) }))));

    const shapes = look.querySelector('.shapes');
    drawLook();

    const vocab = h('datalist', { id: 'mods' });
    get('/api/mods').then(d => vocab.replaceChildren(...d.mods.map(m => h('option', { value: m }))), () => {});
    editor.replaceChildren(
      h('div', { class: 'editor-head' }, big, h('input', { type: 'text', class: 'title-input', 'aria-label': 'Rule name', value: r.name, onchange: e => edit('name', e.target.value.trim()) }),
        h('button', { type: 'button', class: 'icon-btn', title: 'Wins earlier (move up)', 'aria-label': 'Move the rule up', disabled: i === 0, onclick: () => move(-1) }, icon('up')),
        h('button', { type: 'button', class: 'icon-btn', title: 'Wins later (move down)', 'aria-label': 'Move the rule down', disabled: i === store.rules.length - 1, onclick: () => move(1) }, icon('down')),
        h('button', { type: 'button', class: 'icon-btn', title: 'Delete rule', 'aria-label': 'Delete rule', onclick: remove }, icon('trash'))),
      h('fieldset', {}, h('legend', {}, 'What to do'),
        h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: r.hide, onchange: e => { edit('hide', e.target.checked); look.disabled = r.hide; redrawMark(); } }), 'Hide from the map'),
        h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: r.navigable, onchange: e => edit('navigable', e.target.checked) }), 'Draw a route to it automatically')),
      look,
      h('fieldset', {}, h('legend', {}, 'When it applies'),
        h('p', { class: 'help' }, 'Everything marked has to match. Blank matches anything.'),
        h('div', { class: 'chips', role: 'group', 'aria-label': 'Type' }, Object.entries(TYPES).map(([k, t]) => {
          const b = h('button', { type: 'button', class: 'chip', 'aria-pressed': String(!!r.categories?.includes(k)), onclick: () => { const has = r.categories?.includes(k); edit('categories', has ? r.categories.filter(x => x !== k) : [...(r.categories || []), k]); b.setAttribute('aria-pressed', String(!has)); } }, icon('check'), t);
          return b;
        })),
        h('div', { class: 'fields' }, CONDITIONS.map(([k, label, names]) => field(label, h('select', { onchange: e => edit(k, e.target.value || null) }, h('option', { value: '' }, 'Any'), Object.entries(names).map(([v, t]) => h('option', { value: v, selected: r[k] === v }, t)))))),
        field("The game's internal name contains", h('input', { type: 'text', spellcheck: 'false', value: (r.match || []).join(', '), placeholder: 'StrongBoxes, Shrine', onchange: e => edit('match', terms(e.target.value)) }), 'Separate with commas. One match is enough. Accepts * and ?.'),
        field('Monster mod contains', h('input', { type: 'text', spellcheck: 'false', list: 'mods', value: (r.mods || []).join(', '), placeholder: 'Aura', onchange: e => edit('mods', terms(e.target.value)) }), 'Only monsters with one of these mods.'), vocab));
  }

  const all = h('button', { type: 'button', class: 'btn small ghost', onclick: () => {
    const before = store.rules.map(r => r.enabled), on = !before.every(Boolean);
    store.rules.forEach(r => { r.enabled = on; }); save(); drawList();
    toast(on ? 'All rules turned on.' : 'All rules turned off.', () => { store.rules.forEach((r, i) => { r.enabled = before[i] ?? r.enabled; }); save(); drawList(); });
  } });
  const add = r => { saveRules([r, ...store.rules]); words = ''; filter.value = ''; pick(r); list.scrollTop = 0; };
  const filter = h('input', { type: 'search', placeholder: 'Filter rules', 'aria-label': 'Filter rules', oninput: e => { words = norm(e.target.value); drawList(); } });
  drawList(); drawEditor();
  return h('div', { class: 'split' },
    h('div', { class: 'pane' }, h('div', { class: 'toolbar' }, filter, all), list,
      h('div', { class: 'toolbar foot' }, h('button', { type: 'button', class: 'btn primary', onclick: () => fromGame(add) }, icon('plus'), 'New rule from the game'),
        h('button', { type: 'button', class: 'btn', onclick: () => add({ enabled: true, name: 'New rule', categories: [], match: [], mods: [], shape: 'Circle', color: '#ffd926', opacity: 1, size: 4 }) }, 'Blank'))),
    editor);
}

/** Pick something that exists right now in the area and turn it into a rule. */
async function fromGame(add) {
  const last = s => (s || '').split('/').pop().replace(/@\d+$/, '').replace(/\.tdt$/i, '');
  const list = h('div', { class: 'scroll' }, empty('Reading the area'));
  let items = [], words = '', kind = '';
  const draw = () => {
    const shown = items.filter(i => (!kind || i.kind === kind) && i.text.includes(words)).slice(0, 400);
    list.replaceChildren(...(shown.length ? shown.map(i => h('button', { type: 'button', class: 'dest', onclick: () => { box.close(); add(i.rule()); } }, h('span', { class: 'tag' }, i.type), h('span', { class: 'grow' }, h('span', { class: 'name' }, i.name), h('span', { class: 'help path' }, i.sub))))
      : [empty(items.length ? 'Nothing with that name in this area.' : 'Nothing to show. Enter an area in the game and open this again.')]));
  };
  const chips = [['', 'All'], ['entity', 'Creatures and objects'], ['tile', 'Landmarks'], ['mod', 'Monster mods']].map(([k, t]) => {
    const b = h('button', { type: 'button', class: 'chip', 'aria-pressed': String(!k), onclick: () => { kind = k; chips.forEach(c => c.setAttribute('aria-pressed', String(c === b))); draw(); } }, t); return b;
  });
  const box = h('dialog', { class: 'dialog', 'aria-label': 'New rule from the game', onclose: () => box.remove(), onclick: e => { if (e.target === box) box.close(); } },
    h('div', { class: 'dialog-in' }, h('div', { class: 'list-head' }, h('h2', {}, 'New rule from the game'), h('button', { type: 'button', class: 'icon-btn', 'aria-label': 'Close', onclick: () => box.close() }, icon('x'))),
      h('p', { class: 'help' }, 'What exists in your area right now. Pick one and the rule comes filled in.'),
      h('input', { type: 'search', placeholder: 'Filter by name', 'aria-label': 'Filter by name', oninput: e => { words = norm(e.target.value); draw(); } }), h('div', { class: 'chips' }, chips), list));
  document.body.append(box); box.showModal();
  const [ents, tiles] = await Promise.all([get('/entities?limit=1000').catch(() => []), get('/api/tiles').catch(() => ({ tiles: [] }))]);
  const base = { enabled: true, categories: [], match: [], mods: [], opacity: 1, size: 6 }, seen = new Set(), mods = new Map();
  for (const e of ents) {
    for (const m of e.mods || []) { const v = mods.get(m) || new Set(); v.add(e.name); mods.set(m, v); }
    const k = e.category + e.metadata; if (seen.has(k)) continue; seen.add(k);
    items.push({ kind: 'entity', type: TYPES[e.category] || e.category, name: e.name || last(e.metadata), sub: e.metadata, rule: () => ({ ...base, name: e.name || last(e.metadata), categories: [e.category], match: [last(e.metadata)], shape: 'Star', color: '#ffd926' }) });
  }
  for (const p of tiles.tiles) items.push({ kind: 'tile', type: TYPES.Tile, name: last(p), sub: p, rule: () => ({ ...base, name: last(p), categories: ['Tile'], match: [last(p)], shape: 'Diamond', color: '#f259f2', size: 5, navigable: true }) });
  for (const [m, who] of mods) items.push({ kind: 'mod', type: 'Mod', name: m, sub: [...who].slice(0, 4).join(', '), rule: () => ({ ...base, name: m, categories: ['Monster'], mods: [m], shape: 'Star', color: '#26d9c0' }) });
  items.forEach(i => { i.text = norm(`${i.name} ${i.sub} ${i.type}`); });
  draw();
}

/** Hard cull: gone from the map, the lists and the routes, before any rule runs. */
export function hidden() {
  const list = h('div', { class: 'chips pad' });
  let patterns = null;
  const draw = () => list.replaceChildren(...(!patterns ? [] : patterns.length ? patterns.map(p => h('button', { type: 'button', class: 'chip', 'aria-label': `Show ${p} again`, onclick: () => send({ remove: p }) }, p, icon('x'))) : [empty('Nothing hidden.')]));
  const load = () => get('/api/hidden').then(d => { patterns = d.patterns || []; draw(); }, () => list.replaceChildren(empty('Could not read the list.')));
  const send = async body => { await write(() => post('/api/hidden', body)); await load(); };
  const input = h('input', { type: 'text', id: 'pattern', spellcheck: 'false', placeholder: 'AbyssCrack or *Daemon*' });
  load(); live(() => {});
  return h('div', { class: 'column' }, h('section', { class: 'section' }, h('h2', {}, 'Hide for good'),
    h('p', { class: 'section-help' }, 'Gone from the map, the lists and the routes, before any rule. To remove only the icon, use a rule with “Hide from the map”.'),
    h('form', { class: 'toolbar', onsubmit: e => { e.preventDefault(); const p = input.value.trim(); if (p) { input.value = ''; send({ add: p }); } } },
      h('label', { class: 'block grow', for: 'pattern' }, "The game's internal name", input), h('button', { class: 'btn' }, 'Hide')), list));
}
