import { h, icon, empty, redraw, toast, norm } from '../dom.js';
import { store, get, post, write, value, set, isOn } from '../store.js';
import { live, onLeave, row } from '../controls.js';

// The ring drawn in the game takes the color of the row's type.
const COLOR = { Boss: '#e0533a', Mechanic: '#3ca0ff', Influence: '#a06cff', Hidden: '#ff5db1', Citadel: '#e0b341', Tower: '#2fb6a8', Temple: '#d98a2b', Vaal: '#c0395a', Unique: '#c678dd', Merchant: '#5aa9e6', Map: '#8a93a0', Type: '#d98a2b', Island: '#40ebe0' };
const TYPE = { Mechanic: 'Mechanic', Influence: 'Influence', Hidden: 'Hidden', Tower: 'Tower', Temple: 'Temple', Map: 'Map', Type: 'Type', Island: 'Island' };
const ofContent = t => /not shown|\[dnt\]/i.test(t) ? 'Hidden' : /boss/i.test(t) ? 'Boss' : /influence/i.test(t) ? 'Influence' : 'Mechanic';
const ofMap = t => /citadel/i.test(t) ? 'Citadel' : /tower/i.test(t) ? 'Tower' : /temple/i.test(t) ? 'Temple' : /vaal/i.test(t) ? 'Vaal' : 'Map';
/** A rule whose map isn't on the Atlas now keeps the color it was saved with. */
const colorOf = r => r.color || COLOR[r.cat] || '#3ca0ff';
const ACTIONS = [['track', 'Highlight', 'ring', 'Circles it on the Atlas'], ['nav', 'Route', 'route', 'Draws the route to it'], ['arrow', 'Arrow', 'arrow', 'Points at it when it is off screen']];
const PRESETS = [
  ['Citadels', r => r.cat === 'Citadel' || /citadel/i.test(r.tag), ['track', 'nav', 'arrow']], ['Deadly Boss', r => /deadly/i.test(r.tag), ['track', 'nav']],
  ['Bosses', r => /boss/i.test(r.tag), ['track']], ['Towers', r => r.cat === 'Tower' || /tower/i.test(r.tag), ['track', 'nav']], ['Uniques', r => r.cat === 'Unique' || /unique/i.test(r.tag), ['track', 'nav']],
];

