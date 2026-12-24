// The language server, as an editor talks to it: errors while typing, completion, hover, definition, outline.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { LYNFS, app, check, done, same, sleep } from './lib.mjs';

const dir = fs.realpathSync(app('lsp', {
  'app/Prices.fs': 'module Prices\n\n/// Cents as text.\nlet euros (cents: int) = $"{cents} ct"\n',
  'ui/lib/Shop.lynfs': `module Shop

type Tea = { sku: string; name: string; price: int }

let teas () : Tea list = [ { sku = "a"; name = "Assam"; price = 390 } ]
let label (t: Tea) : string = t.name.ToUpperInvariant()

/// Buys something.
[<Rpc>]
[<Public>]
let order (sku: string) (pieces: int) : string = $"{pieces} of {sku}"
`,
  'ui/components/Card.lfs': '/// A box with a title.\nlet Card (title: string) (wide: bool option) (children: LynNode) =\n    <section class={if wide = Some true then "wide" else ""}><h2>{title}</h2>{children}</section>\n',
  'ui/pages/index.lynfs': 'let Index () = <p>hello</p>\n',
}, { bootstrap: null }));
const child = spawn(LYNFS, ['lsp'], { stdio: ['pipe', 'pipe', 'pipe'] });
let log = '';
child.stderr.on('data', d => log += d);
process.on('exit', () => child.kill('SIGKILL'));
let buffer = Buffer.alloc(0);
const got = [];
child.stdout.on('data', d => {
  buffer = Buffer.concat([buffer, d]);
  for (;;) {
    const m = /^Content-Length: (\d+)\r\n\r\n/.exec(buffer.toString('latin1'));
    if (!m || buffer.length < m[0].length + +m[1]) return;
    got.push(JSON.parse(buffer.subarray(m[0].length, m[0].length + +m[1]).toString()));
    buffer = buffer.subarray(m[0].length + +m[1]);
  }
});
const send = m => { const b = Buffer.from(JSON.stringify({ jsonrpc: '2.0', ...m })); child.stdin.write(`Content-Length: ${b.length}\r\n\r\n`); child.stdin.write(b); };
const answer = async (f, ms = 40000) => { for (const t = Date.now(); Date.now() - t < ms; await sleep(5)) { const i = got.findIndex(f); if (i >= 0) return got.splice(i, 1)[0]; } throw new Error(`no answer: ${f}\n${log}`); };
let id = 0;
const ask = async (method, params) => { const n = ++id; send({ id: n, method, params }); const r = await answer(m => m.id === n); if (r.error) throw new Error(JSON.stringify(r.error)); return r.result; };
const uri = f => pathToFileURL(path.join(dir, f)).href;
const PAGE = uri('ui/pages/index.lynfs');
let version = 0, text = '';
const type = async (t, u = PAGE) => {
  text = t;
  got.splice(0, got.length, ...got.filter(m => m.method !== 'textDocument/publishDiagnostics'));
  send(version++ ? { method: 'textDocument/didChange', params: { textDocument: { uri: u, version }, contentChanges: [{ text }] } } : { method: 'textDocument/didOpen', params: { textDocument: { uri: u, languageId: 'lynfs', version, text } } });
  return (await answer(m => m.method === 'textDocument/publishDiagnostics' && m.params.uri === u)).params.diagnostics;
};
/** The place of | in what is asked for, seen from its line. */
const at = (piece, u = PAGE) => {
  const n = piece.indexOf('|'), i = text.indexOf(piece.replace('|', '')) + n;
  if (i < n) throw new Error(`not in the text: ${piece}`);
  const before = text.slice(0, i).split('\n');
  return { textDocument: { uri: u }, position: { line: before.length - 1, character: before.at(-1).length } };
};
const hover = async piece => (await ask('textDocument/hover', at(piece)))?.contents?.value ?? 'nothing';
const complete = async piece => (await ask('textDocument/completion', at(piece))).map(i => i.label);
const target = async piece => { const r = await ask('textDocument/definition', at(piece)); return r && [r.uri, r.range.start.line, r.range.start.character]; };

const init = await ask('initialize', { processId: null, rootUri: pathToFileURL(dir).href, capabilities: {} });
check(['hoverProvider', 'definitionProvider', 'documentSymbolProvider', 'completionProvider'].every(k => init.capabilities[k]), 'what it can do', init);
send({ method: 'initialized', params: {} });

const good = `open Shop

[<Page "/">]
let Index () =
    let all = teas ()
    let count = state 1
    let said = state ""
    let more () = count <- count + 1
    <Card title="Teas é">
        <button onClick={fun _ -> more (); said <- order all.Head.sku count}>{count}</button>
        {for tea in all -> <p key={tea.sku}>{tea.name} {Prices.euros tea.price}</p>}
        <b>{said}</b>
    </Card>
`;
same(await type(good), [], 'a page that is right');
const places = d => d.map(x => [x.range.start.line, x.range.start.character, x.range.end.character]);
const wrong = await type(good.replace('count + 1', 'cuont + 1'));
same([places(wrong), /cuont/.test(wrong[0]?.message)], [[[7, 27, 32]], true], 'a name that is wrong, at its place');
same((await type(good.replace('</Card>', '</Crad>'))).length, 1, 'markup that does not close');
same(places(await type(good.replace('title="Teas é"', 'title={5}'))).map(p => p[0]), [8], 'a value of another type for a component');
same(places(await type(good.replace('order all.Head.sku count', 'string (System.IO.File.Exists "x")'))).map(p => p[0]), [9], 'what the browser cannot do');
same(await type(good.replace('[<Page "/">]', '[<Atuh>]')).then(d => d.length), 1, 'an attribute that there is not');
same(await type(good), [], 'and right again');

