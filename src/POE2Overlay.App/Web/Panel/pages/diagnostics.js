import { h, toast, icon } from '../dom.js';
import { store, get, post } from '../store.js';
import { live, onLeave, row } from '../controls.js';
import { rowOf } from '../settings.js';
import { vkName } from '../keys.js';

const mb = n => n < 1048576 ? `${Math.round(n / 1024)} KB` : `${(n / 1048576).toLocaleString('en-US', { maximumFractionDigits: 1 })} MB`;

export default function diagnostics() {
  const file = h('p', { class: 'help path' }), saved = h('p', { class: 'help path' }), about = h('p', { class: 'help' });
  const show = st => { file.textContent = st?.logPath ? `${st.logPath} (${mb(st.logBytes)} of ${mb(st.logCapBytes)})` : 'The log file is not available.'; };
  const load = () => document.hidden || get('/api/diag/status').then(show, () => {});
  load(); const t = setInterval(load, 5000); onLeave(() => clearInterval(t));
  const key = h('kbd', {}, 'F4');
  live(() => { const b = store.builtins.find(b => /problem report/.test(b.label)); if (b) key.textContent = vkName(b.vk); });
  live(() => {
    const s = store.state;
    about.textContent = [store.version && `Version ${store.version.current}`, s?.fps > 0 && `${Math.round(s.fps)} frames per second`, s?.renderMs > 0 && `${s.renderMs.toFixed(1)} ms per frame`].filter(Boolean).join(', ') || 'No data yet.';
  });
  const act = async (b, job, done) => { b.disabled = true; try { const r = await job(); show(r.status); toast(done); } catch (e) { toast(`That did not work: ${e.message}`); } finally { b.disabled = false; } };
  const note = h('textarea', { id: 'note', rows: '3', maxlength: '2000', placeholder: 'The boss icon disappeared after I changed areas' });
  const save = h('button', { type: 'button', class: 'btn', onclick: () => act(save, async () => { const r = await post('/api/diag/report', { text: note.value.trim() }); note.value = ''; saved.textContent = `Saved in ${r.file}`; return r; }, 'Report saved.') }, icon('camera'), 'Save a report');
  const quit = h('button', { type: 'button', class: 'btn danger', onclick: () => window.chrome?.webview ? window.chrome.webview.postMessage('quit') : toast('In the browser, exit with F9 in the game.') }, icon('power'), 'Exit the radar');
  return h('div', { class: 'column' },
    h('section', { class: 'section' }, h('h2', {}, 'Report a problem'),
      h('ol', { class: 'steps' },
        h('li', {}, h('p', {}, 'When you see a problem in the game, press ', key), h('p', { class: 'help' }, 'It saves everything the radar knows at that moment, and a picture of the game.')),
        h('li', {}, h('label', { for: 'note' }, 'Or save it from here, with a few words about it'), note, save, saved),
        h('li', {}, h('p', {}, 'Download the file and send it to the developers'), h('a', { class: 'btn primary', href: '/api/diag/export', download: '' }, icon('download'), 'Download reports'),
          h('p', { class: 'help' }, 'Your Windows user, PC name, character name and e-mails are removed from the file. The pictures stay on your PC.')))),
    h('section', { class: 'section' }, h('h2', {}, 'Log of this session'), file, about),
    h('section', { class: 'section' }, h('h2', {}, 'Program'), row(rowOf('autoUpdate')), row(rowOf('gpuDrawing')), h('div', { class: 'toolbar' }, quit, h('a', { class: 'btn', href: '/classic' }, 'Open the old panel'))));
}
