/// Finds out what of each component moves in the browser, writes the JavaScript for it (Emit.fs), and says what the
/// server's version of it has to do (Front.Plan).
module Lynfs.Browser

open System
open System.Collections.Generic
open FSharp.Compiler.Symbols
open FSharp.Compiler.Symbols.FSharpExprPatterns
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open LynServer
open Lynfs.Scan
open Lynfs.Front
open Lynfs.Types
open Lynfs.Emit

/// The places of a file's syntax: the checked tree has lost how a match or a loop was written.
type Syntax(tree: ParsedInput) =
    let ranges = HashSet<struct (int * int * int * int)>()
    let matches = Dictionary<struct (int * int), SynExpr * SynMatchClause list>()
    let loops = Dictionary<struct (int * int), range * range>()
    let lets = Dictionary<struct (int * int), range * range>()
    let lasts = Dictionary<struct (int * int), range>()
    let at (r: range) = struct (r.StartLine, r.StartColumn)
    let rec last (e: SynExpr) =
        match e with
        | SynExpr.LetOrUse(l) -> last l.Body
        | SynExpr.Sequential(expr2 = b) -> last b
        | SynExpr.Typed(expr = b) -> last b
        | e -> e.Range
    let rec named p = match p with SynPat.LongIdent(longDotId = SynLongIdent(id = [ i ])) -> Some i | SynPat.Typed(pat = p) -> named p | _ -> None
    let rec ident p = match p with SynPat.Named(ident = SynIdent(i, _)) -> Some i | SynPat.Typed(pat = p) | SynPat.Paren(p, _) -> ident p | SynPat.LongIdent(longDotId = SynLongIdent(id = [ i ]); argPats = SynArgPats.Pats []) -> Some i | _ -> None
    do
        (((), tree) ||> ParsedInput.fold (fun () _ node ->
            match node with
            | SyntaxNode.SynExpr e ->
                ranges.Add(struct (e.Range.StartLine, e.Range.StartColumn, e.Range.EndLine, e.Range.EndColumn)) |> ignore
                match e with
                | SynExpr.Match(expr = x; clauses = l) -> matches[at x.Range] <- (x, l)
                | SynExpr.ForEach(pat = p; enumExpr = x) -> loops[at x.Range] <- (p.Range, x.Range)
                | _ -> ()
            | SyntaxNode.SynBinding(SynBinding(headPat = p; expr = x)) ->
                (match named p with Some i -> lasts[at i.idRange] <- last x | None -> ())
                (match ident p with Some i -> lets[at i.idRange] <- (p.Range, x.Range) | None -> ())
            | _ -> ()))
    /// The last expression of a function: what it returns.
    member _.Last(r: range) = match lasts.TryGetValue(at r) with true, m -> m | _ -> r
    member _.IsExpression(r: range) = ranges.Contains(struct (r.StartLine, r.StartColumn, r.EndLine, r.EndColumn))
    member _.Match(r: range) = match matches.TryGetValue(at r) with true, m -> Some m | _ -> None
    member _.Loop(r: range) = match loops.TryGetValue(at r) with true, m -> Some m | _ -> None
    member _.Let(r: range) = match lets.TryGetValue(at r) with true, m -> Some m | _ -> None

/// A file after checking: what was written, and what F# made of it.
type Checked =
    { Unit: Unit1
      Out: Out
      Lines: string[]
      Syntax: Lazy<Syntax>
      Nodes: Lazy<Dictionary<int, Node>>
      Holes: Lazy<Dictionary<int, Hole>> }
    member c.Start(r: range) = c.Out.Source(r.StartLine, r.StartColumn)
    member c.Error(r: range, message: string) = c.Unit.Src.Error(c.Start r, message)
    /// Something of what was checked, as a place in the source.
    member c.Range(r: range) : (int * int) option =
        let a, b = c.Start r, c.Out.SourceEnd(r.EndLine, r.EndColumn)
        if a >= b then None
        else
            let written = if r.StartLine = r.EndLine then c.Lines[r.StartLine - 1].Substring(r.StartColumn, r.EndColumn - r.StartColumn) else String.Join("\n", Seq.append [ c.Lines[r.StartLine - 1][r.StartColumn ..] ] (Seq.append c.Lines[r.StartLine .. r.EndLine - 2] [ c.Lines[r.EndLine - 1][.. r.EndColumn - 1] ]))
            let bare (t: string) = String.filter (Char.IsWhiteSpace >> not) t
            if written.Contains "LynMarkup." || bare written = bare (c.Unit.Src.Text.Substring(a, b - a)) then
                // (what follows elif is an if by itself)
                if String.CompareOrdinal(c.Unit.Src.Text, a, "elif", 0, 4) = 0 && Char.IsWhiteSpace c.Unit.Src.Text[a + 4] then Some(a + 2, b) else Some(a, b)
            else None

    /// Whether the compiler put brackets around what is there: {for x in list -> ...} is a list.
    member c.Wrapped(r: range, a: int) = c.Lines[r.StartLine - 1][r.StartColumn] = '[' && c.Unit.Src.Text[a] <> '['

type Member = { V: FSharpMemberOrFunctionOrValue; Args: FSharpMemberOrFunctionOrValue list list; Body: FSharpExpr; In: Checked }

type Signal = { Name: string; Kind: string; Init: FSharpExpr; Args: FSharpExpr list }

/// What the compiler hands to the server about a component's browser code.
type Compiled = { Js: string; Debug: string; Modules: string list; Calls: string list }

type Job(members: Dictionary<string, Member>, errors: List<exn>) =
    let facts = Dictionary<string, Facts>()
    member _.Members = members
    member _.Errors = errors
    member _.Find(m: FSharpMemberOrFunctionOrValue) = match members.TryGetValue(fullName m) with true, x -> Some x | _ -> None
    member _.IsComponent(m: FSharpMemberOrFunctionOrValue) =
        match members.TryGetValue(fullName m) with
        | true, x -> not x.In.Unit.Plain && Char.IsUpper x.V.DisplayNameCore[0] && kind x.Body.Type = 'H' && not x.Args.IsEmpty
        | _ -> false
    member j.Facts(m: Member) =
        let k = fullName m.V
        match facts.TryGetValue k with
        | true, f -> f
        | _ ->
            let f = Facts(j, m)
            facts[k] <- f
            f

