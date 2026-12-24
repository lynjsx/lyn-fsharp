// What a page can do, each in jsdom; and what the compiler says about mistakes, at which line and column.
import fs from 'node:fs';
import path from 'node:path';
import { app, ask, check, done, open, rpc, run, same, serve, TMP } from './lib.mjs';

const s = await serve(app('language', {
  'ui/components/Kit.lynfs': `
/// A button that calls what it gets
let Press (label: string) (onPress: unit -> unit) = <button class="press" onClick={onPress}>{label}</button>
let Pick (options: string list) (onPick: string -> unit) = <ul class="pick">{for o in options -> <li key={o} onClick={fun _ -> onPick o}>{o}</li>}</ul>
let Frame (title: string) (footer: LynNode option) (children: LynNode) = <section><h2>{title}</h2><div class="in">{children}</div>{footer}</section>
let Folding (title: string) (children: LynNode) =
    let opened = state false
    <div class="folding">
        <h3 onClick={fun _ -> opened <- not opened}>{title}</h3>
        {if opened then <div class="body">{children}</div>}
    </div>
let Badge () =
    let cart = context "cart" ([]: string list)
    <span class="badge">{cart.Length}</span>
`,
  'ui/pages/index.lynfs': `
[<Page "/">]
let Parts () =
    let n = state 1
    let picked = state "none"
    let add by = n <- n + by
    let double = n * 2
    Page.title $"Parts {n}"
    <main>
        <Press label="one more" onPress={fun () -> n <- n + 1} />
        <button id="ten" onClick={fun _ -> add 10}>ten</button>
        <Pick options={[ "a"; "b" ]} onPick={fun o -> picked <- o} />
        <p id="picked">{picked}</p>
        <Frame title="Alive in children" footer={<i id="double">{double}</i>}><b id="n">{n}</b><button id="in" onClick={fun _ -> n <- n - 1}>less</button></Frame>
        <Folding title={$"Folding {n}"}><em>{n}</em></Folding>
        {if n > 2 then <Folding title="second"><u>x</u></Folding>}
    </main>`,
  'ui/pages/shop.lynfs': `
[<Page "/shop">]
let Shop () =
    let cart = context "cart" ([]: string list)
    <main><Badge /><button onClick={fun _ -> cart <- cart @ [ "x" ]}>buy</button><Badge /></main>`,
  'ui/pages/form.lynfs': `
type Order = { name: string; amount: int; notes: string list; gift: bool; from: string option }

[<Rpc; Public>]
let save (order: Order) =
    validate [ "name", order.name, "required|max:5" ]
    { order with amount = order.amount * 2; gift = true }

[<Rpc; Public>]
let totals (prices: Map<string, float>) = prices |> Map.map (fun _ v -> v * 2.0)

[<Rpc; Public>]
let wide (x: int64) = x + 1L

[<Page "/form">]
let OrderForm () =
    let answer = state (None: Order option)
    let problems = state (Map.empty: Map<string, string>)
    let busy = state false
    <form onSubmit={fun e ->
        e.preventDefault ()
        busy <- true
        let f = e.form ()
        try
            try
                problems <- Map.empty
                let amount = f |> Map.tryFind "amount" |> Option.map int |> Option.defaultValue 0
                answer <- Some(save { name = Map.find "name" f; amount = amount; notes = [ "web" ]; gift = false; from = None })
            with e -> problems <- fieldErrors e
        finally
            busy <- false
    }>
        <input name="name" value="" /><input name="amount" value="3" />
        {for KeyValue(k, v) in problems -> <p class="problem" key={k}>{k}: {v}</p>}
        {match answer with
         | Some a -> <p id="answer">{a.name} x {a.amount} {String.concat "," a.notes} {if a.gift then "gift" else ""}</p>
         | None -> <></>}
        <button disabled={busy}>Send</button>
    </form>`,
  'ui/pages/more.lynfs': `
open Ui.Pages.Form

[<Rpc; Public>]
let echo (x: string) = $"<{x}>"
[<Rpc; Public>]
let broken () : string = fail 409 "not now"
[<Rpc; Public>]
let later (x: int) = task { return x + 1 }
[<Rpc; Public>]
let say (what: string option) = defaultArg what "nothing"

[<Page "/more">]
let More () =
    let log = state ([]: string list)
    let prices = state (Map.ofList [ "2", 1.5; "a", 2.0 ])
    let big = state 9007199254740993L
    let text = state ""
    let count = state 0
    let many _ =
        let mutable out = []
        for i in 1 .. 3 do
            if i <> 2 then out <- out @ [ echo (string i) ]
        for x in [ "x"; "y" ] do
            if x <> "y" then out <- out @ [ echo x ]
        log <- [ for x in [ "a"; "b" ] -> x + x ] @ out
    <main onMount={fun _ -> log <- log @ [ "mounted" ]}>
        <button id="many" onClick={many}>many</button>
        <button id="map" onClick={fun _ -> prices <- totals prices}>map</button>
        <button id="wide" onClick={fun _ -> big <- wide big}>wide</button>
        <button id="fails" onClick={fun _ -> try text <- broken () with e -> text <- e.Message}>fails</button>
        <button id="later" onClick={fun _ -> count <- await (later count)}>later</button>
        <button id="say" onClick={fun _ ->
            let a = say None
            let b = say (Some "b")
            text <- a + b}>say</button>
        <button id="both" onClick={fun e ->
            match text, e.shiftKey with
            | "", _ -> text <- "empty"
            | t, false when t.Length > 3 -> text <- "long"
            | _ -> text <- "?"}>both</button>
        <p id="log">{log |> String.concat "|"}</p><p id="prices">{[ for KeyValue(k, v) in prices -> $"{k}={v}" ] |> String.concat ", "}</p><p id="big">{big}</p><p id="text">{text}</p><p id="count">{count}</p>
    </main>`,
  'ui/pages/wizard.lynfs': `
[<Page "/wizard">]
let Wizard () =
    let step = state 1
    let start = 5
    let rest = start - step
    match step with
    | 1 -> <main><h1>One</h1><button onClick={fun _ -> step <- 2}>next</button></main>
    | 2 -> <main><h1>Two {rest}</h1><button onClick={fun _ -> step <- step + 1}>next</button><Folding title="f"><b>x</b></Folding></main>
    | _ -> <main><h1>Done</h1></main>`,
  'ui/pages/live.lynfs': `
let orders = System.Collections.Concurrent.ConcurrentQueue [ "first" ]
[<Rpc; Public>]
let listOrders (most: int) = orders |> Seq.truncate most |> List.ofSeq
[<Rpc; Public>]
let order (x: string) =
    orders.Enqueue x
    liveNotify "orders"
[<Page "/live">]
let Live () =
    let list = live "orders" (listOrders 3)
    <main><ul>{for x in list -> <li key={x}>{x}</li>}</ul><button onClick={fun _ -> order "next"}>order</button></main>`,
  'ui/pages/weather.lynfs': `
type Weather = { city: string; degrees: float; days: int list }
[<Route "/api/weather">]
let weather (city: string) = { city = city; degrees = 21.5; days = [ 1; 2 ] }
[<Route("/api/weather", "POST")>]
let report (city: string) (degrees: float) = { city = city.ToUpper(); degrees = degrees; days = [] }
[<Page "/weather">]
let WeatherPage () =
    let city = state "Bern"
    let now = call<Weather> $"/api/weather?city={urlEncode city}"
    let send = callOn<Weather> "POST" "/api/weather"
    <main>
        <button id="city" onClick={fun _ -> city <- "Genf & Co"; now.run ()}>x</button>
        <button id="send" onClick={fun _ -> send.send {| city = city; degrees = 3.5 |}}>x</button>
        <p id="now">{if now.loading then "..." else ""}{match now.data with Some w -> $"{w.city} {w.degrees} {w.days.Length}" | None -> "-"}</p>
        <p id="sent">{match send.data with Some w -> $"{w.city} {w.degrees}" | None -> send.status}</p>
    </main>`,
  'ui/pages/tasks/[id].lynfs': 'let Task (id: int) (tab: string option) = <main><b>{id + 1}</b><i>{defaultArg tab "info"}</i></main>',
  'ui/pages/old.lfs': `
let Old () =
    let on = state false
    <main><button onClick={fun _ -> on <- not on}>{if on then "on" else "off"}</button></main>`,
}));

