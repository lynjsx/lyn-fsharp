/// Finds the functions of a file, and writes the file as plain F#: once to have it checked, and once to run it.
module Lynfs.Front

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.RegularExpressions
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open LynServer
open Lynfs.Scan

type Param = { Name: string; Type: string; Optional: bool }

type Attribute = { Name: string; Args: (string * obj) list; Pos: int }

type Function =
    { Name: string
      /// Where its declaration, and its body, begins and ends.
      At: int
      NamePos: int
      Body: int
      End: int
      /// The parameters by group: let f (a: int) (b: int, c: int) has two. () is an empty one.
      Groups: Param list list
      Returns: string
      Attributes: Attribute list
      Doc: string
      Private: bool }
    member f.Has name = f.Attributes |> List.exists (fun a -> a.Name = name)
    member f.Params = List.concat f.Groups
    /// A component is a function whose name begins with a capital letter and that returns markup.
    member f.Capital = Char.IsUpper f.Name[0]

/// A file of the app: with markup, or plain F#.
type Unit1 =
    { Src: Source
      Plain: bool
      Module: string
      /// Where the code behind `module X` begins; -1 without such a line.
      Header: int
      Pieces: Piece list
      Tokens: List<Token>
      Functions: Function list
      Types: string list
      /// Places of <- that change state.
      Changes: HashSet<int>
      /// Names of state by function.
      Signals: Dictionary<string, HashSet<string>> }
    member u.File = u.Src.File
    member u.In(pos: int) = u.Functions |> List.tryFind (fun f -> f.At <= pos && pos < f.End)

let private regex (p: string) = Regex(p, RegexOptions.Compiled)

/// F# says the same things as in any project, so its own words stay; what comes from Lyn's rewriting is said in ours.
let words (m: string) =
    let m = Regex.Replace(m, @"\s+", " ").Trim()
    m.Replace("LynServer.Runtime.LynNode", "LynNode").Replace("Runtime.LynNode", "LynNode")

// --- finding out what is in a file

let private textOf (src: Source) (r: range) (offset: Position -> int) = src.Text.Substring(offset r.Start, offset r.End - offset r.Start)

let private capital (w: string) = if w = "" then w else string (Char.ToUpperInvariant w[0]) + w[1..]

/// ui/pages/tasks/[id].lynfs is the module Ui.Pages.Tasks_Id.
let moduleOf (root: string) (file: string) =
    let parts = Path.ChangeExtension(Path.GetRelativePath(root, file), null).Split('/', '\\') |> Array.map (fun p -> regex(@"[^A-Za-z0-9]+").Split p |> Array.map capital |> String.concat "")
    let parts = parts |> Array.map (fun p -> if p = "" then "Page" elif Char.IsDigit p[0] then "P" + p else p)
    if parts.Length > 2 && parts[0] = "Ui" then parts[0] + "." + parts[1] + "." + String.Join("_", parts[2..])
    elif parts.Length > 1 && parts[0] = "App" then String.Join("_", parts[1..])
    else String.Join("_", parts)

let rec private constant (e: SynExpr) : obj =
    match e with
    | SynExpr.Paren(x, _, _, _) -> constant x
    | SynExpr.Const(SynConst.String(s, _, _), _) -> box s
    | SynExpr.Const(SynConst.Int32 n, _) -> box n
    | SynExpr.Const(SynConst.Bool b, _) -> box b
    | SynExpr.ArrayOrList(_, l, _) -> box (l |> List.map (constant >> string) |> Array.ofList)
    | SynExpr.ArrayOrListComputed(_, x, _) ->
        let rec all x = match x with SynExpr.Sequential(expr1 = a; expr2 = b) -> all a @ all b | x -> [ constant x ]
        box (all x |> List.map string |> Array.ofList)
    | SynExpr.LongIdent(longDotId = SynLongIdent(id = id)) ->
        match id |> List.map _.idText |> List.rev with
        | n :: "AdminType" :: _ -> box (n.ToLowerInvariant())
        | n :: _ -> box n
        | _ -> null
    | SynExpr.Ident i -> box i.idText
    | SynExpr.TypeApp(typeArgs = [ SynType.LongIdent(SynLongIdent(id = id)) ]) -> box (id |> List.map _.idText |> String.concat ".")
    | _ -> null

let private arguments (e: SynExpr) : (string * obj) list =
    let rec one e =
        match e with
        | SynExpr.App(funcExpr = SynExpr.App(isInfix = true; argExpr = SynExpr.Ident n); argExpr = v) -> [ n.idText, constant v ]
        | SynExpr.Paren(x, _, _, _) -> one x
        | SynExpr.Tuple(exprs = l) -> l |> List.collect one
        | SynExpr.Const(SynConst.Unit, _) -> []
        | x -> [ "", constant x ]
    one e

let private attributesOf offset (lists: SynAttributes) =
    [ for l in lists do
        for a in l.Attributes do
            let (SynLongIdent(id = id)) = a.TypeName
            let n = (List.last id).idText
            { Name = (if n.EndsWith "Attribute" then n[.. n.Length - 10] else n); Args = arguments a.ArgExpr; Pos = offset a.Range.Start } ]

