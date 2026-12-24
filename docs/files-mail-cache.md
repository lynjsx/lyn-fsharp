# Files, mail, cache

```fsharp
// app/AppSetup.fs
module AppSetup

open Lyn

let configure (_app: LynApp) =
    match env "SMTP_PASSWORD" with
    | Some password -> Setup.smtp "smtp.example.com" 587 "shop@example.com" "shop" password
    | None -> Setup.mailToTerminal ()
```

```fsharp
// ui/api/pictures.lynfs
module Pictures

[<Route("/api/pictures", "POST")>]
[<Public>]
[<RateLimit(20, 60)>]
let upload (picture: Upload) : LynResponse =
    if isNull picture then fail 422 "Choose a picture."
    picture.Validate(2_000_000L, "image/png", "image/jpeg") |> ignore
    let name = picture.SafeName()
    Files.save $"pictures/{name}" picture.Bytes
    Mail.send "owner@example.com" "A new picture" (<p>{name}</p>)
    LynResponse.Json({| name = name |}, 201)

[<Route "/api/pictures/{name}">]
[<Public>]
let picture (name: string) : LynResponse =
    match Files.read $"pictures/{name}" with
    | Some bytes -> LynResponse.Bytes(bytes, "image/png", 200)
    | None -> fail 404 "There is no such picture."

[<Route "/api/answer">]
[<Public>]
let answer () = {| value = Cache.remember "answer" 60 (fun () -> System.Diagnostics.Stopwatch.GetTimestamp()) |}

[<Route("/api/answer", "DELETE")>]
[<Public>]
let forgetAnswer () =
    Cache.forget "answer"
    {| ok = true |}
```

- `Validate(most, kinds...)` looks at what the file really is, not at its name. `SafeName()` is a random name with the
  right ending. Never use the name that the visitor's computer gave.
- `Files` keeps files in `storage/files` below the app; a key can't leave that folder.
- Mail is sent while the request waits. `Mail.queue` lets the [queue](queue-and-schedule.md) send it.
- In `configure`, `Setup.smtp "smtp.example.com" 587 "shop@example.com" "user" password` says how mail goes out, and
  `Setup.mailToTerminal ()` only prints it. Without either nothing is sent: while developing, Studio shows the mails.
- `Cache.remember key seconds work` runs the work only when nothing is kept.

Storage in S3, R2 or MinIO and a cache in Redis are in the server part, from Lyn C#. They have not been tried with Lyn F#.
