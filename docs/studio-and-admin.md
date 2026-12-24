# Studio and Admin

## Lyn Studio

While you develop, http://127.0.0.1:8080/_lyn/studio shows the app from inside: pages, endpoints and server functions
with their guards, a graph of the components, the tables of the database, migrations, jobs, the schedule, mails, live
events, and the last requests with their queries. It answers this computer only, and in production there is none.

## Lyn Admin

`[<Admin>]` on a function makes a panel at `/_lyn/admin`.

```fsharp
// ui/api/admin.lynfs
module Shop

open System.Collections.Concurrent

let private stock = ConcurrentDictionary(dict [ "Assam", 10; "Sencha", 8 ])

[<Admin(Group = "Shop", Type = AdminType.Stats, Title = "Stock", Order = 1)>]
let stockNumbers () = {| Teas = stock.Count; Pieces = Seq.sum stock.Values |}

[<Admin(Group = "Shop", Type = AdminType.Table, Title = "Teas", Order = 2)>]
let stockTable (search: string option) =
    [ for kv in stock do
        if kv.Key.Contains(defaultArg search "") then {| name = kv.Key; pieces = kv.Value |} ]

[<Admin(Group = "Shop", Type = AdminType.Form, Title = "Restock", Order = 3)>]
[<AdminField("tea", Options = [| "Assam"; "Sencha" |])>]
[<AdminField("pieces", Min = "1", Max = "100")>]
let restock (tea: string) (pieces: int) : string =
    if not (stock.ContainsKey tea) then fail 404 $"There is no {tea}."
    $"{tea}: {stock.AddOrUpdate(tea, pieces, fun _ old -> old + pieces)}"
```

The types are `Stats`, `Table`, `Chart`, `Log`, `Detail`, `Form`, `Action`, `Import` and `Custom`. Parameters become fields.
Without `[<Route>]` such a function has no address of its own; only Lyn Admin calls it.

In production Lyn Admin is off until the app says who may open it. In `app/AppSetup.fs`, with a gate for the ability as in
[Signing in](auth-and-middleware.md):

```fsharp
// app/AppSetup.fs
module AppSetup

open Lyn

let configure (app: LynApp) =
    Setup.sessions app
    Auth.gate "admin" (fun user -> user.text "role" = "admin")
    Setup.admin "admin" app
```

With an ability you have to sign in while developing too. Its **Docs** tab describes everything else: icons, forms, CSV
import, roles and permissions.
