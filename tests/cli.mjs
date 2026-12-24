// The lynfs command: new apps of every kind, check, dev with changes and errors, make:*, build, migrations, the queue and the schedule.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { app, serve, open, rpc, ask, run, check, same, done, sleep, TMP, ROOT, LYNFS } from './lib.mjs';

const text = f => fs.readFileSync(f, 'utf8');
const until = async (f, ms = 60000) => { for (const t = Date.now(); Date.now() - t < ms;) { if (await f()) return true; await sleep(60); } return false; };
const sqlite = async (db, sql) => (await run([db, sql], { bin: 'sqlite3' })).out;
const key = 'k3y-'.repeat(4) + 'fjw93hf8wh3fg8ow4hf8w';

// ---- Options ----
for (const [args, says] of [[['nonsense'], /nonsense/], [['serve', '--prot=1'], /--prot/], [['serve', '--port=99999', TMP], /port/i], [['serve', '--port=x', TMP], /port/i], [['new'], /Usage: lynfs new/],
  [['check', path.join(TMP, 'nowhere')], /nowhere/], [['make:thing', 'x'], /make:page/], [['new', path.join(TMP, 'x'), '--ext=java'], /lynfs.*lfs/], [['new', path.join(TMP, 'x'), '--big'], /--big/], [['build', '--fast'], /--fast/]]) {
  const r = await run(args);
  check(r.code !== 0 && says.test(r.out), `lynfs ${args.join(' ')}`.replaceAll(TMP, '...'), r.out.slice(0, 300));
}
check(/^lyn-fsharp 0\.1\.0 \(\.NET 11/.test((await run(['version'])).out), 'lynfs version');
const help = await run([]);
check(/new <dir>/.test(help.out) && !/C#|Roslyn/.test(help.out), 'without a command: help', help.out);

// ---- However lynfs is started, it finds itself: by its name through PATH, and through links ----
const outside = fs.mkdtempSync(path.join(os.tmpdir(), 'lynfs path-'));
fs.symlinkSync(LYNFS, path.join(outside, 'whole'));
fs.symlinkSync('whole', path.join(outside, 'lynfs'));
for (const [how, bin, PATH] of [['its name', 'lynfs', path.dirname(LYNFS)], ['its name, where PATH has a link', 'lynfs', outside], ['a link to a link', path.join(outside, 'lynfs'), '']]) {
  const r = await run(['version'], { bin, cwd: outside, env: { PATH: `${PATH}:${process.env.PATH}` } });
  check(r.code === 0 && /lyn-fsharp/.test(r.out), `lynfs started by ${how}`, r.out);
}
fs.rmSync(outside, { recursive: true, force: true });

// ---- lynfs new ----
const fresh = name => { const d = path.join(TMP, name); fs.rmSync(d, { recursive: true, force: true }); return d; };
const keys = new Set();
for (const preset of ['default', 'minimal', 'api', 'saas']) {
  const dir = fresh(`new-${preset}`);
  const made = await run(['new', dir, ...(preset === 'default' ? [] : [`--${preset}`]), ...(preset === 'saas' ? ['--ext=lfs'] : [])]);
  check(made.code === 0, `lynfs new --${preset}`, made.out);
  keys.add(/APP_KEY=(\w{64})/.exec(text(path.join(dir, '.env')))?.[1]);
  check(/^\/?\.env$/m.test(text(path.join(dir, '.gitignore'))), `git leaves .env out (${preset})`);
  const all = fs.readdirSync(dir, { recursive: true }).map(String).filter(f => fs.statSync(path.join(dir, f)).isFile());
  check(!all.some(f => /\.cs$/.test(f) || (!f.endsWith('.dll') && /C#|LynStartup/.test(text(path.join(dir, f))))), `nothing of it is C# (${preset})`, all.join(' '));
  const c = await run(['check', dir]);
  check(c.code === 0 && /compiled cleanly/.test(c.out), `lynfs check (${preset})`, c.out);
}
check(keys.size === 4 && !keys.has(undefined), 'every new app has a key of its own');
const sources = fs.readdirSync(path.join(TMP, 'new-saas/ui'), { recursive: true }).map(String).filter(f => /\.\w+$/.test(f));
check(sources.length > 4 && sources.every(f => f.endsWith('.lfs')), '--ext=lfs is for every file', sources.join(' '));
const again = await run(['new', path.join(TMP, 'new-default')]);
check(again.code !== 0 && /not empty/.test(again.out), 'a folder with files in it is left alone', again.out);
{
  const s = await serve(path.join(TMP, 'new-default'));
  const p = await open(s, '/');
  await p.type('input', 'Ada');
  await p.click(p.all('button').find(b => b.textContent === 'Greet'));
  await p.until(() => /Hello from F#, Ada!/.test(p.text('main')), 'the server function answers');
  const more = p.all('button').find(b => b.textContent === '+1');
  await p.click(more); await p.click(more);
  same([p.text('strong'), p.errors], ['2', []], 'the first page of a new app');
  p.close();
  const no = await ask(s, '/nothing');
  check(no.status === 404 && /Nothing here/.test(no.text), 'its page for what isn\'t there');
  await s.stop();
}

// A page over a table: search, sort, make, change, delete
{
  const dir = path.join(TMP, 'new-saas');
  same((await run(['migrate', dir])).code, 0, 'lynfs migrate (saas)');
  const s = await serve(dir);
  const p = await open(s, '/projects');
  const names = () => p.all('tbody tr').map(r => r.children[1]?.textContent ?? r.textContent);
  same(names(), ['No Projects found.'], 'an empty table');
  const add = async (name, plan) => {
    await p.click('.new');
    await p.type('[name=name]', name);
    await p.type('[name=plan]', plan);
    await p.submit('main form');
    await p.until(() => !p.find('main form'), 'saved');
  };
  await add('Beta', 'pro'); await add('Alpha <b>', ''); await add('Gamma', 'free');
  same(names(), ['Gamma', 'Alpha <b>', 'Beta'], 'the newest first');
  await p.click(p.all('th')[1]);
  await p.until(() => names()[0] === 'Alpha <b>', 'sorted by name');
  await p.type('[type=search]', 'eta');
  await p.until(() => names().length === 1, 'a search');
  await p.click(p.all('tbody button')[0]);
  await p.type('[name=name]', '');
  await p.submit('main form');
  await p.until(() => /name.*required/i.test(p.text('[role=alert]')), 'what is missing');
  await p.type('[name=name]', 'Better');
  await p.submit('main form');
  await p.until(() => !p.find('main form'), 'changed');
  await p.type('[type=search]', '');
  await p.until(() => names().length === 3, 'all of them');
  same(names(), ['Alpha <b>', 'Better', 'Gamma'], 'the new name');
  await p.click(p.all('tbody tr')[0].querySelectorAll('button')[1]);
  await p.until(() => names().length === 2, 'deleted');
  same(p.errors, [], 'the generated page has no errors');
  p.close();
  same(await sqlite(path.join(dir, 'database/app.sqlite'), 'select name, plan from projects order by id'), 'Better|pro\nGamma|free\n', 'and the table has it');
  same((await rpc(s, 'updateProject', [99, { name: 'x', plan: '' }])).status, 404, 'a row that is gone');
  await s.stop();
}
{
  const dir = path.join(TMP, 'new-api');
  await run(['migrate', dir]);
  const s = await serve(dir);
  const post = body => ask(s, '/api/items', { method: 'POST', body, headers: { 'Content-Type': 'application/json' } });
  same((await ask(s, '/api/ping')).json, { ok: true, runtime: 'lyn-fsharp' }, 'the API app');
  same((await post('{"name":" Tea "}')).json, { id: 1, name: 'Tea' }, 'something new');
  same((await post('{"name":')).status, 400, 'JSON that isn\'t');
  same((await post('{"name":" "}')).status, 422, 'a name that is missing');
  same((await ask(s, '/api/items')).json, { items: [{ id: 1, name: 'Tea' }] }, 'it is in the list');
  same((await ask(s, '/api/items', { method: 'PUT' })).status, 405, 'and only its methods');
  await s.stop();
}

// ---- lynfs dev: a change, an error, an end to it ----
{
  const view = t => `[<Page "/">]\nlet Index () = <h1>${t}</h1>\n`;
  const dir = app('dev', { 'ui/pages/index.lynfs': view('First') });
  const file = path.join(dir, 'ui/pages/index.lynfs');
  const s = await serve(dir, { command: 'dev' });
  const get = async (u = '/') => { try { return await ask(s, u); } catch { return { status: 0, text: '' }; } };
  check((await get()).text.includes('First'), 'lynfs dev', (await get()).text.slice(0, 200));
  let since = Date.now();
  fs.writeFileSync(file, view('Second'));
  check(await until(async () => (await get()).text.includes('Second')), 'a change is there without a restart', s.log.slice(-600));
  const ms = Date.now() - since;
  check(ms < 10000, 'soon', `${ms} ms`);
  console.log(`  (a change was on the page after ${ms} ms)`);
  fs.writeFileSync(file, view('{nobody}'));
  check(await until(async () => /index\.lynfs/.test((await get()).text) && /nobody/.test((await get()).text)), 'an error is on the page, with its place', (await get()).text.slice(0, 400));
  const far = await ask(s, '/', { headers: { 'X-Forwarded-For': '203.0.113.9' } });
  check(!/nobody/.test(far.text), 'but not for somebody behind a proxy', far.text.slice(0, 300));
  fs.writeFileSync(file, view('Third'));
  check(await until(async () => (await get()).text.includes('Third')), 'and gone once it is put right', s.log.slice(-600));
  fs.writeFileSync(path.join(dir, 'ui/pages/other.lfs'), 'let Other () = <h1>Other</h1>\n');
  check(await until(async () => (await get('/other')).text.includes('Other')), 'a new page is found', s.log.slice(-600));
  fs.writeFileSync(path.join(dir, 'ui/pages/other.lynfs'), 'let Other () = <h1>Other</h1>\n');
  check(await until(async () => /other\.l(yn)?fs/.test((await get('/other')).text) && (await get('/other')).status === 500), 'other.lynfs beside other.lfs is an error that names them', (await get('/other')).text.slice(0, 300));
  await s.stop();
}

// ---- migrations, the queue, the schedule; lynfs build: the folder works by itself, somewhere else, in production ----
const site = app('build', {
  'app/AppSetup.fs': `module AppSetup

let configure (app: LynApp) =
    Setup.sessions app
    Queue.define "greet" 3 (fun payload job -> Db.insertRow ("notes", {| text = "job " + payload.text "who" |}))
    Schedule.everyMinute "minutely" (fun () -> Db.run "INSERT INTO notes (text) VALUES ('scheduled')" |> ignore)
`,
  'database/migrations/M20260101_notes.fs': `module M20260101_notes

let up () = Schema.create "notes" (fun t -> t.Id().String("text"))
let down () = Schema.drop "notes"
`,
  'public/hello.txt': 'hello',
  'public/.hidden': 'hidden',
  'ui/pages/index.lynfs': `// a remark nobody should read
let private secretOfTheSource () = 6 * 7

[<Rpc>]
[<Public>]
let askFor (who: string) : string = Queue.dispatch "greet" {| who = who |}

[<Rpc>]
[<Public>]
let never () : string = "x"

[<Rpc>]
[<Public>]
let breaks () : string = failwith "inside"

let Asks () =
    let x = state ""
    <p onClick={fun _ -> x <- askFor "Ada" + breaks ()}>{x}</p>

[<Page "/">]
let Index () =
    let n = state 0
    <main><b>{n}</b><button onClick={fun _ -> n <- n + 1}>+</button><i>{secretOfTheSource ()}</i></main>
`,
}, { bootstrap: 'app/AppSetup.fs', database: 'database/app.sqlite', migrations: 'database/migrations' });
const db = path.join(site, 'database/app.sqlite');
{
  let r = await run(['migrate:status', site]);
  check(/pending\] M20260101_notes/.test(r.out) && r.code === 0, 'lynfs migrate:status', r.out);
  r = await run(['migrate', site]);
  check(r.code === 0 && /Migrated: M20260101/.test(r.out), 'lynfs migrate', r.out);
  check(/notes/.test(await sqlite(db, '.tables')), 'the table is there');
  r = await run(['migrate:rollback', site]);
  check(r.code === 0 && !/notes/.test(await sqlite(db, '.tables')), 'lynfs migrate:rollback', r.out);
  await run(['migrate', site]);
  const s = await serve(site);
  same((await rpc(s, 'askFor', ['Ada'])).json?.ok, true, 'a job for later');
  same((await rpc(s, 'never')).status, 404, 'what no page calls has no address');
  await s.stop();
  r = await run(['queue:work', site, '--once']);
  check(/job Ada/.test(await sqlite(db, 'select text from notes')), 'lynfs queue:work --once', r.out);
  r = await run(['schedule:list', site]);
  check(/\* \* \* \* \* +minutely/.test(r.out), 'lynfs schedule:list', r.out);
  r = await run(['schedule:run', site]);
  check(/scheduled/.test(await sqlite(db, 'select text from notes')), 'lynfs schedule:run', r.out);
  const list = JSON.parse((await run(['list', site, '--json'])).out);
  same([list.pages.map(p => p.pattern), list.rpcs.sort(), list.components.sort()], [['/'], ['askFor', 'breaks'], ['Asks', 'Index']], 'lynfs list --json');
  for (const flag of [[], ['--js']]) {
    r = await run(['compile', path.join(site, 'ui/pages/index.lynfs'), ...flag]);
    check(r.code === 0 && (flag.length ? /__lyn\.register\("Index"/ : /LynMarkup/).test(r.out), `lynfs compile ${flag}`, r.out.slice(0, 300));
  }
}
{
  const r = await run(['build', site]);
  check(r.code === 0, 'lynfs build', r.out);
  check((await run(['build', site])).code === 0, 'and once more');
  const out = fs.mkdtempSync(path.join(TMP, 'moved '));
  fs.cpSync(path.join(site, 'build'), out, { recursive: true });
  same(fs.readdirSync(out).sort(), ['app.dll', 'app.json', 'lyn.json', 'public', 'server', 'start'], 'the folder has the app and the server');
  const all = fs.readdirSync(out, { recursive: true }).map(String);
  check(!all.some(n => /\.(lynfs|lfs|fs|sqlite)$|Compiler\.Service|\.env/.test(n)), 'no source, no compiler, no database, no .env', all.join(' '));
  const inside = ['app.dll', 'app.json'].map(n => fs.readFileSync(path.join(out, n))).map(b => b.toString('latin1') + b.toString('utf16le')).join('\n');
  check(!inside.includes(ROOT) && !inside.includes(os.homedir()) && !inside.includes('nobody should read'), 'it names no folder of this computer and has no remark of the source');
  const start = path.join(out, 'start');
  const none = await run(['nonsense'], { bin: start, cwd: '/' , env: { APP_KEY: key }, stopWhen: null, timeout: 5000 });
  check(none.code !== 0, 'something that isn\'t an option', none.out);
  const m = await run([path.join(out, 'server/lynfs.dll'), 'migrate', out], { bin: 'dotnet', cwd: '/', env: { APP_KEY: key } });
  check(m.code === 0 && /Migrated: M20260101/.test(m.out), 'the built program does its migrations', m.out);
  const s = await serve(out, { bin: start, cwd: '/', env: { APP_KEY: key } });
  const p = await open(s, '/');
  await p.click('button');
  same([p.status, p.text('b'), p.text('i'), p.errors], [200, '1', '42', []], 'and serves its page, from any folder');
  check(!/hmr/.test(p.html), 'without the tools of development');
  p.close();
  same((await rpc(s, 'askFor', ['Bo'])).json?.ok, true, 'its functions too');
  const broken = await rpc(s, 'breaks');
  check(broken.status === 500 && !/inside/.test(broken.text) && await s.logged('ui/pages/index.lynfs:14'), 'an error of its own is in the log, with its place', s.log.slice(-900));
  same((await ask(s, '/hello.txt')).text, 'hello', 'and its files');
  for (const u of ['/.hidden', '/lyn.json', '/app.dll', '/app.json', '/database/app.sqlite', '/../lyn.json', '/%2e%2e/lyn.json', '/_lyn/studio', '/_lyn/studio/api/overview', '/_lyn/hmr']) {
    const { status } = await ask(s, u);
    check([400, 403, 404].includes(status), `${u} isn't there in production`, String(status));
  }
  await s.stop();
  const own = await run(['build', site, `--out=${site}`]);
  check(own.code !== 0 && fs.existsSync(path.join(site, 'lyn.json')), 'lynfs build doesn\'t write over the app itself', own.out);
  check((await run(['build', site, `--out=${path.join(TMP, 'new-api')}`])).code !== 0, 'nor over something else');
}

// ---- make:*, and the components to copy ----
{
  const dir = app('make', { 'ui/pages/index.lynfs': '[<Page "/">]\nlet Index () = <p>x</p>\n' }, { migrations: 'database/migrations', database: 'database/app.sqlite' });
  for (const [kind, name, ...more] of [['migration', 'create_notes'], ['migration', 'add_done_to_notes'], ['migration', 'tidy'], ['page', 'users/[id]'], ['page', 'blog/[...slug]'], ['page', 'about'], ['component', 'Card'], ['job', 'SendReport'],
    ['model', 'Task', '--fields=title:string,done:bool,points:int:nullable', '--migration'], ['crud', 'Book', '--fields=title:string,price:float,pages:int:nullable,type:string:nullable,sold:bool'], ['crud', 'Film', '--virtual', '--auth']]) {
    const r = await run([`make:${kind}`, name, dir, ...more]);
    check(r.code === 0, `lynfs make:${kind} ${name}`, r.out);
  }
  for (const c of ['DataTable', 'VirtualList', 'Pagination', 'CrudPanel']) { const r = await run(['ui:add', c, dir]); check(r.code === 0, `lynfs ui:add ${c}`, r.out); }
  const c = await run(['check', dir]);
  check(c.code === 0, 'which all compile', c.out);
  const m = await run(['migrate', dir]);
  check(m.code === 0 && /create_notes[^]*add_done[^]*create_tasks[^]*create_books/.test(m.out), 'and migrate', m.out);
  check((await run(['make:component', 'Card', dir])).code !== 0, 'and aren\'t written twice');
  for (const [kind, name] of [['component', '../Card'], ['page', '../x'], ['page', 'a//b']]) check((await run([`make:${kind}`, name, dir])).code !== 0, `a name is a name: ${kind} ${name}`);
  fs.writeFileSync(path.join(dir, 'ui/pages/kit.lynfs'), `let private cities = [ for i in 1 .. 40 -> [ $"Name {i}"; (if i % 2 = 0 then "Lima" else "Oslo") ] ]
let Kit () =
    let page = state 1
    <main>
        <DataTable columns={[ "Name"; "City" ]} rows={cities} title={Some "People"} />
        <CrudPanel initial={[ "One"; "Two" ]} />
        <VirtualList items={[ for i in 1 .. 1000 -> $"Row {i}" ]} />
        <Pagination total={100} perPage={Some 10} onPage={fun n -> page <- n} />
        <b class="at">{page}</b>
    </main>
`);
  fs.writeFileSync(path.join(dir, 'ui/pages/tasks.lynfs'), `let TaskList () =
    Tasks.add {| title = "Write"; \`\`done\`\` = false |} |> ignore
    <ul>{for t in Tasks.all () -> <li>{t.title} {t.points}</li>}</ul>
`);
  const s = await serve(dir);
  check(/<li>Write <\/li>/.test((await ask(s, '/tasks')).text), 'the model reads and writes', (await ask(s, '/tasks')).text.slice(0, 500));
  const p = await open(s, '/kit');
  const table = p.find('section');
  same(table.querySelectorAll('tbody tr').length, 15, 'DataTable: a page of it');
  await p.type('[aria-label=Search]', 'lima');
  same([table.querySelectorAll('tbody tr').length, /20 rows/.test(table.textContent)], [15, true], 'DataTable: a search');
  await p.click(table.querySelectorAll('tbody input')[0]);
  check(/1 selected/.test(table.textContent), 'DataTable: a row is selected');
  await p.click(p.all('nav[aria-label=Pagination] button').find(b => b.textContent === '3'));
  same(p.text('.at'), '3', 'Pagination tells the page');
  const panel = p.all('section')[1];
  await p.type('[aria-label="A new name"]', 'Three');
  await p.submit(panel.querySelector('form'));
  same([...panel.querySelectorAll('li span')].map(x => x.textContent), ['One', 'Two', 'Three'], 'CrudPanel: a name more');
  check(p.all('main > div')[0].querySelectorAll('div > div > div').length < 30, 'VirtualList draws what is in view');
  same(p.errors, [], 'the components have no errors');
  p.close();
  for (const u of ['/about', '/users/7', '/blog/a/b', '/books']) same((await ask(s, u)).status, 200, `the page ${u}`);
  same((await rpc(s, 'createFilm', [{ name: 'x', status: '' }])).status, 401, 'make:crud --auth is for who is signed in');
  same((await rpc(s, 'createBook', [{ title: 'Emma', price: '9.5', pages: '', type: '', sold: true }])).status, 200, 'a book');
  same((await rpc(s, 'createBook', [{ title: 'Emma', price: 'x', pages: '1.5', type: '', sold: true }])).status, 422, 'a price that is none');
  same(await sqlite(path.join(dir, 'database/app.sqlite'), 'select title, price, pages, type, sold from books'), 'Emma|9.5|||1\n', 'as it should be in the table');
  await s.stop();
}

// ---- A component as one file, and back; the cache folder ----
{
  const index = { 'ui/pages/index.lynfs': '[<Page "/">]\nlet Index () = <p>x</p>\n' };
  const one = app('one', index), two = app('two', index);
  let r = await run(['ui:add', 'DataTable', one]);
  check(r.code === 0, 'lynfs ui:add', r.out);
  const file = path.join(TMP, 'table.lyn-ui.json');
  r = await run(['ui:export', path.join(one, 'ui/components/DataTable.lynfs'), `--out=${file}`]);
  check(r.code === 0 && JSON.parse(text(file)), 'lynfs ui:export', r.out);
  r = await run(['ui:install', file, two]);
  check(r.code === 0 && text(path.join(two, 'ui/components/DataTable.lynfs')) === text(path.join(one, 'ui/components/DataTable.lynfs')), 'lynfs ui:install writes the same component', r.out);
  check((await run(['ui:install', file, two])).code !== 0, 'and doesn\'t write over it');
  r = await run(['check', two]);
  check(r.code === 0, 'which compiles there', r.out);
  const cache = path.join(two, '.lyn-cache');
  r = await run(['clear', two]);
  check(r.code === 0 && !fs.existsSync(cache), 'lynfs clear empties the cache', r.out);
  const wide = app('wide', index, { cache: '.' });
  r = await run(['clear', wide]);
  check(r.code !== 0 && /nothing was deleted/.test(r.out) && fs.existsSync(path.join(wide, 'ui/pages/index.lynfs')), 'and never the app itself');
}

// ---- Services in processes of their own ----
{
  const dir = app('services', {
    'ui/lib/billing.lynfs': `module Billing
[<Rpc>]
[<Public>]
[<Service "billing">]
let charge (cents: int) : string =
    if cents < 1 then fail 422 "Nothing to pay"
    $"{cents} in {System.Environment.ProcessId}"

[<Rpc>]
[<Public>]
let here () : int = System.Environment.ProcessId
`,
    'ui/pages/index.lynfs': `open Billing

[<Page "/">]
let Index () =
    let a = state ""
    <p onClick={fun _ -> a <- charge 5 + string (here ())}>{a}</p>
`,
  });
  const plan = await run(['split:plan', dir]);
  check(plan.code === 0 && /"billing": \[\s*"charge"/.test(plan.out), 'lynfs split:plan', plan.out);
  const s = await serve(dir, { args: ['--split'], env: { APP_KEY: key } });
  const here = (await rpc(s, 'here')).json.result;
  let paid;
  await until(async () => { paid = await rpc(s, 'charge', [5]); return paid.status === 200; });
  const other = /^5 in (\d+)$/.exec(paid.json?.result)?.[1];
  check(other && other !== String(here), '--split: the service answers in a process of its own', `${paid.text} ${here}`);
  same((await rpc(s, 'charge', [0])).status, 422, 'and its errors arrive');
  await s.stop();
  check(await until(() => { try { process.kill(+other, 0); return false; } catch { return true; } }, 10000), 'which ends with the app');
}
done('cli');
