// What went wrong in other ports of Lyn before.
import fs from 'node:fs';
import path from 'node:path';
import { app, ask, check, done, open, rpc, run, same, serve, sleep } from './lib.mjs';

const said = async (name, code, more = {}) => { const r = await run(['check', app(name, { 'ui/pages/index.lynfs': code, ...more })]); return { ok: r.code === 0, out: r.out }; };
const refused = async (name, code, words, what) => { const r = await said(name, code); check(!r.ok && words.test(r.out) && /ui\/pages\/index\.lynfs:\d+:\d+/.test(r.out), what, r.out.slice(0, 500)); };

async function guards() {
  await refused('route-option', '[<Route("/api/x", Metod = "POST")>]\n[<Public>]\nlet x () = 1\n', /Metod/, 'a misspelled option of a route');
  await refused('guard-option', '[<Route "/api/x">]\n[<Permission("x", Labl = "X")>]\nlet x () = 1\n', /Labl/, 'a misspelled option of a guard');
  await refused('unknown', '[<Atuh>]\n[<Route "/api/x">]\n[<Public>]\nlet x () = 1\n', /Atuh/, 'an attribute that doesn\'t exist');
  await refused('handler', '[<Page "/">]\nlet Index () =\n    let n = state 1\n    <b onClick={n}>x</b>\n', /onClick|int/, 'a handler that is no function');
  await refused('handler-text', '[<Page "/">]\nlet Index () = <b onClick="go()">x</b>\n', /onClick/, 'a handler as text');
  const note = await said('note', '/// [<Auth>] is for later.\n// [<Admin>]\n(* [<Rpc>] *)\n[<Route "/api/x">]\n[<Public>]\nlet x () = 1\n');
  check(note.ok, 'attributes in a comment are words', note.out);
  const two = await said('two', '[<Page "/a">]\nlet One () = <b>1</b>\n', { 'ui/pages/two.lynfs': '[<Page "/a">]\nlet Two () = <b>2</b>\n' });
  check(!two.ok && two.out.includes('index.lynfs') && two.out.includes('two.lynfs'), 'two pages at one address name both files', two.out);
  const both = await said('both', 'let Index () = <b>1</b>\n', { 'ui/pages/index.lfs': 'let Other () = <b>2</b>\n' });
  check(!both.ok && both.out.includes('index.lynfs') && both.out.includes('index.lfs'), 'one page with both extensions names both files', both.out);
  for (const kind of ['layout', 'not_found']) {
    const r = await said(`both-${kind}`, 'let Index () = <b>1</b>\n', { [`ui/pages/${kind}.lynfs`]: kind === 'layout' ? 'let A (children: LynNode) = <b>{children}</b>\n' : 'let A () = <b>x</b>\n', [`ui/pages/${kind}.lfs`]: kind === 'layout' ? 'let B (children: LynNode) = <i>{children}</i>\n' : 'let B () = <i>x</i>\n' });
    check(!r.ok && r.out.includes(`${kind}.lynfs`) && r.out.includes(`${kind}.lfs`), `two files for one ${kind}`, r.out);
  }
}