/// Markup as `null` and spaces, so that every place in the file stays where it is.
let private blank (src: Source) (pieces: Piece list) =
    let c = src.Text.ToCharArray()
    for p in pieces do
        match p with
        | Markup n ->
            for i in n.At .. n.End - 1 do if c[i] <> '\n' && c[i] <> '\r' then c[i] <- ' '
            "null" |> String.iteri (fun i x -> if n.At + i < n.End && c[n.At + i] = ' ' then c[n.At + i] <- x)
        | Code _ -> ()
    String c

let read (checker: FSharpChecker) (options: FSharpParsingOptions) (root: string) (file: string) (text: string) : Unit1 =
    let src = Source(file, text)
    let plain = file.EndsWith ".fs"
    let pieces, tokens = if plain then [ Code(0, text.Length) ], List<Token>() else Scan.read src
    let code = if plain then text else blank src pieces
    let name = Path.ChangeExtension(file, ".fs")
    let tree = checker.ParseFile(name, SourceText.ofString code, { options with SourceFiles = [| name |] }) |> Async.RunSynchronously
    let offset (p: Position) = min text.Length (src.LineStart p.Line + p.Column)
    for d in tree.Diagnostics do
        if d.Severity.IsError then raise (src.Error(offset d.Range.Start, words d.Message))
    let functions = List<Function>()
    let types = List<string>()
    let mutable modul = moduleOf root file
    let mutable header = -1
    let param (p: SynPat) : Param list =
        let rec one ty p =
            match p with
            | SynPat.Paren(p, _) | SynPat.Attrib(p, _, _) -> one ty p
            | SynPat.Typed(p, t, _) -> one (textOf src t.Range offset) p
            | SynPat.Named(ident = SynIdent(i, _)) -> [ { Name = i.idText; Type = ty; Optional = ty.EndsWith " option" || ty.StartsWith "option<" || ty.StartsWith "Option<" } ]
            | SynPat.Tuple(elementPats = l) -> l |> List.collect (one "")
            | SynPat.Const(SynConst.Unit, _) -> []
            | SynPat.Wild _ -> [ { Name = "_"; Type = ty; Optional = false } ]
            | _ -> [ { Name = "_"; Type = ty; Optional = false } ]
        one "" p
    // (markup was `null` for F#: its real end is further on)
    let whole pos = pieces |> List.tryPick (function Markup n when n.At < pos && pos <= n.End -> Some n.End | _ -> None) |> Option.defaultValue pos
    let binding (SynBinding(accessibility = access; attributes = attrs; xmlDoc = doc; headPat = head; returnInfo = ret; expr = e; range = r)) =
        let add (id: Ident) (groups: SynPat list) access2 =
            let e = match e with SynExpr.Typed(expr = x) when ret.IsSome -> x | x -> x
            let returns = match ret with Some(SynBindingReturnInfo(typeName = t)) -> textOf src t.Range offset | None -> ""
            let body = offset e.Range.Start
            let attributes = attributesOf offset attrs
            functions.Add
                { Name = id.idText; At = (attributes |> List.map _.Pos |> List.fold min (offset r.Start)); NamePos = offset id.idRange.Start; Body = body; End = whole (offset e.Range.End)
                  Groups = groups |> List.map param; Returns = returns; Attributes = attributes
                  Doc = (doc.ToXmlDoc(false, None).UnprocessedLines |> Array.map (fun l -> l.Trim()) |> Array.filter ((<>) "") |> String.concat " ")
                  Private = (match access, access2 with Some(SynAccess.Private _), _ | _, Some(SynAccess.Private _) -> true | _ -> false) }
        match head with
        | SynPat.LongIdent(longDotId = SynLongIdent(id = [ id ]); argPats = SynArgPats.Pats pats; accessibility = a) -> add id pats a
        | SynPat.Named(ident = SynIdent(id, _); accessibility = a) -> add id [] a
        | SynPat.Typed(pat = SynPat.Named(ident = SynIdent(id, _); accessibility = a)) -> add id [] a
        | _ -> ()
    match tree.ParseTree with
    | ParsedInput.ImplFile(ParsedImplFileInput(contents = modules)) ->
        for SynModuleOrNamespace(longId = id; kind = kind; decls = decls) in modules do
            if kind <> SynModuleOrNamespaceKind.AnonModule && header < 0 then
                modul <- id |> List.map _.idText |> String.concat "."
                let e = if id.IsEmpty then 0 else offset (List.last id).idRange.End
                header <- (let n = text.IndexOf('\n', e) in if n < 0 then text.Length else n + 1)
            for d in decls do
                match d with
                | SynModuleDecl.Let(bindings = l) -> List.iter binding l
                | SynModuleDecl.Types(l, _) -> for SynTypeDefn(typeInfo = info) in l do types.Add (List.last info.LongIdent).idText
                | _ -> ()
    | _ -> ()
    let functions = List.ofSeq functions
    // What is state, and where it changes
    let signals = Dictionary<string, HashSet<string>>()
    let changes = HashSet<int>()
    let word (t: Token) = text.Substring(t.Start, t.Stop - t.Start)
    if not plain then
        let owner pos = match functions |> List.tryFind (fun f -> f.At <= pos && pos < f.End) with Some f -> f.Name | None -> ""
        for i in 0 .. tokens.Count - 4 do
            if word tokens[i] = "let" then
                let mut = word tokens[i + 1] = "mutable"
                let n = if mut then i + 2 else i + 1
                let mutable j = n + 1
                while j < tokens.Count && j < n + 12 && word tokens[j] <> "=" && word tokens[j] <> "let" do j <- j + 1
                if j + 1 < tokens.Count && word tokens[j] = "=" && Char.IsLetter((word tokens[n])[0]) then
                    let w = word tokens[j + 1]
                    if w = "state" || w = "context" || w = "live" then
                        if mut then fail src tokens[i + 1].Start $"State needs no mutable: let {word tokens[n]} = {w} ..., and a handler changes it with {word tokens[n]} <- ..."
                        if word tokens[n + 1] = "=" || word tokens[n + 1] = ":" then
                            let o = owner tokens[n].Start
                            if not (signals.ContainsKey o) then signals[o] <- HashSet()
                            signals[o].Add(word tokens[n]) |> ignore
        // A handler may have a variable of its own with the name of state: let mutable count = 0
        let firsts = [| for i in 0 .. tokens.Count - 1 do if i = 0 || src.Line tokens[i].Start <> src.Line tokens[i - 1].Start then tokens[i].Start |]
        let own =
            [| for i in 0 .. tokens.Count - 3 do
                if word tokens[i] = "let" && word tokens[i + 1] = "mutable" then
                    let column = src.Column tokens[i].Start
                    let after = match firsts |> Array.tryFind (fun p -> p > tokens[i].Start && src.Column p < column) with Some p -> p | None -> text.Length
                    let mutable j = i + 2
                    while j < tokens.Count && word tokens[j] <> "=" && word tokens[j] <> "let" do
                        struct (word tokens[j], tokens[i].Start, after)
                        j <- j + 1 |]
        let isOwn name pos = own |> Array.exists (fun struct (n, a, b) -> n = name && a < pos && pos < b)
        for i in 1 .. tokens.Count - 1 do
            if word tokens[i] = "<-" && tokens[i - 1].Kind = Operand && not (i > 1 && word tokens[i - 2] = ".") then
                match signals.TryGetValue(owner tokens[i].Start) with
                | true, s when s.Contains(word tokens[i - 1]) && not (isOwn (word tokens[i - 1]) tokens[i].Start) -> changes.Add tokens[i].Start |> ignore
                | _ -> ()
    { Src = src; Plain = plain; Module = modul; Header = header; Pieces = pieces; Tokens = tokens; Functions = functions; Types = List.ofSeq types; Changes = changes; Signals = signals }

