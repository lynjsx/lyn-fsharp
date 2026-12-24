module Seed

open System
open Lyn

let createTables () =
    let make (sql: string) = Db.run sql |> ignore
    make """CREATE TABLE IF NOT EXISTS users (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, email TEXT NOT NULL UNIQUE,
        password TEXT NOT NULL, role TEXT NOT NULL, title TEXT NOT NULL, color TEXT NOT NULL, capacity INTEGER NOT NULL)"""
    make """CREATE TABLE IF NOT EXISTS projects (id INTEGER PRIMARY KEY AUTOINCREMENT, code TEXT NOT NULL UNIQUE, name TEXT NOT NULL, about TEXT NOT NULL,
        color TEXT NOT NULL, next_number INTEGER NOT NULL)"""
    make """CREATE TABLE IF NOT EXISTS columns (id INTEGER PRIMARY KEY AUTOINCREMENT, project_id INTEGER NOT NULL, name TEXT NOT NULL, color TEXT NOT NULL,
        most INTEGER NOT NULL, position INTEGER NOT NULL, done INTEGER NOT NULL)"""
    make """CREATE TABLE IF NOT EXISTS sprints (id INTEGER PRIMARY KEY AUTOINCREMENT, project_id INTEGER NOT NULL, name TEXT NOT NULL, goal TEXT NOT NULL,
        starts TEXT NOT NULL, ends TEXT NOT NULL, status TEXT NOT NULL)"""
    make """CREATE TABLE IF NOT EXISTS tasks (id INTEGER PRIMARY KEY AUTOINCREMENT, project_id INTEGER NOT NULL, column_id INTEGER NOT NULL, sprint_id INTEGER,
        code TEXT NOT NULL UNIQUE, title TEXT NOT NULL, about TEXT NOT NULL DEFAULT '', priority TEXT NOT NULL, kind TEXT NOT NULL, points INTEGER NOT NULL,
        owner_id INTEGER, due TEXT, position INTEGER NOT NULL)"""
    make """CREATE TABLE IF NOT EXISTS comments (id INTEGER PRIMARY KEY AUTOINCREMENT, task_id INTEGER NOT NULL, user_id INTEGER NOT NULL, body TEXT NOT NULL,
        created_at TEXT NOT NULL DEFAULT (datetime('now')))"""
    make """CREATE TABLE IF NOT EXISTS activity (id INTEGER PRIMARY KEY AUTOINCREMENT, who TEXT NOT NULL, what TEXT NOT NULL,
        created_at TEXT NOT NULL DEFAULT (datetime('now')))"""
    make "CREATE TABLE IF NOT EXISTS snapshots (sprint_id INTEGER NOT NULL, day TEXT NOT NULL, remaining INTEGER NOT NULL, total INTEGER NOT NULL, PRIMARY KEY (sprint_id, day))"
    make """CREATE TABLE IF NOT EXISTS exports (id INTEGER PRIMARY KEY AUTOINCREMENT, project TEXT NOT NULL, content TEXT NOT NULL,
        created_at TEXT NOT NULL DEFAULT (datetime('now')))"""

let private day (offset: int) = DateTime.Today.AddDays(float offset).ToString "yyyy-MM-dd"

type private Seeding(project: int, code: string, columns: int list, first: int) =
    let counts = Array.zeroCreate<int> columns.Length
    let mutable number = first
    member _.Project = project
    member _.Number = number
    member _.Task(column: int, sprint: int option, title: string, priority: string, kind: string, points: int, owner: int option, due: int, ?about: string) : int =
        number <- number + 1
        counts[column] <- counts[column] + 1
        int (Db.insertRow ("tasks",
                {| project_id = project; column_id = columns[column]; sprint_id = sprint; code = $"{code}-{number - 1}"; title = title; about = defaultArg about ""
                   priority = priority; kind = kind; points = points; owner_id = owner; due = day due; position = counts[column] - 1 |}))

let private user (password: string) (name: string) (role: string) (title: string) (color: string) (capacity: int) : int =
    let email = (Array.head (name.Split ' ')).ToLowerInvariant() + "@sprintflow.io"
    int (Db.insertRow ("users", {| name = name; email = email; password = password; role = role; title = title; color = color; capacity = capacity |}))

let private project (code: string) (name: string) (about: string) (color: string) (first: int) =
    let id = int (Db.insertRow ("projects", {| code = code; name = name; about = about; color = color; next_number = 0 |}))
    let columns =
        [ "Backlog", 0, "#94a3b8"; "Ready", 5, "#6366f1"; "In Progress", 3, "#f59e0b"; "In Review", 3, "#0ea5e9"; "Done", 0, "#10b981" ]
        |> List.mapi (fun i (title, most, color) -> int (Db.insertRow ("columns", {| project_id = id; name = title; color = color; most = most; position = i; ``done`` = (i = 4) |})))
    Seeding(id, code, columns, first)

let private sprint (p: Seeding) (name: string) (goal: string) (from: int) (status: string) : int =
    int (Db.insertRow ("sprints", {| project_id = p.Project; name = name; goal = goal; starts = day from; ends = day (from + 13); status = status |}))