let p = await open(s, '/');
same(p.errors, [], 'no errors on the first page');
await p.click('.press');
same([p.text('#n'), p.text('#double')], ['2', '4'], 'a handler that a component gets; markup in children is alive');
same(p.document.title, 'Parts 2', 'the title follows state');
await p.click('#ten'); await p.click('#in');
same(p.text('#n'), '11', 'a function of the component, with an argument');
await p.click(p.all('.pick li')[1]);
same(p.text('#picked'), 'b', 'a handler with a value');
await p.click('.folding h3');
same(p.text('.folding em'), '11', 'a component with its own state around markup that follows ours');
await p.click('.press');
same([p.text('.folding em'), p.text('.folding h3')], ['12', 'Folding 12'], '... keeps its state when we change');
same(p.all('.folding').length, 2, 'a component appears with state');
await p.click(p.all('.folding h3')[1]);
same(p.all('.folding u').length, 1, 'and is alive');
same(p.errors, [], 'no errors');
p.close();

p = await open(s, '/shop');
same(p.all('.badge').map(e => e.textContent), ['0', '0'], 'context from the server');
await p.click('button');
same(p.all('.badge').map(e => e.textContent), ['1', '1'], 'context changes everywhere');
same(p.errors, [], 'no errors with context');
p.close();

