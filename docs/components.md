# Components

## Markup

Markup is an expression. `{ }` in it holds F#: a value, a condition, a list. Text is escaped, always.

```fsharp
// ui/components/Greeting.lynfs
type Person = { name: string; admin: bool }

let Greeting (person: Person option) (children: LynNode) =
    let kind = match person with Some p when p.admin -> "admin" | _ -> "guest"
    <section class={$"greeting {kind}"}>
        <h2>Hello, {match person with Some p -> p.name | None -> "World"}!</h2>
        {if person.IsSome then <p>Welcome back.</p>}
        {children}
    </section>
```

- An attribute is a text in quotes, or F# in braces: `<a href={address}>`. An attribute that is `false` or `None` is left
  out.
- `{if ... then ...}` needs no `else` when it stands right behind the brace. `{for x in list -> ...}` draws a list.
- `<>...</>` puts several elements where one value is asked for.
- `{" "}` is a space between two elements on different lines.
- A `style` is written as CSS: `style={$"color:{color}"}`.
- Comments in braces are F#'s: `{(* like this *)}`.

A component's parameters are what its tag takes, by their names. One of the type `... option` may be left out. What
stands between the tags is the parameter `children`.

## State and handlers

```fsharp
// ui/pages/index.lynfs
open Ui.Components.Greeting

type Note = { id: int; text: string; urgent: bool }

let notes = [ { id = 1; text = "Water the plants"; urgent = true }; { id = 2; text = "Read a book"; urgent = false } ]

[<Rpc>]
[<Public>]
let checkNote (text: string) : string =
    if text.Trim() = "" then fail 422 "A note needs a text."
    text.Trim()

let Counter (start: int) (step: int option) =
    let step = defaultArg step 1
    let count = state start
    let times = count * step
    <p class="counter"><button onClick={fun _ -> count <- count + 1}>+</button> <output>{count} x {step} = {times}</output></p>

[<Page "/">]
let Index () =
    let onlyUrgent = state false
    let draft = state ""
    let added: string list = state []
    let problem = state ""
    let shown = notes |> List.filter (fun n -> not onlyUrgent || n.urgent)

    let add () =
        try
            added <- added @ [ checkNote draft ]
            draft <- ""
            problem <- ""
        with e -> problem <- e.Message

    <main>
        <Greeting person={Some { name = "Ada"; admin = true }}><em>This is a sample.</em></Greeting>
        <Greeting person={None}><em>For everybody.</em></Greeting>
        <Counter start={1} step={5} />
        <Counter start={10} />

        <label><input type="checkbox" checked={onlyUrgent} onChange={fun e -> onlyUrgent <- e.checked} /> Only urgent ones</label>
        <ul>{for n in shown -> <li key={n.id} class={if n.urgent then "urgent" else ""}>{n.text}</li>}</ul>

        <form onSubmit={fun _ -> add ()}>
            <input value={draft} onInput={fun e -> draft <- e.value} aria-label="Note" />
            <button>Add</button>
        </form>
        {if problem <> "" then <p class="problem">{problem}</p>}
        <ol>{for a in added -> <li>{a}</li>}</ol>
    </main>
```

- Only `state`, `context` and `live` make something that the page follows. A `let` that is computed from them follows too.
- State changes in handlers only, with `<-`: in `onClick={fun _ -> ...}`, or in a function of the component that a handler
  calls. Anything else is a compile error. It needs no `mutable`.
- A list is replaced, not changed: `added <- added @ [ text ]`.
- A list's elements need a `key` when they can move, be added or be removed: a field keeps its text and its focus then.
- A form is not sent by the browser when it has an `onSubmit`.
- `match` works in markup, also over state: each case draws its own elements.

A handler can call a function with `[<Rpc>]` as if it were local. What the function refuses arrives as an exception:
`e.Message` is what `fail` said, and `fieldErrors e` has the problems of `validate` by field. A server function that
returns a task is called with `await`: `answer <- await (orderTickets 2)`.

## Handlers as parameters

