// Lyn Studio and Lyn Admin: the shared pages, the shape of every answer (tests/studio-api.shapes, from lyn-php's
// docs/studio-api.md), who may ask, what stays hidden.
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { ROOT, app, ask, check, done, open, rpc, run, same, serve } from './lib.mjs';
import { SHAPES, problems } from './shapes.mjs';

// The files that every Lyn port serves: copied from lyn-php, never edited here
const SHARED = {
  'studio.html': '1af507295f019ce5d2013dccbcea52c4df0565350ab44c1b7bfd67b395355c7c',
  'studio-graph.js': '7fa92d536a4584e9d39c6a51505d993c2cf44e47338fc7f1133c532c4e035125',
  'admin.html': 'f9b534977f4673dbffa9e72bfd425f4fba7b3fb0e84acf7d586c30bf368269ec',
  'admin-login.html': '5220f7b6c6574481085bf999c6433bf12d7172de22af5c00d9eecd8f4c4ddc14',
  'admin-forbidden.html': '0bed1b8ecdfe8ff33415ce8d042afc007ca486075eadeed1a5bd02b8ab32e16a',
};
for (const [file, want] of Object.entries(SHARED))
  same(createHash('sha256').update(fs.readFileSync(path.join(ROOT, 'server/Studio/Resources/ui', file))).digest('hex'), want, `${file} is the shared file, byte for byte`);

const dir = app('studio', {
  '.env': 'APP_KEY=0123456789abcdef0123456789abcdef\nPAYMENT_SECRET=sk_live_abcdefghijklmnop\nSHORT_TOKEN=abc\nAPP_COLOUR=blue\nDB_URL=postgres://ann:geheim@db/x\n',
  'app/AppSetup.fs': `module AppSetup

open Lyn

let configure (app: LynApp) =
    Setup.sessions app
    let run (sql: string) = Db.run sql |> ignore
    run "CREATE TABLE IF NOT EXISTS users (id INTEGER PRIMARY KEY, name TEXT, email TEXT, role TEXT, password TEXT)"
    run "CREATE TABLE IF NOT EXISTS teas (id INTEGER PRIMARY KEY, name TEXT NOT NULL, price REAL, stock INTEGER NOT NULL)"
    if (Db.rows "SELECT id FROM users").IsEmpty then
        run "INSERT INTO users VALUES (1, 'Ada', 'ada@example.com', 'admin', 'hash-of-ada'), (2, 'Ben', 'ben@example.com', 'member', 'hash-of-ben')"
        run "INSERT INTO teas VALUES (1, 'Assam', 3.9, 10), (2, 'Sencha', 4.5, 8)"
    Auth.gate "admin" (fun user -> user.text "role" = "admin")
    Permissions.define "teas.view" "See teas" "Teas"
    Setup.service "billing" "https://billing.example.com" "secret-of-billing"
    Queue.define "letter" 3 (fun payload job ->
        job.Progress(40, "Writing")
        "sent to " + payload.text "reader")
    Queue.define "broken" 1 (fun _ _ -> failwith "No ink in the printer")
    Schedule.cron "clean-up" "*/5 * * * *" (fun () -> run "UPDATE teas SET stock = stock + 1")
    Schedule.cron "never" "every now and then" ignore
    Schedule.cron "breaks" "0 3 * * *" (fun () -> failwith "no broom")
`,
  'ui/pages/layout.lynfs': 'let Layout (children: LynNode) = <main>{children}</main>\n',
  'ui/pages/index.lynfs': `[<Rpc>]
[<Public>]
[<RateLimit(100, 60)>]
let orderTickets (quantity: int) (note: string option) : string = $"Ordered: {quantity}"

let Price (amount: int) = <b>{amount}</b>

[<Page "/">]
let Index () =
    let n = state 1
    let answer = state ""
    let basket = context "basket" ([]: string list)
    <section onClick={fun _ -> basket <- "x" :: basket}><Price amount={3} /><button onClick={fun _ -> answer <- orderTickets n (Some "x")}>{answer} {basket.Length}</button></section>
`,
  'ui/pages/staff.lynfs': '[<Page "/staff">]\n[<Auth "admin">]\nlet Staff () = <p>staff</p>\n',
  'ui/api/teas.lynfs': `[<Route "/api/teas/{id}">]
[<Permission "teas.view">]
let tea (id: int) = Db.first<Row> ("SELECT * FROM teas WHERE id = ?", id)

[<Route("/api/keep", "POST")>]
[<Public>]
let keep () =
    Cache.put "report" 600 "a slow result"
    Queue.dispatch "letter" {| reader = "Ben" |} |> ignore
    Queue.dispatch "broken" {| x = 1 |} |> ignore
    Live.send "orders" {| id = 7 |}
    Mail.sendText "ben@example.com" "Your tea" "It is on its way: open-sesame"
    {| ok = true |}

[<Route("/api/fail", "POST")>]
[<Public>]
let failing () : string =
    Db.rows ("SELECT name FROM users WHERE password = ?", "hush-hush") |> ignore
    failwith "It broke"

[<Admin(Group = "Shop", Type = AdminType.Table, Title = "Teas")>]
[<Auth "admin">]
[<Route "/api/admin/teas">]
let adminTeas (search: string option) =
    let wanted = defaultArg search ""
    {| items = Db.rows ("SELECT * FROM teas WHERE name LIKE ?", $"%%{wanted}%%") |}

[<Admin(Group = "Shop", Type = AdminType.Form, Title = "Restock")>]
[<AdminField("tea", Options = [| "1=Assam"; "2=Sencha" |])>]
[<Auth "admin">]
let restock (tea: int) (pieces: int option) =
    let pieces = defaultArg pieces 5
    if (Db.rows ("SELECT id FROM teas WHERE id = ?", tea)).IsEmpty then fail 404 "There is no such tea."
    Db.run ("UPDATE teas SET stock = stock + ? WHERE id = ?", pieces, tea) |> ignore
    {| added = pieces |}
`,
  'database/migrations/M20260101000000_add_origin.fs': `module M20260101000000_add_origin

open Lyn

let up () = Schema.addColumn "teas" "origin" "TEXT"
let down () = Schema.dropColumn "teas" "origin"
`,
}, { bootstrap: 'app/AppSetup.fs', database: 'database/app.sqlite', migrations: 'database/migrations' });
const s = await serve(dir, { env: { LYN_STUDIO_HOSTS: 'studio.test' } });
const API = '/_lyn/studio/api/', X = { 'X-Lyn-Studio': '1', 'Content-Type': 'application/json' };
const fits = (action, r) => { if (r.status === 200) same(problems(r.json, SHAPES[action.split('?')[0]] || [{ word: 'nothing' }]).slice(0, 6), [], `the shape of ${action}`); return r; };
const get = async (action, headers = {}, cookie = '') => fits(action, await ask(s, API + action, { headers: { ...X, ...headers }, cookie }));
const post = async (action, body = {}, cookie = '') => fits(action, await ask(s, API + action, { method: 'POST', headers: X, cookie, body: JSON.stringify(body) }));

