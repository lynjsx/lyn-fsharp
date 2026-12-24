/// The language server: `lynfs lsp`. It speaks the Language Server Protocol 3.17 over stdin and stdout.
module Lynfs.Lsp

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.EditorServices
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text
open LynServer
open Lynfs.Scan
open Lynfs.Front
open Lynfs.Compiler

let private obj' (l: (string * JsonNode) list) : JsonNode =
    let o = JsonObject()
    for k, v in l do o[k] <- v
    o
let private arr (l: JsonNode seq) : JsonNode = JsonArray(Array.ofSeq l)
let private str' (s: string) : JsonNode = JsonValue.Create s
let private num (n: int) : JsonNode = JsonValue.Create n
let private yes (b: bool) : JsonNode = JsonValue.Create b

let private isTag = set [ "a"; "abbr"; "article"; "aside"; "audio"; "b"; "blockquote"; "br"; "button"; "canvas"; "caption"; "code"; "dd"; "details"; "dialog"; "div"; "dl"; "dt"; "em"; "fieldset"; "figcaption"; "figure"; "footer"; "form"; "h1"; "h2"; "h3"; "h4"; "h5"; "h6"; "header"; "hr"; "i"; "img"; "input"; "kbd"; "label"; "legend"; "li"; "link"; "main"; "mark"; "meta"; "nav"; "ol"; "optgroup"; "option"; "output"; "p"; "picture"; "pre"; "progress"; "s"; "script"; "section"; "select"; "small"; "source"; "span"; "strong"; "style"; "sub"; "summary"; "sup"; "svg"; "table"; "tbody"; "td"; "template"; "textarea"; "tfoot"; "th"; "thead"; "time"; "title"; "tr"; "u"; "ul"; "video" ]

let private htmlAttributes =
    [ "class"; "id"; "style"; "title"; "key"; "href"; "src"; "alt"; "type"; "name"; "value"; "checked"; "disabled"; "placeholder"; "required"; "min"; "max"; "step"; "rows"; "cols"; "for"; "action"; "method"; "target"; "rel"; "role"; "hidden"; "selected"
      "multiple"; "accept"; "autofocus"; "autocomplete"; "colspan"; "rowspan"; "tabindex"; "width"; "height"; "html"; "permission"
      "onClick"; "onInput"; "onChange"; "onSubmit"; "onKeyDown"; "onKeyUp"; "onFocus"; "onBlur"; "onDoubleClick"; "onMouseEnter"; "onMouseLeave"; "onMouseDown"; "onMouseUp"; "onMount" ]

let private attributeNames =
    [ "Page", "This component is the page at an address: [<Page \"/tasks\">]"
      "Route", "This function answers at an address with data: [<Route(\"/api/tasks\", \"POST\")>]"
      "Rpc", "Handlers in the browser may call this function. Say who may: [<Public>], [<Auth>] or [<Permission \"...\">]"
      "Public", "Everybody may call this"
      "Auth", "Only who is signed in"
      "Permission", "Only accounts with this permission: [<Permission \"tasks.edit\">]"
      "RateLimit", "At most so many requests in so many seconds from one address: [<RateLimit(30, 60)>]"
      "Middleware", "Code of your own around this page, endpoint or function"
      "Service", "Another Lyn app may call this function"
      "Admin", "Shows this function in the Admin Console"
      "AdminField", "How the Admin Console asks for a parameter" ]

let private nameChar c = Char.IsLetterOrDigit c || c = '_' || c = '\''

/// A place in the text by line and character, which count from 0.
let private offset (text: string) (line: int) (character: int) : int =
    let mutable at = 0
    let mutable l = 0
    while l < line && at >= 0 do
        at <- (let n = text.IndexOf('\n', at) in if n < 0 then -1 else n + 1)
        l <- l + 1
    if at < 0 then text.Length
    else (let e = text.IndexOf('\n', at) in min (at + max 0 character) (if e < 0 then text.Length else e))

let private place (src: Source) (pos: int) : JsonNode = obj' [ "line", num (src.Line pos - 1); "character", num (src.Column pos - 1) ]
let private span (src: Source) a b : JsonNode = obj' [ "start", place src a; "end", place src b ]