const says = async (piece, words, what) => { const h = await hover(piece); check(words.test(h), `hover: ${what}`, h); };
await says('let a|ll', /let all: Shop\.Tea list/, 'a value');
await says('{cou|nt}', /state count: int/, 'state');
await says('ord|er all', /\[<Rpc>\] \[<Public>\] let order \(sku: string\) \(pieces: int\) : string\n[^]*Buys something/, 'a server function, with what is written above it');
await says('{te|a.name}', /let tea: Shop\.Tea/, 'the variable of a loop');
await says('tea.pr|ice', /price: int/, 'a field');
await says('<Ca|rd', /let Card \(title: string\) \(wide: bool option\) \(children: LynNode\)[^]*A box with a title/, 'a component');
await says('= st|ate 1', /state[^]*handlers only/, "a word of Lyn's");
await says('Prices.eu|ros', /euros \(cents: int\)[^]*Cents as text/, 'a function in app/');
same(await target('ord|er all'), [uri('ui/lib/Shop.lynfs'), 10, 4], 'definition: in another file');
same(await target('<Ca|rd'), [uri('ui/components/Card.lfs'), 1, 4], 'definition: a component in a .lfs file');
same(await target('mo|re ();'), [PAGE, 7, 8], 'definition: in this file');
same(await target('Prices.eu|ros'), [uri('app/Prices.fs'), 3, 4], 'definition: in app/');
same(await target('tea.na|me'), [uri('ui/lib/Shop.lynfs'), 2, 26], 'definition: a field');
same(await target('= st|ate 1'), null, "definition: Lyn's own has none");

// Completion while the line isn't finished: F# is asked with the rest of the file
await type(good.replace('{tea.name}', '{tea.}'));
let words = await complete('{tea.|}');
check(['sku', 'name', 'price'].every(w => words.includes(w)), 'completion: what a value has', words);
await type(good.replace('{tea.name}', '{tea.name.ToUp}'));
words = await complete('tea.name.ToUp|');
check(words.includes('ToUpperInvariant') && !words.includes('Length'), 'completion: of a text, what begins so', words);
await type(good.replace('    let said', '    Page.\n    let said'));
check((await complete('Page.|')).includes('title'), 'completion: a module', await complete('Page.|'));
await type(good.replace('<b>', '<Ca'));
words = await complete('<Ca|');
check(words.includes('Card') && !words.includes('teas'), 'completion: a component', words);
await type(good.replace('<b>', '<se'));
check((await complete('<se|')).includes('section'), 'completion: a tag', await complete('<se|'));
await type(good.replace('<Card title="Teas é">', '<Card title="Teas é" >'));
same((await complete('é" |')).slice(0, 3), ['title', 'wide', 'children'], "completion: what a component takes");
await type(good.replace('<b>', '<b class="x" >'));
check((await complete('class="x" |')).includes('onClick'), 'completion: attributes');
await type(good.replace('    <Card', '    co\n    <Card'));
words = await complete('    co|');
check(words.includes('count') && words.includes('context') && !words.includes('all'), 'completion: names that begin so', words);
await type(good.replace('{said}', '{}'));
words = await complete('<b>{|}');
check(['count', 'all', 'more', 'teas', 'order', 'said'].every(w => words.includes(w)), 'completion: names', words);
await type('[<\n' + good);
check((await complete('[<|')).includes('Page'), 'completion: attributes of functions');

await type(good);
same((await ask('textDocument/documentSymbol', { textDocument: { uri: PAGE } })).map(s => [s.name, s.selectionRange.start.line]), [['Index', 3]], 'the outline');
// An error in a file that isn't open is told too, and is taken back
fs.writeFileSync(path.join(dir, 'ui/components/Card.lfs'), 'let Card (title: strin) (children: LynNode) = <b>{title}{children}</b>\n');
send({ method: 'textDocument/didSave', params: { textDocument: { uri: uri('ui/components/Card.lfs') } } });
check((await answer(m => m.method === 'textDocument/publishDiagnostics' && m.params.uri.endsWith('Card.lfs'))).params.diagnostics.length > 0, 'an error in another file');
fs.writeFileSync(path.join(dir, 'ui/components/Card.lfs'), 'let Card (title: string) (children: LynNode) = <b>{title}{children}</b>\n');
send({ method: 'textDocument/didSave', params: { textDocument: { uri: uri('ui/components/Card.lfs') } } });
same((await answer(m => m.method === 'textDocument/publishDiagnostics' && m.params.uri.endsWith('Card.lfs') && !m.params.diagnostics.length)).params.diagnostics, [], 'and it is taken back');

// What makes no sense is answered or left out, and the server goes on
send({ id: 'far', method: 'workspace/unheardOf', params: {} });
same((await answer(m => m.id === 'far')).error?.code, -32601, 'a question that it does not know');
send([1, 2]);
send({ id: 'odd', method: 'textDocument/hover', params: 7 });
check(await answer(m => m.id === 'odd'), 'a question without a place');
child.stdin.write('Content-Length: 3\r\n\r\n{{{');
same(await ask('textDocument/hover', { textDocument: { uri: 'untitled:1' }, position: { line: 0, character: 0 } }), null, 'a file without a place');
await ask('shutdown');
const over = new Promise(r => child.on('close', r));
send({ method: 'exit' });
same(await Promise.race([over, sleep(5000).then(() => 'still there')]), 0, 'exit');
done('lsp');
