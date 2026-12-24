// Behaviour tests for RemoteControl/index.html (Phase 4 tasks 16, 17, 19), run with: node remote-page.test.js
// The page script runs in a sandbox with a fake DOM and a fake fetch; no server, phone or network is used.
'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const html = fs.readFileSync(path.join(__dirname, '..', '..', 'RemoteControl', 'index.html'), 'utf8');
const scripts = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)].map(m => m[1]);
if (scripts.length !== 1) throw new Error('expected one inline script, found ' + scripts.length);

let failures = 0;
function check(name, ok, detail) {
  console.log((ok ? 'PASS  ' : 'FAIL  ') + name + (ok || detail === undefined ? '' : '  ' + JSON.stringify(detail)));
  if (!ok) failures++;
}
const tick = () => new Promise(r => setImmediate(r));
async function settle() { for (let i = 0; i < 20; i++) await tick(); }

function makeElement(id) {
  const classes = new Set();
  return {
    id, textContent: '', innerHTML: '', value: '50', style: {}, dataset: {}, attrs: {},
    classList: {
      add: c => classes.add(c), remove: c => classes.delete(c), contains: c => classes.has(c),
      toggle: (c, on) => { const v = on === undefined ? !classes.has(c) : !!on; v ? classes.add(c) : classes.delete(c); return v; }
    },
    setAttribute(k, v) { this.attrs[k] = v; }, getAttribute(k) { return this.attrs[k]; },
    addEventListener() { }, appendChild() { }, querySelector: () => makeElement('child'),
  };
}

function createPage() {
  const elements = {};
  const body = makeElement('body');
  const document = {
    body, visibilityState: 'visible',
    getElementById: id => (elements[id] ??= makeElement(id)),
    querySelectorAll: () => [], createElement: () => makeElement('new'), addEventListener() { },
  };
  // Every fetch is held until the test answers it, so ordering and overlap can be observed.
  const requests = [];
  const fetch = (url, opts = {}) => new Promise((resolve, reject) => {
    const req = { url, method: opts.method || 'GET', resolve, reject,
      answer(status, body) { resolve({ ok: status >= 200 && status < 300, status, json: async () => body }); },
      fail() { reject(new TypeError('Failed to fetch')); } };
    requests.push(req);
    if (opts.signal) opts.signal.addEventListener('abort', () => reject(Object.assign(new Error('aborted'), { name: 'AbortError' })));
  });
  const sandbox = {
    document, fetch, console: { log() { }, warn() { }, error() { } }, AbortController, Date, Math, Number, JSON, Promise,
    encodeURIComponent, String, Array, Object,
    setTimeout: (fn, ms) => { const t = setTimeout(fn, ms); t.unref(); return t; },
    clearTimeout, setInterval: () => 0, clearInterval: () => { },
  };
  vm.createContext(sandbox);
  vm.runInContext(scripts[0], sandbox);
  return { sandbox, document, elements, requests, run: code => vm.runInContext(code, sandbox) };
}

const pending = (reqs, part) => reqs.filter(r => r.url.includes(part) && !r.done);
function answer(req, status, body) { req.done = true; req.answer(status, body); }
function failReq(req) { req.done = true; req.fail(); }

