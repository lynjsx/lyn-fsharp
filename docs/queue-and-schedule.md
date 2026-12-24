# Queue and schedule

```fsharp
// app/AppSetup.fs
module AppSetup

open Lyn

let configure (_app: LynApp) =
    // A name, how often it is tried, and the work
    Queue.define "report" 3 (fun payload job ->
        let rows = payload.int "rows"
        for i in 1 .. rows do job.Progress(i * 100 / rows, $"Row {i}")
        {| rows = rows |})
    Schedule.dailyAt "tidy" "04:10" (fun () -> printfn "tidied up")
    Schedule.everyMinute "heartbeat" (fun () -> printfn "still here")
```

```fsharp
// ui/pages/index.lynfs
[<Rpc>]
[<Public>]
let startReport (rows: int) : string = Queue.dispatch "report" {| rows = rows |> max 1 |> min 1000 |}

[<Rpc>]
[<Public>]
let reportStatus (job: string) : string =
    match Queue.progress job with
    | Some p -> $"""{p.text "status"}: {p.text "message"}"""
    | None -> fail 404 "There is no such job."

[<Page "/">]
let Reports () =
    let job = state ""
    let status = state ""
    <main>
        <button onClick={fun _ -> job <- startReport 10; status <- "started"}>Start</button>
        <button disabled={job = ""} onClick={fun _ -> status <- reportStatus job}>Look</button>
        <p>{status}</p>
    </main>
```

While you develop, `lynfs dev` also works the jobs and the schedule; `--no-worker` turns that off. In production, start it
with `--worker`, or let `lynfs queue:work` and `lynfs schedule:work` run in processes of their own. `lynfs schedule:run`
runs once what is due, for a crontab with a line for each minute. Jobs are kept in the app's folder and survive a
restart.

A job that throws is tried again later, as often as `Queue.define` says. A job can run twice when a process dies in the
middle: write it so that this does no harm.

The number of a job is random and long. Give it only to who started the job.

`Queue.dispatchLater 60 "report" ...` waits a minute first. Besides `dailyAt` and `everyMinute` there are
`Schedule.hourly`, `Schedule.weekly` and `Schedule.cron "report" "0 7 * * 1"`.