p = await open(s, '/form');
await p.submit('form');
check(/^name: /.test(p.text('.problem')), 'the problem of a field', p.text('.problem'));
p.find('[name=name]').value = 'Ada';
await p.submit('form');
same(p.text('#answer'), 'Ada x 6 web gift', 'a record goes to the server and comes back');
same([p.all('.problem').length, p.find('button').disabled], [0, false], 'finally ran');
same(p.errors, [], 'no errors in the form');
p.close();

p = await open(s, '/more');
same(p.text('#log'), 'mounted', 'onMount');
await p.click('#many'); await p.idle(30);
same(p.text('#log'), 'aa|bb|<1>|<3>|<x>', 'server functions in loops');
await p.click('#map');
same(p.text('#prices'), '2=3, a=4', 'a map keeps its order and its numbers');
await p.click('#wide');
same(p.text('#big'), '9007199254740994', 'an int64 that JavaScript would round');
await p.click('#fails');
same(p.text('#text'), 'not now', 'with knows what the server said');
await p.click('#later');
same(p.text('#count'), '1', 'a server function that returns a task');
await p.click('#say');
same(p.text('#text'), 'nothingb', 'an option as an argument');
await p.click('#both');
same(p.text('#text'), 'long', 'a match with a guard in a handler');
same(p.errors, [], 'no errors');
p.close();

p = await open(s, '/wizard');
await p.click('button');
same(p.text('h1'), 'Two 3', 'another page of a match on state');
await p.click('.folding h3');
same(p.all('.folding b').length, 1, 'a component in there is alive');
await p.click('button');
same(p.text('main'), 'Done', 'the last one');
same(p.errors, [], 'no errors');
p.close();

p = await open(s, '/live');
same(p.all('li').map(e => e.textContent), ['first'], 'live from the server');
check(p.html.includes('"rpc":"listOrders"') && p.html.includes('"args":[3]'), 'the page knows what to ask again');
same(p.errors, [], 'no errors with live');
p.close();

p = await open(s, '/weather');
await p.until(() => p.text('#now') === 'Bern 21.5 2', 'call() has its answer');
await p.click('#city');
await p.until(() => p.text('#now') === 'Genf & Co 21.5 2', 'call() asks again');
same(p.text('#sent'), 'idle', 'callOn waits');
await p.click('#send');
await p.until(() => p.text('#sent') === 'GENF & CO 3.5', 'and sends');
same(p.errors, [], 'no errors with call');
p.close();

