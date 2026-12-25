import { h, toast, icon } from '../dom.js';
import { store, get, post } from '../store.js';
import { live, onLeave, row } from '../controls.js';
import { rowOf } from '../settings.js';

const mb = n => n < 1048576 ? `${Math.round(n / 1024)} KB` : `${(n / 1048576).toLocaleString('en-US', { maximumFractionDigits: 1 })} MB`;

export default function diagnostics() {
  const file = h('p', { class: 'help path' }), about = h('p', { class: 'help' });
  const show = st => { file.textContent = st?.logPath ? `${st.logPath} (${mb(st.logBytes)} of ${mb(st.logCapBytes)})` : 'The log file is not available.'; };
  const load = () => document.hidden || get('/api/diag/status').then(show, () => {});
  load(); const t = setInterval(load, 5000); onLeave(() => clearInterval(t));
  live(() => {
    const s = store.state;
    about.textContent = [store.version && `Version ${store.version.current}`, s?.fps > 0 && `${Math.round(s.fps)} frames per second`, s?.renderMs > 0 && `${s.renderMs.toFixed(1)} ms per frame`].filter(Boolean).join(', ') || 'No data yet.';
  });
  const act = async (b, job, done) => { b.disabled = true; try { const r = await job(); show(r.status); toast(done); } catch (e) { toast(`That did not work: ${e.message}`); } finally { b.disabled = false; } };
  const note = h('textarea', { id: 'note', rows: '3', maxlength: '2000', placeholder: 'The boss icon disappeared after I changed areas' });
  const add = h('button', { type: 'button', class: 'btn', onclick: () => { const text = note.value.trim(); if (!text) { note.focus(); return; } act(add, async () => { const r = await post('/api/diag/note', { text }); note.value = ''; return r; }, 'Added to the log.'); } }, 'Add note');
  const snap = h('button', { type: 'button', class: 'btn', onclick: () => act(snap, () => post('/api/diag/snapshot', {}), 'Snapshot saved.') }, icon('camera'), 'Take a snapshot');
  const quit = h('button', { type: 'button', class: 'btn danger', onclick: () => window.chrome?.webview ? window.chrome.webview.postMessage('quit') : toast('In the browser, exit with F9 in the game.') }, icon('power'), 'Exit the radar');
  return h('div', { class: 'column' },
    h('section', { class: 'section' }, h('h2', {}, 'Report a problem'),
      h('ol', { class: 'steps' },
        h('li', {}, h('label', { for: 'note' }, 'Write what you are seeing'), note, add),
        h('li', {}, h('p', {}, 'While the problem is happening, save the state of the radar'), snap),
        h('li', {}, h('p', {}, 'Download the file and send it to the developers'), h('a', { class: 'btn primary', href: '/api/diag/export', download: '' }, icon('download'), 'Download report'),
          h('p', { class: 'help' }, 'Your Windows user, PC name, character name and e-mails are removed from the file.')))),
    h('section', { class: 'section' }, h('h2', {}, 'Log of this session'), file, about),
    h('section', { class: 'section' }, h('h2', {}, 'Program'), row(rowOf('autoUpdate')), h('div', { class: 'toolbar' }, quit, h('a', { class: 'btn', href: '/classic' }, 'Open the old panel'))));
}
