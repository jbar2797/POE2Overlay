import { h, icon } from './dom.js';
import { store, watch, value, set, preview, isOn, setFeature, bindKey } from './store.js';
import { toVk, isModifier, comboName, sameCombo, vkName, builtinName } from './keys.js';
import { rowOf } from './settings.js';

/** Things to undo when the page changes: store watchers of the controls on screen. */
let cleanups = [];
export const live = fn => { cleanups.push(watch(fn)); fn(); };
export const onLeave = fn => cleanups.push(fn);
export const leavePage = () => { cleanups.forEach(f => f()); cleanups = []; stopCapture?.(); };

export const featureName = id => rowOf(id)?.name || store.features.get(id)?.name || id;
const busy = el => document.activeElement === el;   // never overwrite a field being typed in

export function toggle(id, label) {
  const el = h('input', { type: 'checkbox', class: 'switch', role: 'switch', 'aria-label': label, onchange: () => setFeature(id, el.checked) });
  live(() => { el.checked = isOn(id); el.disabled = store.features.get(id)?.writable === false; });
  return el;
}

/** Number box bound to a setting. `factor`: stored value = shown value x factor. */
export function number(path, { min, max, step = 1, unit, factor = 1, label }) {
  const digits = (String(step).split('.')[1] || '').length;
  const show = v => String(+(v / factor).toFixed(Math.max(digits, 2)));
  const el = h('input', { type: 'number', min: String(min), max: String(max), step: String(step), inputmode: 'decimal', 'aria-label': label,
    onchange: () => {
      const v = el.valueAsNumber;
      if (Number.isNaN(v)) { el.value = show(value(path)); return; }
      const ok = Math.min(max, Math.max(min, v));
      el.value = String(ok);
      set(path, +(ok * factor).toFixed(4));
    },
    onkeydown: e => { if (e.key === 'Enter') el.blur(); } });
  live(() => { if (!busy(el) && value(path) != null) el.value = show(value(path)); });
  return h('span', { class: 'field', style: { '--u': unit ? `${unit.length * 7 + 4}px` : '0px' } }, el, unit && h('span', { class: 'unit' }, unit));
}

export function percent(path, label, factor = 1) {
  const out = h('output', {});
  const el = h('input', { type: 'range', min: '0', max: '100', 'aria-label': label,
    oninput: () => preview(path, +el.value * factor), onchange: () => set(path, +el.value * factor) });
  live(() => { const v = Math.round((value(path) ?? 0) / factor); if (+el.value !== v) el.value = String(v); out.value = v + '%'; });
  return h('span', { class: 'slider' }, el, out);
}

export function color(path, label) {
  const el = h('input', { type: 'color', 'aria-label': label, oninput: () => preview(path, el.value), onchange: () => set(path, el.value) });
  live(() => { const v = (value(path) || '#ffffff').toLowerCase(); if (el.value !== v) el.value = v; });
  return el;
}

export function select(path, options, label, cast = String) {
  const el = h('select', { 'aria-label': label, onchange: () => set(path, cast(el.value)) });
  live(() => {
    const v = String(value(path) ?? '');
    const all = options.some(([k]) => String(k) === v) ? options : [...options, [v, v]];   // keep a custom saved value
    if (el.options.length !== all.length) el.replaceChildren(...all.map(([k, t]) => h('option', { value: String(k) }, t)));
    if (!busy(el)) el.value = v;
  });
  return el;
}

function text(path, label) {
  const el = h('input', { type: 'text', 'aria-label': label, autocomplete: 'off', spellcheck: 'false', onchange: () => set(path, el.value.trim()),
    onkeydown: e => { if (e.key === 'Enter') el.blur(); } });
  live(() => { if (!busy(el)) el.value = value(path) ?? ''; el.placeholder = path === 'groundItems.league' ? store.league || '' : path === 'priceCheck.accountName' ? 'Account#1234' : ''; });
  return el;
}

function chips(path, options, label) {
  const box = h('div', { class: 'chips', role: 'group', 'aria-label': label });
  for (const [k, t] of options) {
    const b = h('button', { type: 'button', class: 'chip', onclick: () => {
      const cur = value(path) || [];
      set(path, cur.includes(k) ? cur.filter(x => x !== k) : [...cur, k]);
    } }, icon('check'), t);
    live(() => b.setAttribute('aria-pressed', String((value(path) || []).includes(k))));
    box.append(b);
  }
  return box;
}

