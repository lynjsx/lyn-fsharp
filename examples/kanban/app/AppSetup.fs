module AppSetup

open Lyn

let private everybody = [ "tasks.create"; "tasks.edit"; "insights.view" ]
let private leads = everybody @ [ "tasks.delete"; "sprints.manage"; "insights.export" ]
let private admins = leads @ [ "users.manage"; "admin.access" ]

/// Runs once, before the first request: sessions, tables, who may do what, jobs.
let configure (app: LynApp) =
    Setup.sessions app
    // While developing, whoever opens the board is Maya, until they choose somebody else
    if Demo.developing then
        app |> Setup.before (fun _ ->
            if (Auth.user ()).IsNone then
                Db.first<Row> "SELECT * FROM users WHERE id = 1" |> Option.iter Setup.signedInAs)

    Seed.createTables ()
    if (Db.rows "SELECT id FROM users LIMIT 1").IsEmpty then Db.transaction Seed.seed

    for key, label in
        [ "tasks.create", "Add tasks"
          "tasks.edit", "Move and edit tasks"
          "tasks.delete", "Delete tasks"
          "sprints.manage", "Start and finish sprints"
          "insights.view", "See the numbers"
          "insights.export", "Export tasks"
          "users.manage", "Manage accounts"
          "admin.access", "Open Lyn Admin" ] do
        Permissions.define key label (key.Split('.')[0])
    Permissions.resolve (fun () ->
        match Auth.user () |> Option.map (fun u -> u.text "role") with
        | Some "admin" -> admins
        | Some "lead" -> leads
        | Some "member" -> everybody
        | _ -> [])

    Queue.define "export-tasks" 3 (fun payload job ->
        let project = payload.text "project"
        job.Progress(20, "Reading the tasks")
        let csv = Reports.tasksAsCsv project
        job.Progress(90, "Writing the file")
        Db.insertRow ("exports", {| project = project; content = csv |}) |> ignore
        {| tasks = csv.Trim().Split('\n').Length - 1 |})
    Schedule.dailyAt "burndown" "23:55" (fun () -> for id in Db.query<int> "SELECT id FROM sprints WHERE status = 'active'" do Reports.snapshot id)
    Schedule.weekly "tidy-exports" 0 "04:10" (fun () -> Db.run "DELETE FROM exports WHERE created_at < datetime('now', '-7 days')" |> ignore)
