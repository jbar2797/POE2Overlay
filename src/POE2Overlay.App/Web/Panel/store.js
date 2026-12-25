// State + every call to the local API. Pages read from `store` and write through set()/setFeature().
export const store = { settings: {}, features: new Map(), builtins: [], state: null, zone: null, rules: [], icons: new Map(), gameIcons: { columns: 1, names: [], at: new Map() }, auto: [], online: false };

const listeners = new Set();
/** Run fn after every refresh or edit, until the returned function is called. */
export const watch = fn => { listeners.add(fn); return () => listeners.delete(fn); };
export const changed = () => listeners.forEach(fn => fn());

export async function get(url) {
  const r = await fetch(url, { cache: 'no-store' });
  if (!r.ok) throw new Error(`HTTP ${r.status}`);
  return r.json();
}
export async function post(url, body) {
  const r = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
  const j = await r.json().catch(() => ({}));
  if (!r.ok) throw Object.assign(new Error(j.error || `HTTP ${r.status}`), { reply: j });
  return j;
}

let onSaved = () => {};
export const whenSaved = fn => { onSaved = fn; };

// Writes run one at a time: nested settings are posted as whole objects, so two in flight would undo each other.
let queue = Promise.resolve(), pending = 0;
/** Queue a write; reports "saved" or the error. Resolves to the reply, or undefined when it failed. */
export function write(job) {
  pending++;
  const run = queue.then(job).then(r => { onSaved(null); return r; }, e => { onSaved(e); });
  queue = run.finally(() => { pending--; });
  return run;
}

const dig = (o, path) => path.split('.').reduce((v, k) => v?.[k], o);
function put(o, path, value) {
  const keys = path.split('.'), last = keys.pop();
  keys.reduce((v, k) => (v[k] ??= {}), o)[last] = value;
}
export const value = path => dig(store.settings, path);
/** Local-only change, for live previews while dragging. */
export const preview = (path, v) => { put(store.settings, path, v); changed(); };

/** Save one setting. For a nested one the live object is re-read first: an in-game hotkey may have changed it. */
export function set(path, v) {
  preview(path, v);
  const root = path.split('.')[0];
  return write(async () => {
    let body = v;
    if (root !== path) {
      const live = await get('/api/settings');
      put(live, path, v);
      body = live[root];
    }
    const r = await post('/api/settings', { [root]: body });
    if (r.settings && pending <= 1) store.settings = r.settings;   // the server may have clamped the value
    changed();
    if (!r.applied?.includes(root)) throw new Error('the radar refused that value');
    return r;
  });
}

function takeFeatures(d) {
  store.features = new Map(d.features.map(f => [f.id, f]));
  store.builtins = d.builtins;
}
export const isOn = id => !!store.features.get(id)?.enabled;
export function setFeature(id, enabled) {
  const f = store.features.get(id);
  if (f && !f.action) f.enabled = enabled;
  changed();
  return write(async () => { const r = await post('/api/features', { id, enabled }); takeFeatures(r.features); changed(); return r; });
}
export const bindKey = (id, binding) =>
  write(async () => { const r = await post('/api/features', { id, binding }); takeFeatures(r.features); changed(); return r; });

export async function refreshSettings() {
  const [s, f] = await Promise.all([get('/api/settings'), get('/api/features')]);
  if (pending) return;   // an edit is on its way: its reply is newer than this read
  store.settings = s; takeFeatures(f); changed();
}
export async function refreshState() {
  try {
    const before = store.state?.areaCode;
    store.state = await get('/state');
    if (!store.zone || store.state.areaCode !== before) store.zone = await get('/api/zone');
    store.online = true;
  } catch { store.online = false; }
  changed();
}
export async function loadStatic() {
  const [icons, rules, game] = await Promise.all([get('/api/icons'), get('/api/display-rules'), get('/api/game-icons')]);
  store.gameIcons = { ...game, at: new Map(game.names.map((n, i) => [n, i])) };
  store.icons = new Map(icons.map(i => [i.name.toLowerCase(), i]));
  store.rules = rules.rules; store.auto = rules.auto;
}
/** The game icon a rule draws with, or null when it uses its own shape. */
export function ruleIcon(r) {
  if (!isOn('gameIcons') || r.icon === 'none') return null;
  return r.icon || store.auto[store.rules.indexOf(r)] || null;
}
export function saveRules(rules) {
  store.auto = rules.map(r => store.auto[store.rules.indexOf(r)] ?? null);
  store.rules = rules; changed();
  return write(async () => { const r = await post('/api/display-rules', { rules }); if (pending <= 1) { store.auto = r.auto; changed(); } return r; });
}
