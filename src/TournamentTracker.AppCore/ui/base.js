// What the apps' own pages share: The Button (ui/index.html), Red Alert (ui/caster.html) and its Watch page
// (ui/watch.html) load this before their own script, which uses these helpers.
const $ = id => document.getElementById(id);
const esc = s => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
const head = c => `/crew/${c >= 0 && c < 18 ? c : 15}.png`;
// A player's colour is their crewmate head next to their name; "[[6|Jake]]" in a text is both.
const sw = c => `<img class="sw" src="${head(+c)}" alt="">`;
const rich = t => esc(t).replace(/\[\[(\d+)\|([^\]]*)\]\]/g, (m, c, n) => `<span class="who">${sw(c)}${n}</span>`);
const plain = t => (t || '').replace(/\[\[(\d+)\|([^\]]*)\]\]/g, '$2');
// How exciting a lobby is, and what a team suggestion asks for (Red Alert's desk and the Watch page).
const TIER_NAME = { must: 'Must show', veryHigh: 'Very high', high: 'High', medium: 'Medium', low: 'Low', offline: 'Offline' };
const suggWhat = x => x.cam ? `Cam on ${sw(x.cam.color)}${esc(x.cam.name)}` : esc(x.label);
// The parts there are, with dots between them.
const dots = (...parts) => parts.filter(Boolean).join(' · ');

// A listener on an element; with listenIn, for what matches sel inside it (now or later): fn(that element, event).
const listen = (id, type, fn) => $(id).addEventListener(type, fn);
const listenIn = (id, type, sel, fn) => listen(id, type, e => { const el = e.target.closest(sel); if (el) fn(el, e); });

// A mouse button held down on a part: it isn't rewritten until it's let go (replacing a button between the press
// and the release loses the click), then it catches up (a page that draws on demand sets redraw).
let ptrDown = null, ptrAgain = false, redraw = () => { };
const held = el => ptrDown && el.contains(ptrDown) && (ptrAgain = true);
const ptrUp = () => { ptrDown = null; if (ptrAgain) { ptrAgain = false; setTimeout(redraw, 0); } };
addEventListener('pointerdown', e => { ptrDown = e.target; }, true);
addEventListener('pointerup', ptrUp, true);
addEventListener('pointercancel', ptrUp, true);
addEventListener('pointermove', e => { if (ptrDown && !e.buttons) ptrUp(); }, true);   // let go where the page couldn't see it

// Written only when it changes (a rewrite also closes menus and tooltips and drops the keyboard focus).
const setText = (el, t) => { if (el && el.textContent !== t) el.textContent = t; };
const setClass = (el, c) => { if (el && el.className !== c) el.className = c; };
function setHtml(el, h) { if (el && el._h !== h && !held(el)) { el.innerHTML = h; el._h = h; } }
// A switch's button: its lit look, and its word where it has two.
function lit(id, on, yes, no) { const el = $(id); el.classList.toggle('on', !!on); if (yes) setText(el, on ? yes : no); }
// A line that's only there while it has something to say.
function showLine(id, text) { $(id).hidden = !text; setText($(id), text || ''); }

// A setting as it is now, not while it's being changed.
function setBox(id, on) { const el = $(id); if (document.activeElement !== el) el.checked = !!on; }
function fill(id, value) { const el = $(id); if (document.activeElement !== el) el.value = value; }

function toast(text) { const t = $('toast'); t.textContent = text; t.classList.add('show'); clearTimeout(t._h); t._h = setTimeout(() => t.classList.remove('show'), 4200); }
// An action (through the page's own api()): what came of it is said.
async function tell(path, body) { const r = await api('POST', path, body); toast(plain(r.message)); return r; }
// What this window remembers; one without storage remembers nothing.
function stored(key, where = 'localStorage') { try { return window[where].getItem(key); } catch (e) { return null; } }
function store(key, value, where = 'localStorage') { try { window[where].setItem(key, value); } catch (e) { } }

// ---- Window: the header is the title bar (drag, double-click to maximise) --------------------
(() => {
  const host = window.chrome?.webview;
  if (!host) return;
  $('winctl').hidden = false;
  $('winctl').innerHTML = `
    <button data-win="min" title="Minimise" aria-label="Minimise"><svg viewBox="0 0 12 12"><path d="M2 6.5h8"/></svg></button>
    <button data-win="max" title="Maximise" aria-label="Maximise"><svg viewBox="0 0 12 12" class="i-max"><rect x="2" y="2" width="8" height="8" rx="1"/></svg><svg viewBox="0 0 12 12" class="i-restore"><rect x="2" y="4" width="6" height="6" rx="1"/><path d="M4 4V2.5a.5.5 0 0 1 .5-.5H9.5a.5.5 0 0 1 .5.5V7.5a.5.5 0 0 1-.5.5H8"/></svg></button>
    <button data-win="close" class="x" title="Close" aria-label="Close"><svg viewBox="0 0 12 12"><path d="M2.5 2.5l7 7M9.5 2.5l-7 7"/></svg></button>`;
  document.querySelector('header').addEventListener('mousedown', e => {
    if (e.button !== 0 || e.target.closest('button,a,input,select,textarea,.alert')) return;
    e.preventDefault();
    host.postMessage('drag');
    ptrUp();                                    // Windows has the mouse now: the page isn't told when it's let go
  });
  listenIn('winctl', 'click', '[data-win]', b => host.postMessage(b.dataset.win));
  host.addEventListener('message', e => {
    if (typeof e.data === 'string' && e.data.startsWith('maximized:')) {
      const on = e.data === 'maximized:true';
      document.body.classList.toggle('maxed', on);
      document.querySelector('[data-win="max"]').title = on ? 'Restore' : 'Maximise';
    }
  });
})();
