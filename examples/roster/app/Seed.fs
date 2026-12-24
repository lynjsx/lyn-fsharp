module Seed

open System
open Lyn

let createTables () =
    for sql in
        [ "CREATE TABLE IF NOT EXISTS departments (id INTEGER PRIMARY KEY, code TEXT NOT NULL, name TEXT NOT NULL, color TEXT NOT NULL, target INTEGER NOT NULL)"
          "CREATE TABLE IF NOT EXISTS users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL UNIQUE, password TEXT NOT NULL, role TEXT NOT NULL,
            title TEXT NOT NULL, department_id INTEGER NOT NULL, max_hours INTEGER NOT NULL, rate_cents INTEGER NOT NULL)"
          "CREATE TABLE IF NOT EXISTS shifts (id INTEGER PRIMARY KEY, employee_id INTEGER, department_id INTEGER NOT NULL, day TEXT NOT NULL, start TEXT NOT NULL,
            finish TEXT NOT NULL, pause INTEGER NOT NULL, status TEXT NOT NULL, notes TEXT NOT NULL DEFAULT '')"
          "CREATE INDEX IF NOT EXISTS shifts_by_day ON shifts (day)"
          "CREATE TABLE IF NOT EXISTS swaps (id INTEGER PRIMARY KEY, shift_id INTEGER NOT NULL, from_id INTEGER NOT NULL, to_id INTEGER NOT NULL, reason TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending', reviewer TEXT NOT NULL DEFAULT '')"
          "CREATE TABLE IF NOT EXISTS time_off (id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, first TEXT NOT NULL, last TEXT NOT NULL, reason TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending', reviewer TEXT NOT NULL DEFAULT '')" ] do
        Db.run sql |> ignore

let seed () =
    for code, name, color, target in [ "ICU", "Intensive Care", "#6366f1", 2; "ER", "Emergency", "#ef4444", 2; "LAB", "Laboratory", "#0ea5e9", 1 ] do
        Db.insertRow ("departments", {| code = code; name = name; color = color; target = target |}) |> ignore

    // Without a password for the demo nobody can sign in to these: it is one that nobody knows then
    let password = Auth.hashPassword (if Demo.password = "" then $"{Guid.NewGuid()}{Guid.NewGuid()}" else Demo.password)
    for name, role, title, department, hours, rate in
        [ "Priya Nair", "admin", "Head of Nursing", 1, 40, 6200
          "Marcus Webb", "lead", "Shift Lead", 2, 40, 5100
          "Elena Petrova", "staff", "ICU Nurse", 1, 36, 4400
          "Tom Okafor", "staff", "ICU Nurse", 1, 36, 4250
          "Sofia Reyes", "staff", "ER Nurse", 2, 40, 4300
          "Jonas Lind", "staff", "Paramedic", 2, 32, 3900
          "Hana Sato", "staff", "Lab Technician", 3, 36, 3700
          "Ben Carter", "staff", "Lab Assistant", 3, 24, 2900 ] do
        let email = (Array.head (name.Split ' ')).ToLowerInvariant() + "@shiftgrid.io"
        Db.insertRow ("users",
            {| name = name; email = email; password = password; role = role; title = title; department_id = department; max_hours = hours; rate_cents = rate |}) |> ignore

    let monday = DateTime.Today.AddDays(-float ((int DateTime.Today.DayOfWeek + 6) % 7))
    let on (day: int) = monday.AddDays(float day).ToString "yyyy-MM-dd"
    let shift (day: int) (who: int option) (department: int) (start: string) (finish: string) (status: string) (notes: string) =
        Db.insertRow ("shifts",
            {| employee_id = who; department_id = department; day = on day; start = start; finish = finish; pause = 30; status = status; notes = notes |}) |> ignore
    for week in [ -1; 0 ] do
        for day in 0..4 do
            let date = week * 7 + day
            shift date (Some(if day % 2 = 0 then 3 else 4)) 1 "07:00" "15:30" "published" ""
            shift date (Some(if day % 2 = 0 then 5 else 6)) 2 "07:00" "15:30" "published" (if day = 0 then "Handover with Marcus" else "")
            shift date (Some(if day < 3 then 7 else 8)) 3 "08:00" "16:30" (if week = 0 && day > 2 then "draft" else "published") ""
    shift 1 (Some 2) 2 "15:00" "23:30" "published" "Lead"
    shift 2 None 1 "15:00" "23:30" "open" "Evening cover"
    shift 5 None 2 "22:00" "06:30" "open" "Night, over midnight"
    shift 6 None 1 "07:00" "15:30" "open" ""

    let swapped = (Db.query<int> ("SELECT id FROM shifts WHERE employee_id = 5 AND day >= ? ORDER BY day LIMIT 1", on 0)).Head
    Db.insertRow ("swaps", {| shift_id = swapped; from_id = 5; to_id = 6; reason = "Dentist in the morning" |}) |> ignore
    Db.insertRow ("time_off", {| user_id = 8; first = on 9; last = on 11; reason = "A long weekend" |}) |> ignore
    Db.insertRow ("time_off", {| user_id = 4; first = on 5; last = on 6; reason = "Family visit"; status = "approved"; reviewer = "Priya Nair" |}) |> ignore