let seed () =
    // Without a password of its own (see Demo) an account gets one that nobody knows
    let password = Auth.hashPassword (if Demo.password = "" then $"{Guid.NewGuid()}{Guid.NewGuid()}" else Demo.password)
    user password "Maya Chen" "admin" "Product lead" "#4f46e5" 16 |> ignore
    let jordan = user password "Jordan Reyes" "lead" "Backend lead" "#0891b2" 20
    let aisha = user password "Aisha Khan" "lead" "Design lead" "#db2777" 18
    let lucas = user password "Lucas Meyer" "member" "Frontend engineer" "#059669" 20
    let nadia = user password "Nadia Petrova" "member" "Platform engineer" "#d97706" 20
    let rafael = user password "Rafael Costa" "member" "Quality engineer" "#7c3aed" 16
    let sfl = project "SFL" "SprintFlow web" "The board that the team works on every day" "#6366f1" 101
    let old = sprint sfl "Sprint 11" "Comments and checklists" (-20) "finished"
    let now = sprint sfl "Sprint 12" "Moving cards feels instant" (-6) "active"
    let next = sprint sfl "Sprint 13" "Single sign-on" 8 "planned"
    sfl.Task(0, None, "Colours of its own for a column", "medium", "feature", 5, None, 18, "Let a project choose the colour of a column and when its limit warns.") |> ignore
    sfl.Task(0, Some next, "Sign in with the company's account", "high", "feature", 8, None, 14, "Groups of the company's directory become roles here.") |> ignore
    sfl.Task(0, None, "A list of the keyboard shortcuts", "low", "chore", 2, None, 12, "Shown when somebody presses the question mark.") |> ignore
    let upload = sfl.Task(1, Some now, "Progress of an upload in the drawer", "high", "feature", 5, Some lucas, 3, "People think that nothing happens with a large file.")
    sfl.Task(1, Some now, "A second click on a filter adds to the history", "urgent", "bug", 3, Some rafael, 1, "Going back takes two presses then.") |> ignore
    sfl.Task(1, Some now, "Mail about tasks that are due", "medium", "chore", 3, None, 4, "Every morning, to the leads.") |> ignore
    let drag = sfl.Task(2, Some now, "Cards can be dropped between two others", "urgent", "feature", 8, Some lucas, 1, "With a line that shows where the card will be.")
    sfl.Task(2, Some now, "Two people move cards at the same time", "high", "bug", 5, Some jordan, 2, "The later one gets an error from the database.") |> ignore
    sfl.Task(2, Some now, "Contrast of the dark theme", "medium", "chore", 3, Some aisha, 3, "Every badge has to reach 4.5 to 1.") |> ignore
    sfl.Task(3, Some now, "Share tasks out by free capacity", "high", "feature", 5, Some jordan, 1, "A job that gives tasks without an owner to who has the most room.") |> ignore
    sfl.Task(3, Some now, "Export tasks in the background", "medium", "feature", 3, Some nadia, 3, "A large project takes longer than a request should.") |> ignore
    sfl.Task(4, Some now, "The title of the tab follows the filter", "medium", "feature", 3, Some aisha, -1) |> ignore
    sfl.Task(4, Some now, "Try the board as one file on the server", "high", "spike", 5, Some jordan, -2, "The .NET runtime is all that the machine needs.") |> ignore
    sfl.Task(4, Some old, "Comments on a task", "medium", "feature", 5, Some lucas, -9) |> ignore
    sfl.Task(4, Some old, "Tests of what people do on the board", "high", "chore", 5, Some rafael, -8) |> ignore

    let api = project "API" "Public API" "What partners build on" "#0891b2" 201
    let apiNow = sprint api "API sprint 4" "Keys that change without a pause" (-4) "active"
    api.Task(0, None, "Say how many requests are left", "medium", "feature", 3, None, 8, "In the headers of every answer.") |> ignore
    api.Task(1, Some apiNow, "Ten thousand messages a second", "high", "spike", 5, Some nadia, 5, "For an hour, without losing one.") |> ignore
    api.Task(2, Some apiNow, "Two keys are valid while they change", "urgent", "feature", 5, Some jordan, 1, "The old one for a day longer.") |> ignore
    api.Task(3, Some apiNow, "Check the size of a direct upload", "high", "feature", 5, Some nadia, 2) |> ignore
    api.Task(4, Some apiNow, "A stream of events goes on after a break", "medium", "feature", 3, Some jordan, -1) |> ignore

    let mob = project "MOB" "Mobile" "The board on a phone" "#db2777" 301
    let mobNow = sprint mob "Mobile sprint 2" "One thumb is enough" (-3) "active"
    mob.Task(1, Some mobNow, "Move a card with one tap", "high", "feature", 3, Some aisha, 2) |> ignore
    mob.Task(2, Some mobNow, "The numbers fit a small screen", "medium", "feature", 3, Some aisha, 2) |> ignore
    mob.Task(3, Some mobNow, "The app's colour follows the theme", "low", "chore", 2, Some lucas, 5) |> ignore
    mob.Task(4, Some mobNow, "Say when there is no connection", "medium", "bug", 2, Some rafael, -1) |> ignore

    for p in [ sfl; api; mob ] do Db.updateRow ("projects", p.Project, {| next_number = p.Number |}) |> ignore
    Db.insertRow ("comments", {| task_id = drag; user_id = aisha; body = "The line should be two pixels, one is lost on a bright screen." |}) |> ignore
    Db.insertRow ("comments", {| task_id = drag; user_id = lucas; body = "Done, and it moves with the card's column now." |}) |> ignore
    Db.insertRow ("comments", {| task_id = upload; user_id = rafael; body = "I test it with a file of 200 MB." |}) |> ignore
    for who, what in [ "Jordan Reyes", "started Sprint 12"; "Lucas Meyer", "moved SFL-107 to In Progress"; "Aisha Khan", "finished SFL-112" ] do
        Db.insertRow ("activity", {| who = who; what = what |}) |> ignore
    [ 43; 43; 38; 35; 31 ] |> List.iteri (fun i left -> Db.insertRow ("snapshots", {| sprint_id = now; day = day (i - 5); remaining = left; total = 43 |}) |> ignore)