// --- the order of files

/// Every file behind the ones that it uses. F# reads files in order; here nobody has to write it down.
let order (units: Unit1 list) : Unit1 list =
    let last (m: string) = m[m.LastIndexOf '.' + 1 ..]
    let rank (u: Unit1) = if u.Plain then (if last u.Module = "AppSetup" then 3 else 0) elif u.File.Contains "/pages/" then 2 else 1
    let units = units |> List.sortBy (fun u -> rank u, u.File)
    let comps = Dictionary<string, Unit1>()
    for u in units do for f in u.Functions do if f.Capital && not u.Plain then comps.TryAdd(f.Name, u) |> ignore
    let uses =
        dict [ for u in units ->
                 let words = HashSet<string>()
                 for m in regex(@"\b([A-Z][A-Za-z0-9_]*)\s*\.|\bopen\s+(?:[A-Za-z0-9_]+\.)*([A-Za-z0-9_]+)").Matches u.Src.Text do
                     words.Add(if m.Groups[1].Success then m.Groups[1].Value else m.Groups[2].Value) |> ignore
                 let tags = markups u.Pieces |> Seq.filter _.IsComponent |> Seq.map (fun n -> n.Tag[n.Tag.LastIndexOf '.' + 1 ..]) |> HashSet
                 u.File, [ for v in units do
                             if v.File <> u.File && (words.Contains(last v.Module) || v.Functions |> List.exists (fun f -> tags.Contains f.Name && not (u.Functions |> List.exists (fun g -> g.Name = f.Name)) && obj.ReferenceEquals(comps.GetValueOrDefault f.Name, v))) then
                                 yield v ] ]
    let out = List<Unit1>()
    let state = Dictionary<string, int>()
    let rec visit (path: Unit1 list) (u: Unit1) =
        match state.TryGetValue u.File with
        | true, 2 -> ()
        | true, _ ->
            // Around in a circle: against the usual order of folders a name is only a name
            let around = u :: List.rev (path |> List.takeWhile (fun p -> p.File <> u.File))
            if around |> List.forall (fun p -> rank p = rank u) then
                let show (p: Unit1) = Path.GetFileName p.File
                let b = path.Head
                fail u.Src 0 $"{show u} and {show b} use each other, and F# reads one file after the other. Put what both need into a third file"
        | _ ->
            state[u.File] <- 1
            for v in uses[u.File] do if rank v <= rank u then visit (u :: path) v
            state[u.File] <- 2
            out.Add u
    for u in units do visit [] u
    List.ofSeq out

// --- the components of the whole app

