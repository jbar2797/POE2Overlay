import { h, icon, norm, toast } from './dom.js';
import { store, watch, isOn, refreshSettings, refreshState, loadStatic, whenSaved, get, post } from './store.js';
import { PAGES, ROWS, MASTER, GROUP_PAGE, rowOf } from './settings.js';
import { section, toggle, leavePage, live } from './controls.js';
import { sample } from './preview.js';
import { hpBars, prices, flask, manaFlask } from './pages/parts.js';
import home from './pages/home.js';
import { rules, hidden } from './pages/rules.js';
import landmarks from './pages/landmarks.js';
import { atlasMaps, atlasGroups, atlasHideouts, rumours } from './pages/atlas.js';
import keys from './pages/keys.js';
import diagnostics from './pages/diagnostics.js';
import regex from './pages/regex.js';
import { searches, scoutPlace } from './pages/market.js';

const $ = id => document.getElementById(id);
const CUSTOM = { hpbars: hpBars, prices, scout: scoutPlace, flask, manaFlask };
// Pages (or tabs) with their own code; the rest is built from settings.js alone.
const VIEWS = { home: home, 'rules/rules': rules, 'rules/hidden': hidden, landmarks: landmarks, 'atlas/maps': atlasMaps,
  'atlas/colors': atlasGroups, 'atlas/hideouts': atlasHideouts, 'expedition/islands': rumours, hotkeys: keys, diagnostics: diagnostics, regex, 'market/searches': searches };

let at = { page: '', tab: '' };
const lastTab = {};

/** Features registered in C# that settings.js doesn't list yet, so a new function is never without a switch. */
const newFeatures = page => [...store.features.values()]
  .filter(f => !rowOf(f.id) && (GROUP_PAGE[f.group] || 'map') === page)
  .map(f => ({ path: f.id, name: f.name, help: f.description || null, kind: f.action ? 'action' : f.hold ? 'hold' : f.writable ? undefined : 'locked', label: 'Do it' }));

function open(pageId, tabId, path) {
  const page = PAGES.find(p => p.id === pageId) || PAGES[0];
  const tab = page.tabs ? (page.tabs.some(t => t[0] === tabId) ? tabId : lastTab[page.id] || page.tabs[0][0]) : '';
  leavePage();
  at = { page: page.id, tab }; lastTab[page.id] = tab;
  history.replaceState(null, '', '#' + page.id + (tab ? '/' + tab : ''));
  document.title = `${page.title} - POE2Overlay`;
  const moved = at.page !== page.id || at.tab !== tab, samePage = at.page === page.id;
  $('title').textContent = page.title; $('lead').textContent = page.lead;
  document.querySelectorAll('#nav button').forEach(b => b.dataset.page === page.id ? b.setAttribute('aria-current', 'page') : b.removeAttribute('aria-current'));

  const tabs = $('tabs');
  tabs.hidden = !page.tabs;
  tabs.replaceChildren(...(page.tabs || []).map(([id, name]) => h('button', { type: 'button', role: 'tab', id: 'tab-' + id, 'aria-selected': String(id === tab), 'aria-controls': 'content',
    tabindex: id === tab ? '0' : '-1', onclick: () => open(page.id, id) }, name)), tabLine);
  placeTabLine(samePage);

  const box = $('content');
  const view = VIEWS[page.id] || VIEWS[`${page.id}/${tab}`];
  const plain = (page.sections || []).filter(s => !s.tab || s.tab === tab).map(s => section(s, ...(s.custom ? [CUSTOM[s.custom]()] : [])));
  const fresh = !page.tabs || tab === page.tabs[0][0] ? newFeatures(page.id) : [];
  if (fresh.length) plain.push(section({ title: 'New', help: 'New radar features that do not have their own place here yet.', rows: fresh }));
  box.className = view && !plain.length ? 'wide' : page.preview ? 'with-sample' : '';
  box.replaceChildren(...(view && !plain.length ? [view()] : [h('div', { class: 'column' }, plain, view?.()), page.preview && sample({ bars: page.id === 'monsters' })].filter(Boolean)));
  box.scrollTop = 0;
  if (moved) enter(box, samePage);
  if (path) focusRow(path);
}

const tabLine = h('span', { id: 'tab-line', 'aria-hidden': 'true' });
/** Puts the line under the open tab. It only slides between tabs of the same page. */
function placeTabLine(slide) {
  const tab = $('tabs').querySelector('[aria-selected=true]');
  if (!tab) return;
  const w = tab.offsetWidth, to = `translate(${tab.offsetLeft}px, ${tab.offsetTop + tab.offsetHeight - 2}px) scaleX(${w / 100})`;
  if (!slide) { tabLine.style.transition = 'none'; tabLine.style.transform = to; void tabLine.offsetWidth; tabLine.style.transition = ''; }
  else tabLine.style.transform = to;
}

