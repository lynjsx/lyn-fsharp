/// From the app's files to an assembly, the browser's JavaScript and what the server has to know about both.
module Lynfs.Compiler

open System
open System.Collections.Generic
open System.IO
open System.Linq
open System.Reflection
open System.Runtime.Loader
open System.Text.RegularExpressions
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open FSharp.Compiler.Symbols.FSharpExprPatterns
open LynServer
open LynServer.Compiler
open Lynfs.Scan
open Lynfs.Front
open Lynfs.Types
open Lynfs.Emit
open Lynfs.Browser

/// The dll files that an app is compiled against: .NET's own, F#'s library and Lyn's.
let references (moreIn: string list) : string list =
    let shared = Path.GetDirectoryName typeof<obj>.Assembly.Location
    let version = Path.GetFileName shared
    let dotnet = Path.GetFullPath(Path.Combine(shared, "../../.."))
    let packs = Path.Combine(dotnet, "packs", "Microsoft.NETCore.App.Ref")
    let framework =
        let refs = if Directory.Exists packs then Directory.GetDirectories packs |> Array.filter (fun d -> (Path.GetFileName d).Split('.').[0] = version.Split('.').[0]) |> Array.sort |> Array.tryLast else None
        match refs |> Option.map (fun d -> Path.Combine(d, "ref", $"net{Environment.Version.Major}.{Environment.Version.Minor}")) with
        | Some d when Directory.Exists d -> Directory.GetFiles(d, "*.dll")
        | _ -> Directory.GetFiles(shared, "*.dll") |> Array.filter (fun f -> let n = Path.GetFileName f in n.StartsWith "System." || n = "netstandard.dll" || n = "mscorlib.dll" || n = "Microsoft.CSharp.dll" || n = "Microsoft.Win32.Primitives.dll")
    [ yield! framework
      yield typeof<list<int>>.Assembly.Location
      yield typeof<Lyn.PageAttribute>.Assembly.Location
      yield typeof<LynProject>.Assembly.Location
      for d in moreIn do
          if Directory.Exists d then yield! Directory.GetFiles(d, "*.dll") ]

/// What F# says, with a hint where Lyn's rules are the reason.
let private friendly (u: Unit1) (all: Unit1 list) (d: FSharpDiagnostic) (pos: int) : string =
    let m = words d.Message
    let name = Regex.Match(m, "'([^']+)' is not defined|The value or constructor '([^']+)'")
    let n = if name.Groups[1].Success then name.Groups[1].Value else name.Groups[2].Value
    match d.ErrorNumber with
    | 39 when n <> "" ->
        match u.Functions |> List.tryFind (fun f -> f.Name = n && f.At > pos) with
        | Some f -> $"{n} is written below, in line {u.Src.Line f.NamePos}, and F# reads a file from top to bottom: put it in front of this"
        | None ->
            match all |> List.tryFind (fun v -> v.File <> u.File && v.Functions |> List.exists (fun f -> f.Name = n)) with
            | Some v -> $"{n} is in {Path.GetFileName v.File}: write {v.Module}.{n}, or open {v.Module} at the top of this file"
            | None -> m
    | 58 -> "The indentation is off here: this line has to begin further to the right, or exactly below the one that it belongs to"
    | 10 when m.StartsWith "Unexpected symbol ')'" && (u.Src.Text.Length <= pos || u.Src.Text[pos] <> ')') -> "The code in these braces isn't complete: something is missing at its end"
    | 1 when m.Contains "LynHandler" || m.Contains "LynProbe" -> m
    | 1 | 193 when m.Contains "expected to have type 'unit' but here has type 'LynNode'" || m.Contains "'LynNode' is not compatible with type 'unit'" -> "An if without else works right behind the { only. Here it needs one, such as else <></>, or braces of its own: <>{if ... then ...}</>"
    | _ when m.StartsWith "Invalid interpolated string. " && m.Contains "ormat specifier" -> "In a $\"...\" text a % sign is written twice: $\"{percent}%%\""
    | 27 -> m.Replace("Consider using the mutable keyword", "In a component, let x = state ... makes a value that handlers may change; in other code it takes the mutable keyword")
    | _ -> m

type Made =
    { Unit: Unit1
      Written: string
      File: FileCompiler.CompiledFile }