// ---- The page, and who may ask
const ui = name => fs.readFileSync(path.join(ROOT, 'server/Studio/Resources/ui', name), 'utf8');
const page = await ask(s, '/_lyn/studio');
check(page.text === ui('studio.html').replace('__STUDIO_GRAPH_JS__', () => ui('studio-graph.js')), 'the page is the shared file with the graph script in its place');
same((await ask(s, '/_lyn/studio', { headers: { Host: 'studio.test:99' } })).status, 200, 'a host that LYN_STUDIO_HOSTS names');
for (const [what, headers] of Object.entries({ 'another host': { Host: 'evil.test' }, 'another site': { 'Sec-Fetch-Site': 'cross-site' }, 'the Origin of another site': { Origin: 'https://evil.test' }, 'a proxy': { 'X-Forwarded-For': '9.9.9.9' } }))
  same([(await ask(s, API + 'overview', { headers })).status, (await ask(s, '/_lyn/studio', { headers })).status], [403, 403], `${what} may not read`);
for (const a of ['impersonation/start', 'env/reveal', 'db/query', 'migrations/run', 'queue/work', 'cache/flush', 'profiler/clear', 'ui/add', 'ui/crud', 'ui/install', 'live/send', 'schedules/run', 'mail/clear']) {
  same((await ask(s, API + a, { headers: X })).status, 405, `${a} takes only a POST`);
  same((await ask(s, API + a, { method: 'POST', body: '{}', headers: { 'Content-Type': 'application/json' } })).status, 403, `${a} without X-Lyn-Studio`);
}