export function atlasMaps() {
  const on = { track: new Set(), nav: new Set(), arrow: new Set() };
  let rows = [], colors = {}, words = '', active = false, busy = false;
  const list = h('div', { class: 'scroll' }), status = h('p', { class: 'help' });
  const has = r => ACTIONS.some(([k]) => on[k].has(norm(r.tag)));

  async function load() {
    if (busy) return; busy = true; refresh.disabled = true;
    status.textContent = 'Reading the Atlas';
    try {
      const d = await get('/api/atlas');
      const take = (l, group, cat) => (l || []).map(t => ({ tag: t.tag, name: t.label || t.tag, count: t.count, help: t.desc, cat: cat(t), group }));
      rows = [...take(d.allKinds, 'kind', t => t.tag), ...take(d.allDataTags, 'type', () => 'Type'), ...take(d.allTags, 'content', t => ofContent(t.tag)), ...take(d.allMaps, 'map', t => t.island ? 'Island' : ofMap(t.tag))];
      for (const [k, src] of [['track', d.highlightTags], ['nav', d.navTags], ['arrow', d.arrowTags]]) on[k] = new Set((src || []).map(norm));
      // Rules saved for maps that aren't on the atlas right now stay listed: saving would drop them otherwise.
      const known = new Set(rows.map(r => norm(r.tag))), saved = new Map(Object.entries(d.colors || {}).map(([t, c]) => [norm(t), c]));
      for (const tag of new Set([...(d.highlightTags || []), ...(d.navTags || []), ...(d.arrowTags || [])])) if (!known.has(norm(tag))) { known.add(norm(tag)); rows.push({ tag, name: tag.replace(/^Island:(.*)$/i, '$1 (island)'), count: 0, cat: /^Island:/i.test(tag) ? 'Island' : ofMap(tag), color: saved.get(norm(tag)), group: 'map' }); }
      status.textContent = d.nodes?.total ? `${d.nodes.total.toLocaleString('en-US')} maps read, ${d.nodes.hasContent.toLocaleString('en-US')} with content.` : 'The Atlas is closed. Open it in the game and click Read again.';
    } catch { status.textContent = 'Could not read the Atlas.'; }
    busy = false; refresh.disabled = false; draw();
  }
  const save = () => { draw(); return write(() => post('/api/atlas-highlight', { rules: rows.filter(has).map(r => { const k = norm(r.tag); return { tag: r.tag, color: colorOf(r), track: on.track.has(k), nav: on.nav.has(k), arrow: on.arrow.has(k) }; }) })); };
  function draw() {
    const top = list.scrollTop;
    const shown = rows.filter(r => (!active || has(r)) && norm(`${r.name} ${r.cat} ${TYPE[r.cat] || ''}`).includes(words)).sort((a, b) => has(b) - has(a) || b.count - a.count || a.name.localeCompare(b.name));
    list.replaceChildren(...(shown.length ? shown.map(r => {
      const k = norm(r.tag);
      return h('div', { class: 'grid-row atlas-row' + (has(r) ? ' on' : '') }, h('span', { class: 'dot', style: { background: colorOf(r) } }), h('span', { class: 'name', title: r.help || '' }, r.name), h('span', { class: 'help' }, TYPE[r.cat] || r.cat), h('span', { class: 'help num' }, r.count || 'none'),
        ACTIONS.map(([a, t, ic]) => h('button', { type: 'button', class: 'mini', 'aria-pressed': String(on[a].has(k)), 'aria-label': `${t}: ${r.name}`, onclick: () => { on[a].has(k) ? on[a].delete(k) : on[a].add(k); save(); } }, icon(ic))));
    }) : [empty(!rows.length ? 'Open the Atlas in the game to list the maps.' : active ? 'Nothing marked yet. Mark a map or use a shortcut above.' : 'Nothing with that name on the Atlas.')]));
    list.scrollTop = top;
    clear.disabled = !rows.some(has);
  }
  const refresh = h('button', { type: 'button', class: 'btn small', onclick: load }, icon('refresh'), 'Read again');
  const restore = old => { Object.assign(on, old); save(); };
  const snapshot = () => ({ track: new Set(on.track), nav: new Set(on.nav), arrow: new Set(on.arrow) });
  const clear = h('button', { type: 'button', class: 'btn small ghost', onclick: () => { const old = snapshot(); ACTIONS.forEach(([a]) => on[a].clear()); save(); toast('Atlas marks cleared.', () => restore(old)); } }, 'Clear all');
  const only = h('button', { type: 'button', class: 'chip', 'aria-pressed': 'false', onclick: () => { active = !active; only.setAttribute('aria-pressed', String(active)); draw(); } }, 'Marked only');
  load(); live(() => {});
  return h('div', { class: 'stack' },
    h('div', { class: 'toolbar' }, h('span', {}, 'Mark at once'), PRESETS.map(([t, match, acts]) => h('button', { type: 'button', class: 'btn small', onclick: () => {
      const hit = rows.filter(match); if (!hit.length) { toast(`No ${t} on the Atlas right now.`); return; }
      const old = snapshot(); hit.forEach(r => acts.forEach(a => on[a].add(norm(r.tag)))); save(); toast(`${t} marked.`, () => restore(old));
    } }, t)), h('span', { class: 'push' }), status, refresh),
    h('div', { class: 'toolbar' }, h('input', { type: 'search', placeholder: 'Filter maps and content', 'aria-label': 'Filter maps and content', oninput: e => { words = norm(e.target.value); draw(); } }), only, clear),
    h('div', { class: 'table' }, h('div', { class: 'grid-row atlas-row head' }, h('span', {}), h('span', {}, 'Name'), h('span', {}, 'Type'), h('span', { class: 'num' }, 'On the Atlas'), ACTIONS.map(([, t, , help]) => h('span', { title: help }, t))), list));
}

export function atlasGroups() {
  const box = h('div', {});
  const groups = () => value('atlasGroups') || [];
  const save = g => { set('atlasGroups', g); draw(); };
  function draw() {
    box.replaceChildren(...(groups().length ? groups().map((g, i) => {
      const edit = (k, v) => set('atlasGroups', groups().map((x, j) => j === i ? { ...x, [k]: v } : x));
      return h('div', { class: 'group' }, h('input', { type: 'color', 'aria-label': `Color of ${g.name}`, value: (g.color || '#e0b341').toLowerCase(), onchange: e => edit('color', e.target.value) }),
        h('input', { type: 'text', 'aria-label': 'Group name', value: g.name, onchange: e => edit('name', e.target.value.trim()) }),
        h('textarea', { rows: String(Math.min(6, Math.max(2, (g.maps || []).length))), 'aria-label': `Maps of ${g.name}, one per line`, placeholder: 'One map per line', spellcheck: 'false', onchange: e => edit('maps', e.target.value.split('\n').map(x => x.trim()).filter(Boolean)) }, (g.maps || []).join('\n')),
        h('button', { type: 'button', class: 'icon-btn', 'aria-label': `Delete the group ${g.name}`, title: 'Delete group', onclick: () => { const old = groups(); save(old.filter((_, j) => j !== i)); toast(`Group “${g.name}” deleted.`, () => save(old)); } }, icon('trash')));
    }) : [empty('No groups. Create one to give several maps the same color.')]));
  }
  draw(); live(() => {});
  return h('div', { class: 'column' }, h('section', { class: 'section' }, h('h2', {}, 'Color groups'),
    h('p', { class: 'section-help' }, 'Every map in the group has the same color on the Atlas. For an Expedition island, write Island: before the name (Island:Sprawling Jungle).'), box,
    h('button', { type: 'button', class: 'btn', onclick: () => save([...groups(), { name: 'New group', color: '#e0b341', maps: [] }]) }, icon('plus'), 'New group')));
}