async function browser() {
  const s = await serve(app('page', { 'ui/pages/index.lynfs': `type Item = { id: int64; name: string }

let mutable private items = [ { id = 9007199254740992L; name = "even" }; { id = 9007199254740993L; name = "odd" }; { id = -5L; name = "minus" } ]

[<Rpc>]
[<Public>]
let list () : Item list = items

[<Rpc>]
[<Public>]
let drop (id: int64) : Item list =
    if not (items |> List.exists (fun r -> r.id = id)) then fail 404 "gone"
    items <- items |> List.filter (fun r -> r.id <> id)
    items

[<Rpc>]
[<Public>]
let boom (n: int) : int =
    let parts = [ 1; 2; 3 ]
    parts[n + 7]

[<Page "/">]
let Index () =
    let list = state (list ())
    let n = state 1
    let text = state ""
    let found = state [ "start" ]
    let marks = "a\\u0001" + "5\\u0002b"
    let more () =
        n <- n + 1
        found <- found @ [ marks + string n ]
    <main>
        <ul>{for r in list -> <li key={r.id}><u onClick={fun _ -> list <- drop r.id}>{r.id} {r.name}</u></li>}</ul>
        <p id="note">{n (* the number *)}{" "}{text // what was typed
        }</p>
        <p id="mixed">{n} of {list.Length} <input value={text} onInput={fun e -> text <- e.value} /></p>
        <button onClick={fun _ -> more ()}>more</button>
        <p id="marks">{String.concat "|" found}</p>
        <i title={$"\\"\\u0301<x>\\" {n}"}>q</i>
        <textarea id="area">{"\\nfirst"}</textarea>
        <s id="boom" onClick={fun _ -> n <- boom n}>boom</s>
    </main>
` }));
  const p = await open(s, '/');
  same(p.all('li u').map(e => e.textContent), ['9007199254740992 even', '9007199254740993 odd', '-5 minus'], 'whole numbers beyond 2^53 are drawn as they are');
  await p.click(p.all('li u')[1]);
  same(p.all('li u').map(e => e.textContent), ['9007199254740992 even', '-5 minus'], 'the row that was clicked is the one that goes');
  await p.click(p.all('li u')[1]);
  same(p.all('li u').length, 1, 'a negative id is a row like others');
  same(p.find('#area').value, '\nfirst', 'the line break that a textarea begins with');
  await p.type('#mixed input', 'typed');
  const field = p.find('#mixed input');
  await p.click('button');
  same([p.text('#note'), p.find('#mixed input') === field, field.value], ['2 typed', true, 'typed'], 'a comment at the end of { }, a field after mixed text');
  same(p.text('#marks'), 'start|a\u00015\u0002b2', 'signs that a compiler might use itself');
  same(p.find('i').getAttribute('title'), '"\u0301<x>" 2', 'a quote with a mark on it');
  same(p.errors, [], 'and no errors');
  p.close();
  const r = await rpc(s, 'boom', [1]);
  check(r.status === 500 && r.text.includes('outside the range'), 'an error in a server function', r.text);
  check(await s.logged('ui/pages/index.lynfs:20\n'), 'it names the line of the file in the log', s.log);
  const far = await ask(s, '/_lyn/rpc', { method: 'POST', body: '{"fn":"boom","args":[1]}', headers: { 'content-type': 'application/json', 'x-lyn-rpc': '1', 'X-Forwarded-For': '203.0.113.9' } });
  check(!/index\.lynfs|range/.test(far.text), 'and not to somebody elsewhere', far.text);
  await s.stop();
}

/** Every statement that throws names its own line: before, in and behind markup of several lines */
async function lines() {
  const s = await serve(app('lines', { 'ui/pages/index.lynfs': `let stop (n: int) = if Page.query "at" = string n then failwith "stop" else ""

let Part (text: string) =
    let extra = stop 4
    <u>{text}{extra}</u>

[<Page "/">]
let Index () =
    let a = stop 9
    // the page
    <main
        class={$"x {stop 12}"}
        title={
            stop 14
        }
    >
        {for x in [ 1 ] ->
            let y = stop 18
            <b key={x}>
                text {
                    stop 21}
                <Part text={stop 22} />
            </b>}
        {if Page.query "at" <> "" then
            <i>{stop 25}{y ()}</i>}
        {a}
    </main>
`.replace('{y ()}', '') }));
  same((await ask(s, '/')).status, 200, 'the page');
  // (stop itself is in line 1, so the page that shows the error is read for the line that called it)
  for (const n of [4, 9, 12, 14, 18, 21, 22, 25]) {
    const r = await ask(s, `/?at=${n}`);
    check(r.status === 500 && r.text.includes(`index.lynfs:${n}`), `the error of line ${n}`, `${r.status} ` + [...new Set(r.text.match(/index\.lynfs:\d+/g) || [])].join(' '));
  }
  await s.stop();
}

/**
 * The same for every kind of place, also behind markup and texts of several lines: each one is made to fail in turn.
 * F# knows the line on which a statement begins: (*-1*) says that this one does so a line earlier.
 */
