import { h, toast } from '../dom.js';
import { post } from '../store.js';
import { onLeave } from '../controls.js';

const ask = async (route, body = {}) => {
  try { const r = await post('/tools-api/scout/' + route, body); if (r.ok) return r.data; toast(r.error); }
  catch (e) { toast(e.message); }
};

/** The list of searches is the screen of PoE2 Round Radar, served by the radar at /tools/. Pausing it is the same switch as marketScout.enabled. */
export const searches = () => h('div', { class: 'tool-page' }, h('iframe', { src: '/tools/index.html#/monitor', title: 'Market scout searches' }));

/** Where the box stays, and an alert to see and hear without waiting for a find. */
export function scoutPlace() {
  let moving = false;
  const move = h('button', { type: 'button', class: 'btn small', onclick: () => set(!moving) }), hint = h('p', { class: 'help', role: 'status' });
  const draw = () => { move.textContent = moving ? 'Done' : 'Move the box'; move.classList.toggle('primary', moving); hint.textContent = moving ? 'Drag the box over the game, then click Done.' : ''; };
  const set = async on => { if (await ask('move', { on }) === undefined) return; moving = on; draw(); };
  draw();
  // Leaving the page or closing the panel also means done: the box stops taking the mouse.
  const gone = () => { if (document.hidden && moving) set(false); };
  document.addEventListener('visibilitychange', gone);
  onLeave(() => { document.removeEventListener('visibilitychange', gone); if (moving) ask('move', { on: false }); });
  return h('div', { class: 'scout-tools' },
    h('div', { class: 'buttons' }, move,
      h('button', { type: 'button', class: 'btn small', onclick: () => ask('reset-place') }, 'Back to the usual place'),
      h('button', { type: 'button', class: 'btn small', onclick: () => ask('test') }, 'Try the alert')), hint);
}
