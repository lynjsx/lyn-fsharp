module AppSetup

open System
open Lyn

let private createTables () =
    for sql in
        [ "CREATE TABLE IF NOT EXISTS users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL UNIQUE, password TEXT NOT NULL, role TEXT NOT NULL)"
          "CREATE TABLE IF NOT EXISTS threads (id INTEGER PRIMARY KEY, category TEXT NOT NULL, title TEXT NOT NULL, user_id INTEGER NOT NULL, created TEXT NOT NULL,
            active TEXT NOT NULL, locked INTEGER NOT NULL DEFAULT 0, solution_id INTEGER)"
          "CREATE TABLE IF NOT EXISTS posts (id INTEGER PRIMARY KEY, thread_id INTEGER NOT NULL, user_id INTEGER NOT NULL, body TEXT NOT NULL, created TEXT NOT NULL, hidden INTEGER NOT NULL DEFAULT 0)"
          "CREATE INDEX IF NOT EXISTS posts_by_thread ON posts (thread_id)"
          "CREATE TABLE IF NOT EXISTS likes (post_id INTEGER NOT NULL, user_id INTEGER NOT NULL, PRIMARY KEY (post_id, user_id))" ] do
        Db.run sql |> ignore

let private seed () =
    // Without a password for the demo nobody can sign in to these: it is one that nobody knows then
    let password = Auth.hashPassword (if Demo.password = "" then $"{Guid.NewGuid()}{Guid.NewGuid()}" else Demo.password)
    for name, role in [ "Ada Brandt", "admin"; "Milo Reyes", "moderator"; "Nora Kim", "member"; "Sam Field", "member" ] do
        let email = (Array.head (name.Split ' ')).ToLowerInvariant() + "@commons.example"
        Db.insertRow ("users", {| name = name; email = email; password = password; role = role |}) |> ignore

    let mutable minute = 0
    let now () =
        minute <- minute + 1
        $"2026-01-05 09:%02d{minute}"
    let thread (category: string) (title: string) (posts: (int * string) list) =
        let at = now ()
        let id = int (Db.insertRow ("threads", {| category = category; title = title; user_id = fst posts.Head; created = at; active = at |}))
        id, [ for user, body in posts -> int (Db.insertRow ("posts", {| thread_id = id; user_id = user; body = body; created = now () |})) ]

    let rules, _ = thread "news" "Welcome, and how we talk here" [ 1, "Be kind, stay on the subject, and say what you tried.\n\nQuestions go into Help." ]
    Db.updateRow ("threads", rules, {| locked = true |}) |> ignore
    let filter, answers =
        thread "help" "How do I keep a filter in the address?"
            [ 3, "I want to send a colleague the list as I see it."
              4, "Read it with Page.query and make the filters links."
              2, "A form with method=\"get\" does it too." ]
    Db.updateRow ("threads", filter, {| solution_id = answers[1] |}) |> ignore
    Db.insertRow ("likes", {| post_id = answers[1]; user_id = 3 |}) |> ignore
    thread "show" "A reading list for our book club" [ 4, "Forty lines, one table. It shows who has which book."; 3, "Nice! Does it send reminders?" ] |> ignore

/// Runs once, before the first request: sessions, tables, who may do what.
let configure (app: LynApp) =
    Setup.sessions app
    createTables ()
    if (Db.rows "SELECT id FROM users LIMIT 1").IsEmpty then Db.transaction seed

    Permissions.define "posts.moderate" "Lock threads and hide posts" "posts"
    Permissions.define "admin.access" "Open Lyn Admin" "admin"
    Permissions.resolve (fun user ->
        match user |> Option.map (fun u -> u.text "role") with
        | Some "admin" -> [ "posts.moderate"; "admin.access" ]
        | Some "moderator" -> [ "posts.moderate" ]
        | _ -> [])
