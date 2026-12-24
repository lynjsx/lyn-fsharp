namespace Lyn

open System
open System.Collections.Generic
open System.Threading.Tasks
open LynServer
open LynServer.Auth
open LynServer.Db
open LynServer.Http
open LynServer.Runtime

/// The address of a page: `[<Page "/tasks/{id}">]` on a component. A file in ui/pages has the address of its place without one.
[<AttributeUsage(AttributeTargets.Method ||| AttributeTargets.Property ||| AttributeTargets.Field)>]
type PageAttribute(path: string) =
    inherit Attribute()
    member _.Path = path

/// The browser may call this function; who may is said by Public, Auth or Permission.
[<AttributeUsage(AttributeTargets.Method ||| AttributeTargets.Property)>]
type RpcAttribute() = inherit Attribute()

/// Everybody may call this function.
[<AttributeUsage(AttributeTargets.Method ||| AttributeTargets.Property)>]
type PublicAttribute() = inherit Attribute()

/// A function that only computes something, and that the browser may run too, in handlers and in markup that follows
/// state: `[<Shared>] let price cents = ...`. Everybody can read its code there.
[<AttributeUsage(AttributeTargets.Method ||| AttributeTargets.Property ||| AttributeTargets.Field)>]
type SharedAttribute() = inherit Attribute()

/// An endpoint: the function answers at this address, with JSON for whatever it returns. `[<Route("/api/tasks", "POST")>]`
type RouteAttribute = LynServer.RouteAttribute
/// Only for those who are signed in and, with a name in it, have that ability.
type AuthAttribute = LynServer.AuthAttribute
/// Only for those who have the permission.
type PermissionAttribute = LynServer.PermissionAttribute
/// At most so many requests of one address in so many seconds.
type RateLimitAttribute = LynServer.RateLimitAttribute
/// The function runs in the process of a service when the app is split.
type ServiceAttribute = LynServer.ServiceAttribute
type MiddlewareAttribute = LynServer.MiddlewareAttribute
/// A screen of the Admin Console.
type AdminAttribute = LynServer.AdminAttribute
type AdminFieldAttribute = LynServer.AdminFieldAttribute
type AdminType = LynServer.AdminType

type LynApp = LynServer.Http.LynApp
/// A query of the builder: `Db.table("tasks").Where("done", false).OrderBy("id")`.
type DbQuery = LynDb.Query
type LynRequest = LynServer.Http.LynRequest
type LynResponse = LynServer.Http.LynResponse

/// A row of a table: `row.text "title"`, `row.int "id"`.
type Row(values: Dict) =
    member _.values = values
    member _.has(name: string) = values.ContainsKey name && not (isNull values[name])
    member _.get<'T>(name: string) : 'T =
        if values.ContainsKey name then Values.read<'T> values[name] else failwith $"The row has no column {name}"
    member r.text(name: string) : string = if r.has name then r.get<string> name else ""
    member r.int(name: string) : int = if r.has name then r.get<int> name else 0
    member r.int64(name: string) : int64 = if r.has name then r.get<int64> name else 0L
    member r.float(name: string) : float = if r.has name then r.get<float> name else 0.0
    member r.decimal(name: string) : decimal = if r.has name then r.get<decimal> name else 0m
    member r.bool(name: string) : bool = r.has name && r.get<bool> name
    /// The row as a record: its fields are the columns with the same names.
    member _.read<'T>() : 'T = Values.read<'T> values
    interface LynServer.Compiler.IPlain with
        member _.Plain = box values

