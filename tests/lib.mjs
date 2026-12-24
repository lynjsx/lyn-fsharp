// What the tests in this folder share: an app in build/tmp, a server on a free port, requests, and a page in jsdom.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
export const LYNFS = process.env.LYNFS || path.join(ROOT, 'bin/lynfs');
export const sleep = ms => new Promise(r => setTimeout(r, ms));

/** What the tests write; every test file has a folder of its own there, so that two can run at once */
export const TMP = path.join(ROOT, 'build/tmp', path.basename(process.argv[1] || 'repl', '.mjs'));
fs.mkdirSync(TMP, { recursive: true });

export function freePort() {
  return new Promise((done, fail) => {
    const s = net.createServer();
    s.on('error', fail);
    s.listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => done(port)); });
  });
}

/** Writes an app into build/tmp/<test>/<name>: { 'ui/pages/index.lynfs': '...' } */
export function app(name, files, config = {}) {
  const dir = path.join(TMP, name);
  fs.rmSync(dir, { recursive: true, force: true });
  for (const [file, text] of Object.entries({ 'lyn.json': JSON.stringify({ name, ...config }), ...files })) {
    fs.mkdirSync(path.dirname(path.join(dir, file)), { recursive: true });
    fs.writeFileSync(path.join(dir, file), text);
  }
  return dir;
}

/** A copy of an example with an empty database */
export function example(name) {
  const dir = path.join(TMP, `demo-${name}`);
  fs.rmSync(dir, { recursive: true, force: true });
  fs.cpSync(path.join(ROOT, 'examples', name), dir, { recursive: true, filter: f => !/\/(storage|dist|\.lyn-cache|[^/]*\.sqlite[^/]*)$/.test(f) });
  return dir;
}

// A test that stops half-way leaves no server behind
const running = new Set();
process.on('exit', () => running.forEach(p => p.kill('SIGKILL')));
for (const sig of ['SIGINT', 'SIGTERM', 'SIGHUP']) process.on(sig, () => process.exit(1));

/** For a suite that goes on after a test that threw: its server would keep the suite from ending */
export const stopAll = () => running.forEach(p => p.kill('SIGKILL'));

const clean = env => {
  const e = { ...process.env, ...env };
  if (!env || !('APP_ENV' in env)) for (const k of ['APP_ENV', 'APP_KEY', 'APP_DEBUG', 'DATABASE_PATH']) if (!env || !(k in env)) delete e[k];
  return e;
};

export function run(args, options = {}) {
  return new Promise(done => {
    const p = spawn(options.bin || LYNFS, args, { cwd: options.cwd || ROOT, env: clean(options.env), stdio: ['ignore', 'pipe', 'pipe'] });
    running.add(p);
    let out = '';
    const late = setTimeout(() => { out += '\n(stopped: too slow)'; p.kill('SIGKILL'); }, options.timeout || 180000);
    // (a command that goes on until it is told to end)
    const look = options.stopWhen && setInterval(() => { if (options.stopWhen()) p.kill('SIGTERM'); }, 200);
    p.stdout.on('data', d => { out += d; });
    p.stderr.on('data', d => { out += d; });
    p.on('error', e => { out += e.message; });
    p.on('close', code => { clearTimeout(late); clearInterval(look); running.delete(p); done({ code, out }); });
  });
}

export async function serve(dir, options = {}) {
  const port = await freePort();
  const args = options.bin ? ['--port', String(port), ...(options.args || [])] : [options.command || 'serve', dir, '--port', String(port), ...(options.args || [])];
  const p = spawn(options.bin || LYNFS, args, { cwd: options.cwd || ROOT, env: clean(options.env) });
  running.add(p);
  const s = { port, dir, base: `http://127.0.0.1:${port}`, log: '', process: p, ended: null };
  p.stdout.on('data', d => { s.log += d; });
  p.stderr.on('data', d => { s.log += d; });
  const closed = new Promise(r => p.on('close', (code, sig) => { s.ended = code ?? sig; running.delete(p); r(); }));
  /** What the server writes arrives after its answer, a moment later on a busy computer */
  s.logged = async text => { for (let i = 0; i < 250 && !s.log.includes(text); i++) await sleep(20); return s.log.includes(text); };
  s.stop = async () => {
    if (s.ended === null) p.kill('SIGTERM');
    const late = setTimeout(() => p.kill('SIGKILL'), 5000);
    await closed;
    clearTimeout(late);
  };
  for (const since = Date.now(); Date.now() - since < 180000;) {
    if (s.ended !== null) throw new Error(`the server of ${dir} ended with ${s.ended}:\n${s.log}`);
    try { await ask(s, '/_lyn/health', { from: options.from }); return s; } catch { /* not yet */ }
    await sleep(50);
  }
  await s.stop();
  throw new Error(`the server of ${dir} doesn't answer:\n${s.log}`);
}

