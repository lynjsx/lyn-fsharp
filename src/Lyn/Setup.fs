namespace Lyn

open System
open System.Collections.Generic
open LynServer.Auth
open LynServer.Db
open LynServer.Http
open LynServer.Queue
open LynServer.Schedule

/// What a job says about how far it is: `job.Progress(50, "Writing the file")`.
type LynJob = LynQueue.JobContext

/// Work for later, in another process: `Queue.define` in app/AppSetup.fs says what it is, `Queue.dispatch` asks for it, and
/// `lynfs queue:work` does it.
module Queue =
    let private dict (payload: 'P) : Dict =
        match Values.wire null (box payload) with
        | null -> Dict()
        | :? Dict as d -> d
        | _ -> invalidArg "payload" "A job's payload is a record, as in Queue.dispatch \"report\" {| project = \"SFL\" |}"

    /// The work of a job: it gets what was sent, and what it returns is the job's result. A job that fails is tried so many times.
    let define (name: string) (attempts: int) (work: Row -> LynJob -> 'T) : unit =
        LynQueue.KeepInFolder()
        LynQueue.Define(name, attempts, Func<_, _, _>(fun payload job -> Values.wire null (box (work (Row payload) job))))

    /// Puts a job into the queue; its id.
    let dispatch (name: string) (payload: 'P) : string = LynQueue.Dispatch(name, dict payload)

    /// The same, but not before so many seconds have passed.
    let dispatchLater (seconds: int) (name: string) (payload: 'P) : string = LynQueue.Dispatch(name, dict payload, int64 seconds)

    /// How far a job is: percent, status, message, result.
    let progress (id: string) : Row option = LynQueue.Progress id |> Option.ofObj |> Option.map Row

    /// Does the next job here and now, as a small app without a worker may.
    let workNext () : unit = LynQueue.WorkNext() |> ignore

    /// How many jobs wait, run, are done and failed.
    let counts () : (string * int) list = [ for kv in LynQueue.Stats() do match kv.Value with :? int as n -> kv.Key, n | :? int64 as n -> kv.Key, int n | _ -> () ]

    /// The jobs that failed: name, error, attempts.
    let failed () : Row list = LynQueue.Failed() |> Seq.map Row |> List.ofSeq

/// What runs at its time: `lynfs schedule:work` runs it, or `lynfs schedule:run` once a minute from the system's cron.
module Schedule =
    /// As cron writes times: `Schedule.cron "report" "0 7 * * 1" (fun () -> ...)`
    let cron (name: string) (time: string) (work: unit -> unit) : unit = LynSchedule.Cron(name, time, Action work) |> ignore
    let everyMinute (name: string) (work: unit -> unit) : unit = LynSchedule.EveryMinute(name, Action work) |> ignore
    let hourly (name: string) (minute: int) (work: unit -> unit) : unit = LynSchedule.Hourly(name, minute, Action work) |> ignore
    /// Every day at a time such as "23:55".
    let dailyAt (name: string) (time: string) (work: unit -> unit) : unit = LynSchedule.DailyAt(name, time, Action work) |> ignore
    /// Once a week; Sunday is 0.
    let weekly (name: string) (day: int) (time: string) (work: unit -> unit) : unit = LynSchedule.Weekly(name, day, time, Action work) |> ignore

    /// The name and the time of everything that is planned.
    let tasks () : (string * string) list = [ for t in LynSchedule.Tasks() -> t.Name, t.Expression ]

/// Tables, for migrations: the same words make them in SQLite, PostgreSQL, MySQL and SQL Server.
module Schema =
    /// `Schema.create "notes" (fun t -> t.Id().String("title").Timestamps())`
    let create (table: string) (columns: LynDb.Schema.TableBuilder -> LynDb.Schema.TableBuilder) : unit =
        LynDb.Schema.Create(table, fun t -> columns t |> ignore)
    let drop (table: string) : unit = LynDb.Schema.DropIfExists table
    /// One column more, with its type in SQL: `Schema.addColumn "notes" "color" "VARCHAR(20)"`
    let addColumn (table: string) (column: string) (kind: string) : unit =
        let db = LynDb.Connection()
        db.Execute($"ALTER TABLE {db.Ident table} ADD {db.Ident column} {kind}") |> ignore
    let dropColumn (table: string) (column: string) : unit =
        let db = LynDb.Connection()
        db.Execute($"ALTER TABLE {db.Ident table} DROP COLUMN {db.Ident column}") |> ignore

/// What app/AppSetup.fs says once, before the first request.
module Setup =
    /// Reads who is signed in from the session cookie, which APP_KEY signs.
    let sessions (app: LynApp) : unit = app.Use(LynApp.SessionMiddleware()) |> ignore

    /// Opens the Admin Console in production too, for those who have this ability.
    let admin (ability: string) (app: LynApp) : unit = app.Admin ability |> ignore

    /// Runs in front of every request.
    let before (work: LynRequest -> unit) (app: LynApp) : unit =
        app.Use(LynMiddleware(fun request next -> work request; next.Invoke request)) |> ignore

    /// Signs somebody in for this request only, without a cookie.
    let signedInAs (user: Row) : unit = LynAuth.Login(LynAuth.StripPassword user.values)

    /// Whether APP_ENV says production, or something that Lyn doesn't know.
    let production () : bool = LynServer.LynConfig.IsProductionEnv()

/// Answers of endpoints that aren't JSON.
module Answer =
    let text (body: string) : LynResponse = LynResponse.Text(body, 200)
    /// A file to keep: `Answer.file "tasks.csv" "text/csv; charset=utf-8" text`
    let file (name: string) (kind: string) (body: string) : LynResponse =
        let r = LynResponse.Text(body, 200)
        r.Headers["Content-Type"] <- kind
        r.Headers["Content-Disposition"] <- "attachment; filename=\"" + name.Replace("\"", "'").Replace("\r", " ").Replace("\n", " ") + "\""
        r
