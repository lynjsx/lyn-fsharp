# Lyn F#

Web apps in F#: components with markup, state in the browser and functions on the server, in one `.lynfs` file.
There is no JavaScript to write, no Node.js to install and no project file to keep.

**0.1.0, incubating: early, not security-reviewed, may change.** Don't put it on the internet with data that matters. It
is a port of [Lyn](https://lynjsx.com). It needs the .NET SDK 11.0 (made and tested with 11.0.101), whose F# compiler it
uses. Its server part is the one of [Lyn C#](https://github.com/lynjsx/lyn-cs) 0.9.0.

```fsharp
// ui/pages/index.lynfs
type Item = { id: int; name: string }

let items = [ { id = 1; name = "Balcony" }; { id = 2; name = "Front row" } ]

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

    <main>
        <p>{quantity} {label}</p>
        <button onClick={fun _ -> quantity <- quantity + 1}>One more</button>
        <button onClick={fun _ -> answer <- orderTickets quantity}>Order</button>
        {if answer <> "" then <p>{answer}</p>}
        <ul>{for item in items -> <li>{item.name}</li>}</ul>
    </main>
```

The server draws the page. The browser gets a small script for what changes: here `quantity`, `answer` and what is
computed from them. `orderTickets` runs on the server; the handler calls it as if it were local. The files are checked
by F#'s own compiler, so a wrong type or name is an error at its line, in markup too.

## Try it

You need the .NET SDK 11.0 and `make`, on Linux or macOS, and the `sqlite3` program for apps with a database (macOS has it;
on Debian and Ubuntu it is `apt install sqlite3`).

```sh
git clone https://github.com/lynjsx/lyn-fsharp
cd lyn-fsharp
make
bin/lynfs new ../my-app
bin/lynfs dev ../my-app
```

Then open http://127.0.0.1:8080. With `lyn-fsharp/bin` in your `PATH` the command is `lynfs` everywhere. The
[guides](docs/README.md) begin with [Getting started](docs/getting-started.md), and there are six finished apps in
[examples/](examples): `bin/lynfs dev examples/kanban` starts one.

Files may end in `.lfs` instead of `.lynfs`; it is the same language.

## How it works

- Only `state` makes something reactive. A `let` that is computed from state follows it. State changes in handlers only,
  with `<-`.
- Handlers and markup that follows state run in the browser. What the browser part doesn't have of F#'s library is a
  compile error, not a surprise.
- A function runs in the browser only when it says `[<Shared>]`. A function that the browser may ask the server for says
  `[<Rpc>]`, with `[<Public>]`, `[<Auth>]` or `[<Permission "...">]` for who may.
- Only what the browser code reads goes into the page. What the server ruled out, as in `if admin && opened`, stays there.
- F# reads files in order; Lyn finds that order itself.

## What works and what is missing

Works and is tested: components, state, handlers and reactive markup, server functions, endpoints, pages and layouts,
sessions and permissions, SQLite with migrations, live pages, the queue and the schedule, uploads, mail and the cache;
source maps, so that the tools of a browser show your F#; the `lynfs` command with `new`, `dev`, `check`, `build` and the
rest; Lyn Studio and Lyn Admin; and a [language server](docs/editors.md).

Missing: an extension for VS Code, NuGet packages, releases. Other databases than SQLite, S3 and Redis are in the
server part but haven't been tried from F#. The whole list is in [Limits](docs/limits.md).

## Working on it

The tests open the pages in jsdom, so they need Node.js 22 or newer:

```sh
npm ci --ignore-scripts
make test
```

`make test-lsp` runs one suite. The compiler is in `src/lynfs`, the library that apps see in `src/Lyn`, the server part in `server/`
([what was changed in it](server/CHANGES.md)), and what pages load in `runtime/`.

## License

MIT, see [LICENSE](LICENSE).