/** A request with any header, also Host, which fetch() doesn't let through */
export function ask(s, url, { method = 'GET', headers = {}, body, cookie = '', from = '127.0.0.1' } = {}) {
  return new Promise((done, fail) => {
    if (body !== undefined && !Object.keys(headers).some(k => /^(content-length|transfer-encoding)$/i.test(k))) headers = { ...headers, 'Content-Length': Buffer.byteLength(body) };
    if (cookie) headers = { ...headers, Cookie: cookie };
    const r = http.request({ host: from, port: s.port, path: url, method, headers, agent: false, timeout: 30000 }, res => {
      if (/event-stream/.test(res.headers['content-type'])) { done({ status: res.statusCode, headers: res.headers, text: '', cookie: '' }); r.destroy(); return; } // it wouldn't end
      const parts = [];
      res.on('data', d => parts.push(d));
      res.on('error', fail);
      res.on('end', () => {
        const text = Buffer.concat(parts).toString();
        let json; try { json = JSON.parse(text); } catch { /* not JSON */ }
        done({ status: res.statusCode, headers: res.headers, text, json, cookie: (res.headers['set-cookie'] || []).map(c => c.split(';')[0]).join('; ') });
      });
    });
    r.on('error', fail);
    r.on('timeout', () => r.destroy(new Error('no answer within 30 s')));
    r.end(body);
  });
}

/** Bytes as they are; what comes back until the server closes, or after ms */
export function raw(s, bytes, ms = 5000) {
  return new Promise(done => {
    const parts = [];
    const c = net.connect(s.port, '127.0.0.1', () => c.write(bytes));
    const end = closed => { clearTimeout(late); c.destroy(); done({ closed, text: Buffer.concat(parts).toString('latin1') }); };
    const late = setTimeout(() => end(false), ms);
    c.on('data', d => parts.push(d));
    c.on('error', () => end(true));
    c.on('close', () => end(true));
  });
}

export const rpc = (s, fn, args = [], { cookie = '', headers = {} } = {}) => ask(s, '/_lyn/rpc', {
  method: 'POST', body: JSON.stringify({ fn, args }), cookie, headers: { 'Content-Type': 'application/json', 'X-Lyn-Rpc': '1', ...headers },
});