type Index(units: Unit1 list) =
    let all = Dictionary<string, List<Unit1 * Function>>()
    do
        for u in units do
            if not u.Plain then
                for f in u.Functions do
                    if f.Capital && not (f.Groups.IsEmpty) then
                        if not (all.ContainsKey f.Name) then all[f.Name] <- List()
                        all[f.Name].Add((u, f))
    member _.Names = all.Keys
    member _.Find(u: Unit1, n: Node) : Unit1 * Function =
        let name = n.Tag[n.Tag.LastIndexOf '.' + 1 ..]
        match all.TryGetValue name with
        | true, l ->
            let own = l |> Seq.tryFind (fun (v, _) -> v.File = u.File && name = n.Tag)
            match own with
            | Some(_, f) when f.At <= n.At && n.At < f.End -> fail u.Src n.At $"<{name}> is in itself, and would never end"
            | Some(_, f) when f.At > n.At -> fail u.Src n.At $"<{name}> is written below, in line {u.Src.Line f.NamePos}, and F# reads a file from top to bottom: put it in front of this"
            | Some x -> x
            | None ->
                let l = l |> Seq.filter (fun (v, _) -> v.File <> u.File && (name = n.Tag || ("." + v.Module).EndsWith("." + n.Tag[.. n.Tag.LastIndexOf '.' - 1]))) |> List.ofSeq
                match l with
                | [ x ] -> x
                | [] -> fail u.Src n.At $"There is no component <{n.Tag}>: no .lynfs or .lfs file has such a function"
                | _ ->
                    let places = l |> List.map (fun (v, _) -> $"<{v.Module}.{name}>") |> String.concat " or "
                    fail u.Src n.At $"<{name}> is in several files. Say which one: {places}"
        | _ ->
            let near = all.Keys |> Seq.tryFind (fun k -> String.Equals(k, name, StringComparison.OrdinalIgnoreCase))
            fail u.Src n.At (match near with Some k -> $"There is no component <{name}>. Did you mean <{k}>?" | None -> $"There is no component <{name}>: a component is a function in a .lynfs or .lfs file whose name begins with a capital letter")

// --- writing F#

/// The text that is being written, and where it came from.
type Out(marks: bool) =
    let sb = StringBuilder()
    let mutable line = 1
    let mutable col = 0
    let mutable follows = -1 // the line of the source that the compiler believes to be here
    let mutable fresh = true
    let places = List<struct (int * int * int * int)>() // line, column, source, length
    member _.Text = sb.ToString()
    member _.Col = col
    member _.Places = places
    member _.Raw(s: string) =
        for c in s do
            sb.Append c |> ignore
            if c = '\n' then (line <- line + 1; col <- 0; (if follows > 0 then follows <- follows + 1); fresh <- true)
            else (col <- col + 1; (if c <> ' ' then fresh <- false))
    member o.Line(column: int) = o.Raw("\n" + String(' ', max 0 column))
    /// A new line for something of the source: a stack trace names that line.
    member o.Line(column: int, src: Source, pos: int) =
        o.Raw "\n"
        if marks && follows <> src.Line pos then
            o.Raw $"# {src.Line pos} \"{src.File}\"\n"
            follows <- src.Line pos
        o.Raw(String(' ', max 0 column))
    member _.Note(pos: int, length: int) = places.Add(struct (line, col, pos, length))
    member o.Copy(u: Unit1, a: int, b: int, shift: int) =
        let s = u.Src.Text
        let mutable i = a
        // (a line inside a text can't have a word of the compiler's in front of it)
        let inText p = u.Tokens |> Seq.exists (fun t -> t.Start < p && p < t.Stop)
        o.Note(a, 0)
        while i < b do
            if s[i] = '\n' then
                o.Raw "\n"
                i <- i + 1
                if i < b && s[i] <> '\n' && s[i] <> '\r' then
                    if marks && follows <> u.Src.Line i && not (inText i) then
                        o.Raw $"# {u.Src.Line i} \"{u.Src.File}\"\n"
                        follows <- u.Src.Line i
                    o.Raw(String(' ', shift))
                    o.Note(i, 0)
            elif u.Changes.Contains i then
                o.Raw ":="
                i <- i + 2
            elif shift <> 0 && (s[i] = '"' || s[i] = '$' || s[i] = '@') then
                match u.Tokens |> Seq.tryFind (fun t -> t.Start = i && t.Stop <= b && s.IndexOf('\n', t.Start, t.Stop - t.Start) >= 0) with
                | None -> o.Raw(string s[i]); i <- i + 1
                | Some t ->
                    let raw = s.Substring(t.Start, t.Stop - t.Start)
                    let quoted (v: string) = "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n") + "\""
                    if raw.StartsWith "\"\"\"" then o.Raw(quoted raw[3 .. raw.Length - 4])
                    elif raw.StartsWith "@" then o.Raw(quoted (raw[2 .. raw.Length - 2].Replace("\"\"", "\"")))
                    elif raw.StartsWith "\"" then o.Raw(raw.Replace("\r", "").Replace("\n", "\\n"))
                    else fail u.Src t.Start "A text with values in it that goes over several lines can't stand in markup: give it a name in a let before the markup"
                    i <- t.Stop
                    o.Note(i, 0)
            else
                o.Raw(string s[i])
                i <- i + 1
    /// Where a place of what was written comes from.
    member _.Source(atLine: int, atCol: int) : int =
        let mutable lo = 0
        let mutable hi = places.Count - 1
        let mutable found = -1
        while lo <= hi do
            let m = (lo + hi) / 2
            let struct (l, c, _, _) = places[m]
            if l < atLine || (l = atLine && c <= atCol) then (found <- m; lo <- m + 1) else hi <- m - 1
        if found < 0 then 0
        else
            let struct (l, c, p, n) = places[found]
            if n < 0 || l <> atLine then p else p + (atCol - c)
    /// The other way around: the line and the column that a place of the source came to.
    member o.Written(pos: int) : (int * int) option =
        let mutable best = None
        for struct (l, c, p, n) in places do
            if n >= 0 && p <= pos && (match best with Some struct (_, _, q) -> p >= q | None -> true) && o.Source(l, c + pos - p) = pos then best <- Some struct (l, c, p)
        best |> Option.map (fun struct (l, c, p) -> l, c + pos - p)
    /// The end of something that ends here.
    member o.SourceEnd(atLine: int, atCol: int) : int =
        let i = places.FindLastIndex(fun (struct (l, c, _, _)) -> l < atLine || (l = atLine && c <= atCol - 1))
        if i < 0 then 0 else (let struct (_, _, p, n) = places[i] in if n < 0 then p else o.Source(atLine, atCol - 1) + 1)