```fsharp
// ui/components/Stars.lynfs
let Stars (value: int) (onRate: int -> unit) =
    <span class="stars">{for n in 1 .. 5 -> <button key={n} onClick={fun _ -> onRate n}>{if n <= value then "★" else "☆"}</button>}</span>
```

```fsharp
// ui/pages/rate.lynfs
[<Page "/rate">]
let Rate () =
    let stars = state 3
    let rate n = stars <- n
    <main><Stars value={stars} onRate={rate} /><p>{stars} of 5</p></main>
```

The name of such a parameter begins with `on`.

## Functions that both sides use

A function of yours runs on the server. With `[<Shared>]` the browser may run it too, in handlers and in markup that
follows state. Everybody can read its code there.

```fsharp
// ui/pages/price.lynfs
[<Shared>]
let euros (cents: int) : string = sprintf "%d.%02d EUR" (cents / 100) (cents % 100)

[<Page "/price">]
let Price () =
    let pieces = state 1
    <main><button onClick={fun _ -> pieces <- pieces + 1}>One more</button><p>{euros (pieces * 390)}</p></main>
```

## Asking an address

`[<Rpc>]` functions are the simple way to the server. For an address that is there anyway, and for an upload whose progress
the page shows, there are `call` and `callOn`.

```fsharp
// ui/api/files.lynfs
module Files

type Saved = { name: string; bytes: int }

[<Route "/api/time">]
[<Public>]
let time (zone: string) = {| zone = zone; now = System.DateTime.UtcNow.ToString "o" |}

[<Route("/api/files", "POST")>]
[<Public>]
[<RateLimit(20, 60)>]
let saveFile (file: Upload) : Saved =
    if isNull file then fail 422 "Choose a file."
    file.Validate(1_000_000L, "text/plain") |> ignore
    { name = file.SafeName(); bytes = file.Bytes.Length }
```

```fsharp
// ui/pages/upload.lynfs
type Time = { zone: string; now: string }

[<Page "/upload">]
let UploadPage () =
    let zone = state "UTC"
    let time = call<Time> $"/api/time?zone={urlEncode zone}"
    let upload = callOn<Files.Saved> "POST" "/api/files"
    let send (e: LynEvent) =
        match e.target.file with
        | Some f -> upload.send f
        | None -> ()

    <main>
        <p id="time">{match time.data with Some t -> t.zone | None -> "..."}</p>
        <button onClick={fun _ -> zone <- "Asia/Manila"; time.run ()}>Manila</button>
        <input type="file" onChange={fun e -> send e} aria-label="File" />
        {if upload.loading then <progress value={upload.progress} max="100"></progress>}
        {match upload.data with
         | Some s -> <p id="saved">{s.bytes} bytes are kept as {s.name}</p>
         | None -> <></>}
        {match upload.error with
         | Some e -> <p id="error">{e}</p>
         | None -> <></>}
    </main>
```

`call` asks as soon as the page is there, `callOn` when a handler calls `run()` or `send(...)`. `send` takes a record, a
map, a list or a file; a file arrives as the parameter `file`, and an endpoint with one record as its parameter gets the
record. The page follows `data`, `loading`, `status`, `progress`, `error` and `code`.

## State that components share

`context` is state with a name. Every component that asks for the name has the same value, also one in the layout and
one on the page.

```fsharp
// ui/components/Cart.lynfs
let CartCount () =
    let cart: string list = context "cart" []
    <span class="cart">{cart.Length} in the cart</span>

let AddToCart (name: string) =
    let cart: string list = context "cart" []
    <button class="add" onClick={fun _ -> cart <- cart @ [ name ]}>Add {name}</button>
```

```fsharp
// ui/pages/shop.lynfs
[<Page "/shop">]
let Shop () = <main><CartCount /><AddToCart name="Tea" /><AddToCart name="Mug" /></main>
```

## Files and modules

A file is a module. `ui/components/Cart.lynfs` is `Ui.Components.Cart` unless its first line says another name, as
`module Files` above. Components are found by their names in every file; everything else is used as in F#, with
`Files.Saved` or `open Files`.