/// What the last check looked at: for the editor.
type Look =
    { Units: Unit1 list
      Written: (Unit1 * Out * string) list
      Options: FSharpProjectOptions }

let private strings (o: obj) = match o with :? (obj[]) as l -> l |> Array.map string |> List.ofArray | :? (string[]) as l -> List.ofArray l | null -> [] | o -> [ string o ]

type HostCompiler() =
    let checker = lazy (FSharpChecker.Create(projectCacheSize = 3, keepAssemblyContents = true, keepAllBackgroundResolutions = false, keepAllBackgroundSymbolUses = false))
    let parsing = { FSharpParsingOptions.Default with IsInteractive = false; IsExe = true }
    let sync = obj ()

    /// Parsed files by their path, as long as their text is the same.
    let units = Dictionary<string, Unit1>()
    let read root path text =
        match units.TryGetValue path with
        | true, u when u.Src.Text = text -> u
        | _ ->
            let u = Front.read checker.Value parsing root path text
            units[path] <- u
            u

    let write (path: string) (text: string) =
        if not (File.Exists path) || File.ReadAllText path <> text then
            Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
            File.WriteAllText(path, text)

    /// Every mistake in one go; nothing when there is none.
    let raiseAll (errors: exn seq) =
        let l = errors |> Seq.map (function :? LynErrors.CompileError as e -> e | e -> LynErrors.CompileError(e.Message)) |> Seq.distinctBy (fun e -> e.File, e.Line, e.Message) |> Seq.truncate 40 |> List
        if l.Count > 0 then raise (LynErrors.CompileError.Of l)

    let each (errors: List<exn>) (f: 'a -> 'b option) (l: 'a list) =
        l |> List.choose (fun x -> try f x with :? LynErrors.CompileError as e -> (errors.Add e; None))

    /// The functions and values that a checked file declares.
    let rec members (c: Checked) (into: Dictionary<string, Member>) (list: FSharpImplementationFileDeclaration list) =
        for d in list do
            match d with
            | FSharpImplementationFileDeclaration.Entity(_, inner) -> members c into inner
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(v, args, body) when not v.IsCompilerGenerated ->
                into[fullName v] <- { V = v; Args = args; Body = body; In = c }
            | _ -> ()

    /// The class that the file's module became.
    let rec moduleClass (list: FSharpImplementationFileDeclaration list) =
        list |> List.tryPick (function
            | FSharpImplementationFileDeclaration.Entity(e, inner) -> if e.IsFSharpModule then Some(entityName e) elif e.IsNamespace then moduleClass inner else None
            | _ -> None)

    let attribute (a: FSharpAttribute) =
        let named = dict [ for _, n, _, v in a.NamedArguments -> n, v ]
        let text n fallback = match named.TryGetValue n with true, v when not (isNull v) -> string v | _ -> fallback
        let given = a.ConstructorArguments |> Seq.map snd |> List.ofSeq
        named, text, given

    /// The guards and the address that a function declares.
    let declared (c: Checked) (m: Member) (f: Function) =
        let src = c.Unit.Src
        let at n = match f.Attributes |> List.tryFind (fun a -> a.Name = n) with Some a -> a.Pos | None -> f.NamePos
        let wrong n message : unit = raise (src.Error(at n, message))
        let mutable route: Analyzer.RouteAnn = null
        let mutable auth: Analyzer.AuthAnn = null
        let mutable rate: Analyzer.RateLimitAnn = null
        let mutable service: Analyzer.ServiceAnn = null
        let mutable admin: AdminMeta = null
        let permissions, middlewares = List<Analyzer.PermissionAnn>(), List<Analyzer.MiddlewareAnn>()
        let fields = Dictionary<string, Dictionary<string, obj>>(StringComparer.Ordinal)
        for a in m.V.Attributes do
            let named, text, given = attribute a
            let first = match given with x :: _ when not (isNull x) -> string x | _ -> ""
            match entityName a.AttributeType with
            | "Lyn.PageAttribute" ->
                if not (first.StartsWith "/") then wrong "Page" $"The address of a page begins with a slash: [<Page \"/{first}\">]"
                route <- Analyzer.RouteAnn(first, List [ "GET" ])
            | "LynServer.RouteAttribute" ->
                if not (first.StartsWith "/") then wrong "Route" $"The address of an endpoint begins with a slash: [<Route \"/{first}\">]"
                let verbs = match named.TryGetValue "Methods" with
                            | true, v -> strings v
                            | _ -> given |> List.skip 1 |> List.collect strings
                route <- Analyzer.RouteAnn(first, List((if verbs.IsEmpty then [ "GET" ] else verbs) |> List.map _.ToUpperInvariant()))
            | "LynServer.AuthAttribute" -> auth <- Analyzer.AuthAnn(match first.Trim() with "" -> null | s -> s)
            | "LynServer.RateLimitAttribute" ->
                let number i n fallback = match named.TryGetValue n with
                                          | true, v -> Convert.ToInt32 v
                                          | _ -> (match List.tryItem i given with Some v -> Convert.ToInt32 v | None -> fallback)
                let max, per = number 0 "Max" 60, number 1 "Per" 60
                if max < 1 || per < 1 then wrong "RateLimit" "[<RateLimit>] needs whole numbers above 0: [<RateLimit(30, 60)>] is 30 requests in 60 seconds"
                rate <- Analyzer.RateLimitAnn(max, per)
            | "LynServer.PermissionAttribute" ->
                if first.Trim() = "" then wrong "Permission" "[<Permission>] needs a key: [<Permission \"tasks.edit\">]"
                permissions.Add(Analyzer.PermissionAnn(first, text "Label" "", text "Group" "", text "Description" "", text "Fallback" "", (match named.TryGetValue "Enforce" with true, (:? bool as b) -> b | _ -> true)))
            | "LynServer.MiddlewareAttribute" -> middlewares.Add(Analyzer.MiddlewareAnn first)
            | "LynServer.ServiceAttribute" -> service <- Analyzer.ServiceAnn(first.Trim())
            | "LynServer.AdminAttribute" ->
                let meta = AdminMeta()
                meta.Group <- text "Group" "General"
                meta.Type <- text "Type" AdminType.Action
                meta.Title <- text "Title" null
                meta.Description <- text "Description" ""
                meta.Icon <- text "Icon" ""
                (match named.TryGetValue "Order" with true, v -> meta.Order <- Convert.ToInt32 v | _ -> ())
                (match named.TryGetValue "GroupOrder" with true, v -> meta.GroupOrder <- Nullable(Convert.ToInt32 v) | _ -> ())
                meta.Ability <- text "Ability" null
                (match named.TryGetValue "Columns" with true, v -> meta.Columns <- List(strings v) | _ -> ())
                meta.Confirm <- text "Confirm" null
                (match named.TryGetValue "Danger" with true, (:? bool as b) -> meta.Danger <- b | _ -> ())
                (match (text "AutoLoad" "").ToLowerInvariant() with
                 | "" -> ()
                 | "true" -> meta.AutoLoad <- Nullable true
                 | "false" -> meta.AutoLoad <- Nullable false
                 | _ -> wrong "Admin" "AutoLoad is \"true\" or \"false\"")
                meta.SubmitLabel <- text "SubmitLabel" null
                (match named.TryGetValue "Hidden" with true, (:? bool as b) -> meta.Hidden <- b | _ -> ())
                admin <- meta
            | "LynServer.AdminFieldAttribute" ->
                let known = m.Args |> List.concat |> List.map _.DisplayName
                if not (List.contains first known) then wrong "AdminField" $"""[<AdminField "{first}">]: {f.Name} has no parameter {first}"""
                let spec = Dictionary<string, obj>(StringComparer.Ordinal)
                for kv in named do
                    if not (isNull kv.Value) then
                        let k = match kv.Key with "DefaultValue" -> "default" | k -> string (Char.ToLowerInvariant k[0]) + k[1..]
                        match kv.Key with
                        | "Options" -> spec["options"] <- AdminMeta.Options(strings kv.Value)
                        | "Required" -> spec["required"] <- (string kv.Value).ToLowerInvariant() = "true"
                        | "Rows" -> spec["rows"] <- kv.Value
                        | _ -> spec[k] <- string kv.Value
                fields[first] <- spec
            | _ -> ()
        if fields.Count > 0 then
            if isNull admin then wrong "AdminField" "[<AdminField>] describes a parameter of a function with [<Admin>], and this one has none"
            admin.Fields <- fields
        route, auth, rate, service, permissions, middlewares, admin

    let parameters (m: Member) =
        List(m.Args |> List.concat |> List.filter (fun p -> kind p.FullType <> 'U')
             |> List.map (fun p -> Analyzer.Param(show p.FullType, p.DisplayName, (if kind p.FullType = 'O' || (kind p.FullType = 'H') then "None" else null))))

    /// Mistakes that F# has no reason to see.
    let inspect (job: Job) (m: Member) (f: Function option) =
        let c = m.In
        let add (r: FSharp.Compiler.Text.range) message = job.Errors.Add(c.Error(r, message))
        let component' = job.IsComponent m.V
        let signals = if component' then (job.Facts m).Signals.Count else 0
        let mutable seen = 0
        m.Body |> visit (fun e ->
            match e with
            | Writes("Put", _, [ v ]) when not (Checks.canShow v.Type) -> (add v.Range (Checks.shown v.Type); true)
            | Writes("Attr", _, [ n; v ]) when "FRAVTPZKHLQYX?".Contains(kind v.Type) ->
                (add v.Range (if kind v.Type = 'F' then $"{str n} gets a function here ({show v.Type}): only names such as onClick take one" else $"The attribute {str n} can't be {show v.Type}: make a text of it"); true)
            | Writes(("On" | "Does"), _, _) when not component' ->
                add e.Range "A handler belongs in a component: a function whose name begins with a capital letter, used as <Name ... />"
                false
            | Call(None, g, _, _, _) when (fullName g).StartsWith "Lyn.Functions." && List.contains g.LogicalName [ "state"; "context"; "live"; "call"; "callOn" ] ->
                if not component' then add e.Range $"{g.LogicalName} belongs in a component: a function whose name begins with a capital letter and that returns markup"
                else
                    seen <- seen + 1
                    if seen > signals then add e.Range $"{g.LogicalName} stands at the top of a component, as let name = {g.LogicalName} ...: not in a branch, a loop or in the middle of something"
                true
            | _ -> true)
        match f with
        | None -> ()
        | Some f ->
            let src = c.Unit.Src
            let at n = match f.Attributes |> List.tryFind (fun a -> a.Name = n) with Some a -> a.Pos | None -> f.NamePos
            let bad n message = job.Errors.Add(src.Error(at n, message))
            let has n = f.Has n
            let guard = [ "Public"; "Auth"; "Permission" ] |> List.tryFind has
            if has "Rpc" then
                if component' then bad "Rpc" $"{f.Name} is a component: [<Rpc>] is for a function that the browser calls"
                elif f.Private then bad "Rpc" $"{f.Name} is private, and [<Rpc>] lets the browser call it"
                elif m.Args.IsEmpty then bad "Rpc" $"{f.Name} is a value, not a function: write let {f.Name} () = ..."
                elif guard.IsNone then bad "Rpc" $"Say who may call {f.Name}: [<Public>] for everybody, [<Auth>] for those who are signed in, or [<Permission \"...\">]"
                elif has "Admin" then bad "Admin" $"{f.Name} has [<Admin>]: only the Admin Console calls it, so [<Rpc>] can't stand beside it"
                elif has "Route" then bad "Route" $"{f.Name} is either an endpoint with an address or a function that pages call: take [<Route>] or [<Rpc>]"
            if has "Public" && (has "Auth" || has "Permission") then bad "Public" "[<Public>] is for everybody, and the other attribute isn't: take one of them"
            if has "Page" && not component' then bad "Page" $"A page is a component: {f.Name} needs a name with a capital letter in front, and it has to return markup"
            if not component' && not (has "Rpc" || has "Route" || has "Admin" || has "Service") then
                for n in [ "Public"; "Auth"; "Permission"; "RateLimit"; "Middleware" ] do
                    if has n then bad n $"[<{n}>] guards nothing here: {f.Name} is called by the server's own code only. It belongs on a page, on [<Rpc>] or on [<Route>]"
            if component' && has "Route" then bad "Route" $"{f.Name} is a page: its address is [<Page \"...\">]. [<Route>] is for functions that answer with data"

    let graph (c: Checked) (job: Job) (components: Member list) =
        let renders = Dictionary<string, List<struct (string * List<string> * int)>>(StringComparer.Ordinal)
        let stores = Dictionary<string, List<struct (string * string * string * string * string)>>(StringComparer.Ordinal)
        for m in components do
            let f = c.Unit.Functions |> List.find (fun f -> f.Name = m.V.DisplayNameCore)
            let l = List()
            for n in markups c.Unit.Pieces do
                if n.IsComponent && n.At >= f.At && n.At < f.End then
                    l.Add(struct (n.Tag[n.Tag.LastIndexOf '.' + 1 ..], List(n.Attrs |> List.map _.Name), c.Unit.Src.Line n.At))
            renders[f.Name] <- l
            let s = List()
            for x in (job.Facts m).Signals.Values do
                if x.Kind = "context" then
                    match x.Args with
                    | Const((:? string as k), _) :: rest ->
                        let first = match rest |> List.tryPick (fun a -> c.Range a.Range) with Some(a, b) -> c.Unit.Src.Text.Substring(a, b - a) | None -> null
                        s.Add(struct (k, "read", "context", first, x.Name))
                        if exists (function Call(None, g, _, _, Value v :: _) when fullName g = "Lyn.Functions.op_ColonEquals" && v.DisplayName = x.Name -> true | _ -> false) m.Body then s.Add(struct (k, "write", "context", null, x.Name))
                    | _ -> ()
            if s.Count > 0 then stores[f.Name] <- s
        Analyzer.FileGraph(Renders = renders, Stores = stores)

    /// The folder below .lyn-cache/fsharp for what F# checks: an editor's is another one than the server's.
    member val Folder = "check" with get, set
    member val Last: Look option = None with get, set
    member _.Checker = checker.Value
    member _.Read(root, path, text) = Front.read checker.Value parsing root path text

    member x.Make(config: LynConfig, files: (string * string) list, code: (string * string) list) : Made list * (string * Out * Unit1) list =
        lock sync (fun () ->
            let root = config.Root
            let cache = Path.Combine(config.CacheDir, "fsharp")
            let errors = List<exn>()
            let units = files @ code |> each errors (fun (path, text) -> Some(read root path text))
            raiseAll errors
            for g in units |> List.groupBy _.Module do
                match g with
                | m, a :: b :: _ -> errors.Add(b.Src.Error(0, $"{Path.GetFileName b.File} and {Path.GetFileName a.File} are both the module {m}: begin one of them with another name, as in module {m}2"))
                | _ -> ()
            raiseAll errors
            let units = Front.order units
            let index = Index units
            // First as F# to check, with everything in it that says where it comes from
            let folder = Path.Combine(cache, x.Folder)
            let written =
                units |> each errors (fun u ->
                    let e = Emitter(u, index, None)
                    e.File()
                    let path = Path.Combine(folder, u.Module + ".fs")
                    write path e.Out.Text
                    Some(u, e.Out, path))
            raiseAll errors
            let options: FSharpProjectOptions =
                { ProjectFileName = Path.Combine(folder, "app.fsproj"); ProjectId = None
                  SourceFiles = written |> List.map (fun (_, _, p) -> p) |> Array.ofList
                  OtherOptions = [| yield! HostCompiler.Flags; for r in references [ Path.Combine(root, "lib") ] do yield "-r:" + r |]
                  ReferencedProjects = [||]; IsIncompleteTypeCheckEnvironment = false; UseScriptResolutionRules = false
                  LoadTime = DateTime.UnixEpoch; UnresolvedReferences = None; OriginalLoadReferences = []; Stamp = None }
            x.Last <- Some { Units = units; Written = written; Options = options }
            let result = checker.Value.ParseAndCheckProject options |> Async.RunSynchronously
            let byPath = dict [ for u, o, p in written -> p, (u, o) ]
            // What follows from a line that F# couldn't read says nothing: only the first such place in a file counts
            let syntax (d: FSharpDiagnostic) = List.contains d.ErrorNumber [ 10; 58; 583; 584; 3524; 3118; 3100; 3156; 514; 604; 588 ]
            let found = result.Diagnostics |> Array.filter _.Severity.IsError
            let found =
                if found |> Array.exists syntax then found |> Array.filter syntax |> Array.sortBy (fun d -> d.Range.FileName, d.Range.StartLine, d.Range.StartColumn) |> Array.distinctBy _.Range.FileName
                else found
            for d in found do
                    begin
                    match byPath.TryGetValue d.Range.FileName with
                    | true, (u, o) ->
                        let pos = o.Source(d.Range.StartLine, d.Range.StartColumn)
                        errors.Add(u.Src.Error(pos, friendly u units d pos))
                    | _ -> errors.Add(LynErrors.CompileError(words d.Message))
                    end
            raiseAll errors
            // Then what the browser gets
            let members' = Dictionary<string, Member>()
            let job = Job(members', errors)
            let checkedFiles =
                result.AssemblyContents.ImplementationFiles |> List.map (fun i ->
                    let u, o = byPath[i.FileName]
                    let c =
                        { Unit = u; Out = o; Lines = o.Text.Split '\n'
                          Syntax = lazy (Syntax((checker.Value.ParseFile(i.FileName, FSharp.Compiler.Text.SourceText.ofString o.Text, { parsing with SourceFiles = [| i.FileName |] }) |> Async.RunSynchronously).ParseTree))
                          Nodes = lazy (let d = Dictionary() in (for n in markups u.Pieces do d[n.Id] <- n); d)
                          Holes = lazy (Dictionary()) }
                    members c members' i.Declarations
                    c, i)
            let out = List<Made>()
            for c, i in checkedFiles do
                let u = c.Unit
                let own = members'.Values |> Seq.filter (fun m -> obj.ReferenceEquals(m.In, c)) |> List.ofSeq
                let functionOf (m: Member) = u.Functions |> List.tryFind (fun f -> f.Name = m.V.DisplayNameCore)
                let plan = Plan()
                let scripts = Dictionary<string, string>(StringComparer.Ordinal)
                let debug = Dictionary<string, string>(StringComparer.Ordinal)
                let meta = Dictionary<string, JsEmitter.CompMeta>(StringComparer.Ordinal)
                let calls = HashSet<string>(StringComparer.Ordinal)
                let components, functions = List<Analyzer.CompDef>(), List<Analyzer.FnDef>()
                let shown = own |> List.filter (fun m -> job.IsComponent m.V && (functionOf m).IsSome)
                for m in own do
                    let before = errors.Count
                    inspect job m (functionOf m)
                    match functionOf m with
                    | None -> ()
                    | Some f ->
                        try
                            let route, auth, rate, service, permissions, middlewares, admin = declared c m f
                            let line = u.Src.Line f.NamePos
                            let body = u.Src.Text.Substring(f.Body, f.End - f.Body)
                            if job.IsComponent m.V then
                                let d = Analyzer.CompDef(f.Name, parameters m, body, line, route, auth, rate, permissions, middlewares, BodyLine = u.Src.Line f.Body)
                                let facts = job.Facts m
                                for s in facts.Signals.Values do
                                    match s.Kind with
                                    | "state" -> d.StateVars.Add(Analyzer.StateVar(s.Name, ""))
                                    | "context" -> d.ContextVars.Add(Analyzer.ContextVar(s.Name, (match s.Args with Const(k, _) :: _ -> string k | _ -> ""), ""))
                                    | "live" -> d.LiveVars.Add(Analyzer.LiveVar(s.Name, null, ""))
                                    | _ -> d.CallSpecs.Add(Analyzer.CallSpec(s.Name, "", Dictionary(), false))
                                if errors.Count = before then
                                    match Island(job, m, plan).Compile() with
                                    | Some x ->
                                        scripts[f.Name] <- x.Js
                                        debug[f.Name] <- x.Debug
                                        meta[f.Name] <- JsEmitter.CompMeta(true, List x.Modules, false, Text.Encoding.UTF8.GetByteCount x.Js)
                                        d.IsInteractive <- true
                                        d.UsesServer <- not x.Calls.IsEmpty
                                        calls.UnionWith x.Calls
                                    | None -> ()
                                components.Add d
                            elif f.Has "Rpc" || f.Has "Route" || f.Has "Admin" || f.Has "Service" then
                                functions.Add(Analyzer.FnDef(f.Returns, f.Name, parameters m, body, line, route, auth, rate, service, permissions, middlewares, admin, f.Doc,
                                                             BodyLine = u.Src.Line f.Body, IsPrivate = f.Private, IsAsync = isTask m.Body.Type, CalledFromHandlers = false))
                        with
                        | :? LynErrors.CompileError as e -> errors.Add e
                        | Unsupported(r, why) -> errors.Add(c.Error(r, why))
                if errors.Count = 0 then
                    let e = Emitter(u, index, Some plan)
                    e.File()
                    let cls = moduleClass i.Declarations |> Option.defaultValue u.Module
                    out.Add
                        { Unit = u; Written = e.Out.Text
                          File = FileCompiler.CompiledFile(File = u.File, FullClassName = cls, Hash = FileCompiler.Sha1Hex u.Src.Text,
                                                           Analysis = Analyzer.Analysis(u.File, u.Src.Text, components, functions, Graph = graph c job shown),
                                                           JsComponents = scripts, JsDebug = debug, Meta = meta, BrowserCalls = calls) }
            raiseAll errors
            List.ofSeq out, written |> List.map (fun (u, o, p) -> p, o, u))

    /// For lynfs build: no name of a folder of this computer in what comes out.
    member val Final = false with get, set

    static member val Flags = [| "--noframework"; "--targetprofile:netcore"; "--target:library"; "--simpleresolution"; "--nowarn:25,64,1182,3370,57,26"; "--warnaserror:20,3221"; "--langversion:latest"; "--define:LYN" |]

    /// The app's own assembly, as bytes.
    member x.Build(config: LynConfig, made: Made list) : byte[] =
        let folder = Path.Combine(config.CacheDir, "fsharp", "run")
        let paths = made |> List.map (fun m -> (let p = Path.Combine(folder, m.Unit.Module + ".fs") in write p m.Written; p))
        let dll = Path.Combine(folder, "app.dll")
        let args = [| yield "fsc.exe"; yield "-o:" + dll; yield! HostCompiler.Flags; yield "--debug:embedded"; if x.Final then yield $"--pathmap:{folder}=app,{config.Root}/="
                      // (while developing every line keeps its place, so that an error names the one that threw)
                      yield (if x.Final then "--optimize+" else "--optimize-"); yield "--crossoptimize-"; yield "--tailcalls-"
                      for r in references [ Path.Combine(config.Root, "lib") ] do yield "-r:" + r
                      yield! paths |]
        let diagnostics, failure = checker.Value.Compile args |> Async.RunSynchronously
        let errors = diagnostics |> Array.filter _.Severity.IsError
        if errors.Length > 0 || failure.IsSome then
            // The first pass found nothing, so this is a mistake of Lyn's: it says where, and that it is ours
            let d = errors |> Array.tryHead
            let file, line = match d with Some d -> d.Range.FileName, d.Range.StartLine | None -> null, 1
            let file = match made |> List.tryFind (fun m -> not (isNull file) && Path.GetFileName file = m.Unit.Module + ".fs") with Some m -> m.Unit.File | None -> file
            raise (LynErrors.CompileError("Lyn wrote F# for this file that F# doesn't take. That is a mistake in Lyn: " + (match d with Some d -> words d.Message | None -> string failure), file, line))
        File.ReadAllBytes dll

    interface IHostCompiler with
        member _.HasApp = false
        member _.ComponentNames(source, file) =
            let file = Path.GetFullPath file
            let u = read (Path.GetDirectoryName file) file source
            List(u.Functions |> List.filter (fun f -> f.Capital && not f.Groups.IsEmpty) |> List.map _.Name)
        member x.Show(config, path, js) =
            let text (p: string) = p, File.ReadAllText p
            let made, _ = x.Make(config, config.SourceFiles() |> Seq.map text |> List.ofSeq, config.CodeFiles() |> Seq.map text |> List.ofSeq)
            match made |> List.tryFind (fun m -> Path.GetFullPath m.Unit.File = Path.GetFullPath path) with
            | None -> raise (FileNotFoundException($"{Path.GetFileName path} isn't one of the app's files"))
            | Some m when js -> String.Join("\n", m.File.JsComponents.Values)
            | Some m -> m.Written
        member x.Compile(config, files, code, checkOnly, inspect) =
            let list (l: IReadOnlyList<struct (string * string)>) = [ for struct (a, b) in l -> a, b ]
            let made, _ = x.Make(config, list files, list code)
            let compiled = List(made |> List.filter (fun m -> not m.Unit.Plain || m.File.Analysis.Functions.Count > 0) |> List.map _.File)
            if checkOnly then HostBuild(Files = compiled)
            else
                let bytes = x.Build(config, made)
                if not (isNull inspect) then inspect.Invoke bytes
                let assembly, context = Loading.load [ Path.Combine(config.Root, "lib") ] bytes
                HostBuild(Files = compiled, Assembly = assembly, LoadContext = context)