/** Opens a page of the server in jsdom, which has no layout but a browser's rules for HTML, events and scripts */
export async function open(s, url, { jar = {}, wait = true } = {}) {
  const { JSDOM, VirtualConsole } = await import('jsdom');
  const errors = [], calls = [], open = new Set();
  let busy = 0;
  const cookies = () => Object.entries(jar).map(([k, v]) => `${k}=${v}`).join('; ');
  const keep = res => { for (const c of res.headers['set-cookie'] || []) { const [k, ...v] = c.split(';')[0].split('='); jar[k] = v.join('='); } };
  const get = async (u, options = {}) => { const r = await ask(s, u, { ...options, cookie: cookies() }); keep(r); return r; };
  const res = await get(url);
  const say = new VirtualConsole();
  say.on('jsdomError', e => { if (!/Not implemented/.test(e.message)) errors.push(String(e.detail?.stack || e.detail || e)); });
  say.on('error', (...a) => errors.push(a.map(x => x?.stack || String(x)).join(' ')));
  // jsdom loads no scripts by their address: they stand in the page, at the same places
  let html = res.text;
  for (const [tag, src] of html.matchAll(/<script[^>]* src="(\/[^"]*)"[^>]*><\/script>/g)) {
    const r = await get(src);
    if (r.status !== 200) errors.push(`${src}: ${r.status}`);
    html = html.replace(tag, () => `<script data-at="${src}">${r.text.replace(/<\/script/gi, '<\\/script')}</script>`);
  }
  const { window } = new JSDOM(html, {
    url: s.base + url, runScripts: 'dangerously', pretendToBeVisual: true, virtualConsole: say,
    beforeParse(w) {
      w.TextEncoder = TextEncoder; w.TextDecoder = TextDecoder;
      w.matchMedia = () => ({ matches: false, addEventListener() {}, removeEventListener() {} });
      w.scrollTo = () => {};
      w.structuredClone = structuredClone;
      w.EventSource = class { constructor() { this.listeners = {}; } addEventListener() {} close() {} };
      w.fetch = async (u, options = {}) => {
        busy++;
        try {
          const to = new URL(String(u), s.base + url);
          const headers = Object.fromEntries(options.headers instanceof w.Headers ? options.headers : Object.entries(options.headers || {}));
          const seen = { url: to.pathname + to.search, method: options.method || 'GET', body: options.body };
          calls.push(seen);
          const r = await get(to.pathname + to.search, { method: options.method || 'GET', headers: { Origin: s.base, ...headers }, body: options.body });
          seen.status = r.status;
          return { status: r.status, ok: r.status >= 200 && r.status < 300, redirected: false, url: to.href, headers: { get: k => r.headers[k.toLowerCase()] ?? null }, text: async () => r.text, json: async () => JSON.parse(r.text) };
        } finally { busy--; }
      };
      w.addEventListener('unhandledrejection', e => errors.push(String(e.reason?.stack || e.reason)));
    },
  });
  // (they have run; nav.js looks for what the page has already by its address)
  window.document.querySelectorAll('script[data-at]').forEach(e => { e.setAttribute('src', e.getAttribute('data-at')); e.removeAttribute('data-at'); });
  const failed = e => errors.push(String(e?.stack || e));
  process.setMaxListeners(0);
  process.on('unhandledRejection', failed);
  const document = window.document;
  const p = {
    window, document, errors, calls, jar, status: res.status, html: res.text, headers: res.headers,
    find: q => document.querySelector(q),
    all: q => [...document.querySelectorAll(q)],
    text: q => { const e = document.querySelector(q); if (!e) throw new Error(`not on the page: ${q}`); return e.textContent; },
    async idle(ms = 0) { if (ms) await sleep(ms); for (let quiet = 0; quiet < 4; quiet = busy ? 0 : quiet + 1) await sleep(1); },
    async click(q) { const e = typeof q === 'string' ? document.querySelector(q) : q; if (!e) throw new Error(`not on the page: ${q}`); e.click(); await p.idle(); },
    async type(q, value) {
      const e = typeof q === 'string' ? document.querySelector(q) : q;
      if (!e) throw new Error(`not on the page: ${q}`);
      e.value = value;
      e.dispatchEvent(new window.Event('input', { bubbles: true }));
      e.dispatchEvent(new window.Event('change', { bubbles: true }));
      await p.idle();
    },
    async submit(q) { (typeof q === 'string' ? document.querySelector(q) : q).dispatchEvent(new window.Event('submit', { bubbles: true, cancelable: true })); await p.idle(); },
    async until(f, what) { for (const since = Date.now(); Date.now() - since < 10000;) { if (f()) return; await sleep(5); } throw new Error(`never came true: ${what || f}`); },
    /** Markup without the marks by which the browser finds its places, and with what is in the fields */
    bare(e) {
      const c = e.cloneNode(true);
      const live = [...e.querySelectorAll('input, option, textarea')];
      [...c.querySelectorAll('input, option, textarea')].forEach((x, i) => {
        if (x.localName === 'textarea') { x.textContent = live[i].value; return; }
        const on = x.localName === 'option' ? 'selected' : 'checked';
        if (x.localName === 'option' || /^(checkbox|radio)$/.test(x.type)) x.toggleAttribute(on, live[i][on]);
        else { x.removeAttribute('value'); if (live[i].value !== '') x.setAttribute('value', live[i].value); }
      });
      c.querySelectorAll('script, template').forEach(x => x.remove());
      return c.innerHTML.replace(/<!--.*?-->/gs, '').replace(/ data-(pe|lyn-k)[a-z-]*(="[^"]*")?/g, '');
    },
    close() { process.off('unhandledRejection', failed); window.close(); },
  };
  if (wait) await p.idle();
  return p;
}

let passed = 0;
const failures = [];
export function check(ok, what, detail = '') {
  if (ok) { passed++; return true; }
  failures.push(what);
  console.log(`  FAIL ${what}${detail === '' ? '' : `\n       ${typeof detail === 'string' ? detail : JSON.stringify(detail)}`}`);
  return false;
}
export const same = (got, want, what) => check(JSON.stringify(got) === JSON.stringify(want), what, `got  ${JSON.stringify(got)}\n       want ${JSON.stringify(want)}`);
export function done(title) {
  console.log(`${title}: ${passed} passed, ${failures.length} failed`);
  process.exitCode = failures.length ? 1 : 0;
}