/// A condition that the server's own values decide, as places in the source.
type Cond =
    | Range of int * int
    /// Written by the compiler.
    | Said of string
    | Not of Cond
    | All of Cond list
    | Any of Cond list

/// Where in the server's code a value for the browser is worked out: only where the page could show it.
type Scope =
    | When of Cond
    /// match a, b with: the clauses before this one, and this one; each with its patterns and its `when`.
    | Clause of (int * int) list * ((int * int) list * (int * int) option) list
    | Bind of (int * int) * (int * int)
    | Loop of (int * int) * (int * int)

type Before =
    | Raw of string
    /// A value for the browser: its name, where it is worked out, and what it is.
    | Take of string * Scope list * Choice<string, int * int>
    /// The arguments of a live() call: the variable, the channel, the server function.
    | Follow of string * (int * int) * string * (int * int) list

type End = { Root: int; RootEnd: int; Before: Before list; Whole: int option; Done: string; Name: string }

/// What the browser part found out, for the version that runs.
type Plan() =
    member val Elements = Dictionary<int, int>()
    member val Texts = Dictionary<int, int>()
    member val Blocks = Dictionary<int, int>()
    /// By function: what to put in front of its last expression, and how to end it.
    member val Ends = Dictionary<string, End>()

let literal (s: string) =
    let sb = StringBuilder "\""
    for c in s do
        match c with
        | '"' -> sb.Append "\\\"" |> ignore
        | '\\' -> sb.Append "\\\\" |> ignore
        | '\n' -> sb.Append "\\n" |> ignore
        | '\r' -> sb.Append "\\r" |> ignore
        | '\t' -> sb.Append "\\t" |> ignore
        | c when Char.IsControl c || Char.IsSurrogate c || c = '\u2028' || c = '\u2029' -> sb.Append("\\u").Append((int c).ToString "x4") |> ignore
        | c -> sb.Append c |> ignore
    sb.Append('"').ToString()

let private events = dict [ "onDoubleClick", "dblclick"; "onMount", "mount" ]
let eventOf (n: string) = match events.TryGetValue n with true, e -> e | _ -> n[2..].ToLowerInvariant()
let isEvent (n: string) = n.Length > 2 && n.StartsWith "on" && Char.IsUpper n[2]