async function places() {
  const code = `module Places

open System

type Box = { a: string; b: string }

let private at (n: int) = if Page.query "at" = string n then failwith "stop" else string n

let private long = """first
  second
third"""

let Small (text: string) (children: LynNode) =
    <u title={long}>
        {text}
        {children}
    </u>

/// A remark
/// of two lines
let private work (x: int) =
    let one = at @
    let two =
        [ "a"
          at @ ] (*-2*)
    (* a comment
       of lines *)
    let box =
        { a = at @ (*-1*)
          b =
            at @ (*-3*) }
    for i in 1 .. 2 do
        at @ |> ignore
    match x with
    | 1 ->
        at @ + box.a
    | _ when at @ = "" ->
        "never"
    | _ ->
        if x > 5 then
            at @
        else
            at @

let private later () = task {
    let! x = System.Threading.Tasks.Task.FromResult 1
    let y = at @
    return y }

[<Page "/">]
let Index () =
    let n = state 1
    let text =
        at @ (*-1*)
    let double = n * 2
    let w = work 1 + work 2 + work 7
    let t = later().Result
    <main class={at @}
          id="x">
        <Small
            text={at @ (*-1*)}>
            <b>{at @}</b>
            {// a remark
             at @}
        </Small>
        <p onClick={fun _ -> n <- n + 1}>{n} {double}</p>
        {match w with
         | "" -> <i>nothing</i>
         | _ ->
            <i>
                {at @}
            </i>}
        {for x in [ 1; 2 ] do
            let y = at @
            <li key={x}>{y}</li>}
        {[ "a"; at @ ] |> List.length}
        {t}{text}
        <textarea value={at @} />
    </main>
`.split('\n').map((l, i) => l.replace('@', i + 1));
  const lines = code.flatMap((l, i) => /\bat \d/.test(l) ? [i + 1] : []);
  const s = await serve(app('places', { 'ui/pages/index.lynfs': code.join('\n') }));
  const page = await ask(s, '/');
  check(page.status === 200 && page.text.includes('first\n  second\nthird'), 'a page with all of them', page.text.slice(0, 1500));
  const wrong = [];
  for (const at of lines) {
    const n = at + +(/\(\*(-\d)\*\)/.exec(code[at - 1])?.[1] || 0);
    const r = await ask(s, `/?at=${at}`);
    if (r.status !== 500 || !r.text.includes(`index.lynfs:${n}`)) wrong.push(`${at}: ${r.status} ${[...new Set(r.text.match(/index\.lynfs:\d+/g) || [])].join(' ')}`);
  }
  check(lines.length > 18 && !wrong.length, `the errors of ${lines.length} places name their lines`, wrong.join('\n       '));
  await s.stop();
}

/** A handler may have variables of its own with the names of the state: those are changed then, not the state. */
async function ownNames() {
  const s = await serve(app('own-names', { 'ui/pages/index.lynfs': `type Box = { id: int; text: string }

let Closer (box: Box) (onClose: string -> unit) = <i class="closer" onClick={fun _ -> onClose $"closed {box.id}"}>{box.text}</i>

[<Page "/">]
let Index () =
    let count = state 1
    let text = state "a"
    let opened: Box option = state None
    let one () =
        let count = 5
        text <- $"own {count}"
    let two () =
        let mutable count, more = 7, 8
        count <- count + 1
        text <- $"pair {count} {more}"
    let three () =
        count <- count + 1
        if count > 1 then
            let mutable count = 40
            count <- count + 1
            text <- $"inner {count}"
        count <- count + 1
    let four () =
        for count in [ 3; 4 ] do text <- text + string count
        count <- count * 2
    let next () =
        match opened with
        | Some box when box.id < 3 -> opened <- Some { box with id = box.id + 1 }
        | _ -> opened <- None
    let close said =
        opened <- None
        text <- said
    <main>
        <p>{count} {text}</p>
        <button onClick={fun _ -> one ()}>1</button>
        <button onClick={fun _ -> two ()}>2</button>
        <button onClick={fun _ -> three ()}>3</button>
        <button onClick={fun _ -> four ()}>4</button>
        <b id="open" onClick={fun _ -> opened <- Some { id = 1; text = "one" }}>open</b>
        <b id="next" onClick={fun _ -> next ()}>next</b>
        {match opened with
         | Some box -> <Closer box={box} onClose={close} />
         | None -> <em>none</em>}
        <s>{opened |> Option.map (fun b -> b.id) |> Option.defaultValue 0}</s>
    </main>
` }));
  const p = await open(s, '/');
  const press = async n => { await p.click(p.all('button')[n]); return p.text('p'); };
  same([await press(0), await press(1), await press(2), await press(3)], ['1 own 5', '1 pair 8 8', '3 inner 41', '6 inner 4134'], 'a handler\'s own variables with names of the state');
  await p.click('#open');
  await p.click('#next');
  same([p.text('s'), p.text('.closer')], ['2', 'one'], 'an option that is matched in a handler');
  await p.click('.closer');
  same([p.text('p'), p.text('em')], ['6 closed 2', 'none'], 'a component inside match closes itself');
  await p.click('#open');
  for (let i = 0; i < 3; i++) await p.click('#next');
  same(p.text('em'), 'none', 'until there is none');
  same(p.errors, [], 'without errors');
  p.close();
  await s.stop();
}

