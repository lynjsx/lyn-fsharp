// The page from the README, end to end in jsdom: the server draws it, the browser part takes over, handlers change
// state, a server function is asked, markup comes and goes, and what the server ruled out isn't in the page.
import fs from 'node:fs';
import path from 'node:path';
import { ROOT, app, check, done, open, rpc, same, serve } from './lib.mjs';

const PAGE = `
type Item = { id: int; name: string; secret: string }

let items = [ { id = 1; name = "One"; secret = "hush" }; { id = 2; name = "Two"; secret = "hush" } ]

[<Rpc>]
[<Public>]
let orderTickets (quantity: int) : string =
    if quantity > 20 then fail 422 "Too many"
    $"Ordered: {quantity}"

[<Page "/">]
let Tickets () =
    let quantity = state 2
    let answer = state ""
    let label = if quantity > 1 then "tickets" else "ticket"
    let admin = items.Length > 5

    <main>
        <b>{quantity}</b> {label}
        <button id="more" onClick={fun _ -> quantity <- quantity + 1}>more</button>
        <button id="less" onClick={fun _ -> quantity <- quantity - 1}>less</button>
        <input value={answer} onInput={fun e -> answer <- e.target.value} />
        <button id="order" onClick={fun _ -> answer <- orderTickets quantity}>Order</button>
        {if answer <> "" then <p>{answer}</p>}
        <ul>{for item in items -> <li>{item.name}</li>}</ul>
        {if quantity > 3 then
            <ol>{for i in items do <li key={i.id} onClick={fun _ -> answer <- i.name}>{i.name} x {quantity}</li>}</ol>}
        {if admin && quantity > 3 then <p>{items[1].secret}</p>}
    </main>
`;
const s = await serve(app('tickets', { 'ui/pages/index.lynfs': PAGE }));
const p = await open(s, '/');
same(p.status, 200, 'the page is there');
check(p.html.includes('<b><!--pe:t:'), 'the server marks where state is shown', p.html);
same(p.find('main b').textContent, '2', 'state from the server');
check(/2 tickets/.test(p.find('main').textContent), 'what follows from state', p.find('main').textContent);
await p.click('#more');
same(p.text('main b'), '3', 'a handler changes state');
await p.click('#less'); await p.click('#less');
check(/1 ticket(?!s)/.test(p.find('main').textContent), 'a value computed from it follows');
await p.click('#order');
same(p.text('main p'), 'Ordered: 1', "a server function's answer");
same(p.find('input').value, 'Ordered: 1', 'an attribute follows state');
await p.type('input', 'typed');
same(p.text('main p'), 'typed', 'typing changes state');
same(p.all('ul li').map(e => e.textContent), ['One', 'Two'], 'a list of the server');
for (let i = 0; i < 3; i++) await p.click('#more');
same(p.all('ol li').map(e => e.textContent), ['One x 4', 'Two x 4'], 'a list that the browser draws');
await p.click(p.all('ol li')[1]);
same(p.text('main p'), 'Two', 'a handler in a list knows its item');
check(!p.html.includes('hush'), 'what the server ruled out is not in the page');
same(p.errors, [], 'no errors in the browser');
p.close();

same((await rpc(s, 'orderTickets', [3])).json, { ok: true, result: 'Ordered: 3' }, 'the function by itself');
same((await rpc(s, 'orderTickets', [21])).status, 422, 'its own refusal');
await s.stop();

const readme = fs.readFileSync(path.join(ROOT, 'README.md'), 'utf8').match(/```fsharp\n([^]*?)```/)[1];
const r = await serve(app('readme', { 'ui/pages/index.lfs': readme }), { command: 'dev' });
const q = await open(r, '/');
await q.click(q.all('button')[0]); await q.click(q.all('button')[1]);
same(q.all('main p').map(e => e.textContent), ['3 tickets', 'Ordered: 3'], "the README's page, in a file with the other extension");
same(q.errors, [], 'without errors');
q.close();
await r.stop();
done('core');