// ── key capture ──
let stopCapture = null;
/** Listen for one key combo on `button`; Esc or a click elsewhere cancels. */
function capture(button, done) {
  stopCapture?.();
  const old = [...button.childNodes];
  button.replaceChildren('Press the key');
  button.classList.add('listening');
  const end = () => {
    document.removeEventListener('keydown', key, true); document.removeEventListener('pointerdown', out, true);
    button.classList.remove('listening'); button.replaceChildren(...old); stopCapture = null;
  };
  const out = e => { if (!button.contains(e.target)) end(); };
  const key = e => {
    e.preventDefault(); e.stopPropagation();
    if (e.code === 'Escape') { end(); return; }
    if (isModifier(e)) return;
    const vk = toVk(e);
    if (!vk) return;
    end();
    done({ vk, ctrl: e.ctrlKey, alt: e.altKey, shift: e.shiftKey });
  };
  document.addEventListener('keydown', key, true); document.addEventListener('pointerdown', out, true);
  stopCapture = end;
}

/** Why a combo can't be used, or null. */
function conflict(id, b) {
  const fixed = store.builtins.find(x => x.vk === b.vk);
  if (fixed) return `${vkName(b.vk)} already belongs to the radar: ${builtinName(fixed).toLowerCase()}`;
  const other = [...store.features.values()].find(f => f.id !== id && f.binding && sameCombo(f.binding, b));
  return other ? `${comboName(b)} already toggles “${featureName(other.id)}”` : null;
}

/** Key button of a feature: shows the combo, or an invitation that appears with the row under the mouse. */
export function keyButton(id, say) {
  const main = h('button', { type: 'button', class: 'key', onclick: () => capture(main, b => {
    const why = conflict(id, b);
    if (why) { say(why + '. Pick another one.'); return; }
    say(''); bindKey(id, b);
  }) });
  const clear = h('button', { type: 'button', class: 'icon-btn', 'aria-label': `Remove the key of ${featureName(id)}`, title: 'Remove the key', onclick: () => { say(''); bindKey(id, null); } }, icon('x'));
  const box = h('span', { class: 'key-box' }, clear, main);
  live(() => {
    if (main.classList.contains('listening')) return;
    const b = store.features.get(id)?.binding;
    box.classList.toggle('bound', !!b);
    main.textContent = b ? comboName(b) : 'Set key';
    main.setAttribute('aria-label', b ? `Key of ${featureName(id)}: ${comboName(b)}. Change` : `Set a key for ${featureName(id)}`);
    clear.hidden = !b;
  });
  return box;
}

/** One setting: name and help on the left, control on the right. */
export function row(r) {
  const warn = h('p', { class: 'warn', role: 'alert', hidden: true });
  const say = t => { warn.textContent = t; warn.hidden = !t; };
  const isFeature = !r.kind || ['action', 'hold', 'locked'].includes(r.kind);
  const control = {
    num: () => number(r.path, { ...r, label: r.name }),
    pct: () => percent(r.path, r.name),
    tint: () => h('span', { class: 'tint' }, color(r.path, `Color: ${r.name}`), percent(r.opacity, `Opacity: ${r.name}`, 0.01)),
    select: () => select(r.path, r.options, r.name, r.cast),
    text: () => text(r.path, r.name),
    chips: () => chips(r.path, r.options, r.name),
    action: () => h('button', { type: 'button', class: 'btn small', onclick: () => setFeature(r.path, true) }, r.label),
    hold: () => null,
    locked: () => { const s = h('span', { class: 'state' }); live(() => { const on = isOn(r.path); s.textContent = on ? 'On' : 'Off'; s.classList.toggle('on', on); }); return s; },
  }[r.kind || ''];
  return h('div', { class: `row${r.kind === 'chips' ? ' tall' : ''}`, 'data-path': r.path },
    h('div', { class: 'what' },
      h('p', { class: 'name' }, r.swatch && h('span', { class: 'swatch', style: { background: r.swatch } }), r.name),
      r.help && h('p', { class: 'help' }, r.help), warn),
    h('div', { class: 'ctl' }, isFeature && keyButton(r.path, say), control ? control() : toggle(r.path, r.name)));
}

export function section(s, ...extra) {
  const body = [s.help && h('p', { class: 'section-help' }, s.help), ...extra, ...(s.rows || []).map(row)];
  return s.fold
    ? h('details', { class: 'section' }, h('summary', {}, h('h2', {}, s.title), icon('chevron')), body)
    : h('section', { class: 'section' }, h('h2', {}, s.title), body);
}