/** The new page settles in; with reduced motion it only fades. */
function enter(box, sameHeader) {
  const calm = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const from = calm ? { opacity: 0 } : { opacity: 0, transform: 'translateY(8px)' };
  for (const el of [...box.children, ...(sameHeader ? [] : [document.querySelector('.top-title')])]) el.animate([from, { opacity: 1, transform: 'none' }], { duration: calm ? 120 : 280, easing: 'cubic-bezier(.22, 1, .36, 1)' });
}

function focusRow(path) {
  const el = $('content').querySelector(`[data-path="${CSS.escape(path)}"]`);
  if (!el) return;
  el.closest('details')?.setAttribute('open', '');
  el.scrollIntoView({ block: 'center' });
  el.classList.add('found');
  setTimeout(() => el.classList.remove('found'), 2200);
  el.querySelector('input, select, button:not([hidden])')?.focus({ preventScroll: true });
}

function buildNav() {
  let group;
  $('nav').append(...PAGES.map(p => {
    const b = h('button', { type: 'button', 'data-page': p.id, class: group !== undefined && group !== p.group ? 'new-group' : '', onclick: () => open(p.id) }, icon(p.icon), p.title);
    group = p.group;
    return b;
  }));
  $('tabs').addEventListener('keydown', e => {
    const step = { ArrowRight: 1, ArrowLeft: -1 }[e.key]; if (!step) return;
    const all = [...$('tabs').children], i = all.findIndex(x => x.getAttribute('aria-selected') === 'true');
    all[(i + step + all.length) % all.length].click();
    $('tabs').querySelector('[aria-selected=true]').focus();
  });
}

function buildStatus() {
  const dot = h('p', { class: 'conn' }), where = h('p', { class: 'help' });
  // Lives outside the pages, so it watches the store directly instead of through live().
  const master = h('input', { type: 'checkbox', class: 'switch', role: 'switch', 'aria-label': MASTER.name, onchange: async () => (await import('./store.js')).setFeature(MASTER.path, master.checked) });
  $('status').append(h('label', { class: 'master' }, h('span', {}, MASTER.name), master), dot, where);
  const draw = () => {
    const s = store.state;
    dot.textContent = !store.online ? 'Radar closed' : s?.inGame ? 'In game' : 'Not in an area';
    dot.dataset.on = !store.online ? 'off' : s?.inGame ? 'yes' : 'idle';
    where.textContent = store.online ? (s?.inGame ? s.areaName || s.areaCode : 'Enter an area so the radar can read the map.') : 'Open the program again to change settings.';
    $('mark').classList.toggle('lit', !!(store.online && s?.inGame && isOn(MASTER.path)));
    master.checked = isOn(MASTER.path); master.disabled = !store.online;
  };
  watch(draw); draw();
}

function buildSearch() {
  const items = [
    ...PAGES.map(p => ({ name: p.title, where: 'Page', page: p.id, text: norm(`${p.title} ${p.lead} ${p.keywords || ''}`), weight: 1 })),
    ...ROWS.map(r => { const p = PAGES.find(x => x.id === r.page); return { name: r.name, where: [p.title, r.section].filter(Boolean).join(', '), page: r.page, tab: r.tab, path: r.path, text: norm(`${r.name} ${r.help || ''} ${r.path} ${p.title} ${r.section || ''}`), weight: 0 }; }),
  ];
  let hits = [], sel = 0;
  const list = h('ul', { id: 'hits', role: 'listbox', 'aria-label': 'Settings found', hidden: true });
  const input = h('input', { type: 'search', placeholder: 'Search settings', 'aria-label': 'Search settings (Ctrl+F)', role: 'combobox', 'aria-controls': 'hits', 'aria-expanded': 'false', autocomplete: 'off', spellcheck: 'false' });
  const go = it => { input.value = ''; draw(); input.blur(); open(it.page, it.tab, it.path); };
  const draw = () => {
    const words = norm(input.value).split(/\s+/).filter(Boolean);
    hits = words.length ? items.filter(i => words.every(w => i.text.includes(w)))
      .map(i => ({ ...i, score: (words.every(w => norm(i.name).includes(w)) ? 0 : 2) + i.weight })).sort((a, b) => a.score - b.score).slice(0, 9) : [];
    sel = Math.min(sel, Math.max(0, hits.length - 1));
    list.hidden = !words.length; input.setAttribute('aria-expanded', String(!list.hidden));
    list.replaceChildren(...(hits.length ? hits.map((x, i) => h('li', { role: 'option', id: 'hit-' + i, 'aria-selected': String(i === sel), onpointerdown: e => { e.preventDefault(); go(x); } }, h('span', {}, x.name), h('small', {}, x.where)))
      : [h('li', { class: 'none' }, 'No setting with that name.')]));
    input.setAttribute('aria-activedescendant', hits.length ? 'hit-' + sel : '');
  };
  input.addEventListener('input', () => { sel = 0; draw(); });
  input.addEventListener('blur', () => { list.hidden = true; input.setAttribute('aria-expanded', 'false'); });
  input.addEventListener('focus', () => input.value && draw());
  input.addEventListener('keydown', e => {
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); if (hits.length) { sel = (sel + (e.key === 'ArrowDown' ? 1 : -1) + hits.length) % hits.length; draw(); } }
    else if (e.key === 'Enter' && hits[sel]) go(hits[sel]);
    else if (e.key === 'Escape') { e.stopPropagation(); input.value = ''; draw(); input.blur(); }
  });
  $('search').append(icon('search'), input, list);
  return input;
}