/// What a component has in it.
and Facts(job: Job, m: Member) =
    let signals = Dictionary<string, Signal>()
    let moving = HashSet<string>()
    let functions = Dictionary<string, FSharpExpr>()
    let locals = List<FSharpMemberOrFunctionOrValue * FSharpExpr>()
    let names = List<string>()
    let mutable handlers = false
    let mutable root = m.Body
    let parameters = m.Args |> List.concat |> List.map idOf |> HashSet

    let isParameter e = match e with Value v -> parameters.Contains(idOf v) | _ -> false
    let rec outside (f: FSharpExpr -> unit) (e: FSharpExpr) =
        f e
        match e with
        | Writes(("On" | "Does"), _, _) -> ()
        | _ -> for x in e.ImmediateSubExpressions do outside f x
    do
        // The names at the top of the component, in their order
        let rec go e =
            match e with
            | Let((v, Call(None, f, _, _, args), _), b) when (fullName f).StartsWith "Lyn.Functions." && List.contains f.LogicalName [ "state"; "context"; "live"; "call"; "callOn" ] ->
                signals[idOf v] <- { Name = v.DisplayName; Kind = (if f.LogicalName = "callOn" then "call" else f.LogicalName); Init = List.last args; Args = args }
                names.Add v.DisplayName
                go b
            | Let((v, init, _), b) ->
                locals.Add((v, init))
                names.Add v.DisplayName
                if kind v.FullType = 'F' then functions[idOf v] <- init
                go b
            | LetRec(l, b) ->
                for v, init, _ in l do
                    locals.Add((v, init))
                    names.Add v.DisplayName
                    if kind v.FullType = 'F' then functions[idOf v] <- init
                go b
            | Sequential(_, b) -> go b
            | e -> root <- e
        go m.Body
        m.Body |> outside (fun e ->
            match e with
            | Writes("On", _, _) -> handlers <- true
            | Writes("Does", _, [ _; h ]) when not (isParameter h) -> handlers <- true
            | _ -> ())

    let handler (e: FSharpExpr) = (let t = strip e.Type in t.IsFunctionType && kind t.GenericArguments[1] = 'U')

    let moves (more: string -> bool) (e: FSharpExpr) =
        exists (fun x ->
            match x with
            | Value v -> (let k = idOf v in signals.ContainsKey k || moving.Contains k || more k)
            | Writes("On", _, _) -> true
            | Writes("Does", _, [ _; h ]) -> not (isParameter h) || more ""
            | Call(None, f, _, _, _) when (fullName f) = "Lyn.Functions.op_ColonEquals" -> true
            | Call(None, f, _, _, args) when job.IsComponent f -> args |> List.exists (fun a -> handler a && not (isParameter a))
            | _ -> false) e
    do
        let mutable go = true
        while go do
            go <- false
            for v, init in locals do
                if not (moving.Contains(idOf v)) && moves (fun _ -> false) init then
                    moving.Add(idOf v) |> ignore
                    go <- true

    /// What a name at the top of the component stands for.
    member _.Init(v: FSharpMemberOrFunctionOrValue) = locals |> Seq.tryPick (fun (w, init) -> if idOf w = idOf v && not w.IsMutable then Some init else None)
    member _.Signals = signals
    member _.Calls = signals.Values |> Seq.filter (fun s -> s.Kind = "call") |> List.ofSeq
    member _.Moving = moving
    member _.Functions = functions
    member _.Root = root
    member _.Names = names
    member _.IsHandler e = handler e
    member _.IsParameter(v: FSharpMemberOrFunctionOrValue) = parameters.Contains(idOf v)
    member _.Moves(e, more) = moves more e
    member _.Interactive = signals.Count > 0 || handlers
    /// Whether a parameter is shown in one place, whatever happens.
    member _.ShownOnce(p: FSharpMemberOrFunctionOrValue) =
        let mutable all = 0
        let mutable shown = 0
        m.Body |> visit (fun e ->
            (match e with
             | Value v when idOf v = idOf p -> all <- all + 1
             | Writes("Put", _, [ Value v ]) when idOf v = idOf p -> shown <- shown + 1
             | _ -> ())
            true)
        // (in a lambda, a branch or a list it could be there more often or not at all)
        let direct = (match isMarkup root with Some(_, b) -> statements b |> List.exists (function Writes("Put", _, [ Value v ]) -> idOf v = idOf p | _ -> false) | None -> false)
        all = 1 && shown = 1 && direct

let private noEnv frame server = { Frame = frame; Names = Map.empty; Origins = Map.empty; Server = server; Handler = false; Guards = []; Declared = []; Outer = ValueNone }

let private arrow (f: Frame) (code: string) = if f.Temps.Count > 0 then $"{{ let {(commas f.Temps)}; return {code}; }}" else wrap code

let private contexts (f: Facts) =
    let l = f.Signals.Values |> Seq.filter (fun s -> s.Kind = "context") |> List.ofSeq
    if l.IsEmpty then None
    else
        Some("{ " + (l |> List.map (fun s ->
            match s.Args with
            | Const((:? string as k), _) :: _ -> $"{s.Name}: {js k}"
            | _ -> no s.Init.Range "context needs its name written out: context \"cart\" ...") |> String.concat ", ") + " }")

/// Whether a function does what only a handler may: change state, use the browser or the event.
let private writes (e: FSharpExpr) =
    exists (function Call(None, f, _, _, _) -> (let n = fullName f in n = "Lyn.Functions.op_ColonEquals" || n.StartsWith "Lyn.Browser.")
                     | Call(Some _, f, _, _, _) ->
                         let n = fullName f
                         n.StartsWith "Lyn.LynEvent." || n.StartsWith "Lyn.LynElement." || n.StartsWith "Lyn.LynFile." || (n.StartsWith "Lyn.LynCall`1." && List.contains f.LogicalName [ "run"; "send" ])
                     | _ -> false) e

