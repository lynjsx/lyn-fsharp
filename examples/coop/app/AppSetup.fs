module AppSetup

open System
open Lyn

let private createTables () =
    for sql in
        [ "CREATE TABLE IF NOT EXISTS users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL UNIQUE, password TEXT NOT NULL, role TEXT NOT NULL)"
          // The book: a row is never changed. A balance is the sum of its rows. Amounts are cents
          "CREATE TABLE IF NOT EXISTS entries (id INTEGER PRIMARY KEY, member_id INTEGER NOT NULL, account TEXT NOT NULL, amount INTEGER NOT NULL, note TEXT NOT NULL,
            by_id INTEGER NOT NULL, day TEXT NOT NULL)"
          "CREATE INDEX IF NOT EXISTS entries_by_member ON entries (member_id, account)"
          "CREATE TABLE IF NOT EXISTS loans (id INTEGER PRIMARY KEY, member_id INTEGER NOT NULL, amount INTEGER NOT NULL, months INTEGER NOT NULL, purpose TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'waiting', decided_by INTEGER, day TEXT NOT NULL)" ] do
        Db.run sql |> ignore

let private seed () =
    // Without a password for the demo nobody can sign in to these: it is one that nobody knows then
    let password = Auth.hashPassword (if Demo.password = "" then $"{Guid.NewGuid()}{Guid.NewGuid()}" else Demo.password)
    for name, role in [ "Tessa Moor", "treasurer"; "Bram Okoye", "board"; "Lena Fuchs", "member"; "Omar Haddad", "member" ] do
        let email = (Array.head (name.Split ' ')).ToLowerInvariant() + "@harbor.example"
        Db.insertRow ("users", {| name = name; email = email; password = password; role = role |}) |> ignore
    for memberId, month, cents in [ 3, 1, 50_000; 3, 2, 25_000; 4, 1, 120_000; 4, 3, -20_000; 2, 1, 80_000 ] do
        let note = if cents > 0 then "Paid in" else "Paid out"
        Db.insertRow ("entries", {| member_id = memberId; account = "savings"; amount = cents; note = note; by_id = 1; day = $"2026-0{month}-05" |}) |> ignore
    Db.insertRow ("loans", {| member_id = 4; amount = 150_000; months = 12; purpose = "A new boiler"; day = "2026-03-10" |}) |> ignore

/// Runs once, before the first request: sessions, tables, who may do what.
let configure (app: LynApp) =
    Setup.sessions app
    createTables ()
    if (Db.rows "SELECT id FROM users LIMIT 1").IsEmpty then Db.transaction seed

    Permissions.define "money.record" "Record what is paid in and out" "money"
    Permissions.define "loans.decide" "Decide about loans" "loans"
    Permissions.define "admin.access" "Open Lyn Admin" "admin"
    Permissions.resolve (fun user ->
        match user |> Option.map (fun u -> u.text "role") with
        | Some "treasurer" -> [ "money.record"; "admin.access" ]
        | Some "board" -> [ "loans.decide" ]
        | _ -> [])
    // The treasurer may open Lyn Admin, in production too
    Setup.admin "admin.access" app