// ---- Overview, routes, graph
const o = (await get('overview')).json;
same([o.framework.name, o.framework.id, o.framework.lang, o.framework.fileExt, o.framework.runtime, o.dbDriver, o.dbConnected], ['Lyn F#', 'lyn-fsharp', 'fsharp', '.lynfs', '.NET', 'sqlite', true], 'the framework and the app');
check(/^11\.\d+\.\d+/.test(o.framework.runtimeVersion), 'the versions', o.framework.runtimeVersion);
same([o.pagesCount, o.endpointsCount, o.serverFunctionsCount, o.componentsCount], [2, 4, 1, 4], 'what the app has');
check(!/public LynNode|=&gt;|\bvar |LynStartup|C#|php/i.test(JSON.stringify(o.text)), 'no text of another language', JSON.stringify(o.text));
const wanted = [...new Set([...ui('studio.html').matchAll(/\bT\('(\w+)'/g)].map(m => m[1]))];
check(wanted.length > 5 && wanted.every(k => o.text[k] || /^(workflows|traces)/.test(k)), 'every text the page asks for', wanted.filter(k => !o.text[k]));
const env = Object.fromEntries(o.env.map(e => [e.key, e]));
same([env.PAYMENT_SECRET.masked, env.SHORT_TOKEN.masked, env.APP_COLOUR.value, JSON.stringify(o.env).includes('geheim')], [true, true, 'blue', false], 'secrets are hidden');
same((await post('env/reveal', { key: 'PAYMENT_SECRET' })).json, { key: 'PAYMENT_SECRET', value: 'sk_live_abcdefghijklmnop' }, 'and shown on demand');
const routes = (await get('routes')).json;
same(routes.pages.map(p => [p.path, p.component, p.layouts, p.attributes]).sort(), [['/', 'Index', ['Layout'], []], ['/staff', 'Staff', ['Layout'], ['[<Auth "admin">]']]], 'the pages and who guards them');
same(routes.serverFunctions.map(f => [f.function, f.line, f.callers, f.signature, f.params]), [['orderTickets', 4, ['ui/pages/index.lynfs'], 'orderTickets (quantity: int) (note: string option)',
  [{ name: 'quantity', type: 'int', optional: false }, { name: 'note', type: 'string option', optional: true }]]], 'the function that browser code calls');
const graph = (await get('graph')).json;
check(graph.components.find(c => c.name === 'Index')?.renders.some(r => r.component === 'Price' && r.props.includes('amount')), 'the graph: who renders what', graph.components);
same(graph.contexts.map(c => [c.key, c.kind, c.default, c.readers, c.writers]), [['basket', 'client', '[]', ['Index'], ['Index']]], 'and what they share');
same((await get('middlewares')).json.routes.find(r => r.target === '/staff')?.protected, true, 'who is protected');
same((await get('services')).json.services.map(x => [x.name, x.url]), [['billing', 'https://billing.example.com/_lyn/rpc']], 'services');
check(!(await get('services')).text.includes('secret-of'), 'without their secret');

// ---- Accounts, database, migrations
const im = await get('impersonation');
check(im.json.accounts.length === 2 && !im.text.includes('hash-of'), 'accounts, without their passwords', im.text);
const ben = await post('impersonation/start', { id: 2 });
same((await ask(s, '/staff', { cookie: ben.cookie })).status, 403, 'as a member');
const ada = await post('impersonation/start', { id: 1 });
same((await ask(s, '/staff', { cookie: ada.cookie })).status, 200, 'as an admin');
same((await post('impersonation/stop', {}, ada.cookie)).json.isImpersonating, false, 'and back');
await get('db/connections');
same((await get('db/tables')).json.tables.find(t => t.name === 'teas')?.rows, 2, 'the tables');
same((await get('db/rows?table=teas&perPage=1&page=2')).json.items.map(t => t.name), ['Sencha'], 'a page of rows');
same((await post('db/query', { sql: 'SELECT name FROM teas ORDER BY id' })).json.rows, [{ name: 'Assam' }, { name: 'Sencha' }], 'a SELECT');
same((await post('db/query', { sql: 'DELETE FROM teas' })).status, 403, 'nothing is written unless allowed');
if ((await get('migrations')).json.migrations[0].status === 'ran') await post('migrations/rollback');
same((await post('migrations/run')).json.migrations.map(m => m.status), ['ran'], 'a migration in F#');
same((await post('migrations/rollback')).json.migrations.map(m => m.status), ['pending'], 'and back');

// ---- Queue, cache, live, schedules, mail, profiler
await ask(s, '/api/keep', { method: 'POST', body: '{}', headers: { 'Content-Type': 'application/json' } });
await post('queue/work', { maxJobs: 5 });
const q = (await get('queue')).json;
same([q.failed.length, q.failed[0]?.name], [1, 'broken'], 'a job that failed');
same((await post('queue/forget', { all: true })).json?.stats?.failed, 0, 'and is forgotten');
check(!(await get('cache')).text.includes('a slow result'), 'the names in the cache, never the values');
same((await post('cache/flush')).json, { ok: true }, 'the cache is emptied');
check((await get('live')).json.events.some(e => e.channel === 'orders'), 'live events');
same((await post('live/send', { channel: 'orders', payload: '{"id": 8}' })).json?.ok, true, 'one from Studio');
const tasks = (await get('schedules')).json.tasks;
same(tasks.map(t => [t.name, !!t.problem]), [['clean-up', false], ['never', true], ['breaks', false]], 'what runs when, and what never does');
same((await post('schedules/run', { id: tasks[0].id })).json?.status, 'ran', 'Run now');
const broke = (await post('schedules/run', { id: tasks[2].id })).json;
same([broke?.status, broke?.error], ['failed', 'no broom'], 'one that fails says why');
const mails = (await get('mail')).json.messages;
same(mails.map(m => m.subject), ['Your tea'], 'the mail');
check((await get(`mail/message?id=${mails[0]?.id}`)).text.includes('open-sesame'), 'its text');
same((await post('mail/clear')).json, { ok: true }, 'and it is cleared');
await ask(s, '/api/fail', { method: 'POST', body: '{"password":"hush-hush"}', headers: { 'Content-Type': 'application/json' } });
const prof = await get('profiler');
check(prof.json.entries[0]?.status === 500 && prof.json.entries[0].queryCount === 1 && !prof.text.includes('hush-hush'), 'the profiler: what went wrong, without secrets', prof.text.slice(0, 900));
await get('diagnostics');

// ---- Admin
const A = '/_lyn/admin/api/', H = { 'X-Lyn-Admin': '1', 'Content-Type': 'application/json' };
const admin = (what, body, cookie = '') => ask(s, A + what, body === undefined ? { headers: H, cookie } : { method: 'POST', headers: H, body: JSON.stringify(body), cookie });
const boss = (await admin('dev-login', { id: 1 })).cookie;
const schema = (await admin('schema', undefined, boss)).json;
const panels = Object.fromEntries((schema.items || []).map(i => [i.title, i]));
same([panels.Teas?.type, panels.Restock?.type, panels.Restock?.params.map(p => [p.name, p.required])], ['table', 'form', [['tea', true], ['pieces', false]]], 'Admin: the panels');
same((await admin('invoke', { id: panels.Teas.id, args: { search: 'sen' } }, boss)).json?.result?.items?.map?.(t => t.name), ['Sencha'], 'Admin: a table with a search');
same((await admin('invoke', { id: panels.Restock.id, args: { tea: '2' } }, boss)).json?.result, { added: 5 }, 'Admin: a form');
same((await admin('invoke', { id: panels.Restock.id, args: { tea: '9' } }, boss)).status, 404, 'Admin: a refusal keeps its status');
same((await admin('invoke', { id: panels.Teas.id, args: {} }, ben.cookie)).status, 401, 'Admin: not for a member');
same((await rpc(s, 'restock', [1, 5])).status, 404, 'Admin: a panel without Rpc has no address for browsers');
const docs = (await admin('docs', undefined, boss)).json;
check(docs?.sections?.length > 5 && !/public Dict|new List|\.lyncs|C#|LynStartup/.test(JSON.stringify(docs)), 'Admin: its documentation', JSON.stringify(docs).slice(0, 200));
await s.stop();

// In production nobody gets Studio, and Admin only when the app opens it
const prod = await serve(dir, { env: { APP_ENV: 'production', APP_KEY: 'a-key-that-only-this-test-knows-' } });
for (const u of ['/_lyn/studio', '/_lyn/studio/api/overview', '/_lyn/admin', '/_lyn/admin/api/schema']) same((await ask(prod, u, { headers: { ...X, ...H } })).status, 404, `production: no ${u}`);
await prod.stop();

done('studio');