/** Player hideouts and island rumours come from the same light endpoint, polled while on screen. */
function polled(draw) {
  let data = null;
  const load = async () => { if (document.hidden) return; try { data = await get('/api/atlas-hideouts'); } catch { data = { failed: true }; } draw(data); };
  load(); const t = setInterval(load, 3000); onLeave(() => clearInterval(t));
  live(() => data && draw(data));
}
const closed = d => d.failed ? empty('Could not read the Atlas.') : !d.open ? empty('Open the Atlas in the game to see the list.') : null;
const flip = (path, key) => { const cur = value(path) || []; const at = cur.findIndex(x => norm(x) === norm(key)); set(path, at < 0 ? [...cur, key] : cur.filter((_, i) => i !== at)); };
const includes = (path, key) => (value(path) || []).some(x => norm(x) === norm(key));

export function atlasHideouts() {
  const list = h('div', { class: 'scroll' }), table = h('div', { class: 'scroll' }), old = h('div', {});
  let catalog = new Map(), failed = false;

  const rules = () => value('atlasHideoutRewards') || [];
  const save = next => set('atlasHideoutRewards', next);
  const edit = (name, change) => save(rules().map(r => r.name === name ? { ...r, ...change } : r));

  polled(d => {
    const words = norm(value('atlasHideoutRewardFilter')).split(',').map(x => x.trim()).filter(Boolean);
    const found = d.list || [], rows = found.filter(x => x.pick !== 'hidden' && (!words.length || words.some(w => norm(`${x.reward}|${x.rewardId}|${x.owner}`).includes(w))));
    const off = found.length - rows.length;
    redraw(list, JSON.stringify([d, words, value('atlasHideoutUnselected'), isOn('atlasShowPlayerHideouts')]), () => !isOn('atlasShowPlayerHideouts') ? empty('Turn it on above to mark hideouts on the Atlas.') : closed(d) || [rows.map(x => {
      const key = x.key || x.owner || '@' + (x.grid || []).join(',');
      return h('label', { class: 'grid-row hide-row' }, h('input', { type: 'checkbox', checked: !includes('atlasHideoutUnselected', key), onchange: () => flip('atlasHideoutUnselected', key) }), h('span', { class: 'name' }, x.reward || 'Reward not read', x.pick === 'star' && h('span', { class: 'starred' }, icon('star'), 'Highlighted')), h('span', {}, x.owner || 'Unknown owner'), h('span', { class: 'help' }, x.map || ''), h('span', { class: 'help' }, x.fogged ? 'Fogged' : ''));
    }), off ? h('p', { class: 'grid-row help' }, `${off} more on the Atlas, left out by the rewards below.`) : !found.length && empty('No player hideouts on the Atlas right now.')]);
  });

  const line = r => {
    const c = catalog.get(norm(r.name)), amounts = c?.amounts || [r.min], at = Math.max(0, amounts.findIndex(n => n >= r.min));
    const from = amounts.length > 1 ? h('select', { 'aria-label': `Smallest amount of ${r.name}`, disabled: !r.show, onchange: e => edit(r.name, { min: +e.target.value }) },
      amounts.map((n, i) => h('option', { value: String(n), selected: i === at }, i ? `${n} or more` : 'Any amount'))) : h('span', { class: 'help' }, amounts[0] > 1 ? `Always ${amounts[0].toLocaleString('en-US')}` : 'Always 1');
    return h('div', { class: 'grid-row reward-row' + (r.show ? '' : ' off') },
      h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: r.show, onchange: e => edit(r.name, { show: e.target.checked }) }), r.name), from,
      h('span', { class: 'help num' }, c?.worth?.[at] || 'no price'),
      h('button', { type: 'button', class: 'mini', disabled: !r.show, 'aria-pressed': String(r.show && r.star), 'aria-label': `Highlight ${r.name}`, title: 'Highlight: gold, with an arrow and a route', onclick: () => edit(r.name, { star: !r.star }) }, icon('star')),
      h('button', { type: 'button', class: 'mini', 'aria-label': `Remove ${r.name}`, title: 'Remove from the table', onclick: () => { const before = rules(); save(before.filter(x => x !== r && x.name !== r.name)); toast(`${r.name} removed.`, () => save(before)); } }, icon('x')));
  };
  const drawTable = () => redraw(table, JSON.stringify([rules(), catalog.size, failed]), () => rules().length ? rules().map(line) : empty('No rewards here. Add one above.'));
  live(drawTable);
  live(() => redraw(old, String(!!value('atlasHideoutRewardFilter')), () => value('atlasHideoutRewardFilter') ? row({ path: 'atlasHideoutRewardFilter', kind: 'text', name: 'Text filter', help: 'From an older version. It also has to match; clear it to use only the table.' }) : null));

  const names = h('datalist', { id: 'reward-names' }), say = h('p', { class: 'warn', role: 'alert', hidden: true });
  const input = h('input', { type: 'text', id: 'reward', list: 'reward-names', autocomplete: 'off', spellcheck: 'false', placeholder: 'Orb of Annulment, Headhunter…', oninput: () => { say.hidden = true; } });
  get('/api/hideout-rewards').then(d => { catalog = new Map(d.rewards.map(x => [norm(x.name), x])); names.replaceChildren(...d.rewards.map(x => h('option', { value: x.name }, x.worth ? x.worth.at(-1) : ''))); }, () => { failed = true; }).then(drawTable);
  const add = e => {
    e.preventDefault();
    const c = catalog.get(norm(input.value.trim())), warn = t => { say.textContent = t; say.hidden = false; input.focus(); };
    if (!c) return warn(input.value.trim() ? 'No hideout gives that reward. Pick a name from the list.' : 'Write the name of a reward.');
    if (rules().some(r => norm(r.name) === norm(c.name))) return warn(`${c.name} is already in the table.`);
    input.value = ''; save([{ name: c.name, show: true, min: c.amounts[0], star: false }, ...rules()]);
  };

  return h('div', { class: 'column' }, h('section', { class: 'section' }, h('h2', {}, 'Player hideouts'),
    row({ path: 'atlasShowPlayerHideouts', name: 'Mark player hideouts', help: 'Shows the owner and the reward, even under the fog.' }), old, h('div', { class: 'table' }, list)),
  h('section', { class: 'section' }, h('h2', {}, 'Rewards to mark'),
    h('p', { class: 'section-help' }, 'Tick what is worth the trip. A star highlights the hideout in gold, with an arrow and a route to it.'),
    h('form', { class: 'toolbar', onsubmit: add }, h('label', { class: 'block grow', for: 'reward' }, 'Add a reward', input), names, h('button', { class: 'btn' }, icon('plus'), 'Add')), say,
    h('div', { class: 'table rewards' }, h('div', { class: 'grid-row reward-row head' }, h('span', {}, 'Reward'), h('span', {}, 'Amount'), h('span', { class: 'num' }, 'Worth'), h('span', {}, 'Highlight'), h('span', {})), table),
    row({ path: 'atlasHideoutOthers', name: 'Any other reward', help: 'Also marks hideouts whose reward is not in the table.' })));
}

export function rumours() {
  const list = h('div', { class: 'scroll' });
  polled(d => redraw(list, JSON.stringify([d.open, d.failed, d.rumours, value('atlasRumourHidden'), value('atlasRumourArrows')]), () => closed(d) || (d.rumours?.length ? d.rumours.map(r => {
    const off = includes('atlasRumourHidden', r.text);
    return h('div', { class: 'grid-row rumour-row' + (off ? ' off' : '') }, h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: !off, onchange: () => flip('atlasRumourHidden', r.text) }), r.text), h('span', { class: 'help num' }, r.count ? `${r.count} on the Atlas` : 'none now'),
      h('button', { type: 'button', class: 'mini', disabled: off, 'aria-pressed': String(!off && includes('atlasRumourArrows', r.text)), 'aria-label': `Arrow to the islands with ${r.text}`, title: 'Circle and point with an arrow', onclick: () => flip('atlasRumourArrows', r.text) }, icon('arrow')));
  }) : empty('No rumours on the Atlas right now.'))));
  return h('section', { class: 'section' }, h('h2', {}, 'Rumours'), h('p', { class: 'section-help' }, 'Untick the ones you do not care about. The arrow points at every island with that rumour.'), h('div', { class: 'table' }, list));
}
