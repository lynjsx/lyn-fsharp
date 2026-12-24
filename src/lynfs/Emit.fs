/// F#'s checked tree as JavaScript with the same results. What it doesn't know is an error, never a guess.
module Lynfs.Emit

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open FSharp.Compiler.Symbols
open FSharp.Compiler.Symbols.FSharpExprPatterns
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open Lynfs.Front
open Lynfs.Types

let idOf (v: FSharpMemberOrFunctionOrValue) = let r = v.DeclarationLocation in $"{v.LogicalName}@{r.StartLine},{r.StartColumn},{r.EndColumn}"

/// "List.map", "String.ToUpper", "Operators.not": how Table.fs names a member of the library.
let keyOf (m: FSharpMemberOrFunctionOrValue) =
    let owner = match m.DeclaringEntity with Some d -> d.CompiledName | None -> ""
    let owner =
        match m.DeclaringEntity |> Option.map entityName with
        | Some "Microsoft.FSharp.Core.StringModule" -> "Str"
        | Some n when n.StartsWith "Microsoft.FSharp." && owner.EndsWith "Module" -> owner[.. owner.Length - 7]
        | _ -> owner
    let name = if m.IsPropertyGetterMethod && m.CompiledName.StartsWith "get_" then m.CompiledName[4..] else m.DisplayNameCore
    if name.StartsWith "|" then name.Trim('|').Split('|').[0] + "Pattern" else owner + "." + name

let fullName (m: FSharpMemberOrFunctionOrValue) = (match m.DeclaringEntity with Some d -> entityName d + "." | None -> "") + (if m.LogicalName.StartsWith "op_" then m.LogicalName else m.DisplayNameCore)

let hasAttribute (name: string) (m: FSharpMemberOrFunctionOrValue) = m.Attributes |> Seq.exists (fun a -> entityName a.AttributeType = "Lyn." + name + "Attribute")

/// Whether a member is the app's own, in a file that is compiled now.
let isOwn (m: FSharpMemberOrFunctionOrValue) = m.Assembly.FileName.IsNone

let isMarkup e =
    match e with
    | Call(None, m, _, _, [ Lambda(h, body) ]) when m.LogicalName = "probe" && fullName m = "Lyn.LynMarkup.probe" -> Some(h, body)
    | _ -> None
let (|MarkupOf|_|) e = isMarkup e

let isUnit e = match e with Const(null, t) when kind t = 'U' -> true | _ -> false

/// The calls that markup is made of, one after the other.
let rec statements e = match e with Sequential(a, b) -> statements a @ statements b | e -> [ e ]

/// A call on the probe: its name, its number and its other arguments.
let (|Writes|_|) e =
    match e with
    | Call(Some(Value h), m, _, _, args) when (nameOf h.FullType) = "Lyn.LynProbe" ->
        match args with
        | Const(id, _) :: rest when (id :? int) -> Some(m.LogicalName, unbox<int> id, rest)
        | rest -> Some(m.LogicalName, 0, rest)
    | _ -> None

let (|PermissionOf|_|) e =
    match e with
    | IfThenElse(Writes("Allowed", id, [ p ]), body, _) -> Some(id, p, body)
    | _ -> None

/// What the compiler made out of something at the same place: the test of a pattern, for, if and yield in a list.
let rec isInner e = match e with Coerce(_, y) -> isInner y | Call(None, m, _, _, _) -> (let n = keyOf m in n.StartsWith "Seq." || n = "Operators.seq") | _ -> false
let isMade (e: FSharpExpr) =
    isInner e
    || (match e with
        | UnionCaseTest _ | UnionCaseGet _ | TupleGet _ | TypeTest _ | UnionCaseTag _ -> true
        | Call(None, _, _, _, [ y; Const _ ]) -> y.Range = e.Range
        | IfThenElse(a, _, _) -> a.Range = e.Range
        | _ -> false)

let str e = match e with Const(s, _) -> string s | _ -> ""

let rec visit (f: FSharpExpr -> bool) (e: FSharpExpr) =
    if f e then for x in e.ImmediateSubExpressions do visit f x

let exists (f: FSharpExpr -> bool) (e: FSharpExpr) =
    let mutable found = false
    visit (fun x -> (if not found && f x then found <- true); not found) e
    found

// ---------------------------------------------------------------------------------------------

let private reserved =
    HashSet<string>([ "s"; "p"; "e"; "await"; "async"; "break"; "case"; "catch"; "class"; "const"; "continue"; "debugger"; "default"; "delete"; "do"; "else"; "enum"; "export"; "extends"; "false"; "finally"; "for"; "function"; "if"
                      "implements"; "import"; "in"; "instanceof"; "interface"; "let"; "new"; "null"; "package"; "private"; "protected"; "public"; "return"; "static"; "super"; "switch"; "this"; "throw"; "true"; "try"; "typeof"; "var"
                      "void"; "while"; "with"; "yield"; "eval"; "arguments"; "undefined"; "NaN"; "Infinity"; "window"; "document"; "console"; "Math"; "Number"; "String"; "Array"; "Object"; "BigInt"; "Date"; "Symbol"; "JSON"
                      "Promise"; "__fs"; "__pe"; "__lyn"; "setTimeout"; "location"; "x"; "r"; "a"; "i" ])

/// The browser code of one component.
type Script() =
    let names = Dictionary<string, int>()
    let reads = Dictionary<string, HashSet<string>>()
    /// Functions and components in front of the registration, in the order that they need.
    member val Parts = List<string>()
    /// The files that the code is from, by the numbers in its marks.
    member val Files = List<Unit1>()
    member s.Mark(u: Unit1, pos: int) =
        let known = s.Files.FindIndex(fun f -> obj.ReferenceEquals(f, u))
        if known < 0 then s.Files.Add u
        Maps.mark (if known < 0 then s.Files.Count - 1 else known) pos
    member val Named = Dictionary<string, string>()
    member val Asyncs = HashSet<string>()
    member val Modules = HashSet<string>()
    member val Calls = HashSet<string>()
    member val Everything = false with get, set
    member s.Name(wanted: string) : string =
        let w = String.map (fun c -> if Char.IsAsciiLetterOrDigit c || c = '_' then c else '$') wanted
        let w = if w = "" || Char.IsDigit w[0] then "_" + w else w
        let w = if reserved.Contains w then w + "$" else w
        match names.TryGetValue w with
        | true, n -> (names[w] <- n + 1; s.Name $"{w}$${n + 1}")
        | _ -> (names[w] <- 1; w)
    member _.Read(e: FSharpEntity, field: string) =
        let n = entityName e
        if not (reads.ContainsKey n) then reads[n] <- HashSet()
        reads[n].Add field |> ignore
    /// The whole of a value leaves the code that is known here: all of it has to be there.
    member s.Whole(t: FSharpType, ?depth: int) : unit =
        let depth = defaultArg depth 0
        if depth < 8 then
            match kind t with
            | 'R' ->
                let e = (define t).Value
                let n = entityName e
                if not (reads.ContainsKey n) then reads[n] <- HashSet()
                if reads[n].Add "*" then for f in e.FSharpFields do s.Whole(fieldType t f, depth + 1)
            | 'V' -> for c in (define t).Value.UnionCases do for f in c.Fields do s.Whole(fieldType t f, depth + 1)
            | 'G' | '?' -> s.Everything <- true
            | 'O' | 'L' | 'Q' | 'Y' | 'Z' | 'P' | 'T' -> for a in args t do s.Whole(a, depth + 1)
            | _ -> ()
    member s.Reads = if s.Everything then "*" else reads |> Seq.map (fun kv -> kv.Key + ":" + String.Join(",", kv.Value)) |> String.concat ";"

/// One JavaScript function while it is written.
type Frame(mayWait: bool) =
    member val Temps = List<string>()
    member val Waits = false with get, set
    member _.MayWait = mayWait

/// Where a name's value comes from.
type Origin =
    /// It follows state, or belongs to what happens in the browser.
    | Moves
    /// `for x in` a list of the server's: a condition with it can be asked on the server, a value can't be sent once for all.
    | Loops
    /// Of the server's, but in a lambda or worked out here: nothing on the server can ask for it.
    | Hazy
    /// Of the server's, and known by its name where values for the browser are worked out.
    | Known

type Guard =
    | Scope of Scope
    /// Whether this is reached depends on something of the server's that it can't be asked for.
    | Unclear of range

type Env =
    { Frame: Frame
      Names: Map<string, string>
      Origins: Map<string, Origin>
      /// Whether values of the server's can be sent along: in a component that the server draws.
      Server: bool
      Handler: bool
      Guards: Guard list
      /// What is declared in these places comes from there: the variables of a pattern, of a loop.
      Declared: (range * Origin) list
      /// The place of the expression around this one: what has the same place isn't text of its own.
      Outer: range voption }
    member e.With(v: FSharpMemberOrFunctionOrValue, text: string, origin: Origin) =
        let k = idOf v
        { e with Names = (if text = "" then e.Names else e.Names.Add(k, text)); Origins = e.Origins.Add(k, origin) }

let private simple = Regex(@"^[A-Za-z_$][A-Za-z0-9_$]*(\.[A-Za-z_$][A-Za-z0-9_$]*|\[\d+\])*$|^-?\d+(\.\d+)?$|^""[^""\\]*""$|^(true|false|null)$", RegexOptions.Compiled)
let wrap (s: string) = if s.StartsWith "{" then "(" + s + ")" else s

type Sink =
    | Return
    | Drop

