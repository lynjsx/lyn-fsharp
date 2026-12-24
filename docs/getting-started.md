# Getting started

You need the .NET SDK 11.0, and the `sqlite3` program for a database. How to get the `lynfs` command is in the [README](../README.md#try-it).

```sh
lynfs new my-app
lynfs dev my-app
```

Open http://127.0.0.1:8080. When you save a file, the page shows the change a moment later. A mistake is shown on the
page and in the terminal, with its file, line and column.

## What is in the folder

| | |
| --- | --- |
| `ui/pages/` | A file is a page: `about.lynfs` is `/about`, `tasks/[id].lynfs` is `/tasks/7`. `layout.lynfs` is around them |
| `ui/components/` | Components that pages use |
| `app/` | Ordinary F#. `AppSetup.fs` runs once when the app starts |
| `database/` | The SQLite file, and `migrations/` |
| `public/` | Files that are sent as they are |
| `lyn.json` | [Settings](cli.md#lynjson) |
| `.env` | Secrets of this computer. It isn't put into Git |

`lynfs new` also takes `--minimal` (one page), `--api` (endpoints without pages) and `--saas` (accounts and projects).
There is no `.fsproj` file, and no list of files to keep in order: Lyn finds the order itself.

## A page

A component is a function that returns markup. Its name begins with a capital letter.

```fsharp
// ui/pages/index.lynfs
[<Rpc>]
[<Public>]
let orderTickets (quantity: int) : string =
    if quantity < 1 || quantity > 20 then fail 422 "One order is for 1 to 20 tickets."
    $"Ordered: {quantity}"

[<Page "/">]
let Tickets () =
    let quantity = state 2
    let answer = state ""
    let total = quantity * 25

    <main>
        <button onClick={fun _ -> quantity <- quantity - 1} disabled={quantity = 1}>-</button>
        <b>{quantity}</b>
        <button onClick={fun _ -> quantity <- quantity + 1}>+</button>
        <p>Total: {total}</p>
        <button onClick={fun _ -> answer <- orderTickets quantity}>Order</button>
        {if answer <> "" then <p class="answer">{answer}</p>}
    </main>
```

The server draws the page, so it can be read before any script runs. The browser then gets a small script for what
changes. `state` makes a value that the page follows, and `total` follows because it is computed from it.
`orderTickets` runs on the server; the handler waits for its answer.

F# reads a file from top to bottom, so a function stands above the component that uses it. The page is the last
component of its file.

`lynfs compile --js FILE` prints the JavaScript that a file becomes, and without `--js` the F#.

Next: [Components](components.md).