/// The parts that all browser code has.
[<AbstractClass>]
type Base(job: Job, script: Script, home: Checked) =
    inherit Part(script)
    member _.Home = home
    override _.Mark r = script.Mark(home.Unit, home.Start r)
    override _.Note u = match u with Unsupported(r, m) -> (job.Errors.Add(home.Error(r, m)); true) | _ -> false

    /// A function or value of the app with [<Shared>].
    member x.Shared(m: FSharpMemberOrFunctionOrValue, at: range) : (string * string) option =
        if not (hasAttribute "Shared" m) then None
        else
            match job.Find m with
            | None -> None
            | Some target ->
                let k = "shared " + fullName m
                match script.Named.TryGetValue k with
                | true, n -> Some(n, "")
                | _ ->
                    let n = script.Name m.DisplayNameCore
                    script.Named[k] <- n
                    let part = SharedPart(job, script, target.In)
                    try
                        script.Parts.Add $"const {n} = {part.Write target};"
                        Some(n, "")
                    with Unsupported(r, why) -> raise (target.In.Error(r, $"{m.DisplayNameCore} is [<Shared>], and the browser can't do this: {why}"))

    /// <Card ...> in markup that the browser draws.
    member x.Draw(call: FSharpExpr, key: FSharpExpr option, env: Env) : string =
        match call with
        | Call(None, f, _, _, args) ->
            (match job.Find f with
             | Some target when job.IsComponent f ->
                script.Modules.Add "blocks" |> ignore
                script.Modules.Add "components" |> ignore
                let form = x.Form(target, call.Range)
                let ps = List.concat target.Args |> List.filter (fun p -> kind p.FullType <> 'U')
                let args = args |> List.filter (isUnit >> not)
                let props = List<string>()
                let mutable children = "undefined"
                for p, a in List.zip ps args do
                    let n = p.DisplayName
                    match kind p.FullType with
                    | 'F' when kind (strip p.FullType).GenericArguments[1] = 'U' ->
                        if not (isEvent n) then no a.Range $"A handler that a component gets has a name such as onPress: call {n} of {f.DisplayNameCore} on{string (Char.ToUpperInvariant n[0])}{n[1..]}"
                        props.Add $"""{n}: {x.Handler("prop", a, env)}"""
                    | 'H' ->
                        let v = match a with MarkupOf(_, b) -> (let l = x.Markup(b, env) in "[" + (commas l) + "]") | Call(None, e, _, _, _) when fullName e = "Lyn.LynMarkup.empty" -> "null" | _ -> x.Shown(a, env)
                        if n = "children" then children <- v else props.Add $"{n}: {v}"
                    | _ ->
                        let a = match a with Call(None, o, _, _, [ y ]) when (let n = fullName o in n = "Lyn.LynMarkup.opt" || n.StartsWith "Lyn.LynOptional." || n.EndsWith "LynMarkup.opt.Static") -> y | a -> a
                        props.Add $"{n}: {x.Ex(a, env)}"
                let k = key |> Option.map (fun k -> x.Ex(k, { env with Outer = ValueNone }))
                let list = if props.Count = 0 then "{}" else "{ " + (commas props) + " }"
                $"__pe.c({form}, {list}" + (if children <> "undefined" || k.IsSome then ", " + children else "") + (match k with Some k -> ", " + k | None -> "") + ")"
             | _ -> no call.Range "This component can't be drawn in the browser")
        | _ -> no call.Range "This component can't be drawn in the browser"

    member private x.Form(target: Member, at: range) : string =
        let k = "form " + fullName target.V
        match script.Named.TryGetValue k with
        | true, n -> n
        | _ ->
            let n = script.Name target.V.DisplayNameCore
            script.Named[k] <- n
            let part = Drawn(job, script, target)
            try
                script.Parts.Add $"const {n} = {part.Write()};"
                n
            with Unsupported(r, why) when part.Here ->
                let line = target.In.Unit.Src.Line(target.In.Start r)
                let file = IO.Path.GetFileName target.In.Unit.File
                no at $"The browser has to draw <{target.V.DisplayNameCore}> here, because it is in markup that follows state or gets a handler, and line {line} of {file} can't run there: {why}"

/// A function that server and browser share.
and SharedPart(job: Job, script: Script, home: Checked) =
    inherit Base(job, script, home)
    override _.Note _ = false
    override _.Stateful(_, _) = true
    override _.Value(_, _, _) = None
    override _.Take(_, _) = None
    override _.TakeText(_, _, _, r) = no r "Permissions are known on the server only"
    override x.Component(_, call, key, env) = x.Draw(call, key, env)
    override x.Function(m, r, _) = x.Shared(m, r)
    override _.Sides(_, env) = env, env
    override _.Signal(v, r) = no r $"{v.DisplayName} isn't state"
    override _.Asked _ = None
    override _.Clauses(_, _, env) = fun _ -> env
    override _.Looped(_, env) = env
    override _.Bound(_, _, env) = env
    member x.Write(m: Member) : string =
        let f = Frame false
        let ps = List.concat m.Args |> List.filter (fun p -> kind p.FullType <> 'U')
        let names = ps |> List.map (fun p -> script.Name p.DisplayName)
        let env = List.zip ps names |> List.fold (fun (e: Env) (p, n) -> e.With(p, n, Moves)) (noEnv f false)
        if m.Args.IsEmpty then arrow f (x.Ex(m.Body, env)) |> fun c -> (if f.Temps.Count > 0 then $"(() => {c})()" else c)
        else $"""({(commas names)}) => {x.Body(m.Body, env, f, "")}"""