type Emitter(u: Unit1, index: Index, plan: Plan option) =
    let checking = plan.IsNone
    let src = u.Src
    let out = Out(not checking)
    let num (i: int) = if checking then $"{i}, " else ""
    /// The first column of the code between two places.
    let least a b =
        let mutable m = Int32.MaxValue
        let mutable i = a
        while i < b do
            while i < b && Char.IsWhiteSpace src.Text[i] do i <- i + 1
            if i < b then m <- min m (src.Column i - 1)
            let n = src.Text.IndexOf('\n', i)
            i <- if n < 0 then b else n + 1
        if m = Int32.MaxValue then 0 else m

    /// An error in { ... } is one of the line where its code begins, not of the line with the brace.
    let code (h: Hole) =
        let rec go i =
            if i >= h.To then h.From
            elif Char.IsWhiteSpace src.Text[i] then go (i + 1)
            elif String.CompareOrdinal(src.Text, i, "//", 0, 2) = 0 then (let n = src.Text.IndexOf('\n', i) in if n < 0 then h.From else go (n + 1))
            elif String.CompareOrdinal(src.Text, i, "(*", 0, 2) = 0 then (let n = src.Text.IndexOf("*)", i + 2) in if n < 0 then h.From else go (n + 2))
            else i
        go h.From

    /// 1 .. 5, which F# takes in [ ] but not in ( ).
    let isRange (a: int, b: int) =
        let mutable depth, quoted, found = 0, false, false
        for i in a .. b - 2 do
            match src.Text[i] with
            | '"' -> quoted <- not quoted
            | '(' | '[' | '{' when not quoted -> depth <- depth + 1
            | ')' | ']' | '}' when not quoted -> depth <- depth - 1
            | '.' when not quoted && depth = 0 && src.Text[i + 1] = '.' -> found <- true
            | _ -> ()
        found

    member _.Out = out

    member e.Pieces(pieces: Piece list, shift: int) =
        let mutable after = false
        for p in pieces do
            match p with
            | Code(a, b) ->
                if after then
                    let n = src.Text.IndexOf('\n', a, b - a)
                    let rest = src.Text.Substring(a, (if n < 0 then b else n) - a)
                    if rest.Trim() <> "" then
                        let first = a + rest.Length - rest.TrimStart().Length
                        out.Line(src.Column first - 1 + shift, src, first)
                        out.Copy(u, first, b, shift)
                    else out.Copy(u, a, b, shift)
                else out.Copy(u, a, b, shift)
                after <- false
            | Markup n ->
                e.Markup n
                after <- true

    /// Pieces of the source, on lines of their own that begin at or behind a column.
    member e.Block(pieces: Piece list, a: int, b: int, column: int) =
        let first = (let mutable i = a in (while i < b && Char.IsWhiteSpace src.Text[i] do i <- i + 1); i)
        // onClick={fun _ ->            what follows such a line may begin further to the left than it does; F# wants
        //     quantity <- 1            the first line in front of it then
        // }
        let at = src.Column first - 1
        let line = src.Text.IndexOf('\n', first, b - first)
        let rest = if line < 0 then Int32.MaxValue else least line b
        let at =
            if rest >= at then at
            else
                let opens = regex(@"\G(fun|function|if|for|match|while|try|seq|async|task)\b|\G[\[({]").IsMatch(src.Text, first)
                if opens then rest - 1 else rest
        let shift = max 0 (column - min at rest)
        out.Line(at + shift, src, first)
        e.Pieces(Scan.cut pieces first b, shift)

    member e.Hole(h: Hole, column: int, before: string, after: string) =
        out.Raw(before + (if h.Wrap then "([" else "("))
        e.Block(h.Pieces, h.From, h.To, column + 3)
        out.Line(column + 1)
        out.Raw((if h.Wrap then "])" else ")") + after)

    member e.Markup(n: Node) =
        let c = out.Col
        out.Note(n.At, -1)
        out.Raw((if checking then "LynMarkup.probe" else "LynMarkup.node") + $" (fun h{n.Id} ->")
        e.Node(n, c + 2, $"h{n.Id}")
        out.Line(c + 1)
        out.Note(n.End, -1)
        out.Raw ")"

    member private e.Node(n: Node, c: int, h: string) =
        if n.Tag = "" then
            if n.Kids.IsEmpty then (out.Line c; out.Raw "()")
            for k in n.Kids do e.Kid(k, c, h)
        else
            let permission = n.Attrs |> List.tryFind (fun a -> a.Name = "permission")
            let c =
                match permission with
                | None -> c
                | Some a ->
                    out.Line(c, src, a.Pos)
                    out.Note(a.Pos, -1)
                    match a.Value with
                    | Words w -> out.Raw $"if {h}.Allowed({num a.Pos}{literal w}) then"
                    | Expr x -> e.Hole(x, c, $"if {h}.Allowed({num a.Pos}", ") then")
                    | Alone -> fail src a.Pos "permission needs its name: permission=\"tasks.edit\""
                    c + 2
            if n.IsComponent then e.Component(n, c, h) else e.Element(n, c, h)

    member private e.Element(n: Node, c: int, h: string) =
        out.Line(c, src, n.At)
        out.Note(n.At, -1)
        out.Raw $"{h}.Tag({num n.Id}{literal n.Tag})"
        match plan with
        | Some p when p.Elements.ContainsKey n.Id -> (out.Line c; out.Raw $"{h}.Mark {p.Elements[n.Id]}")
        | _ -> ()
        for a in n.Attrs do
            let name = if a.Name = "className" then "class" elif a.Name = "htmlFor" then "for" else a.Name
            let low = name.ToLowerInvariant()
            if low = "srcdoc" then fail src a.Pos "srcdoc isn't allowed: a page inside a page can't be kept safe"
            if name = "permission" then ()
            elif isEvent name then
                match a.Value with
                | Expr x ->
                    if checking then
                        out.Line(c, src, a.Pos)
                        out.Note(a.Pos, -1)
                        let lambda = src.Text.Substring(x.From, x.To - x.From).TrimStart().StartsWith "fun "
                        let call = if lambda then "On" else "Does"
                        e.Hole(x, c, $"{h}.{call}({num a.Pos}{literal (eventOf name)}, ", ")")
                | _ -> fail src a.Pos $"{a.Name} needs a handler: {a.Name}={{fun _ -> ...}}"
            elif low.StartsWith "on" && low.Length > 2 then
                let right = "on" + capital name[2..]
                fail src a.Pos (match a.Value with
                                | Expr _ -> $"An event's name has a capital letter behind on: {right}"
                                | _ -> $"Handlers are F# in Lyn: {right}={{fun _ -> ...}}, not JavaScript in quotes")
            else
                match a.Value with
                | Alone when name <> "key" && name <> "html" -> (out.Line(c, src, a.Pos); out.Note(a.Pos, -1); out.Raw $"{h}.Attr({num a.Pos}{literal name}, true)")
                | Words w when name = "key" -> ()
                | Words w when name <> "html" -> (out.Line(c, src, a.Pos); out.Note(a.Pos, -1); out.Raw $"{h}.Attr({num a.Pos}{literal name}, {literal w})")
                | Expr x ->
                    if name <> "key" || checking then
                        out.Line(c, src, code x)
                        out.Note(a.Pos, -1)
                        e.Hole(x, c, (if name = "html" then $"{h}.Html({num a.Pos}" elif name = "key" then $"{h}.Key({num a.Pos}" else $"{h}.Attr({num a.Pos}{literal name}, "), ")")
                | _ -> fail src a.Pos $"{name} needs a value in braces: {name}={{...}}"
        out.Line c
        out.Raw $"{h}.Open()"
        for k in n.Kids do e.Kid(k, c, h)
        out.Line c
        out.Raw $"{h}.End()"

    member private e.Kid(k: Kid, c: int, h: string) =
        match k with
        | Txt t -> (out.Line c; out.Raw $"{h}.Txt {literal t}")
        | Bare t -> (out.Line c; out.Raw $"{h}.Source {literal t}")
        | Child n -> e.Node(n, c, h)
        | Hole x ->
            let put () =
                out.Line(c, src, code x)
                out.Note(x.From, -1)
                match plan with
                | Some p when p.Texts.ContainsKey x.Key -> e.Hole(x, c, $"{h}.Text({p.Texts[x.Key]}, ", ")")
                | _ -> e.Hole(x, c, $"{h}.Put({num x.Key}", ")")
            e.Slot(x.Key, c, h, put)

    member private _.Slot(key: int, c: int, h: string, write: unit -> unit) =
        match plan with
        | Some p when p.Blocks.ContainsKey key ->
            out.Line c
            out.Raw $"{h}.From {p.Blocks[key]}"
            write ()
            out.Line c
            out.Raw $"{h}.To {p.Blocks[key]}"
        | _ -> write ()

    member private e.Component(n: Node, c: int, h: string) =
        let v, f = index.Find(u, n)
        let known = f.Params |> List.map _.Name
        let given = Dictionary<string, Attr>()
        for a in n.Attrs do
            if a.Name <> "key" && a.Name <> "permission" then
                if not (List.contains a.Name known) then
                    let near = known |> List.tryFind (fun k -> String.Equals(k, a.Name, StringComparison.OrdinalIgnoreCase))
                    let list = known |> List.filter (fun k -> k <> "children" && k <> "_") |> String.concat ", "
                    fail src a.Pos (match near with
                                    | Some k -> $"<{n.Tag}> has no {a.Name}. Did you mean {k}?"
                                    | None -> if list = "" then $"<{n.Tag}> takes no attributes, so it has no {a.Name}" else $"<{n.Tag}> has no {a.Name}. It takes {list}")
                given[a.Name] <- a
        let kids = n.Kids
        if not kids.IsEmpty && not (List.contains "children" known) then fail src n.At $"<{n.Tag}> shows no content: it has no parameter children: LynNode"
        let call = if v.File = u.File then f.Name else (if f.Name = v.Module then v.Module + "." + f.Name else v.Module + "." + f.Name)
        let write () =
            out.Line(c, src, n.At)
            out.Note(n.At, -1)
            match n.Attrs |> List.tryFind (fun a -> a.Name = "key") with
            | Some { Value = Expr x } when checking -> e.Hole(x, c, $"{h}.Keyed({num n.Id}{literal f.Name}, ", ", (fun () ->")
            | _ -> out.Raw $"{h}.Comp({num n.Id}{literal f.Name}, (fun () ->"
            out.Line(c + 4, src, n.At)
            out.Note(n.At, -1)
            out.Raw call
            let argument (p: Param) =
                match given.TryGetValue p.Name with
                | true, a ->
                    out.Line(c + 6, src, a.Pos)
                    out.Note(a.Pos, -1)
                    match a.Value with
                    | Alone -> out.Raw(if p.Optional then "(Some true)" else "true")
                    | Words w ->
                        let t = p.Type.Replace(" option", "").Trim()
                        if List.contains t [ "int"; "int64"; "float"; "decimal"; "bool" ] then fail src a.Pos ($"{p.Name} of <{f.Name}> is {t}, not text: write {p.Name}=" + "{" + (if w = "" then "0" else w) + "}")
                        out.Raw(if p.Optional then $"(Some {literal w})" else literal w)
                    | Expr x -> e.Hole(x, c + 6, (if p.Optional then "(LynMarkup.opt " else ""), (if p.Optional then ")" else ""))
                | _ when p.Name = "children" ->
                    out.Line(c + 6, src, n.At)
                    if kids.IsEmpty then out.Raw(if p.Optional then "None" else "LynMarkup.empty")
                    else
                        if p.Optional then out.Raw "(Some ("
                        out.Raw((if checking then "(LynMarkup.probe" else "(LynMarkup.node") + $" (fun h{n.Id} ->")
                        out.Note(n.At, -2 - n.Id)
                        for k in kids do e.Kid(k, c + 9, $"h{n.Id}")
                        out.Line(c + 8)
                        out.Raw(if p.Optional then "))))" else "))")
                | _ when p.Optional -> (out.Line(c + 6); out.Raw "None")
                | _ -> fail src n.At $"<{n.Tag}> needs {p.Name}" 
            for g in f.Groups do
                match g with
                | [] -> out.Raw " ()"
                | [ p ] -> argument p
                | l ->
                    out.Line(c + 5)
                    out.Raw "("
                    l |> List.iteri (fun i p -> (if i > 0 then (out.Line(c + 5); out.Raw ",")); argument p)
                    out.Raw ")"
            out.Line(c + 1)
            out.Raw "))"
        e.Slot(n.Id, c, h, write)

    /// (...) from the source, on lines of its own.
    member private e.Range((a, b): int * int, c: int) =
        out.Raw "("
        e.Block(u.Pieces, a, b, c + 1)
        out.Line c
        out.Raw ")"

    member private e.Cond(x: Cond, c: int) =
        match x with
        | Range(a, b) -> e.Range((a, b), c)
        | Said t -> out.Raw $"({t})"
        | Not x -> (out.Raw "not "; e.Cond(x, c))
        | All l | Any l ->
            out.Raw "("
            l |> List.iteri (fun i y -> (if i > 0 then (out.Line(c + 1); out.Raw(match x with All _ -> "&& " | _ -> "|| "))); e.Cond(y, c + 1))
            out.Raw ")"

    member private e.Before(x: Before, c: int) =
        match x with
        | Raw t -> (out.Line c; out.Raw t)
        | Follow(name, channel, rpc, args) ->
            out.Line c
            out.Raw $"lyn__.Live({literal name}, "
            e.Range(channel, c + 2)
            out.Raw $", {literal rpc}, [| "
            for a in args do (out.Raw "box "; e.Range(a, c + 2); out.Raw "; ")
            out.Raw "|])"
        | Take(key, scopes, value) ->
            out.Line c
            out.Raw $"lyn__.Try({literal key}, (fun () ->"
            let mutable c = c + 2
            for s in scopes do
                out.Line c
                match s with
                | When x -> (out.Raw "if "; e.Cond(x, c + 2); out.Raw " then")
                | Bind(p, v) -> (out.Raw "let "; e.Range(p, c + 2); out.Raw " = "; e.Range(v, c + 2); c <- c - 2)
                | Loop(p, v) -> (out.Raw "for "; e.Range(p, c + 2); out.Raw " in "; (if isRange v then (out.Raw "["; e.Block(u.Pieces, fst v, snd v, c + 3); out.Line(c + 2); out.Raw "]") else e.Range(v, c + 2)); out.Raw " do")
                | Clause(v, clauses) ->
                    out.Raw "match "
                    let list l = l |> List.iteri (fun i r -> (if i > 0 then (out.Line(c + 2); out.Raw ", ")); e.Range(r, c + 4))
                    list v
                    out.Raw " with"
                    clauses |> List.iteri (fun i (p, w) ->
                        out.Line c
                        out.Raw "| "
                        list p
                        (match w with Some w -> (out.Raw " when "; e.Range(w, c + 2)) | None -> ())
                        out.Raw(if i < clauses.Length - 1 then " -> ()" else " ->"))
                c <- c + 2
            out.Line c
            out.Raw $"lyn__.Cap({literal key}, "
            (match value with
             | Choice1Of2 t -> out.Raw t
             | Choice2Of2(a, b) when b < 0 ->
                // (its brackets were the compiler's)
                out.Raw "["
                e.Block(u.Pieces, a, -b, c + 3)
                out.Line(c + 2)
                out.Raw "]"
             | Choice2Of2 r -> e.Range(r, c + 2))
            out.Raw ")"
            // (what no clause takes; F# only warns about it)
            out.Raw "))"

    member e.File() =
        // What stands in front of the code
        if u.Header < 0 then
            out.Raw $"module {u.Module}\nopen Lyn"
            out.Line(0, src, 0)
            e.Code(0, src.Text.Length)
        else
            e.Code(0, u.Header)
            out.Raw "\nopen Lyn"
            out.Line(0, src, u.Header)
            e.Code(u.Header, src.Text.Length)
        out.Raw "\n"

    /// Code of the file, with what the plan puts into its components.
    member private e.Code(a: int, b: int) =
        match plan with
        | None -> e.Pieces(Scan.cut u.Pieces a b, 0)
        | Some p ->
            let mutable i = a
            for f in u.Functions |> List.sortBy _.At do
                match p.Ends.TryGetValue f.Name with
                | true, x when f.At >= a && f.End <= b ->
                    e.Pieces(Scan.cut u.Pieces i f.Body, 0)
                    let c = src.Column f.Body - 1
                    out.Line c
                    out.Raw $"let lyn__ = LynScope({literal x.Name})"
                    out.Line(c, src, f.Body)
                    e.Pieces(Scan.cut u.Pieces f.Body x.Root, 0)
                    let c = src.Column x.Root - 1
                    for w in x.Before do e.Before(w, c)
                    out.Line c
                    out.Raw("let root__ = " + (match x.Whole with Some n -> $"lyn__.Whole({n}, fun () -> (" | None -> "("))
                    e.Block(u.Pieces, x.Root, x.RootEnd, c + 2)
                    out.Line(c + 1)
                    out.Raw(if x.Whole.IsSome then "))" else ")")
                    out.Line c
                    out.Raw x.Done
                    i <- x.RootEnd
                | _ -> ()
            e.Pieces(Scan.cut u.Pieces i b, 0)
