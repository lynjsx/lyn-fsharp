# Database

`"database": "database/app.sqlite"` in `lyn.json` is all that SQLite needs, besides the `sqlite3` program. The file is
made with the first query.

```fsharp
// database/migrations/M20260101000000_create_accounts.fs
module M20260101000000_create_accounts

open Lyn

let up () =
    Schema.create "accounts" (fun t ->
        t.Id()
            .String("name")
            .Integer("cents")
            .Timestamps())

let down () = Schema.drop "accounts"
```

`lynfs make:migration create_accounts` writes such a file, and `lynfs migrate` runs the ones that haven't run.
`lynfs migrate:rollback` undoes the last ones, `lynfs migrate:status` lists them.

```fsharp
// ui/pages/index.lynfs
type Account = { id: int; name: string; cents: int }

let accounts () = Db.query<Account> "SELECT id, name, cents FROM accounts ORDER BY id"

[<Rpc>]
[<Public>]
let openAccount (name: string) (cents: int) : Account list =
    Db.insertRow ("accounts", {| name = name; cents = cents |}) |> ignore
    accounts ()

[<Rpc>]
[<Public>]
let transfer (source: int) (target: int) (cents: int) : Account list =
    if cents <= 0 then fail 422 "An amount is more than nothing."
    Db.transaction (fun () ->
        // The condition is in the statement: two requests at the same time can't both take the last money
        if Db.run ("UPDATE accounts SET cents = cents - ? WHERE id = ? AND cents >= ?", cents, source, cents) = 0 then
            fail 422 "There isn't enough on the account."
        if Db.run ("UPDATE accounts SET cents = cents + ? WHERE id = ?", cents, target) = 0 then
            fail 404 "There is no such account.")
    accounts ()

[<Page "/">]
let Accounts () =
    let list = state (accounts ())
    let problem = state ""
    let move () =
        try
            list <- transfer 1 2 3000
            problem <- ""
        with e -> problem <- e.Message
    <main>
        <button class="open" onClick={fun _ -> list <- openAccount "Ada" 5000}>Open</button>
        <button class="move" onClick={fun _ -> move ()}>Move 30</button>
        <ul>{for a in list -> <li key={a.id}>{a.name}: {a.cents}</li>}</ul>
        <p class="problem">{problem}</p>
    </main>
```

| | |
| --- | --- |
| `Db.query<T>(sql, values...)` | The rows as records whose fields have the columns' names |
| `Db.first<T>(sql, values...)` | The first row, if there is one: an option |
| `Db.rows(sql, values...)` | The rows as they are: `row.text "name"`, `row.int "id"`, `row.bool "done"` |
| `Db.run(sql, values...)` | Runs a statement; how many rows it changed |
| `Db.insertRow(table, {\| name = name \|})` | The new row's id |
| `Db.updateRow(table, id, {\| name = name \|})`, `Db.deleteRow(table, id)` | How many rows were changed |
| `Db.transaction(fun () -> ...)` | All of it, or with an exception nothing |
| `Db.table("accounts").Where("cents", ">", 100).OrderBy("name").Get()` | A query in steps; `Db.read<T>` makes records of it |

A column that may be `NULL` is an `option` in the record.

**Values go behind the statement, never into its text.** `Db.query<Account>("... WHERE name = ?", name)` is safe;
`$"... WHERE name = '{name}'"` lets a visitor write SQL.

The server part has drivers for PostgreSQL, MySQL and SQL Server, from Lyn C#. They have not been tried with Lyn F#.
