import { h } from '../dom.js';
import { rowOf } from '../settings.js';
import { toggle, live } from '../controls.js';

/** The regex page is the one of PoE2 Round Radar, served by the radar at /tools/. It saves by itself. */
export default function regex() {
  live(() => {});
  return h('div', { class: 'tool-page' },
    h('label', { class: 'quick-switch', 'data-path': 'regexMenu.enabled' }, h('span', {}, rowOf('regexMenu.enabled').name), toggle('regexMenu.enabled', rowOf('regexMenu.enabled').name)),
    h('iframe', { src: '/tools/index.html#/regex', title: 'Saved searches' }));
}