/// A component as the browser draws it by itself, for markup that follows state.
and Drawn(job: Job, script: Script, m: Member) =
    inherit Base(job, script, m.In)
    let facts = job.Facts m
    let failed = Dictionary<string, exn>()
    let mutable here = true
    member _.Here = here
    override _.Note _ = false
    override _.Stateful(e, env) = facts.Moves(e, fun k -> env.Origins.ContainsKey k)
    override _.Value(v, r, _) =
        match failed.TryGetValue(idOf v) with
        | true, e -> raise e
        | _ ->
            match facts.Signals.TryGetValue(idOf v) with
            | true, s when s.Kind = "call" -> no r $"{s.Name} is used by what it has: {s.Name}.data, {s.Name}.loading, {s.Name}.run()"
            | true, s -> Some("s." + s.Name)
            | _ -> if facts.IsParameter v then Some("p." + v.DisplayName) else None
    override _.Take(_, _) = None
    override _.TakeText(_, _, _, r) = no r "Permissions are known on the server only: give the component a parameter for it"
    override x.Component(_, call, key, env) = x.Draw(call, key, env)
    override x.Function(v, r, env) =
        match script.Named.TryGetValue("local " + idOf v + fullName m.V) with
        | true, n -> Some(n, "s, p, ")
        | _ -> x.Shared(v, r)
    override _.Sides(_, env) = env, env
    override _.Signal(v, r) =
        match facts.Signals.TryGetValue(idOf v) with
        | true, s when s.Kind <> "call" -> s.Name
        | _ -> no r $"{v.DisplayName} isn't state"
    override _.Asked _ = None
    override _.Clauses(_, _, env) = fun _ -> env
    override _.Looped(_, env) = env
    override _.Bound(_, _, env) = env

    member x.Write() : string =
        for s in facts.Signals.Values do if s.Kind = "live" || s.Kind = "call" then no s.Init.Range $"{s.Kind} is for components that the server draws"
        let sb = Text.StringBuilder $"{{ name: {js m.V.DisplayNameCore}"
        let ps = List.concat m.Args |> List.filter (fun p -> kind p.FullType <> 'U')
        let optional = ps |> List.filter (fun p -> kind p.FullType = 'O' || kind p.FullType = 'H')
        if not optional.IsEmpty then sb.Append(", d: () => ({ " + (commas (optional |> List.map (fun p -> p.DisplayName + ": null"))) + " })") |> ignore
        /// The names in front of the markup; `state` says what to do with a signal.
        let rec top (e: FSharpExpr) (env: Env) (code: Text.StringBuilder) (init: bool) (left: int ref) : FSharpExpr * Env =
            match e with
            | Let((v, _, _), b) when facts.Signals.ContainsKey(idOf v) ->
                let s = facts.Signals[idOf v]
                if init then
                    let n = script.Name s.Name
                    code.Append $" const {n} = {x.Ex(s.Init, env)};" |> ignore
                    left.Value <- left.Value - 1
                    if left.Value = 0 then b, env.With(v, n, Moves) else top b (env.With(v, n, Moves)) code init left
                else top b env code init left
            | Let((v, value, _), b) -> top b (local v value env code init) code init left
            | LetRec(l, b) ->
                if not init then for v, _, _ in l do script.Named["local " + idOf v + fullName m.V] <- script.Name v.DisplayName
                let mutable env = env
                for v, value, _ in l do env <- local v value env code init
                top b env code init left
            | Sequential(a, b) ->
                (match a with
                 | Call(None, f, _, _, _) when (fullName f).StartsWith "Lyn.Page." -> ()
                 | a when isUnit a -> ()
                 | a -> if not init then no a.Range "This runs while the component is drawn, which the browser does here: only values and markup belong there")
                top b env code init left
            | e -> e, env
        and local v value env code init : Env =
            let key = "local " + idOf v + fullName m.V
            try
                if kind v.FullType = 'F' then
                    if init then env
                    else
                        let n = match script.Named.TryGetValue key with true, n -> n | _ -> script.Name v.DisplayName
                        script.Named[key] <- n
                        let waits = exists x.Asks value
                        if waits then script.Asyncs.Add(idOf v) |> ignore
                        let c, f = x.Lambda(value, { env with Handler = facts.Moving.Contains(idOf v) || waits || writes value }, waits)
                        let c = if c.StartsWith "()" then "(s, p)" + c[2..] else "(s, p, " + c[1..]
                        code.Append($""" const {n} = {(if f.Waits then "async " else "")}{c};""") |> ignore
                        env
                elif not init && facts.Moving.Contains(idOf v) then
                    // It follows the state, also in the middle of a handler
                    let n = script.Name v.DisplayName
                    let f = Frame false
                    let c = arrow f (x.Ex(value, { env with Frame = f }))
                    code.Append $" const {n} = (s, p) => {c};" |> ignore
                    env.With(v, $"{n}(s, p)", Moves)
                else
                    let n = script.Name v.DisplayName
                    let c = x.Ex(value, env)
                    code.Append $" const {n} = {c};" |> ignore
                    env.With(v, n, Moves)
            with Unsupported _ as u ->
                failed[idOf v] <- u
                env
        let temps (f: Frame) = if f.Temps.Count > 0 then $" let {(commas f.Temps)};" else ""
        if facts.Signals.Count > 0 then
            let f = Frame false
            let code = Text.StringBuilder()
            let _, env = top m.Body (noEnv f false) code true (ref facts.Signals.Count)
            let values = facts.Signals |> Seq.map (fun kv -> $"{kv.Value.Name}: {env.Names[kv.Key]}")
            sb.Append($""", init: (p) => {{{temps f}{code} return {{ {(commas values)} }}; }}""") |> ignore
            match contexts facts with
            | Some c -> (sb.Append(", context: " + c) |> ignore; script.Modules.Add "context" |> ignore)
            | None -> ()
        failed.Clear()
        let f = Frame false
        let code = Text.StringBuilder()
        let root, env = top m.Body (noEnv f false) code false (ref 0)
        let body = x.Block(root, env, Return)
        sb.Append($", render: (s, p) => {{{temps f}{code} {body} }} }}").ToString()