/** call: what is sent and read has its F# types; the last request counts */
async function calls() {
  const s = await serve(app('calls', { 'ui/pages/index.lynfs': `type Size = Small | Large
type Tea = { name: string; price: float; size: Size; tags: string list; stock: Map<string, int>; note: string option }

[<Route "/api/tea">]
[<Public>]
let tea () : Tea = { name = "Assam"; price = 7.0; size = Large; tags = [ "black" ]; stock = Map [ "b", 2; "a", 1 ]; note = None }

[<Route("/api/order", "POST")>]
[<Public>]
let order (tea: Tea) : string = $"{tea.name} {tea.price} {tea.size = Large} {tea.tags.Length} {tea.stock.Count} {tea.note.IsNone}"

[<Route "/api/slow">]
[<Public>]
let slow (n: int) : int =
    System.Threading.Thread.Sleep(if n = 1 then 400 else 10)
    n

[<Page "/">]
let Index () =
    let n = state 1
    let tea = call<Tea> "/api/tea"
    let order = callOn<string> "POST" "/api/order"
    let slow = call<int> $"/api/slow?n={n}"
    <main>
        <p id="tea">{match tea.data with
                     | Some t -> $"{t.name} {t.price} {t.size = Large} {t.tags.Length} {Map.count t.stock} {t.note.IsNone}"
                     | None -> "nothing"}</p>
        <p id="code">{tea.status} {tea.code}</p>
        <b id="send" onClick={fun _ -> match tea.data with Some t -> order.send { t with price = 1.5 } | None -> ()}>send</b>
        <p id="order">{Option.defaultValue "-" order.data}</p>
        <b id="next" onClick={fun _ -> n <- n + 1; slow.run ()}>next</b>
        <p id="n">{match slow.data with Some x -> string x | None -> "-"}</p>
    </main>
` }));
  const html = (await ask(s, '/')).text;
  check(html.includes('nothing') && html.includes('idle'), 'call: nothing yet on the server', html.slice(0, 900));
  const p = await open(s, '/');
  await p.until(() => p.text('#code') === 'success 200', 'call: the answer');
  same(p.text('#tea'), 'Assam 7 True 1 2 True', 'call: it has its types');
  await p.click('#send');
  await p.until(() => p.text('#order') !== '-', 'a record is sent');
  same(p.text('#order'), 'Assam 1.5 True 1 2 True', 'call: and read as a record');
  p.find('#next').click();
  await p.until(() => p.text('#n') === '2', 'the newer request');
  await sleep(500);
  same([p.text('#n'), p.errors], ['2', []], 'call: an older answer that comes later is forgotten');
  p.close();
  await s.stop();
}