same((await ask(s, '/tasks/41?tab=notes')).text.match(/<main>.*<\/main>/)?.[0], '<main><b>42</b><i>notes</i></main>', 'a page with a number in its address');
same((await ask(s, '/tasks/x')).status, 400, 'a number that is none');
p = await open(s, '/old'); await p.click('button'); same(p.text('button'), 'on', '.lfs is the same'); p.close();
same((await rpc(s, 'save', [{ name: 'Ada' }])).status, 400, 'a record that is not whole');
same((await rpc(s, 'save', [{ name: 'Ada', amount: 'x', notes: [], gift: false }])).status, 400, 'a number that is none is refused');
await s.stop();

// ----- a layout with a helper above it, elif without else, events in functions, rows of a list that follows state
{
  const s = await serve(app('rows', {
    'ui/pages/layout.lynfs': `let Hint () =
    let n = state 0
    <button id="hint" onClick={fun _ -> n <- n + 1}>{n}</button>
let Layout (children: LynNode) = <div class="frame"><Hint />{children}</div>`,
    'ui/pages/index.lynfs': `type Job = { id: int; status: string; who: string }
[<Rpc>]
[<Public>]
let jobs () : Job list = [ { id = 1; status = "waits"; who = "" }; { id = 2; status = "done"; who = "Ada" }; { id = 3; status = "lost"; who = "" } ]

let Row (job: Job) (onOver: string -> unit) =
    let over (e: LynEvent) place =
        e.preventDefault ()
        onOver place
    <i onDragOver={fun e -> over e $"row {job.id}"}>{job.id}</i>

let List (decides: bool) =
    let list = live "jobs" (jobs ())
    let show = state "all"
    let place = state ""
    let shown = list |> List.filter (fun j -> show = "all" || j.status = show)
    let enter (e: LynEvent) name =
        if decides then
            e.preventDefault ()
            place <- name
    <main onDragOver={fun e -> enter e "main"}>
        <b id="place">{place}</b>
        <button id="done" onClick={fun _ -> show <- "done"}>done</button>
        {for i, j in List.indexed shown ->
            <p key={j.id}>{i} {if j.status = "waits" && decides then <u>decide</u>
                               elif j.who <> "" then <em>{j.who}</em>} <Row job={j} onOver={fun name -> place <- name} /></p>}
    </main>
[<Page "/">]
let Home () = <List decides={true} />` }));
  const p = await open(s, '/');
  const over = async e => { const event = new p.window.Event('dragover', { bubbles: false, cancelable: true }); e.dispatchEvent(event); await p.idle(20); return event.defaultPrevented; };
  same([p.all('.frame #hint').length, p.all('p').map(e => e.textContent.trim().replace(/ +/g, ' '))], [1, ['0 decide 1', '1 Ada 2', '2 3']], 'the last component is the layout, and elif needs no else');
  same([await over(p.find('main')), p.text('#place')], [true, 'main'], 'a function that is given the event');
  same([await over(p.all('i')[1]), p.text('#place')], [true, 'row 2'], 'also in a component that the browser draws');
  await p.click('#done'); await p.click('#hint');
  same([p.all('p').map(e => e.textContent.trim()), p.text('#hint'), p.errors], [['0 Ada 2'], '1', []], 'rows of a list that follows state');
  p.close(); await s.stop();
}