/// A component that the server draws, and that is alive in the browser.
type Island(job: Job, m: Member, plan: Plan) =
    inherit Base(job, Script(), m.In)
    let home = m.In
    let facts = job.Facts m
    let elements = Dictionary<int, int>()
    let events, texts, attrs, blocks, calls, page = List<string>(), List<string>(), List<string>(), List<string>(), List<string>(), List<string>()
    let before = List<Before>()
    let keys = Dictionary<string, string>()
    let used = HashSet<string>()
    let computed = Dictionary<string, string>()
    let pending = Dictionary<string, FSharpExpr>()
    let mutable spots = 0
    let mutable whole = None
    /// The permissions around the markup that is being read.
    let mutable within: Guard list = []

    let keyFor (name: string) =
        let mutable n = name
        let mutable i = 1
        while not (used.Add n) do
            i <- i + 1
            n <- $"{name}{i}"
        n

    /// Whether a function asks the server, itself or through another one.
    let rec asks (e: FSharpExpr) (seen: HashSet<string>) =
        exists (function
            | Call(None, f, _, _, _) -> hasAttribute "Rpc" f || fullName f = "Lyn.Functions.await"
            | Value v when facts.Functions.ContainsKey(idOf v) && seen.Add(idOf v) -> asks facts.Functions[idOf v] seen
            | _ -> false) e

    let attempt (x: Island) (work: unit -> unit) =
        try work () with
        | Unsupported(r, why) -> job.Errors.Add(home.Error(r, why))
        | :? LynErrors.CompileError as e -> job.Errors.Add e

    /// Whether something in e is the server's: a value from there, or a function that the browser doesn't have.
    let needsServer (e: FSharpExpr) (env: Env) =
        let own = HashSet<string>()
        exists (function
            | Lambda(v, _) | Let((v, _, _), _) -> own.Add(idOf v) |> ignore; false
            | DecisionTree(_, targets) -> (for l, _ in targets do for v in l do own.Add(idOf v) |> ignore); false
            | Value v -> not (env.Names.ContainsKey(idOf v) || own.Contains(idOf v))
            | Call(_, m, _, _, _) -> isOwn m && not (hasAttribute "Shared" m)
            | _ -> false) e

    let guards (env: Env) (at: range) =
        [ for g in env.Guards do
            match g with
            | Scope s -> yield s
            | Unclear r -> no at "Whether the browser may know this depends on something that only code in a lambda or a pattern knows. Give the condition a name in a let before the markup" ]

    let take (x: Island) key what (env: Env) (at: range) (name: string) =
        let scopes = guards env at
        let id = sprintf "%A %A" what scopes
        match keys.TryGetValue(sprintf "%A %A" what ([]: Front.Scope list)) with
        | true, k -> k
        | _ ->
            match keys.TryGetValue id with
            | true, k -> k
            | _ ->
                let k = keyFor name
                keys[id] <- k
                before.Add(Front.Take(k, scopes, what))
                k

    member _.Env(f: Frame) = { noEnv f true with Guards = within }

    override _.Stateful(e, env) = facts.Moves(e, fun k -> (match env.Origins.TryFind k with Some Moves -> true | _ -> false))

    override _.Value(v, r, _) =
        match facts.Signals.TryGetValue(idOf v) with
        | true, s when s.Kind = "call" -> no r $"{s.Name} is used by what it has: {s.Name}.data, {s.Name}.loading, {s.Name}.run()"
        | true, s -> Some("s." + s.Name)
        | _ ->
            match computed.TryGetValue(idOf v) with
            | true, n -> Some $"{n}(s, p)"
            | _ -> if facts.IsParameter v && kind v.FullType = 'F' && kind (strip v.FullType).GenericArguments[1] = 'U' then Some "null" else None

    override x.Take(e, env) =
        // (x.Value on an option reads x in place, which gives it a type that can't be named)
        let given = match e with Value v -> v.FullType | _ -> e.Type
        if not (carried 0 given) || kind given = 'U' then None
        elif env.Guards |> List.exists (function Unclear _ -> true | _ -> false) && not (needsServer e env) then None
        else
            // A name that means something else further down would mean that here
            visit (fun y -> (match y with
                             | Value v when not v.IsModuleValueOrMember && not (env.Names.ContainsKey(idOf v)) && (facts.Names |> Seq.filter ((=) v.DisplayName) |> Seq.length) > 1 ->
                                no y.Range $"{v.DisplayName} has two meanings in this component: give the second one another name"
                             | _ -> ()); true) e
            // A name, or a field of one: written as such, wherever the compiler says it stands
            let rec chain e =
                match e with
                | Value v when not v.IsCompilerGenerated || facts.Names.Contains v.DisplayName -> Some [ v.DisplayName ]
                | FSharpFieldGet(Some o, _, f) -> chain o |> Option.map (fun n -> n @ [ f.Name ])
                | Coerce(_, y) | AddressOf y -> chain y
                | Application(f, _, l) when not l.IsEmpty && List.forall isUnit l && kind f.Type <> 'F' -> chain f
                | Call(Some o, m, _, _, l) when m.LogicalName = "get_Value" && List.forall isUnit l && nameOf (match o with Value v -> v.FullType | _ -> o.Type) = "Microsoft.FSharp.Core.FSharpOption`1" -> chain o |> Option.map (fun n -> n @ [ "Value" ])
                | _ -> None
            let shown k = Some(if hasMarkup e.Type then $"__fs.node(p.{k})" else $"p.{k}")
            match chain e with
            | Some path -> shown (take x "" (Choice1Of2("(" + String.concat "." path + ")")) env e.Range ((String.concat "_" path).Split '`' |> String.concat ""))
            | None ->
            let ok = home.Syntax.Value.IsExpression e.Range && (match env.Outer with ValueSome r -> r <> e.Range | ValueNone -> true)
            match (match e with DecisionTree _ | Let _ | Sequential _ | LetRec _ -> None | _ when ok -> home.Range e.Range | _ -> None) with
            | None -> None
            | Some _ when not (isInner e) && isMade e -> None
            | Some(a, b) when isInner e && not (home.Wrapped(e.Range, a)) && (let t = home.Unit.Src.Text.Substring(a, b - a) in not (t.Contains "Seq." || t.StartsWith "seq")) -> None
            | Some(a, b) when home.Wrapped(e.Range, a) -> shown (take x "" (Choice2Of2(a, -b)) env e.Range "k")
            | Some r -> shown (take x "" (Choice2Of2 r) env e.Range "k")

    override x.TakeText(name, code, env, r) = "p." + take x "" (Choice1Of2 code) env r "may"

    override x.Component(id, call, key, env) =
        // With nothing in it that moves, the server draws it and the page has the HTML
        let interactive = match call with Call(None, f, _, _, _) -> (match job.Find f with Some t when job.IsComponent f -> (job.Facts t).Interactive | _ -> false) | _ -> false
        if not env.Handler && not interactive && not (x.Moving(call, env)) && (match key with Some k -> not (x.Moving(k, env)) | None -> true) then
            let n = home.Nodes.Value[id]
            let k = take x "" (Choice2Of2(n.At, n.End)) env call.Range "html"
            $"__fs.node(p.{k})"
        else x.Draw(call, key, env)

    override x.Function(v, r, env) =
        let k = idOf v
        match x.Script.Named.TryGetValue("local " + k) with
        | true, n -> Some(n, "s, p, ")
        | _ ->
            match pending.TryGetValue k with
            | true, value ->
                let script = x.Script
                let n = script.Name v.DisplayName
                script.Named["local " + k] <- n
                let waits = asks value (HashSet())
                if waits then script.Asyncs.Add k |> ignore
                let f = Frame waits
                let c, f = x.Lambda(value, { x.Env f with Handler = waits || writes value }, waits)
                let c = if c.StartsWith "()" then "(s, p)" + c[2..] elif c.StartsWith "(" then "(s, p, " + c[1..] else no v.DeclarationLocation $"{v.DisplayName} is written as let {v.DisplayName} x = ... when the browser uses it"
                script.Parts.Add($"""const {n} = {(if f.Waits then "async " else "")}{c};""")
                Some(n, "s, p, ")
            | _ -> x.Shared(v, r)

    override x.Signal(v, r) =
        match facts.Signals.TryGetValue(idOf v) with
        | true, s when s.Kind <> "call" -> s.Name
        | _ -> no r $"{v.DisplayName} isn't state"

    override _.Asked v = match facts.Signals.TryGetValue(idOf v) with true, s when s.Kind = "call" -> Some(s.Name, facts.Calls |> List.findIndex (fun c -> c.Name = s.Name)) | _ -> None

    // ----- what the server decides

    member private x.Condition(e: FSharpExpr, want: bool, env: Env) : Choice<Cond, unit, range> =
        let both l (join: Cond list -> Cond) needAll =
            let hazy = l |> List.tryPick (function Choice3Of3 r -> Some r | _ -> None)
            match hazy with
            | Some r -> Choice3Of3 r
            | None ->
                let known = l |> List.choose (function Choice1Of3 c -> Some c | _ -> None)
                if known.IsEmpty || (needAll && known.Length < l.Length) then Choice2Of3() else Choice1Of3(join known)
        match e with
        // (the name of a condition that follows state stands for what it is)
        | Value v when facts.Moving.Contains(idOf v) && (facts.Init v).IsSome && kind v.FullType = 'B' -> x.Condition((facts.Init v).Value, want, env)
        | Call(None, f, _, _, ([ a; Const((:? bool as b), _) ] | [ Const((:? bool as b), _); a ])) when f.LogicalName = "op_Equality" || f.LogicalName = "op_Inequality" -> x.Condition(a, (want = (b = (f.LogicalName = "op_Equality"))), env)
        | Let((v, init, _), b) -> x.Condition(b, want, env.With(v, "", (if x.Stateful(init, env) then Moves else Hazy)))
        | _ when not (x.Stateful(e, env)) ->
            if exists (function Value v -> env.Origins.TryFind(idOf v) = Some Hazy | _ -> false) e then Choice3Of3 e.Range
            elif isMade e then
                // The test of a pattern, which the source doesn't have as an expression: said anew, for a name or a field of one
                let rec path e =
                    match e with
                    | Value v when not v.IsCompilerGenerated || facts.Names.Contains v.DisplayName -> Some v.DisplayName
                    | FSharpFieldGet(Some o, _, f) -> path o |> Option.map (fun n -> n + "." + f.Name)
                    | Coerce(_, y) -> path y
                    | _ -> None
                let said =
                    match (match e with Application(f, _, l) when List.forall isUnit l -> f | e -> e) with
                    | Call(None, _, _, _, [ y; Const(c, _) ]) when (match c with :? string | :? int | :? char -> true | _ -> false) ->
                        path y |> Option.map (fun n -> n + " = " + (match c with :? string as s -> literal s | :? char as c -> "char " + string (int c) | c -> "(" + string c + ")"))
                    | Call(o, m, _, _, args) when m.LogicalName.StartsWith "get_" && (Option.toList o @ args |> List.filter (isUnit >> not)).Length = 1 ->
                        path (Option.toList o @ args).Head |> Option.map (fun n -> n + "." + m.LogicalName[4..])
                    | UnionCaseTest(y, t, c) ->
                        let case =
                            match kind t with
                            | 'O' -> if c.Fields.Count > 0 then "Some _" else "None"
                            | 'L' -> if c.Fields.Count > 0 then "_ :: _" else "[]"
                            | _ -> (let d = (define t).Value in (if d.AccessPath = "global" then "" else d.AccessPath + ".") + d.DisplayName + "." + c.Name + (if c.Fields.Count > 0 then " _" else ""))
                        path y |> Option.map (fun n -> $"match {n} with {case} -> true | _ -> false")
                    | _ -> None
                match said with
                | Some t -> Choice1Of3(if want then Said t else Not(Said t))
                | None -> Choice3Of3 e.Range
            else
                match home.Range e.Range with
                | Some(a, b) -> Choice1Of3(if want then Range(a, b) else Not(Range(a, b)))
                | None -> Choice3Of3 e.Range
        | IfThenElse(a, b, Const((:? bool as f), _)) when not f ->
            // a && b
            if want then both [ x.Condition(a, true, env); x.Condition(b, true, env) ] All false else both [ x.Condition(a, false, env); x.Condition(b, false, env) ] Any true
        | IfThenElse(a, Const((:? bool as t), _), b) when t ->
            if want then both [ x.Condition(a, true, env); x.Condition(b, true, env) ] Any true else both [ x.Condition(a, false, env); x.Condition(b, false, env) ] All false
        | Call(None, f, _, _, [ a ]) when fullName f = "Microsoft.FSharp.Core.Operators.not" -> x.Condition(a, not want, env)
        | IfThenElse(a, b, c) ->
            both [ both [ x.Condition(a, true, env); x.Condition(b, want, env) ] All false; both [ x.Condition(a, false, env); x.Condition(c, want, env) ] All false ] Any true
        | _ -> Choice2Of3()

    override x.Sides(e, env) =
        let side want =
            match x.Condition(e, want, env) with
            | Choice1Of3 c -> { env with Guards = env.Guards @ [ Scope(When c) ] }
            | Choice2Of3() -> env
            | Choice3Of3 r -> { env with Guards = env.Guards @ [ Unclear r ] }
        side true, side false

    /// Where the names in a piece of code come from.
    member private x.OriginOfText(r: range, env: Env) : Origin =
        let mutable worst = Known
        let rank o = match o with Known -> 0 | Loops -> 1 | Hazy -> 2 | Moves -> 3
        let up o = if rank o > rank worst then worst <- o
        match home.Range r with
        | None -> Hazy
        | Some(a, b) ->
            for t in home.Unit.Tokens do
                if t.Start >= a && t.Stop <= b && t.Kind = Operand then
                    let w = home.Unit.Src.Text.Substring(t.Start, t.Stop - t.Start).Trim('`')
                    if t.Start = 0 || home.Unit.Src.Text[t.Start - 1] <> '.' then
                        for s in facts.Signals.Values do if s.Name = w then up Moves
                        for k in facts.Moving do if k.StartsWith(w + "@") then up Moves
                        for kv in env.Origins do if kv.Key.StartsWith(w + "@") then up kv.Value
            worst

    override x.Clauses(e, d, env) =
        if not env.Server then fun _ -> env
        else
            let unclear = { env with Guards = env.Guards @ [ Unclear e.Range ] }
            match home.Syntax.Value.Match e.Range with
            | None -> if exists (function Value v -> (match env.Origins.TryFind(idOf v) with Some Moves -> true | _ -> facts.Signals.ContainsKey(idOf v) || facts.Moving.Contains(idOf v)) | _ -> false) d then (fun _ -> env) else (fun _ -> unclear)
            | Some(scrutinee, clauses) ->
                let rec bare p = match p with SynPat.Paren(p, _) -> bare p | p -> p
                let parts = match scrutinee with SynExpr.Tuple(exprs = l) | SynExpr.Paren(expr = SynExpr.Tuple(exprs = l)) -> l | e -> [ e ]
                let origins = parts |> List.map (fun p -> x.OriginOfText(p.Range, env))
                if origins |> List.forall ((=) Moves) then fun _ -> env
                elif origins |> List.contains Hazy then fun _ -> unclear
                else
                    let patterns (p: SynPat) =
                        if parts.Length = 1 then Some [ p ]
                        else match bare p with
                             | SynPat.Tuple(elementPats = l) when l.Length = parts.Length -> Some l
                             | SynPat.Wild _ -> Some(parts |> List.map (fun _ -> p))
                             | _ -> None
                    let free p = match bare p with SynPat.Wild _ | SynPat.Named _ -> true | _ -> false
                    let own l = List.zip origins l |> List.filter (fun (o, _) -> o <> Moves) |> List.map snd
                    let range (r: range) = match home.Range r with Some x -> x | None -> no r "This pattern can't be asked on the server"
                    fun i ->
                        let all = clauses |> List.truncate (i + 1) |> List.map (fun (SynMatchClause(pat = p; whenExpr = w)) -> patterns p, w)
                        if all.Length <= i || all |> List.exists (fun (p, _) -> p.IsNone) then unclear
                        else
                            let lines =
                                all |> List.mapi (fun j (p, w) ->
                                    let p = p.Value
                                    let moves = w |> Option.exists (fun w -> x.OriginOfText(w.Range, { env with Origins = env.Origins }) = Moves)
                                    let others = List.zip origins p |> List.forall (fun (o, p) -> o <> Moves || free p)
                                    if j < i && (moves || not others) then None
                                    else Some(own p |> List.map (fun p -> range p.Range), (match w with Some w when not moves -> Some(range w.Range) | _ -> None)))
                                |> List.choose id
                            let origin = if List.contains Loops origins then Loops else Known
                            let declared = own (all[i] |> fst).Value |> List.map (fun p -> p.Range, origin)
                            { env with Guards = env.Guards @ [ Scope(Clause(own parts |> List.map (fun p -> range p.Range), lines)) ]; Declared = declared @ env.Declared }

    override x.Looped(list, env) =
        if not env.Server || x.Stateful(list, env) then env
        else
            match home.Syntax.Value.Loop list.Range with
            | Some(p, l) when not (exists (function Value v -> env.Origins.TryFind(idOf v) = Some Hazy | _ -> false) list) ->
                (match home.Range p, home.Range l with
                 | Some a, Some b -> { env with Guards = env.Guards @ [ Scope(Loop(a, b)) ]; Declared = (p, Loops) :: env.Declared }
                 | _ -> env)
            | _ -> env

    override x.Bound(v, init, env) =
        match home.Syntax.Value.Let v.DeclarationLocation with
        | Some(p, i) when not v.IsCompilerGenerated && not (exists (function Value w -> env.Origins.TryFind(idOf w) = Some Hazy | _ -> false) init) ->
            (match home.Range p, home.Range i with
             | Some a, Some b ->
                let origin = if exists (function Value w -> env.Origins.TryFind(idOf w) = Some Loops | _ -> false) init then Loops else Known
                { env with Guards = env.Guards @ [ Scope(Front.Bind(a, b)) ]; Declared = (p, origin) :: env.Declared }
             | _ -> env)
        | _ -> env

    // ----- the component

    member private x.Element(id: int) =
        match elements.TryGetValue id with
        | true, n -> n
        | _ ->
            let n = elements.Count + 1
            elements[id] <- n
            plan.Elements[id] <- n
            n

    member private x.Arrow(write: Env -> string) = (let f = Frame false in let c = write (x.Env f) in arrow f c)

    member private x.Slot(key: int, isText: bool, write: Env -> string) =
        spots <- spots + 1
        let n = spots
        let code = x.Arrow write
        if isText then
            texts.Add $"\"{n}\": (s, p) => {code}"
            plan.Texts[key] <- n
        else
            x.Script.Modules.Add "blocks" |> ignore
            blocks.Add $"\"{n}\": (s, p) => {code}"
            plan.Blocks[key] <- n

    member private x.Walk(body: FSharpExpr) =
        let env0 = x.Env(Frame false)
        let mutable element = 0
        let stack = Stack<int>()
        let holds e = x.Stateful(e, env0)
        for s in statements body do
            match s with
            | PermissionOf(_, p, inner) ->
                let outer = within
                (match p with
                 | Const((:? string as key), _) -> within <- within @ [ Scope(When(Said $"isAllowed {literal key}")) ]
                 | _ -> (match home.Range p.Range with
                         | Some(a, b) when not (holds p) -> within <- within @ [ Scope(When(Said $"isAllowed ({home.Unit.Src.Text.Substring(a, b - a)})")) ]
                         | _ -> job.Errors.Add(home.Error(p.Range, "permission is known to the server: a text, or a value from there"))))
                x.Walk inner
                within <- outer
            | Writes("Tag", id, _) -> (stack.Push element; element <- id)
            | Writes("End", _, _) -> element <- stack.Pop()
            | Writes("Attr", _, [ n; v ]) when holds v ->
                attempt x (fun () ->
                    let code = x.Arrow(fun env -> x.Attribute(v, env))
                    attrs.Add $"{{ el: {x.Element element}, attr: {js (str n)}, fn: (s, p) => {code} }}")
            | Writes("Html", _, [ v ]) when holds v ->
                attempt x (fun () ->
                    let code = x.Arrow(fun env -> x.Html(v, env))
                    attrs.Add $"{{ el: {x.Element element}, attr: \"html\", fn: (s, p) => {code} }}")
            | Writes(("On" | "Does"), _, [ n; h ]) ->
                if not (match h with Value v -> facts.IsParameter v | _ -> false) then
                    attempt x (fun () ->
                        let code = x.Handler(str n, h, env0)
                        events.Add $"{{ el: {x.Element element}, event: {js (str n)}, fn: {code} }}")
            | Writes("Put", id, [ v ]) when holds v ->
                attempt x (fun () -> x.Slot(id, "SCIJDME".IndexOf(kind v.Type) >= 0, (fun env -> x.Shown(v, env))))
            | Writes(("Attr" | "Put" | "Html"), _, l) -> x.Effect(List.last l)
            | Writes("Comp", id, [ _; Lambda(_, call) ]) when holds call -> attempt x (fun () -> x.Nested(id, call, None))
            | Writes("Keyed", id, [ _; k; Lambda(_, call) ]) when holds call || holds k -> attempt x (fun () -> x.Nested(id, call, Some k))
            | _ -> ()

    /// <Card ...>...</Card> with something in it that moves.
    member private x.Nested(id: int, call: FSharpExpr, key: FSharpExpr option) =
        let env0 = x.Env(Frame false)
        let alive =
            match call with
            | Call(None, f, _, _, args) ->
                (match job.Find f with
                 | Some t when job.IsComponent f && not (job.Facts t).Interactive && key.IsNone ->
                    // Markup that a component without state of its own shows once stays the server's, alive where it is
                    let ps = List.concat t.Args |> List.filter (fun p -> kind p.FullType <> 'U')
                    let moving = List.zip ps (args |> List.filter (isUnit >> not)) |> List.filter (fun (_, a) -> x.Stateful(a, env0))
                    if moving |> List.forall (fun (p, a) -> (isMarkup a).IsSome && (job.Facts t).ShownOnce p) then Some(moving |> List.map snd) else None
                 | _ -> None)
            | _ -> None
        match alive with
        | Some l -> for a in l do (match a with MarkupOf(_, b) -> x.Walk b | _ -> ())
        | None -> x.Slot(id, false, (fun env -> x.Component(id, call, key, env)))

    member private x.Effect(e: FSharpExpr) =
        let env0 = x.Env(Frame false)
        match e with
        | Call(None, f, _, _, [ a ]) when (fullName f = "Lyn.Page.title" || fullName f = "Lyn.Page.head") ->
            if x.Stateful(a, env0) then
                attempt x (fun () ->
                    let code = x.Arrow(fun env -> x.Ex(a, env))
                    page.Add $"{{ kind: {js f.DisplayNameCore}, fn: (s, p) => {code} }}")
        | e ->
            let follows = x.Stateful(e, env0)
            visit (fun y ->
                match y with
                | ValueSet(v, _) when follows && v.IsMutable ->
                    job.Errors.Add(home.Error(y.Range, $"{v.DisplayName} is changed while the page is drawn, and that follows state: write it as one expression, such as let {v.DisplayName} = List.sum numbers"))
                    false
                | Call(None, f, _, _, _) when (fullName f).StartsWith "Lyn.Browser." ->
                    job.Errors.Add(home.Error(y.Range, $"Browser.{f.DisplayNameCore} belongs in a handler: here the page is being drawn, on the server"))
                    false
                | Call(None, f, _, _, Value v :: _) when fullName f = "Lyn.Functions.op_ColonEquals" ->
                    job.Errors.Add(home.Error(y.Range, $"State changes in handlers only: here the page is being drawn, and {v.DisplayName} <- ... would draw it again without end"))
                    false
                | Lambda _ -> false
                | Value v when facts.Functions.ContainsKey(idOf v) && facts.Moving.Contains(idOf v) && writes facts.Functions[idOf v] ->
                    job.Errors.Add(home.Error(y.Range, $"{v.DisplayName} changes state, so it is for handlers: here the page is being drawn"))
                    false
                | _ -> true) e

    member private x.Signals(v: FSharpMemberOrFunctionOrValue, s: Signal) =
        let env0 = x.Env(Frame false)
        if s.Kind <> "call" then
            for a in s.Args do
                if x.Stateful(a, env0) then
                    job.Errors.Add(home.Error(a.Range, $"{s.Name} begins with a value that depends on other state. State begins with a value from the server; what follows from state is an ordinary let"))
        match s.Kind with
        | "context" -> x.Script.Modules.Add "context" |> ignore
        | "call" ->
            attempt x (fun () ->
                x.Script.Modules.Add "call" |> ignore
                let part a = "(s, p) => " + x.Arrow(fun env -> x.Ex(a, env))
                let vars = [ "data"; "status"; "error"; "loading"; "progress"; "errorData"; "code" ] |> List.map (fun n -> n + ": " + js (s.Name + "." + n)) |> String.concat ", "
                match s.Args with
                | [ url ] -> calls.Add $"{{ vars: {{ {vars} }}, url: {part url}, lazy: false }}"
                | [ verb; url ] -> calls.Add $"{{ vars: {{ {vars} }}, url: {part url}, method: {part verb}, lazy: true }}"
                | _ -> ())
            before.Add(Raw $"lyn__.Call {literal s.Name}")
        | "live" ->
            attempt x (fun () ->
                x.Script.Modules.Add "live" |> ignore
                x.Script.Modules.Add "server" |> ignore
                match s.Args with
                | [ channel; Call(None, f, _, _, args) ] when hasAttribute "Rpc" f ->
                    x.Script.Calls.Add f.DisplayNameCore |> ignore
                    let range (e: FSharpExpr) = match home.Range e.Range with Some r -> r | None -> no e.Range "Give this a name in a let before"
                    before.Add(Follow(s.Name, range channel, f.DisplayNameCore, args |> List.filter (isUnit >> not) |> List.map range))
                | _ -> no s.Init.Range "live needs a call of a function with [<Rpc>], which the page asks again when the channel is told: live \"orders\" (listOrders ())")
        | _ -> ()
        if s.Kind <> "call" then before.Add(Raw $"lyn__.State({literal s.Name}, {v.DisplayName})")

    /// Reads the component; what the browser gets of it, if anything.
    member x.Compile() : Compiled option =
        let env0 = x.Env(Frame false)
        let script = x.Script
        let rec top e =
            match e with
            | Let((v, _, _), b) when facts.Signals.ContainsKey(idOf v) ->
                x.Signals(v, facts.Signals[idOf v])
                top b
            | Let((v, value, _), b) ->
                x.Local(v, value)
                top b
            | LetRec(l, b) ->
                for v, value, _ in l do x.Local(v, value)
                top b
            | Sequential(a, b) ->
                x.Effect a
                top b
            | e -> e
        let root = top m.Body
        let needed = exists (function Call(None, f, _, _, args) when job.IsComponent f -> args |> List.exists (fun a -> facts.IsHandler a && not (match a with Value v -> facts.IsParameter v | _ -> false)) | _ -> false) m.Body
        if not facts.Interactive && not needed then
            x.Effect root
            None
        else
            match isMarkup root with
            | Some(_, body) -> x.Walk body
            | None when x.Stateful(root, env0) ->
                attempt x (fun () ->
                    spots <- spots + 1
                    whole <- Some spots
                    script.Modules.Add "blocks" |> ignore
                    let f = Frame false
                    let code = x.Block(root, x.Env f, Return)
                    let temps = if f.Temps.Count = 0 then "" else $"let {(commas f.Temps)}; "
                    blocks.Add $"\"{whole.Value}\": (s, p) => {{ {temps}{code} }}")
            | None -> x.Effect root
            let defs = List<string>()
            attempt x (fun () -> match contexts facts with Some c -> defs.Add("context: " + c) | None -> ())
            let list name (l: List<string>) a b = if l.Count > 0 then defs.Add($"{name}: {a} " + (commas l) + $" {b}")
            list "events" events "[" "]"
            list "texts" texts "{" "}"
            list "attrs" attrs "[" "]"
            list "blocks" blocks "{" "}"
            list "calls" calls "[" "]"
            list "page" page "[" "]"
            let name = m.V.DisplayNameCore
            let code = $"""__lyn.register({js name}, {{ {(commas defs)} }});"""
            let code = if script.Parts.Count > 0 then "(() => { " + String.Join("\n", script.Parts) + "\n" + code + " })();" else code
            if code.Contains "__fs." then
                script.Modules.Add "fsharp" |> ignore
            let modules = [ "blocks"; "fsharp"; "components"; "context"; "server"; "live"; "call" ] |> List.filter script.Modules.Contains
            let f = home.Unit.Functions |> List.find (fun f -> f.Name = name)
            let start = match isMarkup root with Some _ -> home.Start root.Range | None -> home.Start(home.Syntax.Value.Last m.V.DeclarationLocation)
            plan.Ends[name] <-
                { Root = start; RootEnd = f.End; Before = List.ofSeq before; Whole = whole; Name = name
                  Done = $"""lyn__.Done({literal (String.Join(",", modules))}, {literal script.Reads}, false, root__)""" }
            Some { Js = Maps.plain code; Debug = Maps.debug script.Files name code; Modules = modules; Calls = List.ofSeq script.Calls }

    member private x.Local(v: FSharpMemberOrFunctionOrValue, value: FSharpExpr) =
        let k = idOf v
        if kind v.FullType = 'F' then
            pending[k] <- value
        elif facts.Moving.Contains k then
            let n = x.Script.Name v.DisplayName
            computed[k] <- n
            attempt x (fun () ->
                let code = x.Arrow(fun env -> x.Ex(value, env))
                x.Script.Parts.Add $"const {n} = (s, p) => {code};")
        else x.Effect value