/** Without a locale files and settings are UTF-8 all the same */
async function plain() {
  const env = { LC_ALL: 'C', LANG: 'C', DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: '1' };
  const s = await serve(app('plain', { 'ui/pages/index.lynfs': '[<Page "/">]\nlet Index () =\n    let n = state 1\n    <p>Grüße ☆ {n}{env "WORD" |> Option.defaultValue ""}<b onClick={fun _ -> n <- n + 1}>ä</b></p>\n', '.env': 'WORD=café\n', 'public/grüße.txt': 'hallo' }), { env });
  const r = await ask(s, '/');
  check(r.text.includes('Grüße ☆') && r.text.includes('café'), 'text without a locale', r.text.slice(0, 600));
  same((await ask(s, encodeURI('/grüße.txt'))).status, 200, 'a file\'s name');
  await s.stop();
  const bad = await run(['check', app('plain-bad', { 'ui/pages/index.lynfs': '[<Page "/">]\nlet Index () =\n    let größe: int = "ä"\n    <p>{größe}</p>\n' })], { env });
  check(bad.code === 1 && bad.out.includes('index.lynfs:3'), 'an error there', bad.out);
}

/** Addresses, production, accounts, and the query builder */
async function server() {
  const files = {
    'ui/pages/index.lynfs': 'let Index () = <p>x</p>\n',
    'ui/pages/away.lynfs': '[<Page "/away">]\nlet Away () = Page.redirect "/grüße dich/☆"\n',
    'ui/pages/cut.lynfs': '[<Page "/cut">]\nlet Cut () = Page.redirect "/x\\r\\nX-Evil: 1"\n',
    'ui/api/x.lynfs': `[<Route("/api/clear", "POST")>]
[<Public>]
let clear () = {| gone = Db.table("teas").Where("id", 1).Limit(1).Delete() |}

[<Route "/api/fail">]
[<Public>]
let failing () : int = failwith "sesame-in-the-message"
`,
    'app/AppSetup.fs': 'module AppSetup\n\nopen Lyn\n\nlet configure (app: LynApp) =\n    Setup.sessions app\n    Db.run "CREATE TABLE IF NOT EXISTS teas (id INTEGER PRIMARY KEY)" |> ignore\n    Db.run "INSERT INTO teas DEFAULT VALUES" |> ignore\n',
  };
  const config = { bootstrap: 'app/AppSetup.fs', database: 'database/app.sqlite' };
  const s = await serve(app('server', files, config));
  same((await ask(s, '/away')).headers.location, encodeURI('/grüße dich/☆'), 'an address in a Location header is encoded');
  const cut = await ask(s, '/cut');
  check(!cut.headers['x-evil'], 'and can\'t begin another header', JSON.stringify(cut.headers));
  const clear = await ask(s, '/api/clear', { method: 'POST', body: '{}', headers: { 'content-type': 'application/json' } });
  check(clear.status === 500 && /limit/i.test(clear.text), 'limit in front of delete is refused, not ignored', clear.text);
  await s.stop();
  for (const [name, word] of [['staging', 'staging'], ['a word nobody knows', 'produktion']]) {
    const t = await serve(app('env-' + word, files, config), { env: { APP_ENV: word, APP_KEY: 'a-key-that-only-this-test-knows-' } });
    same((await ask(t, '/_lyn/studio')).status, 404, `APP_ENV: ${name} has no Studio`);
    const f = await ask(t, '/api/fail');
    check(f.status === 500 && !f.text.includes('sesame'), `APP_ENV: ${name} keeps the words of an error to itself`, f.text);
    await t.stop();
  }
}

/** A long file takes time by its length, not by its square */
async function long() {
  const part = i => `let part${i} (x: int) : int =\n    let y = x + ${i}\n    // a line\n    y * 2\n`;
  const text = Array.from({ length: 400 }, (_, i) => part(i)).join('\n') + `\n[<Page "/">]\nlet Index () =\n    let n = state 1\n    <main>\n${Array.from({ length: 300 }, (_, i) => `        <p class="c${i}">{n + ${i}} <i>text</i></p>`).join('\n')}\n    </main>\n`;
  const since = Date.now();
  const r = await said('long', text);
  const ms = Date.now() - since;
  check(r.ok && ms < 60000, `${text.split('\n').length} lines in ${ms} ms`, r.out.slice(0, 500));
}

