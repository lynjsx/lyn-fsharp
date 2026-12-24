module Reports

open Lyn

type private ExportRow = { code: string; title: string; status: string; priority: string; points: int; owner: string option; due: string option }

/// The tasks of a project as CSV. A cell that a spreadsheet would run as a formula gets an apostrophe.
let tasksAsCsv (project: string) : string =
    let cell (text: string) =
        let safe = if text <> "" && "=+-@\t\r".Contains text[0] then "'" + text else text
        "\"" + safe.Replace("\"", "\"\"") + "\""
    let rows =
        Db.query<ExportRow> ("""SELECT t.code, t.title, c.name AS status, t.priority, t.points, u.name AS owner, t.due
            FROM tasks t JOIN columns c ON c.id = t.column_id JOIN projects p ON p.id = t.project_id LEFT JOIN users u ON u.id = t.owner_id
            WHERE p.code = ? ORDER BY c.position, t.position""", project)
    let line r = [ r.code; r.title; r.status; r.priority; string r.points; defaultArg r.owner ""; defaultArg r.due "" ] |> List.map cell |> String.concat ","
    "code,title,status,priority,points,owner,due" :: List.map line rows |> List.map (fun l -> l + "\r\n") |> String.concat ""

/// How many points of a sprint are left today; one row a day.
let snapshot (sprint: int) : unit =
    let sum =
        (Db.rows ("""SELECT coalesce(sum(points), 0) AS total, coalesce(sum(CASE WHEN c.done = 0 THEN points END), 0) AS remaining
            FROM tasks t JOIN columns c ON c.id = t.column_id WHERE t.sprint_id = ?""", sprint)).Head
    Db.run ("""INSERT INTO snapshots (sprint_id, day, remaining, total) VALUES (?, date('now'), ?, ?)
        ON CONFLICT (sprint_id, day) DO UPDATE SET remaining = excluded.remaining, total = excluded.total""", sprint, sum.int "remaining", sum.int "total") |> ignore