[<AbstractClass>]
type Part(script: Script) =
    member _.Script = script

    /// Whether something in e follows state, or belongs to the browser for another reason.
    abstract Stateful: FSharpExpr * Env -> bool
    /// JavaScript for a value that isn't the browser code's own; None: it is the server's.
    abstract Value: FSharpMemberOrFunctionOrValue * range * Env -> string option
    /// Sends a value of the server's along; None: this one is written out instead.
    abstract Take: FSharpExpr * Env -> string option
    abstract TakeText: string * string * Env * range -> string
    abstract Component: int * FSharpExpr * FSharpExpr option * Env -> string
    /// A function in the component, or one of the app's that is shared: its name and what stands in front of its arguments.
    abstract Function: FSharpMemberOrFunctionOrValue * range * Env -> (string * string) option
    /// The guards for the two sides of a condition.
    abstract Sides: FSharpExpr * Env -> Env * Env
    /// The name of state that x := ... changes.
    abstract Signal: FSharpMemberOrFunctionOrValue * range -> string
    /// call(): its name, and which of the component's calls it is.
    abstract Asked: FSharpMemberOrFunctionOrValue -> (string * int) option
    /// The clauses of a match, in the text: guards for each, where the server's part decides.
    abstract Clauses: FSharpExpr * FSharpExpr * Env -> (int -> Env)
    /// For what is in a loop over a list of the server's.
    abstract Looped: FSharpExpr * Env -> Env
    /// For what follows `let x = ...` with something of the server's.
    abstract Bound: FSharpMemberOrFunctionOrValue * FSharpExpr * Env -> Env
    /// The mark of a statement: where it is in the source.
    abstract Mark: range -> string
    /// Notes a problem so that the next one is found too.
    abstract Note: exn -> bool

    /// Whether e can't be worked out on the server ahead of time.
    member x.Moving(e: FSharpExpr, env: Env) =
        x.Stateful(e, env)
        || exists (fun y -> match y with Value v -> (match env.Origins.TryFind(idOf v) with Some Known | None -> false | _ -> true) | _ -> false) e

    // ----- small things

    member _.Constant(o: obj, t: FSharpType, at: range) : string =
        match o with
        | null -> if kind t = 'U' then "undefined" else "null"
        | :? string as s -> js s
        | :? char as c -> js (string c)
        | :? bool as b -> if b then "true" else "false"
        | :? int as n -> if n < 0 then $"({n})" else string n
        | :? int64 as n -> if abs n > 9007199254740991L then js (string n) elif n < 0L then $"({n})" else string n
        | :? float as d -> if Double.IsNaN d then "NaN" elif Double.IsInfinity d then (if d > 0.0 then "Infinity" else "(-Infinity)") else (let s = d.ToString("R", Globalization.CultureInfo.InvariantCulture).Replace("E+", "e").Replace("E", "e") in if d < 0.0 || 1.0 / d < 0.0 then $"({s})" else s)
        | :? decimal as m -> js (m.ToString Globalization.CultureInfo.InvariantCulture)
        | _ when o.GetType().IsEnum -> string (Convert.ToInt32 o)
        | _ -> no at $"{show t} isn't there in the browser: use int, int64, float or decimal"

    /// Text of a value, as `string x` makes it.
    member x.Text(e: FSharpExpr, env: Env) : string = x.TextOf(x.Ex(e, env), e.Type, e.Range)
    member _.TextOf(code: string, t: FSharpType, at: range) : string =
        match kind t with
        | 'S' -> if code.StartsWith "\"" || code.StartsWith "(\"" then code else $"({code} ?? \"\")"
        | 'C' | 'M' | 'E' -> code
        | 'I' | 'J' -> $"String({code})"
        | 'D' -> $"__fs.d({code})"
        | 'B' -> $"({code} ? \"True\" : \"False\")"
        | _ when t.IsGenericParameter -> no at "What is shown here can be of any type: write which one, as in (i: int)"
        | _ -> no at $"The text of {show t} is made on the server only: write out what it shows"

    member _.Fill(template: string, args: string list, types: FSharpType list, at: range, name: string) : string =
        let needed = Regex.Matches(template, @"#[a-z]?(\d)") |> Seq.map (fun m -> int m.Groups[1].Value) |> Set.ofSeq
        if args.Length > (if needed.IsEmpty then 0 else needed.MaximumElement + 1) then no at $"The browser part doesn't know this form of {name}, with {args.Length} arguments"
        let result i = (let rec go (t: FSharpType) = (let t = strip t in if t.IsFunctionType then go t.GenericArguments[1] else t) in go types[i])
        let item i = (match args.Length, kind types[i] with _, 'P' -> types[i] | _ -> (match (strip types[i]).GenericArguments |> List.ofSeq with x :: _ -> x | [] -> types[i]))
        let s =
            Regex.Replace(template, @"#([a-z]?)(\d)", fun m ->
                let i = int m.Groups[2].Value
                if i >= args.Length then "undefined"
                else
                    match m.Groups[1].Value with
                    | "" -> (let next = m.Index + m.Length in if next < template.Length && template[next] = '(' && args[i].Contains "=>" then "(" + args[i] + ")" else args[i])
                    | "c" -> comparer at (result i)
                    | "k" -> js (string (kind (result i)))
                    | "o" -> comparer at types[i]
                    | "i" -> comparer at (item i)
                    | "m" -> comparer at (Types.args (item i)).Head
                    | "j" -> js (string (kind (item i)))
                    | _ -> js (string (kind types[i])))
        Regex.Replace(s, @"(, undefined)+\)", ")")

    // ----- expressions

    /// JavaScript for a value.
    member x.Ex(e: FSharpExpr, env: Env) : string =
        match e with
        | Const(o, t) -> x.Constant(o, t, e.Range)
        | _ ->
            let taken = if env.Server && kind e.Type <> 'F' && not (x.Moving(e, env)) then x.Taken(e, env) else None
            match taken with
            | Some t -> t
            | None -> x.Write(e, if isMade e then env else { env with Outer = ValueSome e.Range })

    /// A value that only the server's things decide. In a handler only what has a name goes along: the rest runs there.
    member private x.Taken(e: FSharpExpr, env: Env) : string option =
        let rec path e =
            match e with
            | Value v -> not (env.Names.ContainsKey(idOf v)) || env.Origins.TryFind(idOf v) = Some Known
            | FSharpFieldGet(Some o, _, _) -> path o
            | Call(Some o, m, _, _, []) when m.IsPropertyGetterMethod && kind o.Type <> 'K' -> path o
            | Call(None, m, _, _, []) when isOwn m || m.IsValue -> not (hasAttribute "Shared" m)
            | Call(None, m, _, _, _) -> fullName m = "Lyn.Functions.isAllowed"
            | Coerce(_, y) -> path y
            | _ -> false
        let rec literal e =
            match e with
            | Const _ | NewUnionCase(_, _, []) -> true
            | NewUnionCase(_, _, l) | NewTuple(_, l) | NewRecord(_, l) | NewArray(_, l) -> List.forall literal l
            | MarkupOf _ -> true
            | Lambda _ -> true
            // (1 .. n is no expression of its own in the text)
            | Call(None, m, _, _, _) when m.LogicalName = "op_Range" || m.LogicalName = "op_RangeStep" -> true
            | _ -> false
        if literal e then None
        elif exists (function Call(None, m, _, _, _) -> (fullName m).StartsWith "Lyn.Browser." | _ -> false) e then None
        elif env.Handler && not (path e) then None
        else x.Take(e, env)

    member private x.Bind(v: FSharpMemberOrFunctionOrValue, code: string, origin: Origin, env: Env) : string * Env =
        // As an expression: a value that is only a name stands for itself, any other gets a variable
        if simple.IsMatch code || kind v.FullType = 'F' then "", env.With(v, code, origin)
        else
            let n = script.Name v.DisplayName
            env.Frame.Temps.Add n
            $"{n} = {code}, ", env.With(v, n, origin)

    member private _.Declared(v: FSharpMemberOrFunctionOrValue, env: Env) =
        if v.IsCompilerGenerated then None else env.Declared |> List.tryPick (fun (r, o) -> if Range.rangeContainsRange r v.DeclarationLocation then Some o else None)

    member private x.OriginOf(v: FSharpMemberOrFunctionOrValue, e: FSharpExpr, env: Env) =
        match x.Declared(v, env) with
        | Some o -> o
        | None ->
        if x.Stateful(e, env) || not env.Server then Moves
        elif exists (function Value v -> env.Origins.TryFind(idOf v) = Some Loops | _ -> false) e then Loops
        else Hazy

    /// Unwraps `let x = ...`: the environment for what follows, and what has to be written for it.
    member private x.Let(v: FSharpMemberOrFunctionOrValue, init: FSharpExpr, env: Env, statement: bool) : string * Env =
        if kind v.FullType = 'F' then
            let isLambda = (let rec go e = (match e with Lambda _ -> true | Let(_, b) -> go b | _ -> false) in go init)
            let waits = env.Handler && exists (fun y -> x.Asks y) init
            let code, frame = x.Lambda(init, { env with Handler = env.Handler }, waits)
            if waits then script.Asyncs.Add(idOf v) |> ignore
            let code = if frame.Waits then "async " + code else code
            if statement && isLambda then
                let n = script.Name v.DisplayName
                $"const {n} = {code}; ", env.With(v, n, (if x.Stateful(init, env) then Moves else Hazy))
            else "", env.With(v, (if simple.IsMatch code then code else $"({code})"), (if x.Stateful(init, env) then Moves else Hazy))
        else
            let origin = x.OriginOf(v, init, env)
            let code = x.Ex(init, env)
            let env' = if not v.IsMutable && (origin = Hazy || origin = Loops) then x.Bound(v, init, env) else env
            let origin = match x.Declared(v, env') with Some o when not v.IsMutable -> o | _ -> origin
            if statement || v.IsMutable then
                if simple.IsMatch code && not v.IsMutable && not (code.StartsWith "s." && env.Handler) then "", env'.With(v, code, origin)
                else
                    let n = script.Name v.DisplayName
                    let word = if v.IsMutable then "let" else "const"
                    if statement then $"{word} {n} = {code}; ", env'.With(v, n, origin)
                    else (env.Frame.Temps.Add n; $"{n} = {code}, ", env'.With(v, n, origin))
            else x.Bind(v, code, origin, env')

    /// Whether e itself asks the server.
    member _.Asks(e: FSharpExpr) =
        match e with
        | Call(None, m, _, _, _) -> hasAttribute "Rpc" m || fullName m = "Lyn.Functions.await"
        | Application(Value v, _, _) | Value v -> script.Asyncs.Contains(idOf v)
        | _ -> false

    member private x.Run(e: FSharpExpr, env: Env) : string =
        // What only a statement can do, in the middle of an expression
        let f = Frame env.Frame.MayWait
        let body = x.Block(e, { env with Frame = f }, Return)
        let temps = if f.Temps.Count = 0 then "" else $"let {(commas f.Temps)}; "
        if f.Waits then (env.Frame.Waits <- true; $"(await (async () => {{ {temps}{body} }})())") else $"(() => {{ {temps}{body} }})()"

    /// The condition of an if: with && and || as F# has them.
    member x.Write(e: FSharpExpr, env: Env) : string =
        match e with
        | Const(o, t) -> x.Constant(o, t, e.Range)
        | Value v -> x.Variable(v, e, env)
        | MarkupOf(_, body) -> (let l = x.Markup(body, env) in if l.Length = 1 then l.Head else "[" + (commas l) + "]")
        | IfThenElse(a, b, Const((:? bool as f), _)) when not f && kind b.Type = 'B' -> $"({x.Ex(a, env)} && {x.Ex(b, fst (x.Sides(a, env)))})"
        | IfThenElse(a, Const((:? bool as t), _), b) when t && kind b.Type = 'B' -> $"({x.Ex(a, env)} || {x.Ex(b, snd (x.Sides(a, env)))})"
        | IfThenElse(a, b, c) ->
            let yes, not' = x.Sides(a, env)
            $"({x.Ex(a, env)} ? {x.Ex(b, yes)} : {x.Ex(c, not')})"
        | Let((v, Call(None, box', _, _, [ inner ]), _), Call(None, m, _, _, [ _; Const(f, _); Value w ])) when v.LogicalName = "interpHole" && idOf v = idOf w && fullName m = "System.String.Format" && box'.LogicalName = "box" ->
            let m = Regex.Match(string f, @"^\{0(?:,(-?\d+))?(?::(.*))?\}$")
            let k = kind inner.Type
            if not m.Success || "IJDMSCE".IndexOf k < 0 then no e.Range $"The browser part doesn't know the format {f} for {show inner.Type}"
            let code = x.Ex(inner, env)
            let text = if m.Groups[2].Success && "IJDM".IndexOf k >= 0 then $"__fs.format({code}, {js m.Groups[2].Value}, {js (string k)})" else x.TextOf(code, inner.Type, e.Range)
            if m.Groups[1].Success then (let w = int m.Groups[1].Value in $"""__fs.pad({text}, "{(if w < 0 then "-" else "")}", {abs w})""") else text
        | Let((v, init, _), body) ->
            let front, env' = x.Let(v, init, env, false)
            let rest = x.Ex(body, env')
            if front = "" then rest else $"({front}{rest})"
        | LetRec _ | WhileLoop _ | FastIntegerForLoop _ | TryWith _ | TryFinally _ -> x.Run(e, env)
        | Sequential(a, b) ->
            // (statements in the middle of an expression)
            if exists (function WhileLoop _ | FastIntegerForLoop _ | TryWith _ | LetRec _ -> true | _ -> false) e then x.Run(e, env)
            else $"({x.Ex(a, env)}, {x.Ex(b, env)})"
        | DecisionTree(d, targets) -> x.Decide(e, d, targets, env)
        | Application(f, _, []) -> x.Ex(f, env)
        | Application(f, _, args) -> x.Apply(f, args, e, env)
        | Lambda _ -> (let code, frame = x.Lambda(e, env, false) in code)
        | Call(o, m, _, targs, args) -> x.Call(e, o, m, List.ofSeq targs, args |> List.filter (isUnit >> not), env)
        | NewTuple(_, l) | NewArray(_, l) -> "[" + (l |> List.map (fun y -> x.Ex(y, env)) |> String.concat ", ") + "]"
        | TupleGet(_, i, y) -> $"{x.Ex(y, env)}[{i}]"
        | NewUnionCase(t, c, l) -> x.Case(t, c, l, e, env)
        | UnionCaseTest(y, t, c) -> x.Test(x.Ex(y, env), t, c)
        | UnionCaseGet(y, t, c, f) ->
            let on = x.Ex(y, env)
            match kind t with
            | 'O' -> on
            | 'L' -> if f.Name = "Tail" then $"{on}.slice(1)" else $"{on}[0]"
            | _ -> $"{on}.{f.Name}"
        | UnionCaseTag(y, t) -> no e.Range $"The number of a case of {show t} is known on the server only"
        | NewRecord(t, l) -> x.Record(t, l, env)
        | AnonRecordGet(y, t, i) -> $"{x.Ex(y, env)}.{(strip y.Type).AnonRecordTypeDetails.SortedFieldNames[i]}"
        | NewAnonRecord(t, l) -> "({ " + (Seq.zip (strip t).AnonRecordTypeDetails.SortedFieldNames l |> Seq.map (fun (n, y) -> $"{n}: {x.Ex(y, env)}") |> String.concat ", ") + " })"
        | FSharpFieldGet(Some y, t, f) ->
            (match define t with Some d when d.IsFSharpRecord -> script.Read(d, f.Name) | _ -> no e.Range $"{show t}.{f.Name} is on the server only")
            $"{x.Ex(y, env)}.{f.Name}"
        // (a text is a sequence of characters)
        | Coerce(t, y) when kind t = 'Y' && kind y.Type = 'S' -> $"""{x.Ex(y, env)}.split("")"""
        | Coerce(t, y) -> x.Ex(y, env)
        | AddressOf y -> x.Ex(y, env)
        | ValueSet(v, y) ->
            (match env.Names.TryFind(idOf v) with
             | Some n -> $"({n} = {x.Ex(y, env)})"
             | None -> no e.Range $"{v.DisplayName} belongs to the component as the server draws it. What changes in the browser is state: let {v.DisplayName} = state ...")
        | TypeTest(t, y) when kind y.Type = 'X' -> x.IsError(x.Ex(y, env), t, e.Range)
        | TypeLambda(_, y) -> x.Ex(y, env)
        | DefaultValue t -> (match kind t with 'I' | 'J' | 'D' -> "0" | 'B' -> "false" | _ -> "null")
        | NewObject(m, _, a) ->
            let n = match m.DeclaringEntity with Some d -> entityName d | None -> ""
            if n = "System.String" && a.Length = 2 then $"{x.Ex(a[0], env)}.repeat({x.Ex(a[1], env)})"
            elif n.EndsWith "Exception" then $"""new Error({(match a with y :: _ when kind y.Type = 'S' -> x.Ex(y, env) | _ -> "\"\"")})"""
            else no e.Range $"{n} is a class of the server's: the browser part knows records, unions, lists and maps"
        | _ -> no e.Range "The browser part doesn't know this form of F#"

    member private _.IsError(code: string, t: FSharpType, at: range) =
        match nameOf t with
        | "System.Exception" -> "true"
        | n when n.StartsWith "System." -> $"({code}.name === {js (n[n.LastIndexOf '.' + 1 ..])})"
        | _ -> no at $"The browser can't tell whether an error is {show t}: look at e.Message, or at fieldErrors e"

    member private x.Variable(v: FSharpMemberOrFunctionOrValue, e: FSharpExpr, env: Env) : string =
        match env.Names.TryFind(idOf v) with
        | Some n -> n
        | None ->
            match x.Value(v, e.Range, env) with
            | Some n -> n
            | None ->
                if kind v.FullType = 'F' then
                    match x.Function(v, e.Range, env) with
                    | Some(n, "") -> n
                    | Some(n, front) ->
                        let ps = x.Arity v.FullType |> fun n -> List.init n (fun i -> $"a{i}")
                        let list = (commas ps)
                        let waits = script.Asyncs.Contains(idOf v)
                        $"(({list}) => {n}({front}{list}))"
                    | None -> no e.Range $"{v.DisplayName} is a function of the server's. Mark it [<Shared>] if the browser may run it too (then everybody can read its code)"
                elif v.IsMutable then no e.Range $"{v.DisplayName} is mutable, and the server is done with it when the browser begins. What changes in the browser is state: let {v.DisplayName} = state ..."
                else no e.Range $"{v.DisplayName} is on the server, and {show v.FullType} can't go to the browser"

    /// How many arguments a function takes, one after the other.
    member x.Arity(t: FSharpType) : int = let t = strip t in if t.IsFunctionType then 1 + x.Arity t.GenericArguments[1] else 0

    member private x.Case(t: FSharpType, c: FSharpUnionCase, l: FSharpExpr list, e: FSharpExpr, env: Env) : string =
        match kind t with
        | 'O' ->
            if l.IsEmpty then "null"
            else
                if (let k = kind l.Head.Type in k = 'O' || k = 'U') then no e.Range "An option in an option is one thing too many for the browser: it can't tell Some None from None"
                x.Ex(l.Head, env)
        | 'L' ->
            let rec items y = match y with NewUnionCase(_, _, [ a; b ]) -> (let l, r = items b in x.Ex(a, env) :: l, r) | NewUnionCase(_, _, []) -> [], None | y -> [], Some y
            let l, rest = items e
            "[" + String.Join(", ", l @ (match rest with Some y -> [ "..." + x.Ex(y, env) ] | None -> [])) + "]"
        | 'E' -> js c.Name
        | 'V' -> "({ " + String.Join(", ", $"\"case\": {js c.Name}" :: (Seq.zip c.Fields l |> Seq.map (fun (f, y) -> $"{f.Name}: {x.Ex(y, env)}") |> List.ofSeq)) + " })"
        | _ -> no e.Range $"{show t} is a type of the server's"

    member private _.Test(on: string, t: FSharpType, c: FSharpUnionCase) : string =
        match kind t with
        | 'O' -> if c.Name = "Some" then $"({on} != null)" else $"({on} == null)"
        | 'L' -> if c.Fields.Count = 0 then $"({on}.length === 0)" else $"({on}.length > 0)"
        | 'E' -> $"({on} === {js c.Name})"
        | _ -> $"({on}.case === {js c.Name})"

    member private x.Record(t: FSharpType, l: FSharpExpr list, env: Env) : string =
        let fields = (define t).Value.FSharpFields |> List.ofSeq
        // { r with A = 1 }: what comes from r unchanged is copied, whatever of it is there
        let from = l |> List.mapi (fun i y -> match y with FSharpFieldGet(Some o, _, f) when f.Name = fields[i].Name && kind o.Type = 'R' && nameOf o.Type = nameOf t -> Some o | _ -> None)
        let same (a: FSharpExpr) (b: FSharpExpr) = a.Range = b.Range || (match a, b with Value v, Value w -> idOf v = idOf w | _ -> false)
        match from |> List.choose id with
        | o :: rest when rest |> List.forall (same o) && fields.Length > 1 && not (env.Server && not (x.Moving(o, env)) ) ->
            let changed = List.zip3 fields l from |> List.filter (fun (_, _, f) -> f.IsNone) |> List.map (fun (f, y, _) -> $"{f.Name}: {x.Ex(y, env)}")
            "({ " + String.Join(", ", ("..." + x.Ex(o, env)) :: changed) + " })"
        | _ -> "({ " + String.Join(", ", List.zip fields l |> List.map (fun (f, y) -> $"{f.Name}: {x.Ex(y, env)}")) + " })"

    // ----- functions

    /// A lambda; its parameters one after the other. Its frame says whether it waits for the server.
    member x.Lambda(e: FSharpExpr, env: Env, mayWait: bool) : string * Frame =
        match e with
        | TypeLambda(_, y) -> x.Lambda(y, env, mayWait)
        | _ ->
        let f = Frame mayWait
        let n = x.Arity e.Type
        let rec go e i (env: Env) (ps: string list) (front: string) =
            match e with
            | Lambda(v, b) when i < n ->
                if kind v.FullType = 'U' then go b (i + 1) env ps front
                else
                    let p = script.Name(if v.IsCompilerGenerated then "_a" else v.DisplayName)
                    go b (i + 1) (env.With(v, p, (match x.Declared(v, env) with Some o -> o | None -> if env.Server && not env.Handler && not (List.contains (v.DeclarationLocation, Moves) env.Declared) then Hazy else Moves))) (ps @ [ p ]) front
            | Let((v, init, _), b) when i < n && i = 0 || (match e with Let(_, (Lambda _ | Let _)) when i < n -> true | _ -> false) ->
                let w, env' = (match e with Let((v, init, _), _) -> x.Let(v, init, env, true) | _ -> "", env)
                go b i env' ps (front + w)
            | _ -> e, i, env, ps, front
        let body, given, env', ps, front = go e 0 { env with Frame = f } [] ""
        if given < n then
            // A function that comes out of an expression: (a) => (...)(a)
            let more = List.init (n - given) (fun i -> script.Name $"_b{i}")
            let code = x.Ex(body, { env' with Outer = ValueNone })
            if given = 0 && front = "" then code, f
            else
                let all = (commas (ps @ more))
                let call = $"({code})({(commas more)})"
                (if front = "" then $"({all}) => {call}" else $"({all}) => {{ {front}return {call}; }}"), f
        else
            let list = (commas ps)
            $"({list}) => {x.Body(body, env', f, front)}", f

    member x.Body(body: FSharpExpr, env: Env, f: Frame, front: string) : string =
        let long = front <> "" || (match body with Let _ | LetRec _ | Sequential _ | DecisionTree _ | WhileLoop _ | FastIntegerForLoop _ | TryWith _ | TryFinally _ -> true | IfThenElse _ -> kind body.Type = 'U' | _ -> false)
        if long && not (match body with Let((v, _, _), Call _) when v.LogicalName = "interpHole" -> true | _ -> false) then
            let code = x.Block(body, env, Return)
            let temps = if f.Temps.Count = 0 then "" else $"let {(commas f.Temps)}; "
            $"{{ {temps}{front}{code} }}"
        else
            let code = x.Ex(body, env)
            if f.Temps.Count > 0 then $"{{ let {(commas f.Temps)}; {x.Mark body.Range}return {code}; }}" else x.Mark body.Range + wrap code

    member private x.Apply(f: FSharpExpr, args: FSharpExpr list, e: FSharpExpr, env: Env) : string =
        let rec format f = match f with Let((_, init, _), _) -> format init | Call(None, m, _, _, [ a ]) when m.LogicalName = "sprintf" || m.LogicalName = "failwithf" || m.LogicalName = "printfn" || m.LogicalName = "printf" -> Some(m.LogicalName, a) | Application(g, _, []) -> format g | _ -> None
        match f with
        | Application(g, _, more) -> x.Apply(g, more @ args, e, env)
        // (F# reads some properties with a () behind them)
        | _ when kind f.Type <> 'F' && args |> List.forall isUnit -> x.Ex(f, env)
        | _ ->
            match format f with
            | Some(name, fmt) ->
                let text, left = x.Format(fmt, args, e, env)
                if left > 0 then no e.Range $"{name} needs all of its values here: write fun x -> {name} ... x"
                if name = "failwithf" then $"__fs.fail({text})" elif name = "sprintf" then text else no e.Range $"{name} writes to the server's console: use Browser.log in a handler"
            | None ->
                match f with
                | Value v when (env.Names.TryFind(idOf v)).IsNone && (x.Value(v, e.Range, env)).IsNone ->
                    (match x.Function(v, e.Range, env) with
                     | Some(n, front) ->
                        let l = args |> List.filter (isUnit >> not) |> List.map (fun a -> x.Ex(a, env))
                        let missing = x.Arity v.FullType - args.Length
                        if missing > 0 then
                            let more = List.init missing (fun i -> $"b{i}")
                            $"(({(commas more)}) => {n}({front}{(commas (l @ more))}))"
                        else
                            let list = (commas l)
                            let list = if list = "" then front.TrimEnd(' ', ',') else front + list
                            let call = $"{n}({list})"
                            if script.Asyncs.Contains(idOf v) then x.Wait(call, v.DisplayName, e.Range, env) else call
                     | None -> no e.Range $"{v.DisplayName} is a function of the server's. Mark it [<Shared>] if the browser may run it too (then everybody can read its code)")
                | Value v when (match env.Names.TryFind(idOf v) with Some n -> n.StartsWith "p." | None -> (x.Value(v, e.Range, env) |> Option.exists (fun n -> n.StartsWith "p." || n = "null"))) ->
                    // A function that the component got as a parameter
                    let n = x.Variable(v, f, env)
                    let l = args |> List.filter (isUnit >> not) |> List.map (fun a -> x.Ex(a, env))
                    if kind e.Type = 'U' then
                        if not env.Handler then no e.Range $"{v.DisplayName} is called while the page is drawn: a handler that a component gets is for its own handlers"
                        if l.Length > 1 then no e.Range "A handler that a component gets has one parameter at most: give it a record or a tuple"
                        if env.Frame.MayWait then env.Frame.Waits <- true
                        let more = l |> List.map (fun a -> ", " + a) |> String.concat ""
                        (if env.Frame.MayWait then "(await " else "(") + $"{n}?.(s, p{more}))"
                    else $"""{n}({(commas l)})"""
                | Lambda _ | Let _ ->
                    // (fun x -> ...) a: the names stand for the arguments
                    x.Inline(f, args, e, env)
                | _ ->
                    let code = x.Ex(f, env)
                    let l = args |> List.filter (isUnit >> not) |> List.map (fun a -> x.Ex(a, env))
                    let call = $"""{(if simple.IsMatch code then code else $"({code})")}({(commas l)})"""
                    if (match f with Value v -> script.Asyncs.Contains(idOf v) | _ -> false) then x.Wait(call, "This function", e.Range, env) else call

    /// Puts arguments into a lambda, as for `xs |> List.map f`.
    member private x.Inline(f: FSharpExpr, args: FSharpExpr list, e: FSharpExpr, env: Env) : string =
        match f, args with
        | _, [] -> x.Ex(f, env)
        | Lambda(v, b), a :: rest ->
            if kind v.FullType = 'U' then x.Inline(b, rest, e, env)
            elif kind v.FullType = 'F' then
                let _, env' = x.Let(v, a, env, false)
                x.Inline(b, rest, e, env')
            else
                let origin = x.OriginOf(v, a, env)
                let code = x.Ex(a, env)
                // A library's function reads its argument once: `list` of List.map
                let once = (let mutable n = 0 in visit (fun y -> (match y with Value w when idOf w = idOf v -> n <- n + 1 | _ -> ()); true) b; n <= 1) && not (exists (function Lambda _ -> true | _ -> false) b)
                if once || simple.IsMatch code then x.Inline(b, rest, e, env.With(v, code, origin))
                else
                    let front, env' = x.Bind(v, code, origin, env)
                    let rest = x.Inline(b, rest, e, env')
                    if front = "" then rest else $"({front}{rest})"
        | Let((v, init, _), b), _ ->
            let front, env' = x.Let(v, init, env, false)
            let rest = x.Inline(b, args, e, env')
            if front = "" then rest else $"({front}{rest})"
        | _ -> x.Apply(f, args, e, env)

    member private _.Wait(call: string, what: string, at: range, env: Env) : string =
        if not env.Handler then no at $"{what} asks the server, and this is drawn in the browser: call it in a handler and keep the answer in state"
        if not env.Frame.MayWait then no at $"{what} asks the server, which can't be waited for in here: call it straight in the handler, or in for ... in ... do"
        env.Frame.Waits <- true
        $"(await {call})"

    /// sprintf's format with its values: the text, and how many values are missing.
    member private x.Format(fmt: FSharpExpr, args: FSharpExpr list, e: FSharpExpr, env: Env) : string * int =
        let text = (let mutable t = null in visit (function Const((:? string as s), _) -> (t <- s; false) | _ -> isNull t) fmt; t)
        if isNull text then no e.Range "The format of sprintf is written out where it is used"
        let parts = List<string>()
        let mutable rest = args
        let mutable missing = 0
        let mutable last = 0
        let add (s: string) = if s <> "" then parts.Add(js (s.Replace("%%", "%")))
        for m in Regex.Matches(text, @"%(?:%|([-+0 ]*)(\d+)?(?:\.(\d+))?([a-zA-Z]))") do
            if m.Value <> "%%" then
                add text[last .. m.Index - 1]
                last <- m.Index + m.Length
                match rest with
                | [] -> missing <- missing + 1
                | a :: more ->
                    rest <- more
                    let k = kind a.Type
                    let code = x.Ex(a, env)
                    let flags = m.Groups[1].Value
                    let places = if m.Groups[3].Success then m.Groups[3].Value else "6"
                    let t =
                        match m.Groups[4].Value with
                        | "s" when k = 'S' -> x.TextOf(code, a.Type, a.Range)
                        | "c" when k = 'C' -> code
                        | "d" | "i" when k = 'I' || k = 'J' -> $"String({code})"
                        | "f" | "F" when k = 'D' || k = 'M' -> $"__fs.fixed({code}, {places})"
                        | "b" when k = 'B' -> $"String({code})"
                        | "M" when k = 'M' -> code
                        | "x" when k = 'I' -> $"__fs.format({code}, \"x\", \"I\")"
                        | "X" when k = 'I' -> $"__fs.format({code}, \"X\", \"I\")"
                        | "O" when k <> 'B' -> x.TextOf(code, a.Type, a.Range)
                        | f -> no a.Range $"The browser part doesn't know %%{f} for {show a.Type}"
                    let t = if flags.Contains '+' then $"__fs.signed({t}, \"+\")" else t
                    parts.Add(if m.Groups[2].Success then $"__fs.pad({t}, {js flags}, {m.Groups[2].Value})" else t)
        add text[last..]
        (match List.ofSeq parts with [] -> "\"\"" | [ one ] -> one | l -> "(" + String.Join(" + ", (if l.Head.StartsWith "\"" || l.Tail.Head.StartsWith "\"" then l else "\"\"" :: l)) + ")"), missing

    // ----- calls

    member private x.Compare(op: string, a: FSharpExpr, b: FSharpExpr, e: FSharpExpr, env: Env) : string =
        let l, r = x.Ex(a, env), x.Ex(b, env)
        let t = if (match a with NewUnionCase _ | Const _ -> true | _ -> false) then b.Type else a.Type
        let k = kind t
        let word = match op with "=" -> "===" | "<>" -> "!==" | o -> o
        match k with
        | 'S' | 'I' | 'B' | 'C' | 'E' when op = "=" || op = "<>" -> $"({l} {word} {r})"
        | 'D' | 'J' when op = "=" || op = "<>" -> $"({l} {word} {r})"
        | 'S' | 'I' | 'D' | 'C' -> $"({l} {op} {r})"
        | 'O' when (op = "=" || op = "<>") && (match b with NewUnionCase(_, _, []) -> true | _ -> false) -> (if op = "=" then $"({l} == null)" else $"({l} != null)")
        | 'F' | 'H' | 'W' | 'X' | 'G' | '?' -> no e.Range $"{show t} can't be compared in the browser"
        | _ when (op = "=" || op = "<>") && not (digits 0 t) ->
            if k = 'R' || k = 'V' then
                if (define t).Value.MembersFunctionsAndValues |> Seq.exists (fun m -> not m.IsCompilerGenerated && m.LogicalName = "Equals") then no e.Range $"{show t} has an Equals of its own, which runs on the server only"
            script.Whole t
            $"""{(if op = "=" then "" else "!")}__fs.eq({l}, {r})"""
        | _ ->
            if op = "=" || op = "<>" || k <> 'E' then script.Whole t
            $"({comparer e.Range t}({l}, {r}) {word} 0)"

    member private x.Math(op: string, a: FSharpExpr, b: FSharpExpr, e: FSharpExpr, env: Env) : string =
        let l, r = x.Ex(a, env), x.Ex(b, env)
        match kind e.Type, op with
        | 'I', "*" -> $"Math.imul({l}, {r})"
        | 'I', "/" -> $"__fs.idiv({l}, {r})"
        | 'I', "%" -> $"__fs.irem({l}, {r})"
        | 'I', _ -> $"(({l} {op} {r}) | 0)"
        | 'J', _ -> $"__fs.ln({js op}, {l}, {r})"
        | 'D', _ -> $"({l} {op} {r})"
        | 'M', _ -> $"__fs.dec({js op}, {l}, {r})"
        | 'S', "+" -> $"({x.TextOf(l, a.Type, a.Range)} + {x.TextOf(r, b.Type, b.Range)})"
        | _ -> no e.Range $"{op} for {show e.Type} isn't there in the browser"

    /// int x, string x, float x, ...
    member private x.Convert(into: string, a: FSharpExpr, e: FSharpExpr, env: Env) : string =
        let c = x.Ex(a, env)
        match into, kind a.Type with
        | "string", _ -> x.TextOf(c, a.Type, e.Range)
        | "int", 'I' | "int64", 'J' | "float", 'D' | "decimal", 'M' | "int64", 'I' | "char", 'C' -> c
        | "float", ('I' | 'J') -> $"__fs.num({c})"
        | "float", 'M' -> $"Number({c})"
        | "float", 'S' -> $"__fs.toFloat({c})"
        | "int", 'S' -> $"__fs.toInt({c})"
        | "int", 'J' -> $"__fs.l2i({c})"
        | "int", 'D' -> $"__fs.d2i({c})"
        | "int", 'M' -> $"__fs.m2i({c})"
        | "int", 'C' -> $"{c}.charCodeAt(0)"
        | "int64", 'S' -> $"__fs.toLong({c})"
        | "int64", 'D' -> $"__fs.d2l({c})"
        | "int64", 'M' -> $"__fs.m2l({c})"
        | "decimal", ('I' | 'J') -> $"String({c})"
        | "decimal", 'D' -> $"__fs.d2m({c})"
        | "decimal", 'S' -> $"__fs.toDecimal({c})"
        | "char", 'I' -> $"String.fromCharCode({c})"
        | _ -> no e.Range $"The browser part doesn't know {into} of {show a.Type}"

    member private x.Call(e: FSharpExpr, o: FSharpExpr option, m: FSharpMemberOrFunctionOrValue, targs: FSharpType list, args: FSharpExpr list, env: Env) : string =
        let full = fullName m
        let ex a = x.Ex(a, env)
        let k = kind e.Type
        let entity = match m.DeclaringEntity with Some d -> entityName d | None -> ""
        if entity = "Lyn.LynCall`1" then
            match o with
            | Some(Value v) when (x.Asked v).IsSome ->
                let name, i = (x.Asked v).Value
                match m.DisplayNameCore with
                | "data" -> $"""__fs.typed(s[{js (name + ".data")}], {shape e.Range 0 (Types.args e.Type).Head})"""
                | "run" | "send" ->
                    if not env.Handler then no e.Range $"{name}.{m.DisplayNameCore} belongs in a handler: here the page is being drawn"
                    (match args with
                     | [ a ] -> (script.Whole a.Type; $"s.__call({i}, __fs.outgoing({ex a}))")
                     | _ -> $"s.__call({i})")
                | n -> $"""s[{js (name + "." + n)}]"""
            | _ -> no e.Range "What call gives is used where it has its name: weather.data, weather.loading, weather.run()"
        elif full.StartsWith "Lyn.Functions." && not (Table.find (keyOf m)).IsSome then
            match m.LogicalName, args with
            | "op_ColonEquals", [ Value v; a ] ->
                let n = x.Signal(v, e.Range)
                if not env.Handler then no e.Range $"State changes in handlers only: here the page is being drawn, and {n} <- ... would draw it again without end"
                $"(s.{n} = {ex a})"
            | "op_ColonEquals", _ -> no e.Range "Only state changes with <- here"
            | "await", [ a ] ->
                (match a with
                 | Call(_, f, _, _, l) when hasAttribute "Rpc" f -> x.Remote(f, l |> List.filter (isUnit >> not), a, env)
                 | _ -> no e.Range "await is for a function with [<Rpc>] that returns a task: answer <- await (loadAnswer 2)")
            | "state", _ | "context", _ | "live", _ | "call", _ | "callOn", _ -> no e.Range $"{m.LogicalName} is written at the top of a component: let name = {m.LogicalName} ..."
            | "isAllowed", _ -> no e.Range "Permissions are known on the server only: give the component a parameter for it"
            | n, _ -> no e.Range $"{n} runs on the server: call a function with [<Rpc>] for it"
        elif isOwn m then
            if not m.IsModuleValueOrMember || m.IsInstanceMember then no e.Range $"{m.DisplayName} is a member of a type of the app's: the browser part knows functions with [<Shared>]"
            elif hasAttribute "Rpc" m then
                if isTask e.Type then no e.Range $"{m.DisplayName} returns a task: write await ({m.DisplayName} ...)"
                x.Remote(m, args, e, env)
            elif m.IsActivePattern then no e.Range "Active patterns of the app's run on the server only"
            else
                match x.Function(m, e.Range, env) with
                | Some(n, front) -> if kind m.FullType <> 'F' then n else $"""{n}({front}{(commas (args |> List.map ex))})"""
                | None ->
                    let word = if kind m.FullType = 'F' then "a function" else "a value"
                    no e.Range (if env.Handler && kind m.FullType = 'F' then $"{m.DisplayName} is a function of the server's. Mark it [<Rpc>] with [<Public>], [<Auth>] or [<Permission \"...\">] if the browser may call it, or [<Shared>] if it may run it itself (then everybody can read its code)"
                                else $"{m.DisplayName} is {word} of the server's. Mark it [<Shared>] if the browser may have it too (then everybody can read its code)")
        else
            let key = keyOf m
            let all = Option.toList o @ args
            // `for x in xs` in a list is one of these
            let env = match m.LogicalName, args with (("collect" | "map"), [ Lambda _; src ]) when entity.EndsWith ".SeqModule" -> x.Looped((match src with Coerce(_, y) -> y | y -> y), env) | _ -> env
            // What a function gets from a list that follows state, the browser has already
            let env =
                let functions, values = args |> List.partition (fun a -> kind a.Type = 'F')
                if not env.Server || functions.IsEmpty || values.IsEmpty || not (values |> List.forall (fun a -> x.Stateful(a, env) || (match a with Const _ -> true | _ -> false))) then env
                else
                    let rec given e = match e with Lambda(v, b) -> (v.DeclarationLocation, Moves) :: given b | _ -> []
                    { env with Declared = (functions |> List.collect given) @ env.Declared }
            let ex a = x.Ex(a, env)
            match entity, m.LogicalName, all with
            | "Microsoft.FSharp.Core.Operators", ("op_Equality" | "op_Inequality" | "op_LessThan" | "op_GreaterThan" | "op_LessThanOrEqual" | "op_GreaterThanOrEqual"), [ a; b ] ->
                x.Compare((match m.LogicalName with "op_Equality" -> "=" | "op_Inequality" -> "<>" | "op_LessThan" -> "<" | "op_GreaterThan" -> ">" | "op_LessThanOrEqual" -> "<=" | _ -> ">="), a, b, e, env)
            | "Microsoft.FSharp.Core.Operators", ("op_Addition" | "op_Subtraction" | "op_Multiply" | "op_Division" | "op_Modulus"), [ a; b ] ->
                x.Math((match m.LogicalName with "op_Addition" -> "+" | "op_Subtraction" -> "-" | "op_Multiply" -> "*" | "op_Division" -> "/" | _ -> "%"), a, b, e, env)
            | "Microsoft.FSharp.Core.Operators", "op_UnaryNegation", [ a ] -> (match k with 'I' -> $"(-{ex a} | 0)" | 'J' -> $"__fs.ln(\"-\", 0, {ex a})" | 'M' -> $"__fs.mneg({ex a})" | _ -> $"(-{ex a})")
            | "Microsoft.FSharp.Core.Operators", "op_UnaryPlus", [ a ] -> ex a
            | "Microsoft.FSharp.Core.Operators", "op_LogicalNot", [ a ] when k = 'I' -> $"(~{ex a})"
            | "Microsoft.FSharp.Core.Operators", ("op_BitwiseAnd" | "op_BitwiseOr" | "op_ExclusiveOr" | "op_LeftShift" | "op_RightShift"), [ a; b ] when k = 'I' ->
                let op = match m.LogicalName with "op_BitwiseAnd" -> "&" | "op_BitwiseOr" -> "|" | "op_ExclusiveOr" -> "^" | "op_LeftShift" -> "<<" | _ -> ">>"
                $"({ex a} {op} {ex b})"
            | "Microsoft.FSharp.Core.Operators", "op_PipeRight", [ a; f ] -> x.Apply(f, [ a ], e, env)
            | "Microsoft.FSharp.Core.Operators", "op_PipeLeft", [ f; a ] -> x.Apply(f, [ a ], e, env)
            | "Microsoft.FSharp.Core.Operators", ("op_ComposeRight" | "op_ComposeLeft"), [ f; g ] ->
                let f, g = if m.LogicalName = "op_ComposeRight" then f, g else g, f
                if x.Arity e.Type <> 1 then no e.Range ">> is for functions with one parameter here"
                $"((x) => ({ex g})(({ex f})(x)))"
            | "Microsoft.FSharp.Core.Operators", "op_Append", [ a; b ] -> $"{ex a}.concat({ex b})"
            | "Microsoft.FSharp.Core.Operators", "op_Concatenate", [ a; b ] -> $"({x.Text(a, env)} + {x.Text(b, env)})"
            | "Microsoft.FSharp.Core.Operators", "op_Exponentiation", [ a; b ] when k = 'D' -> $"Math.pow({ex a}, {ex b})"
            | "Microsoft.FSharp.Core.Operators", "op_Range", [ a; b ] when kind a.Type = 'I' -> $"__fs.range({ex a}, 1, {ex b})"
            | "Microsoft.FSharp.Core.Operators", "op_Range", [ a; b ] when kind a.Type = 'C' -> $"__fs.chars({ex a}, {ex b})"
            | "Microsoft.FSharp.Core.Operators", "op_RangeStep", [ a; s; b ] when kind a.Type = 'I' -> $"__fs.range({ex a}, {ex s}, {ex b})"
            | "Microsoft.FSharp.Core.Operators", "CreateSequence", [ a ] | "Microsoft.FSharp.Core.Operators", "seq", [ a ] -> ex a
            | "Microsoft.FSharp.Core.Operators", ("string" | "int" | "int64" | "float" | "decimal" | "char" | "int32" | "double"), [ a ] -> x.Convert((match m.LogicalName with "int32" -> "int" | "double" -> "float" | n -> n), a, e, env)
            | "Microsoft.FSharp.Core.Operators", ("compare" | "min" | "max"), [ a; b ] ->
                if kind a.Type <> 'E' then script.Whole a.Type
                (match m.LogicalName, kind a.Type with
                 | "compare", _ -> $"{comparer e.Range a.Type}({ex a}, {ex b})"
                 | n, ('I' | 'D') -> $"Math.{n}({ex a}, {ex b})"
                 | n, _ -> $"""__fs.best([{ex a}, {ex b}], null, {comparer e.Range a.Type}, {(if n = "min" then "-1" else "1")})""")
            | "Microsoft.FSharp.Core.Operators", "abs", [ a ] | "System.Math", "Abs", [ a ] -> (match k with 'I' -> $"__fs.iabs({ex a})" | 'J' -> $"__fs.labs({ex a})" | 'M' -> $"({ex a}).replace(\"-\", \"\")" | _ -> $"Math.abs({ex a})")
            | "Microsoft.FSharp.Core.Operators", "sign", [ a ] when kind a.Type = 'I' || kind a.Type = 'D' -> $"Math.sign({ex a})"
            | "Microsoft.FSharp.Core.Operators", "pown", [ a; b ] when k = 'I' -> $"__fs.ipow({ex a}, {ex b})"
            | "Microsoft.FSharp.Core.Operators", "round", [ a ] when k = 'D' -> $"__fs.round({ex a})"
            | "Microsoft.FSharp.Core.Operators", ("round" | "floor" | "ceil" | "truncate"), [ a ] when k = 'M' -> (match m.LogicalName with "round" -> $"__fs.mround({ex a})" | "floor" -> $"__fs.mfloor({ex a})" | "ceil" -> $"__fs.mfloor({ex a}, true)" | _ -> $"__fs.mtrunc({ex a})")
            | "Microsoft.FSharp.Core.Operators", "truncate", [ a ] when k = 'D' -> $"Math.trunc({ex a})"
            | "System.Math", ("Min" | "Max"), [ a; b ] when k = 'I' || k = 'D' -> $"Math.{m.LogicalName.ToLowerInvariant()}({ex a}, {ex b})"
            | "System.Math", ("Floor" | "Ceiling"), [ a ] -> (if k = 'M' then $"""__fs.mfloor({ex a}{(if m.LogicalName = "Floor" then "" else ", true")})""" else $"""Math.{(if m.LogicalName = "Floor" then "floor" else "ceil")}({ex a})""")
            | "System.Math", "Round", a :: rest when k = 'D' || k = 'M' ->
                let away = rest |> List.tryPick (function Const(o, t) when nameOf t = "System.MidpointRounding" -> Some(Convert.ToInt32 o = 1) | _ -> None)
                let places = rest |> List.tryFind (fun r -> kind r.Type = 'I') |> Option.map ex |> Option.defaultValue "0"
                if rest.Length > (if away.IsSome then 1 else 0) + (if places = "0" then 0 else 1) && not (rest |> List.exists (fun r -> kind r.Type = 'I')) then no e.Range "The browser part doesn't know this form of Math.Round"
                $"""__fs.{(if k = 'M' then "m" else "")}round({ex a}, {places}, {(if away = Some true then "true" else "false")})"""
            | "Microsoft.FSharp.Core.Operators", "Reraise", _ | "Microsoft.FSharp.Core.Operators", "Rethrow", _ -> $"__fs.raise(\"Failure\", \"\")"
            | "Microsoft.FSharp.Core.Operators", "raise", [ a ] -> $"(() => {{ throw {ex a}; }})()"
            | "Microsoft.FSharp.Core.Operators", "defaultArg", [ a; b ] -> $"({ex a} ?? {ex b})"
            | "Microsoft.FSharp.Core.LanguagePrimitives.IntrinsicFunctions", "MakeDecimal", l ->
                let n i = match l[i] with Const(o, _) -> o | _ -> box 0
                js (Decimal(unbox<int> (n 0), unbox<int> (n 1), unbox<int> (n 2), unbox<bool> (n 3), Convert.ToByte(n 4)).ToString Globalization.CultureInfo.InvariantCulture)
            | "Microsoft.FSharp.Core.LanguagePrimitives.IntrinsicFunctions", "UnboxGeneric", [ a ] -> ex a
            | "Microsoft.FSharp.Core.NumericLiterals", _, _ -> no e.Range "This number isn't there in the browser"
            | "Microsoft.FSharp.Core.ExtraTopLevelOperators", ("sprintf" | "failwithf"), _ -> x.Apply(e, [], e, env)
            | "Microsoft.FSharp.Core.ExtraTopLevelOperators", "op_Splice", _ -> no e.Range "Quotations run on the server only"
            | "System.String", "Concat", l ->
                let l = match l with [ NewArray(_, l) ] -> l | l -> l
                if l |> List.exists (fun a -> kind a.Type <> 'S') then no e.Range "String.Concat takes texts here"
                "(" + String.Join(" + ", l |> List.map (fun a -> x.Text(a, env))) + ")"
            | "System.String", "Join", [ sep; l ] when kind sep.Type = 'S' && (let i = Types.args l.Type in i.IsEmpty |> not && kind i.Head = 'S') -> $"{ex l}.join({ex sep})"
            | "System.String", ("Trim" | "TrimStart" | "TrimEnd"), s :: rest -> $"""__fs.{(match m.LogicalName with "Trim" -> "trim" | "TrimStart" -> "trimStart" | _ -> "trimEnd")}({(commas (ex s :: (rest |> List.map ex)))})"""
            | "System.String", ("StartsWith" | "EndsWith" | "Contains" | "IndexOf" | "Equals"), [ s; a; Const(c, t) ] when nameOf t = "System.StringComparison" ->
                let c = Convert.ToInt32 c
                let f y = if c % 2 = 1 then $"__fs.upper({ex y})" else ex y
                (match m.LogicalName with
                 | "Equals" -> $"({f s} === {f a})"
                 | n -> $"""{f s}.{(match n with "StartsWith" -> "startsWith" | "EndsWith" -> "endsWith" | "Contains" -> "includes" | _ -> "indexOf")}({f a})""")
            | ("System.Object" | "System.Int32" | "System.Int64" | "System.Double" | "System.Decimal" | "System.Char" | "System.String"), "ToString", [ a ] when "IJDMSCE".IndexOf(kind a.Type) >= 0 -> x.TextOf(ex a, a.Type, e.Range)
            | ("System.Int32" | "System.Int64" | "System.Double" | "System.Decimal"), "ToString", Const _ :: _ -> no e.Range "Write the number as text"
            | ("System.Int32" | "System.Int64" | "System.Double" | "System.Decimal"), "ToString", a :: f :: _ when kind f.Type = 'S' -> $"__fs.format({ex a}, {ex f}, {js (string (kind a.Type))})"
            | ("System.Int32" | "System.Int64" | "System.Double" | "System.Decimal"), ("Parse" | "TryParse"), s :: rest when kind s.Type = 'S' ->
                let f = match entity with "System.Int32" -> "Int" | "System.Int64" -> "Long" | "System.Double" -> "Float" | _ -> "Decimal"
                (match m.LogicalName, rest with
                 | "Parse", [] -> $"__fs.to{f}({ex s})"
                 | "TryParse", [ AddressOf(Value v) ] ->
                    let n = env.Names.TryFind(idOf v) |> Option.defaultWith (fun () -> no e.Range "Write match Int32.TryParse text with | true, n -> ... | _ -> ...")
                    let zero = if f = "Decimal" then "\"0\"" else "0"
                    $"(({n} = __fs.may{f}({ex s})) !== null || (({n} = {zero}), false))"
                 | _ -> no e.Range $"The browser part doesn't know this form of {m.LogicalName}")
            | _ ->
                match Table.find key with
                | Some t ->
                    if Table.handlerOnly key && not env.Handler then no e.Range $"{key} belongs in a handler: here the page is being drawn"
                    let write (a: FSharpExpr) = if kind a.Type = 'F' && key = "Browser.after" then (let c, f = x.Lambda(a, { env with Handler = true }, true) in if f.Waits then "async " + c else c) else ex a
                    let codes = all |> List.map write
                    if key.StartsWith "Set." || key.StartsWith "Map." || key.EndsWith ".contains" || key.Contains ".distinct" || key.Contains ".groupBy" || key.Contains ".countBy" || key.Contains ".except" || key.EndsWith ".sort" || key.EndsWith ".max" || key.EndsWith ".min" then
                        for a in all do
                            match kind a.Type with
                            | 'F' -> (let rec last (t: FSharpType) = (let t = strip t in if t.IsFunctionType then last t.GenericArguments[1] else t) in let r = last a.Type in if kind r = 'R' then script.Whole r)
                            | 'O' | 'L' | 'Q' | 'Y' | 'Z' | 'P' -> for i in Types.args a.Type do (if kind i = 'R' || kind i = 'V' then script.Whole i)
                            | 'R' | 'V' -> script.Whole a.Type
                            | _ -> ()
                    x.Fill(t, codes, all |> List.map _.Type, e.Range, m.DisplayNameCore)
                | None ->
                    let name = (if m.IsExtensionMember || entity.StartsWith "Microsoft.FSharp" then key else entity[entity.LastIndexOf '.' + 1 ..] + "." + m.DisplayNameCore).Replace("ExtraTopLevelOperators.", "").Replace("Operators.", "").Replace("IntrinsicFunctions.SetArray", "a[i] <- x")
                    if List.contains name [ "printfn"; "printf"; "eprintfn" ] && env.Handler then no e.Range $"{name} writes to the server's terminal. In a handler it is Browser.log"
                    no e.Range (if env.Handler then $"{name} runs on the server only. Work it out in a let of the component, or in a function with [<Rpc>]" else $"{name} runs on the server only, and this follows state, so the browser draws it. Work it out in a let before, or show it outside of what follows state")

    /// A server function, called as if it were here.
    member private x.Remote(f: FSharpMemberOrFunctionOrValue, args: FSharpExpr list, e: FSharpExpr, env: Env) : string =
        let n = f.DisplayNameCore
        if not (hasAttribute "Rpc" f) then no e.Range $"{n} has no [<Rpc>]"
        for t in args do script.Whole t.Type
        // The answer is there as a whole; its fields are known
        script.Modules.Add "server" |> ignore
        script.Calls.Add n |> ignore
        let l = args |> List.map (fun a -> x.Ex(a, env))
        x.Wait($"""__lyn.callServer({js n}, [{(commas l)}])""", n, e.Range, env)

    // ----- match

    member private x.Decide(e: FSharpExpr, d: FSharpExpr, targets: (FSharpMemberOrFunctionOrValue list * FSharpExpr) list, env: Env) : string =
        let clause = x.Clauses(e, d, env)
        let first = env
        let rec go d (env: Env) : string =
            match d with
            | IfThenElse(a, b, c) ->
                let yes, not' = if isMade a then env, env else x.Sides(a, env)
                $"({x.Ex(a, env)} ? {go b yes} : {go c not'})"
            | Let((v, init, _), b) ->
                let front, env' = x.Let(v, init, env, false)
                let rest = go b env'
                if front = "" then rest else $"({front}{rest})"
            | DecisionTreeSuccess(i, values) ->
                let vs, body = targets[i]
                let mutable front = ""
                let env0 : Env = clause i
                let mutable env' = (if obj.ReferenceEquals(env0, first) then env else { env with Guards = env0.Guards; Declared = env0.Declared })
                for v, y in List.zip vs values do
                    let code = x.Ex(y, env)
                    let f, n = x.Bind(v, code, x.OriginOf(v, y, env'), env')
                    front <- front + f
                    env' <- n
                let rest = x.Ex(body, env')
                if front = "" then rest else $"({front}{rest})"
            | y -> x.Ex(y, env)
        go d env

    member private x.DecideIn(e: FSharpExpr, d: FSharpExpr, targets: (FSharpMemberOrFunctionOrValue list * FSharpExpr) list, env: Env, sink: Sink) : string =
        let clause = x.Clauses(e, d, env)
        let first = env
        let rec go d (env: Env) : string =
            match d with
            | IfThenElse(a, b, c) ->
                let yes, not' = if isMade a then env, env else x.Sides(a, env)
                $"if ({x.Ex(a, env)}) {{ {go b yes} }} else {{ {go c not'} }}"
            | Let((v, init, _), b) -> (let front, env' = x.Let(v, init, env, true) in front + go b env')
            | DecisionTreeSuccess(i, values) ->
                let vs, body = targets[i]
                let sb = Text.StringBuilder()
                let env0 : Env = clause i
                let mutable env' = (if obj.ReferenceEquals(env0, first) then env else { env with Guards = env0.Guards; Declared = env0.Declared })
                for v, y in List.zip vs values do
                    let code = x.Ex(y, env)
                    let origin = x.OriginOf(v, y, env')
                    if simple.IsMatch code && not (code.StartsWith "s." && env.Handler) then env' <- env'.With(v, code, origin)
                    else
                        let n = script.Name v.DisplayName
                        sb.Append $"const {n} = {code}; " |> ignore
                        env' <- env'.With(v, n, origin)
                sb.Append(x.Block(body, env', sink)).ToString()
            | y -> x.Block(y, env, sink)
        go d env

    // ----- statements

    /// JavaScript statements for e.
    member x.Block(e: FSharpExpr, env: Env, sink: Sink) : string =
        let code = x.Statement(e, env, sink)
        if code = "" || Maps.marked code then code else x.Mark e.Range + code

    member private x.Statement(e: FSharpExpr, env: Env, sink: Sink) : string =
        let last () =
            if isUnit e then ""
            else
                let code = x.Ex(e, env)
                let code = if code.StartsWith "(s." && code.EndsWith ")" && code.Contains " = " then code[1 .. code.Length - 2] else code
                if sink = Return && kind e.Type <> 'U' then $"return {code};" else code + ";"
        match e with
        | Let((v, _, _), Call(None, m, _, _, [ _; _; Value _ ])) when v.LogicalName = "interpHole" -> last ()
        | Let((en, Call(Some src, m, _, _, _), _), TryFinally(WhileLoop(_, Let((v, _, _), body), _), _, _, _)) when m.LogicalName = "GetEnumerator" ->
            let list = (match src with Coerce(_, y) -> y | y -> y)
            let code = x.Ex(list, env)
            let n = script.Name v.DisplayName
            let env' = x.Looped(list, env)
            let env' = env'.With(v, n, (match x.Declared(v, env') with Some o -> o | None -> if x.Stateful(list, env) || not env.Server then Moves else Hazy))
            $"for (const {n} of {code}) {{ {x.Block(body, env', Drop)} }}"
        | Let((v, init, _), body) ->
            let front, env' = x.Let(v, init, env, true)
            front + x.Block(body, env', sink)
        | LetRec(l, body) ->
            let mutable env' = env
            for v, _, _ in l do env' <- env'.With(v, script.Name v.DisplayName, (if l |> List.exists (fun (_, b, _) -> x.Stateful(b, env)) then Moves else Hazy))
            let sb = Text.StringBuilder()
            for v, init, _ in l do
                let waits = env.Handler && exists (fun y -> x.Asks y) init
                if waits then script.Asyncs.Add(idOf v) |> ignore
                let code, f = x.Lambda(init, env', waits)
                sb.Append($"""const {env'.Names[idOf v]} = {(if f.Waits then "async " else "")}{code}; """) |> ignore
            sb.Append(x.Block(body, env', sink)).ToString()
        | Sequential(a, b) -> x.Block(a, env, Drop) + " " + x.Block(b, env, sink)
        | IfThenElse(_, _, Const((:? bool as f), _)) when not f -> last ()
        | IfThenElse(_, Const((:? bool as t), _), _) when t -> last ()
        | IfThenElse(a, b, c) when kind e.Type = 'U' || exists (function Let _ | Sequential _ | LetRec _ | WhileLoop _ | TryWith _ -> true | _ -> false) e ->
            let yes, not' = x.Sides(a, env)
            let other = x.Block(c, not', sink)
            $"if ({x.Ex(a, env)}) {{ {x.Block(b, yes, sink)} }}" + (if other = "" then "" else $" else {{ {other} }}")
        | DecisionTree(d, targets) -> x.DecideIn(e, d, targets, env, sink)
        | WhileLoop(a, b, _) -> $"while ({x.Ex(a, env)}) {{ {x.Block(b, env, Drop)} }}" + (if sink = Return then "" else "")
        | FastIntegerForLoop(a, b, Lambda(v, body), up, _, _) ->
            let n = script.Name v.DisplayName
            let env' = env.With(v, n, (if x.Stateful(a, env) || x.Stateful(b, env) || not env.Server then Moves else Hazy))
            let stop = script.Name "_to"
            let test, move = if up then "<=", "++" else ">=", "--"
            $"for (let {n} = {x.Ex(a, env)}, {stop} = {x.Ex(b, env)}; {n} {test} {stop}; {n}{move}) {{ {x.Block(body, env', Drop)} }}"
        | TryWith(b, _, _, v, h, _, _) ->
            let n = script.Name "_err"
            $"try {{ {x.Block(b, env, sink)} }} catch ({n}) {{ {x.Block(h, env.With(v, n, Moves), sink)} }}"
        | TryFinally(a, b, _, _) -> $"try {{ {x.Block(a, env, sink)} }} finally {{ {x.Block(b, env, Drop)} }}"
        | ValueSet _ -> (let c = x.Ex(e, env) in c[1 .. c.Length - 2] + ";")
        | _ -> last ()

    // ----- markup

    /// Markup as calls of __pe.h().
    member x.Markup(body: FSharpExpr, env: Env) : string list =
        script.Modules.Add "blocks" |> ignore
        let top = List<string>()
        let stack = Stack<string * List<string> * List<string>>()
        let kids () = if stack.Count = 0 then top else (let _, _, k = stack.Peek() in k)
        let attribute (n: string) (v: string) = let _, a, _ = stack.Peek() in a.Add $"{js n}: {v}"
        let noting f = try f () with Unsupported _ as u when x.Note u -> "null"
        let env = { env with Outer = ValueNone }
        for s in statements body do
            match s with
            | PermissionOf(id, p, inner) ->
                if not env.Server then no p.Range "permission=\"...\" is known on the server only: give the component a parameter for it"
                let text = match p with Const(t, _) -> literal (string t) | _ -> no p.Range "Here permission needs its name written out"
                let v = x.TakeText($"may {text}", $"(LynMarkup.may {text})", env, p.Range)
                let l = x.Markup(inner, { env with Guards = env.Guards @ [ Scope(When(Said $"LynMarkup.may {text}")) ] })
                kids().Add $"""({v} ? [{(commas l)}] : null)"""
            | Writes("Tag", _, [ n ]) -> stack.Push((str n, List(), List()))
            | Writes("Attr", _, [ n; v ]) -> attribute (str n) (noting (fun () -> x.Attribute(v, env)))
            | Writes("Key", _, [ v ]) -> attribute "key" (noting (fun () -> x.Ex(v, env)))
            | Writes("Html", _, [ v ]) -> attribute "html" (noting (fun () -> x.Html(v, env)))
            | Writes(("On" | "Does"), _, [ n; h ]) -> (let ev = str n in attribute ("on" + string (Char.ToUpperInvariant ev[0]) + ev[1..]) (noting (fun () -> x.Handler(ev, h, env))))
            | Writes("Open", _, _) -> ()
            | Writes("End", _, _) ->
                let n, a, k = stack.Pop()
                let attrs = if a.Count = 0 then "null" else "{ " + (commas a) + " }"
                kids().Add($"__pe.h({js n}, {attrs}" + String.Join("", k |> Seq.map (fun k -> ", " + k)) + ")")
            | Writes(("Txt" | "Source"), _, [ t ]) -> kids().Add(js (str t))
            | Writes("Put", _, [ v ]) -> kids().Add(noting (fun () -> x.Shown(v, env)))
            | Writes("Comp", id, [ _; Lambda(_, call) ]) -> kids().Add(x.Component(id, call, None, env))
            | Writes("Keyed", id, [ _; k; Lambda(_, call) ]) -> kids().Add(x.Component(id, call, Some k, env))
            | y when isUnit y -> ()
            | y -> no y.Range "This can't be in markup"
        List.ofSeq top

    /// What {x} shows.
    member x.Shown(e: FSharpExpr, env: Env) : string =
        let rec by (t: FSharpType) (code: string) =
            match kind t with
            | 'S' | 'C' | 'I' | 'J' | 'M' | 'H' | 'E' | 'U' -> code
            | 'D' -> $"__fs.show({code})"
            | 'O' -> by (args t).Head code
            | 'L' | 'Q' | 'Y' -> (match by (args t).Head "x" with "x" -> code | c -> $"{code}.map((x) => {c})")
            | _ -> no e.Range (Checks.shown t)
        by e.Type (x.Ex(e, env))

    member x.Attribute(e: FSharpExpr, env: Env) : string =
        let rec by (t: FSharpType) (code: string) =
            match kind t with
            | 'S' | 'C' | 'I' | 'J' | 'M' | 'B' | 'E' -> code
            | 'D' -> $"__fs.show({code})"
            | 'O' -> by (args t).Head code
            | 'P' -> $"__fs.object({code})"
            | 'L' | 'Q' | 'Y' when kind (args t).Head = 'S' -> code
            | _ -> no e.Range $"An attribute is text, a number or a bool, not {show t}"
        by e.Type (x.Ex(e, env))

    member x.Html(e: FSharpExpr, env: Env) : string =
        match e with
        | Call(None, m, _, _, [ a ]) when fullName m = "Lyn.Functions.rawHtml" -> x.Ex(a, env)
        | _ -> (let c = x.Ex(e, env) in "__fs.html(" + (if c.StartsWith "__fs.node(" && c.EndsWith ")" then c[10 .. c.Length - 2] else c) + ")")

    // ----- handlers

    /// (s, p, e) => ...
    member x.Handler(event: string, h: FSharpExpr, env: Env) : string =
        let f = Frame true
        let env = { env with Frame = f; Handler = true; Outer = ValueNone }
        let get = if event = "mount" then "e = __fs.mounted(e); " else ""
        let finish (body: string) =
            let temps = if f.Temps.Count = 0 then "" else $"let {(commas f.Temps)}; "
            (if f.Waits then "async " else "") + $"(s, p, e) => {{ {get}{temps}{body} }}"
        // (a function whose parameter could be anything)
        let used = h.Type
        let h = match h with Application(f, _, []) -> f | h -> h
        match h with
        | Lambda(v, body) -> finish (x.Block(body, (if kind v.FullType = 'U' then env else env.With(v, "e", Moves)), Drop))
        | _ ->
            let t = strip used
            match kind t with
            | 'U' -> finish (x.Block(h, env, Drop))
            | 'F' when x.Arity t = 1 && kind t.GenericArguments[1] = 'U' ->
                let takes = kind t.GenericArguments[0]
                if event <> "prop" && takes <> 'U' && not (List.contains (nameOf t.GenericArguments[0]) [ "Lyn.LynEvent"; "System.Object" ]) then
                    no h.Range $"A handler gets the event, and this function takes {show t.GenericArguments[0]}: write fun _ -> ... and call it there"
                let arg = if takes = 'U' then "" else "e"
                match h with
                | Value v ->
                    (match (if (env.Names.TryFind(idOf v)).IsSome then None else x.Function(v, h.Range, env)) with
                     | Some(n, front) ->
                        let list = if arg = "" then front.TrimEnd(' ', ',') else front + arg
                        if script.Asyncs.Contains(idOf v) then f.Waits <- true
                        finish ((if script.Asyncs.Contains(idOf v) then "await " else "") + $"{n}({list});")
                     | None ->
                        let n = x.Ex(h, env)
                        if n.StartsWith "p." || n = "null" then (let more = (if arg = "" then "" else ", e") in finish $"return {n}?.(s, p{more});") else finish $"{n}({arg});")
                | _ -> finish $"({x.Ex(h, env)})({arg});"
            | _ -> no h.Range $"""on{string (Char.ToUpperInvariant event[0])}{event[1..]} needs what happens then: fun _ -> ... or a function. This is {show h.Type}"""