(async () => {
  // Syntax: the script compiles.
  try { new vm.Script(scripts[0]); check('page script compiles', true); }
  catch (e) { check('page script compiles', false, e.message); }

  // ── Task 17: no overlapping polls; offline after 3 failures; recovery ─────────────────────────────
  {
    const p = createPage();
    await settle();
    p.run('pollStatus(); pollStatus(); pollStatus();');
    check('only one status request at a time', pending(p.requests, '/api/status').length === 1,
      pending(p.requests, '/api/status').length);

    for (let i = 0; i < 2; i++) { failReq(pending(p.requests, '/api/status')[0]); await settle(); p.run('pollStatus()'); }
    check('not offline after 2 failures', !p.document.body.classList.contains('offline'));
    failReq(pending(p.requests, '/api/status')[0]); await settle();
    check('offline banner after 3 failures', p.document.body.classList.contains('offline'));
    check('banner text says reconnecting', /Reconnecting/.test(p.elements['conn-banner'].textContent), p.elements['conn-banner'].textContent);

    p.run('pollStatus()');
    answer(pending(p.requests, '/api/status')[0], 200, { title: 'Idle', volume: 0.5, isBlanked: false, playlistVersion: 1 });
    await settle();
    check('back online after a good status', !p.document.body.classList.contains('offline'));
  }

  // ── Task 19: Blank button shows the blanked state ─────────────────────────────────────────────────
  {
    const p = createPage();
    await settle();
    answer(pending(p.requests, '/api/status')[0], 200, { title: 'Hymn.mp4', volume: 0.5, isBlanked: true, playlistVersion: 1 });
    await settle();
    const btn = p.elements['blank-btn'];
    check('blank button turns red when blanked', btn.classList.contains('active'));
    check('blank button says BLANKED', btn.textContent === 'BLANKED', btn.textContent);
    p.run("pollStatus()");
    answer(pending(p.requests, '/api/status')[0], 200, { title: 'Hymn.mp4', volume: 0.5, isBlanked: false, playlistVersion: 1 });
    await settle();
    check('blank button returns to BLANK after Play', btn.textContent === 'BLANK' && !btn.classList.contains('active'));
  }

  // ── Task 16: one volume request at a time, latest value wins, numbered ────────────────────────────
  {
    const p = createPage();
    await settle();
    answer(pending(p.requests, '/api/status')[0], 200, { title: 'Idle', volume: 0.5, isBlanked: false, playlistVersion: 1 });
    await settle();

    p.run('setVolumeAbsolute(0.8); setVolumeAbsolute(0.6); setVolumeAbsolute(0.3);'); // rapid sweep
    let vols = pending(p.requests, '/api/volume/');
    check('only one volume request in flight', vols.length === 1, vols.map(r => r.url));
    check('first request is the first value, numbered 1', /\/api\/volume\/0\.80\?c=.+&s=1$/.test(vols[0].url), vols[0].url);

    answer(vols[0], 200, { ok: true }); await settle();
    vols = pending(p.requests, '/api/volume/');
    check('next request skips straight to the latest value', vols.length === 1 && /\/0\.30\?.*&s=2$/.test(vols[0].url), vols.map(r => r.url));
    answer(vols[0], 200, { ok: true }); await settle();
    check('nothing else sent afterwards', pending(p.requests, '/api/volume/').length === 0);

    // A status update that does not know about the change yet must not move the slider back.
    p.run('pollStatus()');
    answer(pending(p.requests, '/api/status')[0], 200, { title: 'Idle', volume: 0.8, isBlanked: false, playlistVersion: 1 });
    await settle();
    check('stale status does not move the volume display back', p.elements['volume-display'].textContent === '30%',
      p.elements['volume-display'].textContent);

    // Quick mute then restore works from the operator's own values.
    p.run('document.getElementById("volume-mute-btn"); setVolumeAbsolute(0); setVolumeAbsolute(lastNonZeroVolume);');
    vols = pending(p.requests, '/api/volume/');
    answer(vols[0], 200, { ok: true }); await settle();
    vols = pending(p.requests, '/api/volume/');
    check('mute then restore ends at the restored value', vols.length === 1 && /\/0\.30\?/.test(vols[0].url), vols.map(r => r.url));
    answer(vols[0], 200, { ok: true }); await settle();
  }

  // ── Task 15: failure message from the computer is shown on the phone ─────────────────────────────
  {
    const p = createPage();
    await settle();
    p.run("post('/api/play/3?v=1')");
    answer(pending(p.requests, '/api/play/3')[0], 422, { ok: false, reason: 'file-missing', message: "'prelude.mp4' is missing or its drive is disconnected." });
    await settle();
    const toast = p.elements['toast'];
    check('phone shows the reason a play failed', /prelude\.mp4/.test(toast.textContent), toast.textContent);
    check('failure toast is styled as an error', toast.classList.contains('error'));
  }

  console.log(failures ? failures + ' check(s) failed' : 'All remote page checks passed');
  process.exit(failures ? 1 : 0);
})().catch(e => { console.error(e); process.exit(1); });