// ----- what only a browser can do
{
  const s = await serve(app('browser', {
    'ui/pages/index.lynfs': `[<Page "/">]
let P () =
    let said = state ""
    <main>
        <button id="save" onClick={fun _ -> Browser.save "k" $"v{said.Length}"; said <- Browser.load "k" |> Option.defaultValue "none"}>a</button>
        <button id="forget" onClick={fun _ -> Browser.forget "k"; said <- Browser.load "k" |> Option.defaultValue "none"}>b</button>
        <button id="ask" onClick={fun _ -> if Browser.confirm "Sure?" then said <- "sure" else said <- "not sure"}>c</button>
        <button id="focus" onClick={fun _ -> Browser.focus "field"}>d</button>
        <button id="later" onClick={fun _ -> Browser.after 20 (fun () -> said <- "later")}>e</button>
        <button id="go" onClick={fun _ -> Browser.navigate "/two"}>f</button>
        <button id="away" onClick={fun _ -> Browser.navigate "https://example.com/"}>g</button>
        <input id="field" /><b>{said}</b>
    </main>`, 'ui/pages/two.lynfs': 'let Two () = <h1>Two</h1>', 'ui/pages/layout.lynfs': 'let Layout (children: LynNode) = <div>{children}</div>' }));
  const p = await open(s, '/');
  await p.click('#save'); same(p.text('b'), 'v0', 'Browser.save and load');
  await p.click('#forget'); same(p.text('b'), 'none', 'Browser.forget');
  p.window.confirm = q => q === 'Sure?';
  await p.click('#ask'); same(p.text('b'), 'sure', 'Browser.confirm');
  await p.click('#focus'); await p.idle(); same(p.document.activeElement.id, 'field', 'Browser.focus');
  await p.click('#later'); await p.until(() => p.text('b') === 'later', 'Browser.after');
  await p.click('#away'); check(p.errors.length === 1 && /stays on this site/.test(p.errors.pop()) && p.find('b'), 'Browser.navigate goes to no other site');
  await p.click('#go'); await p.until(() => p.find('h1')?.textContent === 'Two', 'Browser.navigate');
  same(p.errors, [], 'and no errors');
  p.close(); await s.stop();
}