/** Source maps: a position in the browser's code names the line of the file; nothing of the server is in them */
async function maps() {
  const text = `let private key = "server-only-text"

[<Rpc>]
[<Public>]
let save (n: int) = (let note = "server-only-text" in n + note.Length)

[<Shared>]
let twice (n: int) =
    let m = n + n
    m

[<Page "/">]
let Index () =
    let n = state 1
    let add () =
        let before = n
        n <- before + twice 1 + Sums.third n
    <main>
        <b onClick={fun _ -> add ()}>{n}</b>
        <i onClick={fun _ ->
            n <- save n}>s</i>
        <u onClick={fun _ -> n <- n - 7}>u</u>
    </main>
`;
  const sums = 'module Sums\n\nopen Lyn\n\nlet hidden = "server-only-text"\n\n[<Shared>]\nlet third (n: int) =\n    let k = n / 3\n    k + 1\n';
  const files = { 'ui/pages/index.lynfs': text, 'app/Sums.fs': sums };
  const s = await serve(app('maps', files));
  const html = (await ask(s, '/')).text;
  const script = [...html.matchAll(/<script data-lyn-components[^>]*>([\s\S]*?)<\/script>/g)].map(m => m[1]).find(c => c.includes('sourceMappingURL')) || '';
  const map = JSON.parse(Buffer.from(/base64,(\S+)/.exec(script)?.[1] || 'e30=', 'base64').toString());
  const page = (map.sources || []).findIndex(x => x.startsWith('file:///') && x.endsWith('/ui/pages/index.lynfs')), other = (map.sources || []).findIndex(x => x.endsWith('/app/Sums.fs'));
  check(page >= 0 && other >= 0, 'the map names the files', JSON.stringify(map.sources));
  const lines = map.sourcesContent?.[page]?.split('\n') || [];
  same([lines.length, lines[15], map.sourcesContent?.[other]?.split('\n')[8]], [text.split('\n').length, '        let before = n', '    let k = n / 3'], 'with their code at its lines');
  check(!html.includes('server-only') && !JSON.stringify(map).includes('server-only'), 'and only the functions that run in the browser');
  // The place of a piece of code, read as a browser does
  const D = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
  const line = needle => {
    const at = script.indexOf(needle), row = script.slice(0, at).split('\n').length - 1, col = at - script.lastIndexOf('\n', at) - 1;
    let src = 0, file = 0, found = [-1, 0];
    (map.mappings || '').split(';').forEach((group, r) => { let c = 0; for (const seg of group.split(',').filter(Boolean)) { const v = []; let n = 0, sh = 0; for (const ch of seg) { const d = D.indexOf(ch); n |= (d & 31) << sh; sh += 5; if (!(d & 32)) { v.push(n & 1 ? -(n >> 1) : n >> 1); n = 0; sh = 0; } } c += v[0]; file += v[1]; src += v[2]; if (r === row && c <= col) found = [file, src]; } });
    return at < 0 ? needle + ' is not there' : `${found[0] === page ? 'page' : 'sums'}:${found[1] + 1}`;
  };
  same([line('const before'), line('const m ='), line('const k ='), line('"save"'), line('- 7')], ['page:16', 'page:9', 'sums:9', 'page:21', 'page:22'], 'statements at their lines');
  const w = await open(s, '/');
  await w.click('u');
  same(w.text('b'), '-6', 'the code with a map runs');
  const far = await ask(s, '/', { headers: { 'X-Forwarded-For': '203.0.113.9' } });
  check(far.text.includes('__lyn.register') && !far.text.includes('sourceMappingURL') && !/[\u0001\u0002]/.test(far.text), 'nobody else gets them', far.text.slice(0, 200));
  await s.stop();
  const prod = await serve(app('maps-prod', files), { env: { APP_ENV: 'production', APP_KEY: 'a-key-that-only-this-test-knows-' } });
  const live = await ask(prod, '/');
  check(live.text.includes('__lyn.register') && !live.text.includes('sourceMappingURL'), 'and there are none in production', live.text.slice(0, 200));
  await prod.stop();
}

const only = process.argv.slice(2);
const all = [guards, browser, lines, places, ownNames, calls, plain, server, long, maps].filter(f => !only.length || only.includes(f.name));
await Promise.all([0, 1].map(async () => { for (let f; (f = all.shift());) try { await f(); } catch (e) { check(false, f.name, String(e.stack || e)); } }));
done('lessons');
