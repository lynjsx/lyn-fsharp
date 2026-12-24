# Signing in and permissions

```fsharp
// app/OfficeHours.fs
module OfficeHours

open Lyn

/// A page or an endpoint with [<Middleware(typeof<OfficeHours.Check>)>] is asked for through this.
type Check() =
    interface LynServer.Http.ILynMiddleware with
        member _.Handle(request, next) =
            if isNull (request.Header "x-closed") then next.Invoke request else LynResponse.Text("We are closed", 503)
```

```fsharp
// app/AppSetup.fs
module AppSetup

open Lyn

let configure (app: LynApp) =
    // Reads the cookie that Auth.signIn sets. APP_KEY in .env signs it
    Setup.sessions app

    Db.run "CREATE TABLE IF NOT EXISTS users (id INTEGER PRIMARY KEY, name TEXT, email TEXT UNIQUE, password TEXT, role TEXT)" |> ignore
    if (Db.rows "SELECT id FROM users LIMIT 1").IsEmpty then
        for name, role in [ "Ada", "admin"; "Bo", "member" ] do
            Db.insertRow ("users", {| name = name; email = name.ToLowerInvariant() + "@example.com"; password = Auth.hashPassword $"{name}'s password"; role = role |}) |> ignore

    // Who has an ability: for [<Auth "staff">] and Auth.can "staff"
    Auth.gate "staff" (fun user -> List.contains (user.text "role") [ "admin"; "editor" ])

    // Which permissions a user has: for [<Permission>], permission="..." and isAllowed
    Permissions.define "posts.delete" "Delete posts" "Posts"
    Permissions.resolve (fun user ->
        match user with
        | Some u when u.text "role" = "admin" -> [ "posts.*" ]
        | _ -> [])
```

```fsharp
// ui/pages/login.lynfs
[<Rpc>]
[<Public>]
[<RateLimit(10, 60)>]
let signIn (email: string) (password: string) : unit =
    // It takes as long for an address that has no account
    match Auth.attempt email password with
    | Some user -> Auth.signIn user
    | None -> fail 401 "Wrong address or password."

[<Rpc>]
[<Public>]
let signOut () : unit = Auth.signOut ()

[<Page "/login">]
let Login () =
    let email = state ""
    let password = state ""
    let problem = state ""
    let next = match Page.query "next" with "" -> "/account" | path -> path

    let enter () =
        try
            signIn email password
            Browser.visit next
        with e -> problem <- e.Message

    <form onSubmit={fun _ -> enter ()}>
        <input type="email" value={email} onInput={fun e -> email <- e.value} aria-label="Email" />
        <input type="password" value={password} onInput={fun e -> password <- e.value} aria-label="Password" />
        <button>Sign in</button>
        <p class="problem">{problem}</p>
    </form>
```

```fsharp
// ui/pages/account.lynfs
open Ui.Pages.Login

[<Rpc>]
[<Permission "posts.delete">]
let deletePost (id: int) : string = $"Post {id} is gone."

[<Page "/account">]
[<Auth>]
[<Middleware(typeof<OfficeHours.Check>)>]
let Account () =
    let said = state ""
    let name = match Auth.user () with Some u -> u.text "name" | None -> ""
    let leave () =
        signOut ()
        Browser.visit "/login"

    <main>
        <h1>{name}</h1>
        <div permission="posts.delete"><button onClick={fun _ -> said <- deletePost 1}>Delete post 1</button></div>
        <p>{said}</p>
        <i onClick={fun _ -> leave ()}>Sign out</i>
    </main>
```

## Guards

| | Who gets through |
| --- | --- |
| `[<Public>]` | Everybody |
| `[<Auth>]` | Who is signed in |
| `[<Auth "staff">]` | Who has the ability |
| `[<Permission "posts.delete">]` | Who has the permission |
| `[<RateLimit(10, 60)>]` | At most 10 requests of one address in 60 seconds |
| `[<Middleware(typeof<OfficeHours.Check>)>]` | What the middleware lets through |

They work on pages, layouts (for every page inside), endpoints and server functions. Without a sign-in the answer is 401.
With `"login_path": "/login"` in `lyn.json`, a page sends the visitor there instead, and `?next=` says where they
wanted to go. Who is signed in and lacks the right gets a 403.

**A button that isn't shown protects nothing.** Everybody can call a server function by its address. The guard on the
function is what counts; `permission="..."` and `isAllowed "..."` only tidy the page.

Guards are asked when a request comes from outside. A function that your own server code calls runs without them.

A misspelled guard is a compile error, and so is one at a function that nobody outside can call.

## Around every request

In `configure`, `Setup.around` runs code around every request, `Setup.before` in front of it, `Setup.safeHeaders` adds
strict headers, and `Setup.cors [ "https://shop.example" ]` lets pages of another site ask the endpoints.

## Sessions

`Auth.signIn user` sets a cookie that is signed with `APP_KEY`. `Auth.signOut ()` clears it and makes it worthless.
`Auth.user ()` is the row of `users` without its password. `Auth.hashPassword` is for passwords that people choose.

A program that isn't a browser sends a token: `Token.issue user 24` makes one for 24 hours, `Setup.tokens` in `configure`
reads it from `Authorization: Bearer ...`, and `Token.revoke` ends it.