/// The library's own words about its functions, by their signature.
let private docs =
    lazy
        (let d = Dictionary<string, string>()
         for file in [ typeof<Lyn.PageAttribute>.Assembly.Location; typeof<list<int>>.Assembly.Location ] do
             let xml = Path.ChangeExtension(file, ".xml")
             if File.Exists xml then
                 try
                     for m in Xml.Linq.XDocument.Load(xml).Descendants(Xml.Linq.XName.Get "member") do
                         let s = m.Element(Xml.Linq.XName.Get "summary")
                         d[m.Attribute(Xml.Linq.XName.Get "name").Value] <- RegularExpressions.Regex.Replace((if isNull s then m.Value else s.Value), @"\s+", " ").Trim()
                 with :? Xml.XmlException -> ()
         d)

let private docOf (s: FSharpSymbol) (doc: FSharpXmlDoc) (signature: string) =
    match doc with
    | FSharpXmlDoc.FromXmlText t when t.UnprocessedLines.Length > 0 -> String.Join(" ", t.UnprocessedLines |> Array.map _.Trim()).Trim()
    | _ -> docs.Value.GetValueOrDefault(signature, "")

let private show (t: FSharpType) = Types.show t

/// What hover shows for something of F#'s.
let private describe (u: Unit1) (all: Unit1 list) (pos: int) (s: FSharpSymbol) : string * string =
    match s with
    | :? FSharpMemberOrFunctionOrValue as v ->
        let own = all |> List.tryPick (fun x -> x.Functions |> List.tryFind (fun f -> v.IsModuleValueOrMember && f.Name = v.DisplayNameCore && v.DeclarationLocation.FileName.EndsWith("/" + x.Module + ".fs")))
        let attributes = match own with Some f -> f.Attributes |> List.map (fun a -> $"[<{a.Name}>] ") |> String.concat "" | None -> ""
        let state = match u.In pos with Some f when not v.IsModuleValueOrMember && u.Signals.ContainsKey f.Name && u.Signals[f.Name].Contains v.DisplayNameCore -> true | _ -> false
        let groups = v.CurriedParameterGroups |> Seq.map List.ofSeq |> List.ofSeq
        let text =
            if v.IsPropertyGetterMethod || v.IsProperty then $"{v.DisplayNameCore}: {show v.ReturnParameter.Type}"
            elif groups.IsEmpty || not v.IsModuleValueOrMember then $"""{(if state then "state" elif v.IsMutable then "let mutable" else "let")} {v.DisplayNameCore}: {show v.FullType}"""
            else
                let one (p: FSharpParameter) = $"""{(match p.Name with Some n -> n | None -> "_")}: {show p.Type}"""
                let args = groups |> List.map (fun g -> match g with [ p ] when Types.kind p.Type = 'U' && p.Name.IsNone -> "()" | g -> "(" + (g |> List.map one |> String.concat ", ") + ")") |> String.concat " "
                $"{attributes}let {v.DisplayNameCore} {args} : {show v.ReturnParameter.Type}"
        text, (match own with Some f when f.Doc <> "" -> f.Doc | _ when state -> "State: the page follows it, and handlers change it with <-" | _ -> docOf s v.XmlDoc v.XmlDocSig)
    | :? FSharpField as f -> $"{f.Name}: {show f.FieldType}", docOf s f.XmlDoc f.XmlDocSig
    | :? FSharpUnionCase as c ->
        (c.Name + (if c.Fields.Count = 0 then "" else " of " + (c.Fields |> Seq.map (fun f -> show f.FieldType) |> String.concat " * ")) + $": {show c.ReturnType}"), docOf s c.XmlDoc c.XmlDocSig
    | :? FSharpEntity as e ->
        let kind = if e.IsFSharpModule then "module" elif e.IsNamespace then "namespace" else "type"
        let more = if e.IsFSharpRecord then " = { " + (e.FSharpFields |> Seq.map (fun f -> $"{f.Name}: {show f.FieldType}") |> String.concat "; ") + " }" elif e.IsFSharpUnion then " = " + (e.UnionCases |> Seq.map _.Name |> String.concat " | ") else ""
        $"{kind} {e.DisplayName}{more}", docOf s e.XmlDoc e.XmlDocSig
    | :? FSharpParameter as p -> $"""{(match p.Name with Some n -> n | None -> "_")}: {show p.Type}""", ""
    | s -> s.DisplayName, ""