/** The strip at the top: a newer version with its button, the installation going on, or what just changed. */
let noticeShown = '', noticeTimer;
async function notice() {
  clearTimeout(noticeTimer);
  const v = document.hidden ? null : await get('/api/version').catch(() => null);
  if (v) { store.version = v; v.off = ((await get('/api/patch').catch(() => null))?.readings || []).filter(r => r.state === 'wrong').map(r => r.name.toLowerCase()); showNotice(v); }
  clearTimeout(noticeTimer);
  noticeTimer = setTimeout(notice, v?.step === 'downloading' ? 400 : v?.step === 'installed' ? 1000 : 30000);
}
function showNotice(v) {
  const key = [v.step, v.percent, v.latest, v.updateAvailable, v.error, v.off].join('|');
  if (key === noticeShown) return;
  noticeShown = key;
  const link = (url, text) => h('a', { href: url, target: '_blank', rel: 'noopener' }, text, icon('external'));
  const update = text => h('button', { type: 'button', class: 'btn primary small', onclick: async e => {
    e.currentTarget.disabled = true;
    try { await post('/api/update', {}); } catch (err) { toast(err.message); }
    notice();
  } }, text);
  const done = v.step === 'installed';
  let strip = null;
  if (done || v.step === 'downloading') strip = [done ? `Version ${v.latest} is ready. Restarting the radar.` : `Downloading version ${v.latest}: ${v.percent}%`,
    h('progress', { max: 100, value: done ? 100 : v.percent, 'aria-label': 'Download' })];
  else if (v.updateAvailable) strip = [h('span', {}, v.error ? `Version ${v.latest} was not installed. ${v.error}` : `Version ${v.latest} is out. Yours is ${v.current}.`),
    v.canInstall && update(v.error ? 'Try again' : 'Update now'), link(v.url, v.canInstall ? "What's new" : 'Download')];
  else if (v.off?.length) strip = [h('span', {}, `After a game update the overlay can't read: ${v.off.slice(0, 3).join(', ')}${v.off.length > 3 ? ` and ${v.off.length - 3} more` : ''}.`), h('a', { href: '#diagnostics' }, 'See what is off')];
  else if (v.justUpdated) strip = [`The radar was updated to version ${v.current}.`, link(`${v.url}/tag/v${v.current}`, "What's new")];
  $('notice').replaceChildren(...(strip ? [h('div', { class: 'banner', role: 'status' }, strip)] : []));
}

async function start() {
  buildNav();
  const search = buildSearch();
  buildStatus();
  document.addEventListener('keydown', e => {
    if (e.ctrlKey && (e.code === 'KeyF' || e.code === 'KeyK')) { e.preventDefault(); search.focus(); search.select(); }
    else if (e.key === 'F3') { e.preventDefault(); window.chrome?.webview?.postMessage('hide'); }
    else if (e.ctrlKey && e.code === 'KeyR') location.reload();
  });
  let t;
  whenSaved(err => {
    clearTimeout(t);
    const s = $('saved');
    s.className = err ? 'bad' : 'ok';
    s.replaceChildren(icon(err ? 'alert' : 'check'), err ? `Not saved: ${err.message}` : 'Saved');
    t = setTimeout(() => { s.className = ''; s.replaceChildren(); }, err ? 8000 : 1500);
    if (err) refreshSettings().catch(() => {});   // show what is really in the radar
  });

  await refreshState();
  try { await Promise.all([refreshSettings(), loadStatic()]); }
  catch { $('content').replaceChildren(h('div', { class: 'empty' }, h('p', {}, "Could not read the radar's settings."), h('button', { class: 'btn', onclick: () => location.reload() }, 'Try again'))); return; }
  const go = () => { const [p, tb] = location.hash.slice(1).split('/'); open(p || 'home', tb); };
  addEventListener('hashchange', go);
  addEventListener('resize', () => placeTabLine(false)); document.fonts.ready.then(() => placeTabLine(false));
  go();

  // A hidden panel asks for nothing. Settings are re-read because in-game hotkeys change them too.
  let n = 0;
  const tick = () => { if (document.hidden) return; refreshState(); if (++n % 2 === 0 && store.online) refreshSettings().catch(() => {}); };
  setInterval(tick, 1000);
  document.addEventListener('visibilitychange', () => { tick(); if (!document.hidden) notice(); });
  notice();
  setTimeout(notice, 8000);   // the version check on the C# side is still running at startup
}
start().catch(e => toast(`The panel failed to open: ${e.message}`));