// ----- mistakes: where they are, and in words that help
const P = body => `let P () =\n    let n = state 0\n    ${body}`;
const bad = {
  'state in the page': ['let P () =\n    let n = state 0\n    n <- 5\n    <p>{n}</p>', '3:5', /State changes in handlers only.*n <- /],
  'an unknown name': ['let P () =\n    <p>\n        {missing}\n    </p>', '3:10', /'missing' is not defined/],
  'a wrong type in a handler': [P('<p onClick={fun _ -> n <- "x"}>{n}</p>'), '3:31', /int.*string|string.*int/],
  'the wrong type for a component': ['let Q (n: int) = <b>{n}</b>\nlet P () = <Q n="x" />', '2:15', /int/],
  'a parameter that is missing': ['let Q (n: int) = <b>{n}</b>\nlet P () = <Q />', '2:12', /<Q> needs n/],
  'a parameter that is not there': ['let Q (n: int) = <b>{n}</b>\nlet P () = <Q n={1} m={2} />', '2:21', /has no.* m/],
  'a function of the server in a handler': ['let price () = 5\n' + P('<p onClick={fun _ -> n <- price ()}>{n}</p>'), '4:31', /price is a function of the server.*\[<Shared>\]/],
  'a library function that the browser lacks': ['let P () =\n    let n = state "a"\n    <p>{n.Normalize()}</p>', '3:9', /Normalize/],
  'a class of .NET in a handler': ['let P () =\n    let n = state "a"\n    <p onClick={fun _ -> n <- System.IO.File.ReadAllText "x"}>{n}</p>', '3:31', /File.ReadAllText/],
  'braces in quotes': ['let P (tone: string) = <p class="pill {tone}">x</p>', '1:39', /\{\$"\.\.\."\}/],
  'the browser while drawing': ['let P () =\n    let n = state ""\n    <p onClick={fun _ -> n <- "x"}>{n + (Browser.load "k").Value}</p>', '3:42', /handler/],
  'an rpc in markup that follows state': ['[<Rpc; Public>]\nlet now (x: int) = "1"\n' + P('<p onClick={fun _ -> n <- 1}>{now n}</p>'), '5:35', /now asks the server.*handler/],
  'a sum that follows state': ['let P () =\n    let l = state [ 1 ]\n    let mutable t = 0\n    for x in l do t <- t + x\n    <p onClick={fun _ -> l <- 1 :: l}>{t}</p>', '4:19', /t is changed while the page is drawn/],
  'a tag that is not closed': ['let P () =\n    <div>\n        <b>x</div>', '3:13', /<\/div> closes <b>.*<\/b>/],
  'markup without an end': ['let P () =\n    <div>\n', '2:5', /<div> is never closed/],
  'an unknown component': ['let P () = <Buton />', '1:12', /Buton/],
  'a component written below': ['let P () = <Q />\nlet Q () = <b>x</b>', '1:12', /written below, in line 2/],
  'a function written below': ['let P () = <b>{later ()}</b>\nlet later () = "x"', '1:16', /later is written below, in line 2/],
  'an Rpc without who': ['[<Rpc>]\nlet f () = 1\nlet P () = <p>x</p>', '1:3', /\[<Public>\].*\[<Auth>\]/],
  'a guard that guards nothing': ['[<Auth>]\nlet f () = 1\nlet P () = <p>x</p>', '1:3', /guards nothing/],
  'a misspelled guard': ['[<Rpc; Permision "x">]\nlet f () = 1\nlet P () = <p>x</p>', '1:8', /Permision/],
  'Page on a plain function': ['[<Page "/x">]\nlet f () = 1', '1:3', /A page is a component/],
  'an address without a slash': ['[<Page "x">]\nlet P () = <p>x</p>', '1:3', /begins with a slash/],
  'a handler in quotes': ['let P () = <p onclick="x()">x</p>', '1:15', /onClick=\{fun _ ->/],
  'a handler that is none': [P('<p onClick={"x"}>{n}</p>'), '3:17', /fun _ ->/],
  'a handler in a plain function': ['let row () = <p onClick={fun _ -> ()}>x</p>\nlet P () = <p>{row ()}</p>', '1:17', /belongs in a component/],
  'mutable state': ['let P () =\n    let mutable n = state 0\n    <p>{n}</p>', '2:9', /needs no mutable/],
  'state in a branch': ['let P () =\n    if true then\n        let n = state 0\n        <p>{n}</p>\n    else <p>x</p>', '3:17', /top of a component/],
  'state in a plain function': ['let f () =\n    let n = state 0\n    n + 1\nlet P () = <p>{f ()}</p>', '2:13', /belongs in a component/],
  'a type that markup cannot show': ['let P () = <p>{Map.ofList [ 1, 2 ]}</p>', '1:16', /can't show/],
  'a bool in markup': ['let P () = <p>{1 = 1}</p>', '1:16', /if x then/],
  'an int16 in a handler': ['let P () =\n    let n = state 1s\n    <p onClick={fun _ -> n <- n + 1s}>{n}</p>', '3:40', /int16/],
  'if without else': ['let P () = <p>{1 |> fun x -> if x = 1 then <b>x</b>}</p>', '1:44', /else/],
  'code that ends too early': ['let P () = <p>{1 + }</p>', '1:', /incomplete/],
  'an open bracket': ['let P () = <p>{(1 + 2}</p>', '1:22', /\) was expected/],
  'two props of one name': ['let P () = <p class="a" class="b">x</p>', '1:25', /twice/],
  'a component with server code in the browser': ['let load () = 1\nlet Q (n: int) =\n    let x = load ()\n    <b>{x}{n}</b>\n' + P('<div onClick={fun _ -> n <- n + 1}><Q n={n} /></div>'), '7:40', /<Q> here.*line 3.*load/],
  'a comparison instead of a change': [P('<p onClick={fun _ -> n = 5; n <- 1}>{n}</p>'), '3:26', /implicitly (ignored|discarded).*<-/],
  'a list that loses a part': ['let f l = [ for x in l -> x\n            if true then 1 ]\nlet P () = <p>{(f []).Length}</p>', '2:26', /implicitly/],
  'an own operator on state': ['type R = { mutable a: int }\nlet r = { a = 1 }\n' + P('<p onClick={fun _ -> r.a <- 2}>{n}</p>'), '5:26', /r|a/],
};
const only = process.argv[2];
for (const [what, [code, at, say]] of Object.entries(bad).filter(([k]) => !only || k.includes(only))) {
  const dir = app('bad', { 'ui/pages/bad.lynfs': code + '\n' });
  const { code: exit, out } = await run(['check', dir]);
  check(exit === 1 && out.includes(`bad.lynfs:${at}`) && say.test(out), `${what}: at ${at}`, `exit ${exit}: ` + out.split('\n').slice(0, 4).join('\n').replaceAll(TMP + '/', ''));
}
done('language');