let private signature (f: Function) =
    let one (p: Param) = if p.Type = "" then p.Name else $"{p.Name}: {p.Type}"
    f.Name + " " + (f.Groups |> List.map (fun g -> "(" + (g |> List.map one |> String.concat ", ") + ")") |> String.concat " ")

/// One app: the folder with lyn.json.
type private App(root: string, texts: Dictionary<string, string>) =
    let compiler = HostCompiler(Folder = "editor")
    let mutable version = 0
    /// What was looked at last, and the file's check in it.
    let files = Dictionary<string, FSharpCheckFileResults>()
    let mutable last: Look option = None
    member _.Root = root
    member val Told = HashSet<string>() with get, set
    member _.Last = last

    /// Every mistake, by file.
    member _.Check() : (string * (int * int * string)) list =
        Compiler.Host.Compiler <- compiler
        compiler.Last <- None
        files.Clear()
        use project = new LynProject(LynConfig.Load root)
        project.Unsaved <- fun p -> match texts.TryGetValue p with true, t -> t | _ -> null
        let r = project.CheckAll()
        (match compiler.Last with Some l -> last <- Some l | None -> ())
        [ for d in r.Diagnostics -> Path.GetFullPath(Path.Combine(root, string d["file"])), (unbox<int> d["line"], unbox<int> d["col"], string d["message"]) ]

    /// A file as F# sees it, when what was looked at last is what stands there now.
    member private _.File(u: Unit1, o: Out, path: string) =
        match files.TryGetValue u.File with
        | true, r -> Some r
        | _ ->
            version <- version + 1
            match compiler.Checker.ParseAndCheckFileInProject(path, version, SourceText.ofString o.Text, last.Value.Options) |> Async.RunSynchronously with
            | _, FSharpCheckFileAnswer.Succeeded r -> files[u.File] <- r; Some r
            | _ -> None

    member private _.Now(file: string, text: string) = last |> Option.bind (fun l -> l.Written |> List.tryFind (fun (u, _, _) -> u.File = file && u.Src.Text = text))

    /// The component whose tag stands here.
    member private _.Tag(u: Unit1, pos: int) =
        markups u.Pieces |> Seq.tryFind (fun n -> n.IsComponent && ((n.At < pos && pos <= n.At + 1 + n.Tag.Length)
                                                                   || (n.End - n.Tag.Length - 1 <= pos && pos < n.End && u.Src.Text.Substring(n.At, n.End - n.At).EndsWith $"</{n.Tag}>")))
        |> Option.bind (fun n -> try Some(Index(last.Value.Units).Find(u, n)) with :? LynErrors.CompileError -> None)

    member private x.Symbol(file: string, text: string, pos: int) =
        x.Now(file, text) |> Option.bind (fun (u, o, path) ->
            let from = (let mutable i = pos in (while i > 0 && nameChar text[i - 1] do i <- i - 1); i)
            let upto = (let mutable i = pos in (while i < text.Length && nameChar text[i] do i <- i + 1); i)
            if from = upto then None
            else
                match o.Written from, x.File(u, o, path) with
                | Some(line, col), Some r ->
                    let written = (o.Text.Split '\n')[line - 1]
                    let e = col + upto - from
                    let island = match QuickParse.GetCompleteIdentifierIsland false written (min col (written.Length - 1)) with Some(s, _, _) -> s | None -> text.Substring(from, upto - from)
                    let word = text.Substring(from, upto - from)
                    let names = [ List.ofArray (island.Split '.'); [ word ]; [ word + "Attribute" ] ]
                    names |> List.tryPick (fun n -> r.GetSymbolUseAtLocation(line, e, written, n)) |> Option.map (fun s -> u, s.Symbol)
                | _ -> None)

    member x.Hover(file: string, text: string, pos: int) : (string * string) option =
        match x.Now(file, text) with
        | None -> None
        | Some(u, _, _) ->
            match x.Tag(u, pos) with
            | Some(_, f) -> Some($"let {signature f} : LynNode", f.Doc)
            | None -> x.Symbol(file, text, pos) |> Option.map (fun (u, s) -> describe u last.Value.Units pos s)

    /// The file and the place where something is declared.
    member x.Definition(file: string, text: string, pos: int) : (Source * int * int) option =
        match x.Now(file, text) with
        | None -> None
        | Some(u, _, _) ->
            match x.Tag(u, pos) with
            | Some(v, f) -> Some(v.Src, f.NamePos, f.NamePos + f.Name.Length)
            | None ->
                x.Symbol(file, text, pos) |> Option.bind (fun (_, s) ->
                    s.DeclarationLocation |> Option.bind (fun r ->
                        last.Value.Written |> List.tryFind (fun (_, _, p) -> p = r.FileName) |> Option.map (fun (v, o, _) ->
                            let at = o.Source(r.StartLine, r.StartColumn)
                            v.Src, at, at + (r.EndColumn - r.StartColumn))))

    member _.Outline(file: string, text: string) : (Unit1 * Function list) option =
        match last |> Option.bind (fun l -> l.Units |> List.tryFind (fun u -> u.File = file)) with
        | Some u when u.Src.Text = text -> Some(u, u.Functions)
        | _ -> None

    /// What could stand here: names, their kind (as the protocol counts them) and what is said beside them.
    member x.Complete(file: string, text: string, pos: int) : (string * int * string) list =
        let from = (let mutable i = pos in (while i > 0 && nameChar text[i - 1] do i <- i - 1); i)
        let typed = text.Substring(from, pos - from)
        let before n = if from >= n then text.Substring(from - n, n) else ""
        let units = match last with Some l -> l.Units | None -> []
        let components: Function list = units |> List.filter (fun u -> not u.Plain) |> List.collect (fun u -> u.Functions |> List.filter (fun f -> f.Capital && not f.Groups.IsEmpty))
        /// The tag that is open here, in front of its >.
        let tag =
            let rec back i tries =
                if i < 0 || tries > 40 then None
                else
                    match text.LastIndexOf('<', i) with
                    | -1 -> None
                    | a when a + 1 < text.Length && Char.IsLetter text[a + 1] ->
                        let mutable depth, quote, j = 0, false, a + 1
                        let mutable opened = true
                        while opened && j < from do
                            (match text[j] with
                             | '"' when depth = 0 -> quote <- not quote
                             | '{' when not quote -> depth <- depth + 1
                             | '}' when not quote -> depth <- depth - 1
                             | '>' when not quote && depth = 0 -> opened <- false
                             | _ -> ())
                            j <- j + 1
                        if opened && depth = 0 && not quote then
                            let e = (let mutable e = a + 1 in (while e < text.Length && (nameChar text[e] || text[e] = '.' || text[e] = '-') do e <- e + 1); e)
                            if e < from then Some(text.Substring(a + 1, e - a - 1)) else None
                        else back (a - 1) (tries + 1)
                    | a -> back (a - 1) (tries + 1)
            back (from - 1) 0
        let begins (l: (string * int * string) list) = l |> List.filter (fun (n, _, _) -> n.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
        let afterLess = before 1 = "<" && (from < 2 || not (nameChar text[from - 2]))
        if before 2 = "[<" || (before 2 = "; " && (let a = text.LastIndexOf("[<", from) in a >= 0 && text.IndexOf(">]", a) >= from)) then
            begins [ for n, d in attributeNames -> n, 7, d ]
        elif afterLess || before 2 = "</" then
            begins [ yield! components |> List.map (fun f -> f.Name, 7, signature f); for t in isTag -> t, 10, "" ]
        elif before 1 <> "." && tag.IsSome then
            let own = components |> List.tryFind (fun f -> f.Name = tag.Value[tag.Value.LastIndexOf '.' + 1 ..])
            match own with
            | Some f -> begins [ yield! f.Params |> List.map (fun p -> p.Name, 5, p.Type); "key", 5, "" ]
            | None when Char.IsUpper tag.Value[0] -> []
            | None -> begins (htmlAttributes |> List.map (fun a -> a, (if a.StartsWith "on" then 23 else 5), ""))
        else
            let dot = before 1 = "."
            let own () =
                begins [ for u in units do
                            for f in u.Functions do
                                if u.File = file then f.Name, 3, signature f
                         for u in units do
                             if u.File = file then for s in u.Signals.Values do for n in s -> n, 6, "state"
                         for n in [ "state"; "context"; "live"; "call"; "let"; "match"; "fun"; "if"; "for" ] -> n, 14, "" ]
            match last with
            | None -> own ()
            | Some l ->
                // The file without what is being typed can be read; F# is asked with it
                let whole = if dot then text.Remove(from - 1, pos - from + 1) else text.Remove(from, pos - from).Insert(from, "()")
                try
                    let u = compiler.Read(root, file, whole)
                    let e = Emitter(u, Index(u :: List.filter (fun (v: Unit1) -> v.File <> file) l.Units), None)
                    e.File()
                    match e.Out.Written(if dot then from - 2 else from) with
                    | None -> own ()
                    | Some(line, col) ->
                        let lines = e.Out.Text.Split '\n'
                        let col = if dot then col + 1 else col
                        let old = lines[line - 1]
                        let now = if dot then old.Insert(col, "." + typed) else old.Remove(col, 2).Insert(col, typed)
                        let col = col + typed.Length + (if dot then 1 else 0)
                        lines[line - 1] <- now
                        let path = match l.Written |> List.tryFind (fun (v, _, _) -> v.File = file) with Some(_, _, p) -> p | None -> raise (InvalidOperationException file)
                        version <- version + 1
                        match compiler.Checker.ParseAndCheckFileInProject(path, version, SourceText.ofString (String.Join("\n", lines)), l.Options) |> Async.RunSynchronously with
                        | parsed, FSharpCheckFileAnswer.Succeeded r ->
                            let partial = QuickParse.GetPartialLongNameEx(now, col - 1)
                            let d = r.GetDeclarationListInfo(Some parsed, line, now, partial)
                            let kind (g: FSharpGlyph) =
                                match g with
                                | FSharpGlyph.Method | FSharpGlyph.OverridenMethod | FSharpGlyph.ExtensionMethod -> 2
                                | FSharpGlyph.Field | FSharpGlyph.Property -> 5
                                | FSharpGlyph.Module | FSharpGlyph.NameSpace -> 9
                                | FSharpGlyph.EnumMember | FSharpGlyph.Constant -> 20
                                | FSharpGlyph.Class | FSharpGlyph.Struct | FSharpGlyph.Type | FSharpGlyph.Typedef | FSharpGlyph.Union | FSharpGlyph.Enum | FSharpGlyph.Interface -> 7
                                | _ -> 6
                            let found = [ for i in d.Items do if not (i.NameInList.StartsWith "lyn__") && i.NameInList |> Seq.forall nameChar then i.NameInList, (if Char.IsLower i.NameInList[0] && i.Glyph = FSharpGlyph.Variable then 6 else kind i.Glyph), "" ]
                            if dot then begins found
                            else
                                let mine = own ()
                                let seen = mine |> List.map (fun (n, _, _) -> n) |> HashSet
                                mine @ (begins found |> List.filter (fun (n, _, _) -> seen.Add n)) |> List.truncate 800
                        | _ -> own ()
                with
                | :? LynErrors.CompileError -> if dot then [] else own ()

type Server(input: Stream, output: Stream) =
    let texts = Dictionary<string, string>()
    /// The addresses of files as the editor writes them.
    let uris = Dictionary<string, string>()
    let apps = Dictionary<string, App>()
    let queue = new BlockingCollection<JsonNode>()
    let mutable folders: string list = []
    let mutable stopping = false

    let write (n: JsonNode) =
        let body = Encoding.UTF8.GetBytes(n.ToJsonString())
        output.Write(Encoding.ASCII.GetBytes $"Content-Length: {body.Length}\r\n\r\n")
        output.Write body
        output.Flush()

    let read () =
        try
            let line () =
                let l = List<byte>()
                let mutable go, ended = true, false
                while go do
                    match input.ReadByte() with
                    | -1 -> go <- false; ended <- true
                    | 10 -> go <- false
                    | 13 -> ()
                    | b -> (if l.Count < 8192 then l.Add(byte b))
                if ended && l.Count = 0 then None else Some(Encoding.ASCII.GetString(l.ToArray()))
            let mutable go = true
            while go do
                let mutable length = -1
                let mutable headers = true
                while headers && go do
                    match line () with
                    | None -> go <- false
                    | Some "" -> headers <- length < 0 && false
                    | Some h ->
                        let i = h.IndexOf ':'
                        if i > 0 && h[.. i - 1].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase) then
                            match Int32.TryParse(h[i + 1 ..].Trim()) with
                            | true, n when n >= 0 && n < 100_000_000 -> length <- n
                            | _ -> ()
                if go && length >= 0 then
                    let bytes = Array.zeroCreate<byte> length
                    input.ReadExactly bytes
                    match (try JsonNode.Parse(Encoding.UTF8.GetString bytes) with :? JsonException -> null) with
                    | :? JsonObject as o -> queue.Add o
                    | _ -> ()
        with :? EndOfStreamException | :? IOException -> ()
        queue.CompleteAdding()

    let fileOf (uri: string) =
        match Uri.TryCreate(uri, UriKind.Absolute) with
        | true, u when u.IsFile -> Path.GetFullPath(Uri.UnescapeDataString u.AbsolutePath) |> Some
        | _ -> None

    let uriOf (file: string) = match uris.TryGetValue file with true, u -> u | _ -> Uri(file).AbsoluteUri

    let isSource (f: string) = f.EndsWith ".lynfs" || f.EndsWith ".lfs" || f.EndsWith ".fs"

    let appOf (file: string) : App option =
        let rec up (d: string) =
            if String.IsNullOrEmpty d then None
            elif File.Exists(Path.Combine(d, "lyn.json")) then Some d
            else up (Path.GetDirectoryName d)
        up (Path.GetDirectoryName file) |> Option.map (fun root ->
            match apps.TryGetValue root with
            | true, a -> a
            | _ ->
                let a = App(root, texts)
                apps[root] <- a
                a)

    let textOf file = match texts.TryGetValue file with true, t -> t | _ -> (if File.Exists file then File.ReadAllText file else "")

    let check (a: App) =
        let found =
            try a.Check()
            with e -> eprintfn "lynfs lsp: %s" e.Message; [ Path.Combine(a.Root, "lyn.json"), (1, 1, e.Message) ]
        let byFile = found |> List.groupBy fst |> dict
        let now = HashSet byFile.Keys
        // An open file always hears how it is; another one when it has a mistake, or had one
        let told = HashSet now
        for f in texts.Keys do if f.StartsWith(a.Root + "/") then told.Add f |> ignore
        told.UnionWith a.Told
        a.Told <- now
        for file in told do
            let src = lazy (Source(file, textOf file))
            let l =
                match byFile.TryGetValue file with
                | true, l ->
                    [ for _, (line, col, message) in l do
                        let text = src.Value.Text
                        let a = min text.Length (src.Value.LineStart line + col - 1)
                        let b = (let mutable b = a in (while b < text.Length && nameChar text[b] do b <- b + 1); if b = a && a < text.Length && text[a] <> '\n' then a + 1 else b)
                        obj' [ "range", span src.Value a b; "severity", num 1; "source", str' "lynfs"; "message", str' message ] ]
                | _ -> []
            write (obj' [ "jsonrpc", str' "2.0"; "method", str' "textDocument/publishDiagnostics"; "params", obj' [ "uri", str' (uriOf file); "diagnostics", arr l ] ])

    let waiting = HashSet<App>()

    let checkNow (a: App) = if waiting.Remove a || a.Last.IsNone then check a

    let handle (m: string) (p: JsonNode) : JsonNode =
        let get (n: JsonNode) (k: string) = match n with :? JsonObject as o -> o[k] | _ -> null
        let text (n: JsonNode) = match n with :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>() | _ -> null
        let whole (n: JsonNode) = match n with :? JsonValue as v when v.GetValueKind() = JsonValueKind.Number -> int (v.GetValue<double>()) | _ -> 0
        let document = get p "textDocument"
        let uri = text (get document "uri")
        let file = if isNull uri then None else fileOf uri
        let asked f : JsonNode =
            match file with
            | Some file when isSource file ->
                match appOf file with
                | Some a ->
                    let t = textOf file
                    let at = get p "position"
                    f a file t (offset t (whole (get at "line")) (whole (get at "character")))
                | None -> null
            | _ -> null
        match m with
        | "initialize" ->
            obj' [ "capabilities",
                   obj' [ "textDocumentSync", obj' [ "openClose", yes true; "change", num 1; "save", yes true ]
                          "hoverProvider", yes true; "definitionProvider", yes true; "documentSymbolProvider", yes true
                          "completionProvider", obj' [ "triggerCharacters", arr [ str' "."; str' "<"; str' " " ] ] ]
                   "serverInfo", obj' [ "name", str' "lynfs"; "version", str' "0.1.0" ] ]
        | "textDocument/didOpen" | "textDocument/didChange" | "textDocument/didSave" | "textDocument/didClose" ->
            match file with
            | Some file when isSource file ->
                uris[file] <- uri
                (match m with
                 | "textDocument/didOpen" -> texts[file] <- (match text (get document "text") with null -> "" | t -> t)
                 | "textDocument/didChange" ->
                     (match get p "contentChanges" with
                      | :? JsonArray as l when l.Count > 0 -> (match text (get l[l.Count - 1] "text") with null -> () | t -> texts[file] <- t)
                      | _ -> ())
                 | "textDocument/didClose" -> texts.Remove file |> ignore
                 | _ -> ())
                (match appOf file with Some a -> waiting.Add a |> ignore | None -> ())
            | _ -> ()
            null
        | "textDocument/hover" ->
            asked (fun a file t pos ->
                checkNow a
                match a.Hover(file, t, pos) with
                | None -> null
                | Some(code, doc) -> obj' [ "contents", obj' [ "kind", str' "markdown"; "value", str' ($"```fsharp\n{code}\n```" + (if doc = "" then "" else "\n\n" + doc)) ] ])
        | "textDocument/definition" ->
            asked (fun a file t pos ->
                checkNow a
                match a.Definition(file, t, pos) with
                | None -> null
                | Some(src, x, y) -> obj' [ "uri", str' (uriOf src.File); "range", span src x y ])
        | "textDocument/documentSymbol" ->
            asked (fun a file t _ ->
                checkNow a
                match a.Outline(file, t) with
                | None -> arr []
                | Some(u, l) -> arr [ for f in l -> obj' [ "name", str' f.Name; "detail", str' (if f.Capital then "component" else ""); "kind", num (if f.Capital then 5 else 12); "range", span u.Src f.At f.End; "selectionRange", span u.Src f.NamePos (f.NamePos + f.Name.Length) ] ])
        | "textDocument/completion" ->
            asked (fun a file t pos ->
                (if a.Last.IsNone then checkNow a)
                arr [ for i, (n, k, d) in List.indexed (a.Complete(file, t, pos)) -> obj' [ "label", str' n; "kind", num k; "detail", str' d; "sortText", str' (i.ToString "0000") ] ])
        | "shutdown" -> stopping <- true; null
        | _ -> raise (KeyNotFoundException m)

    /// Runs until the editor says exit or goes away.
    member _.Run() : int =
        Thread(read, IsBackground = true).Start()
        let mutable code = -1
        while code < 0 do
            let mutable n: JsonNode = null
            // (a check waits until nobody has typed for a moment)
            let some = try queue.TryTake(&n, (if waiting.Count > 0 then 150 else Timeout.Infinite)) with :? InvalidOperationException -> false
            if some then
                let o = n :?> JsonObject
                let id = o["id"]
                let m = match o["method"] with :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>() | _ -> ""
                if m = "exit" then code <- (if stopping then 0 else 1)
                elif m <> "" then
                    let answer (k: string) (v: JsonNode) = if not (isNull id) then write (obj' [ "jsonrpc", str' "2.0"; "id", id.DeepClone(); k, v ])
                    try answer "result" (handle m o["params"])
                    with
                    | :? KeyNotFoundException as e when e.Message = m -> answer "error" (obj' [ "code", num -32601; "message", str' $"lynfs doesn't know {m}" ])
                    | e -> eprintfn "lynfs lsp: %s: %s" m e.Message; answer "error" (obj' [ "code", num -32603; "message", str' e.Message ])
            elif waiting.Count > 0 then
                let l = List.ofSeq waiting
                waiting.Clear()
                for a in l do check a
            elif queue.IsCompleted then code <- 0
        code

let run () : int =
    use input = Console.OpenStandardInput()
    use output = Console.OpenStandardOutput()
    // Nothing else may write into the conversation
    Console.SetOut Console.Error
    Server(input, output).Run()