/// The database: `Db.query<Task>("SELECT * FROM tasks WHERE done = ?", false)`. Values go in as `?`, never into the SQL's text.
[<AbstractClass; Sealed>]
type Db private () =
    /// An option as its value or NULL, a union without fields as the name of its case.
    static member private Plain(a: obj) : obj =
        match a with
        | null -> null
        | _ -> (match Values.shapeOf (a.GetType()) with
                | Values.Option(_, _, value) -> Db.Plain(value a)
                | Values.Union(_, cases) when cases |> Array.forall (fun (_, f, _, _) -> f.Length = 0) -> box (string a)
                | _ -> a)
    static member private Args(args: obj[]) : IReadOnlyList<obj> = args |> Array.map Db.Plain :> _
    static member private Columns(values: obj) : Dict =
        match values with
        | :? Dict as d -> d
        | null -> invalidArg "values" "Name the columns in a record, as in {| title = title |}"
        | _ ->
            match Values.shapeOf (values.GetType()) with
            | Values.Record(_, read, fields) ->
                let d, l = Dict(), read values
                fields |> Array.iteri (fun i f -> d[f.Name] <- Db.Plain l[i])
                d
            | _ -> invalidArg "values" "Name the columns in a record, as in {| title = title |}"
    static member private Row<'T>(r: Dict) : 'T =
        if typeof<'T> = typeof<Row> then unbox<'T> (box (Row r))
        elif r.Count = 1 && (match Values.shapeOf typeof<'T> with Values.Record _ -> false | _ -> true) then Values.read<'T> (Seq.head r.Values)
        else Values.read<'T> r
    /// The rows as records whose fields have the names of the columns, or as single values of a query with one column.
    static member query<'T>(sql: string, [<ParamArray>] args: obj[]) : 'T list =
        LynDb.Connection().QueryRows(sql, Db.Args args) |> Seq.map (fun r -> Db.Row<'T> r) |> List.ofSeq
    /// The first row, if there is one.
    static member first<'T>(sql: string, [<ParamArray>] args: obj[]) : 'T option =
        LynDb.Connection().QueryRows(sql, Db.Args args) |> Seq.tryHead |> Option.map Db.Row<'T>
    static member rows(sql: string, [<ParamArray>] args: obj[]) : Row list = Db.query<Row>(sql, args)
    /// Runs INSERT, UPDATE, DELETE or anything else; the number of rows it changed.
    static member run(sql: string, [<ParamArray>] args: obj[]) : int = LynDb.Connection().Execute(sql, Db.Args args)
    /// Runs an INSERT; the new row's id.
    static member insert(sql: string, [<ParamArray>] args: obj[]) : int64 = LynDb.Connection().InsertReturningId(sql, Db.Args args)
    /// Puts a row into a table: `Db.insertRow("tasks", {| title = title; ownerId = None |})`; its id.
    static member insertRow(table: string, values: 'T) : int64 = (LynDb.Table table).Insert(Db.Columns(box values))
    /// Changes the columns that the record names, in the row with this id; how many rows that were.
    static member updateRow(table: string, id: obj, values: 'T) : int = (LynDb.Table table).Where("id", id).Update(Db.Columns(box values))
    static member deleteRow(table: string, id: obj) : int = (LynDb.Table table).Where("id", id).Delete()
    /// What a query of Db.table found, as records.
    static member read<'T>(rows: seq<Dict>) : 'T list = rows |> Seq.map Db.Row<'T> |> List.ofSeq
    /// The query builder of a table.
    static member table(name: string) = LynDb.Table name
    /// All of it or nothing: an exception takes back what was written.
    static member transaction(work: unit -> 'T) : 'T = LynDb.Transaction(Func<LynDb.Conn, 'T>(fun _ -> work ()), true)
    static member hasTable(name: string) = LynDb.HasTable name

/// What the page says about itself, and how it was asked for.
module Page =
    type private P = LynServer.Runtime.Page
    let title (text: string) : unit = P.title text
    let head (html: string) : unit = P.head html
    let meta (name: string) (content: string) : unit = P.meta (name, content)
    let status (code: int) : unit = P.status code
    let header (name: string) (value: string) : unit = P.header (name, value)
    /// Shows the page for "not found", with status 404.
    let notFound () : LynNode = P.notFound (); LynNode ""
    /// Sends the visitor to another page of this site: `if moved then Page.redirect "/new" else <p>...</p>`.
    let redirect (path: string) : LynNode = P.redirect path; LynNode ""
    /// Sends the visitor to another site, on purpose.
    let redirectExternal (url: string) : LynNode = P.redirectExternal url; LynNode ""
    let path () : string = P.path
    /// A value of the address's query, or "".
    let query (name: string) : string = P.query name

/// Who is signed in, and signing in and out: in pages, endpoints and server functions.
module Auth =
    let user () : Row option = match LynAuth.User() with :? Dict as d -> Some(Row d) | _ -> None
    /// The user's id, or 0 for a guest.
    let id () : int = match user () with Some u -> u.int LynAuth.IdColumn | None -> 0
    let can (ability: String) : bool = LynAuth.Can ability
    /// The account with this email and password. It takes as long for an address that has no account.
    let attempt (email: string) (password: string) : Row option =
        match LynAuth.Attempt(email.Trim(), password) with null -> None | d -> Some(Row d)
    let hashPassword (password: string) : string = LynAuth.HashPassword password
    let verifyPassword (password: string) (hash: string) : bool = LynAuth.VerifyPassword(password, hash)
    /// Says who has an ability: `Auth.gate "staff" (fun user -> user.text "role" = "staff")`.
    let gate (ability: string) (allowed: Row -> bool) : unit =
        LynAuth.DefineGate(ability, fun u -> match u with :? Dict as d -> allowed (Row d) | _ -> false)
    /// Signs somebody in: the answer sets a session cookie, signed with APP_KEY.
    let signIn (user: Row) : unit = LynServer.Runtime.Session.SignIn user.values
    /// Signs out: the cookie is cleared, and the session it named is worth nothing from now on.
    let signOut () : unit = LynServer.Runtime.Session.SignOut()

/// Who may do what, for `[<Permission>]`, permission="..." and isAllowed.
module Permissions =
    type private P = LynServer.Permissions
    /// Says what an account may do, None is a guest; Lyn's own tables of roles aren't asked then.
    let resolve (allowed: Row option -> string list) : unit =
        P.ResolveUsing(fun user -> List<string>(allowed (match user with :? Dict as d -> Some(Row d) | _ -> None)))
    /// Names a permission for the screen where roles are edited.
    let define (key: string) (label: string) (group: string) : unit = P.Define(key, label, group)

/// What only a browser can do. All of it is for handlers.
module Browser =
    let confirm (question: string) : bool = browser ()
    let alert (text: string) : unit = browser ()
    /// Shows another page of this site.
    let navigate (path: string) : unit = browser ()
    /// Shows another page and loads it anew, layout and all, as after signing in.
    let visit (path: string) : unit = browser ()
    let reload () : unit = browser ()
    let log (value: 'T) : unit = browser ()
    let focus (id: string) : unit = browser ()
    let copy (text: string) : unit = browser ()
    /// Kept by this visitor's browser.
    let load (key: string) : string option = browser ()
    let save (key: string) (value: string) : unit = browser ()
    let forget (key: string) : unit = browser ()
    /// Runs the code after so many milliseconds.
    let after (milliseconds: int) (action: unit -> unit) : unit = browser ()

/// What a call has so far. On the server that is nothing: the browser asks.
type LynCall<'T> internal () =
    /// The last good answer.
    member _.data: 'T option = None
    /// "idle", "loading", "success" or "error"
    member _.status: string = "idle"
    member _.loading: bool = false
    /// What went wrong, in the server's words.
    member _.error: string option = None
    /// The status of the last answer, or 0.
    member _.code: int = 0
    /// How much of what is sent has arrived, 0 to 100.
    member _.progress: int = 0
    /// Asks, again too. An older request that is still running is forgotten.
    member _.run() : unit = browser ()
    /// Asks and sends this: a record, a map or a file.
    member _.send(body: 'B) : unit = browser ()

[<AutoOpen>]
module Functions =
    let private compiled what : 'a = raise (InvalidOperationException $"{what} only works in a component of a .lynfs or .lfs file, where Lyn's compiler reads it")

    /// A value that the page follows: `let count = state 0`. It changes in handlers only: `count <- count + 1`.
    let state (initial: 'T) : 'T = initial

    /// The compiler writes this for `x <- value` where x is state: it changes in the browser only.
    let (:=) (_state: 'T) (_value: 'T) : unit = browser ()

    /// A value that several components share by its key: `let theme = context "theme" "light"`.
    let context (key: string) (initial: 'T) : 'T = Base.Context<'T>(key, initial)

    /// A value that is loaded anew when somebody tells the channel: `let orders = live "orders" (listOrders ())`.
    let live (_channel: string) (value: 'T) : 'T = value

    /// An address that the browser asks when the page is there, and again at run(), with what state is then: `let weather = call<Weather> $"/api/weather?city={city}"`.
    let call<'T> (_url: string) : LynCall<'T> = LynCall<'T>()

    /// The same, but it asks only at run() or send(), and with this method: `let save = callOn<Saved> "POST" "/api/notes"`.
    let callOn<'T> (_method: string) (_url: string) : LynCall<'T> = LynCall<'T>()

    /// The answer of a server function that returns a task, in a handler: `answer <- await (orderTickets 2)`.
    let await (_task: Task<'T>) : 'T = browser ()

    /// Whether the visitor has a permission.
    let isAllowed (permission: string) : bool = LynServer.Permissions.Allowed permission

    /// Text that is HTML already, and is put into the page as it is. Never for what somebody else wrote.
    let rawHtml (html: string) : LynNode = LynNode html

    /// Refuses a request: `fail 404 "No such task"`.
    let fail (status: int) (message: string) : 'a = raise (LynErrors.HttpError(message, status))

    /// Checks input by rules such as `validate [ "email", email, "required|email" ]`; a problem is a 422 that names the field.
    let validate (fields: (string * string * string) list) : unit =
        let data, rules = Dict(), Dictionary<string, string>()
        for name, value, rule in fields do
            data[name] <- box value
            rules[name] <- rule
        Validator.Validate(data, rules) |> ignore

    /// Tells every page that follows the channel.
    let liveNotify (channel: string) : unit = LiveHub.Global.Notify channel |> ignore

    /// What a server function said about the fields, in a `with` of a handler: field and problem.
    let fieldErrors (_error: exn) : Map<string, string> = browser ()

    /// A text as part of an address: "a b" is "a%20b".
    let urlEncode (text: string) : string = Uri.EscapeDataString text

    /// What .env and the system's environment say; the system wins.
    let env (name: string) : string option = LynServer.Env.LynEnv.Get name |> Option.ofObj
