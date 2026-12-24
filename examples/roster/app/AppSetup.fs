module AppSetup

open Lyn

let private staff = [ "shifts.claim"; "requests.send" ]
let private leads = staff @ [ "shifts.manage"; "requests.review"; "pay.view" ]

/// Runs once, before the first request: sessions, tables, who may do what, the job that fills open shifts.
let configure (app: LynApp) =
    Setup.sessions app
    // While developing, whoever opens the roster is Priya, until they choose somebody else
    if Demo.developing then
        app |> Setup.before (fun _ ->
            if (Auth.user ()).IsNone then
                Db.first<Row> "SELECT * FROM users WHERE id = 1" |> Option.iter Setup.signedInAs)

    Seed.createTables ()
    if (Db.rows "SELECT id FROM users LIMIT 1").IsEmpty then Db.transaction Seed.seed

    for key, label in
        [ "shifts.claim", "Take open shifts"
          "shifts.manage", "Plan, move and publish shifts"
          "requests.send", "Ask for a swap or time off"
          "requests.review", "Decide about requests"
          "pay.view", "See pay and budget"
          "admin.access", "Open Lyn Admin" ] do
        Permissions.define key label (key.Split('.')[0])
    Permissions.resolve (fun user ->
        match user |> Option.map (fun u -> u.text "role") with
        | Some "admin" -> "admin.access" :: leads
        | Some "lead" -> leads
        | Some "staff" -> staff
        | _ -> [])

    Queue.define "fill-open-shifts" 1 (fun payload job ->
        let given = Shifts.fillOpenShifts (payload.text "week") (fun finished all -> job.Progress(finished * 100 / all, $"{finished} of {all}"))
        liveNotify "roster"
        {| given = given |})
