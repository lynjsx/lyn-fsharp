/// Reads a source file: F# with markup in it. What isn't markup stays as it is, for F#'s own compiler.
module Lynfs.Scan

open System
open System.Collections.Generic
open System.Net
open LynServer

/// A source file, and where its lines begin.
type Source(file: string, text: string) =
    let starts =
        let l = List<int>([ 0 ])
        text |> String.iteri (fun i c -> if c = '\n' then l.Add(i + 1))
        l
    member _.File = file
    member _.Text = text
    member _.Line(pos: int) = (let i = starts.BinarySearch(max 0 pos) in if i >= 0 then i + 1 else ~~~i)
    member s.Column(pos: int) = max 0 pos - starts[s.Line pos - 1] + 1
    member _.LineStart(line: int) = starts[min (max line 1) starts.Count - 1]
    member s.Error(pos: int, message: string) : exn = LynErrors.CompileError(message, file, s.Line pos, s.Column pos)

let fail (s: Source) pos message : 'a = raise (s.Error(pos, message))

type Piece =
    | Code of from: int * upto: int
    | Markup of Node

and Node =
    { Id: int
      At: int
      End: int
      Line: int
      /// "" for <>...</>
      Tag: string
      Attrs: Attr list
      Kids: Kid list }
    member n.IsComponent = n.Tag <> "" && Char.IsUpper n.Tag[n.Tag.LastIndexOf '.' + 1]

and Attr = { Name: string; Pos: int; Value: Value }

and Value =
    | Alone
    | Words of string
    | Expr of Hole

/// F# in braces.
and Hole = { Key: int; From: int; To: int; Pieces: Piece list; Wrap: bool }

and Kid =
    | Txt of string
    /// Text that stays as it is: what is in <script> and <style>.
    | Bare of string
    | Hole of Hole
    | Child of Node

type Kind =
    | Nothing
    | Operand
    | Word // a keyword
    | Sign

/// A name, keyword or sign in the code outside of markup, text and comments.
[<Struct>]
type Token = { Kind: Kind; Start: int; Stop: int }

let voids = set [ "area"; "base"; "br"; "col"; "embed"; "hr"; "img"; "input"; "link"; "meta"; "param"; "source"; "track"; "wbr" ]

let keywords =
    set [ "abstract"; "and"; "as"; "assert"; "begin"; "class"; "default"; "delegate"; "do"; "done"; "downcast"; "downto"; "elif"; "else"; "end"; "exception"; "extern"; "finally"; "for"; "fun"; "function"; "if"; "in"
          "inherit"; "inline"; "interface"; "internal"; "lazy"; "let"; "match"; "member"; "module"; "mutable"; "namespace"; "new"; "of"; "open"; "or"; "override"; "private"; "public"; "rec"; "return"; "select"; "static"; "struct"
          "then"; "to"; "try"; "type"; "upcast"; "use"; "val"; "void"; "when"; "while"; "with"; "yield"; "const"; "fixed" ]

let isName (c: char) = Char.IsLetterOrDigit c || c = '_' || c = '\''

type Reader(src: Source) =
    let s = src.Text
    let mutable count = 0
    let tokens = List<Token>()
    let next () = count <- count + 1; count
    let at i = if i < s.Length then s[i] else '\000'
    let starts (x: string) i = String.CompareOrdinal(s, i, x, 0, x.Length) = 0

    /// Behind the comment that begins at i.
    let rec comment i =
        let mutable j = i + 2
        while j < s.Length && not (starts "*)" j) do
            if starts "(*" j && at (j + 2) <> ')' then j <- comment j
            else j <- j + 1
        if j >= s.Length then fail src i "This comment is never closed: *) is missing"
        j + 2

    /// Behind the text that begins at i ("..., $"..., @"..., """...).
    let text i =
        let mutable q = i
        while at q <> '"' do q <- q + 1
        let marks = s.Substring(i, q - i)
        if starts "\"\"\"" q then
            let e = s.IndexOf("\"\"\"", q + 3)
            if e < 0 then fail src i "This text is never closed: \"\"\" is missing"
            let mutable e = e + 3
            while at e = '"' do e <- e + 1
            e
        else
            let mutable j = q + 1
            let mutable go = true
            while go do
                if j >= s.Length then fail src i "This text is never closed: \" is missing"
                elif marks.Contains '@' && starts "\"\"" j then j <- j + 2
                elif s[j] = '"' then go <- false
                elif s[j] = '\\' && not (marks.Contains '@') then j <- j + 2
                else j <- j + 1
            j + 1

    let space i = let mutable j = i in (while j < s.Length && Char.IsWhiteSpace s[j] do j <- j + 1); j

    let rec gap i =
        let j = space i
        if starts "//" j then (let e = s.IndexOf('\n', j) in if e < 0 then s.Length else gap e)
        elif starts "(*" j then gap (comment j)
        else j

    let name i =
        let mutable j = i
        while j < s.Length && (Char.IsLetterOrDigit s[j] || s[j] = '_' || s[j] = '-' || s[j] = ':' || s[j] = '.' || s[j] = '@') do j <- j + 1
        j

    /// A < behind a value on the same line: only something that can't be a comparison is markup.
    let looks i =
        let e = name (i + 1)
        at e = '>' || starts "/>" e || (at e = ' ' && (let n = space e in let m = name n in starts "/>" n || (m > n && at m = '=' && (at (m + 1) = '"' || at (m + 1) = '{'))))

    member _.Tokens = tokens

    /// Reads code up to the bracket that closes it, or to the end of the file.
    member r.Code(from: int, close: char) : Piece list * int * bool =
        let pieces = List<Piece>()
        let open' = Stack<struct (char * int)>()
        let mutable start = from
        let mutable i = from
        let mutable last = { Kind = Nothing; Start = from; Stop = from }
        let mutable ifs = 0
        let mutable elses = 0
        let mutable first = ""
        let mutable margin = -1
        let push kind a b =
            last <- { Kind = kind; Start = a; Stop = b }
            tokens.Add last
        let mutable go = true
        while go do
            let c = at i
            if i >= s.Length then
                if close <> '\000' then fail src (from - 1) "This { is never closed: } is missing"
                go <- false
            elif Char.IsWhiteSpace c then i <- i + 1
            elif starts "//" i then (let e = s.IndexOf('\n', i) in i <- if e < 0 then s.Length else e)
            elif starts "(*" i && at (i + 2) <> ')' then i <- comment i
            elif c = '"' || ((c = '$' || c = '@') && (let mutable j = i in (while at j = '$' || at j = '@' do j <- j + 1); at j = '"')) then
                let e = text i
                push Operand i e
                i <- e
            elif starts "``" i then
                let e = s.IndexOf("``", i + 2)
                if e < 0 then fail src i "This name is never closed: `` is missing"
                push Operand i (e + 2)
                i <- e + 2
            elif c = '\'' then
                // 'x', '\n' or a type's name 'a
                let e = if at (i + 1) = '\\' then s.IndexOf('\'', i + 3) else i + 2
                if e > 0 && at e = '\'' && e - i < 12 then (push Operand i (e + 1); i <- e + 1)
                else
                    let mutable j = i + 1
                    while isName (at j) do j <- j + 1
                    push Operand i j
                    i <- max j (i + 1)
            elif Char.IsLetter c || c = '_' then
                let mutable j = i
                while isName (at j) do j <- j + 1
                if at j = '!' && (let w = s.Substring(i, j - i) in w = "let" || w = "do" || w = "return" || w = "yield" || w = "use" || w = "match" || w = "while" || w = "and") then j <- j + 1
                let w = s.Substring(i, j - i)
                if open'.Count = 0 then
                    // `let x = ...` and then `for` or `if` below it: the last line that begins where the first one did decides
                    if first = "" then (first <- w; margin <- src.Column i)
                    elif src.Column i = margin && w <> "elif" && w <> "else" && w <> "then" && s.Substring(s.LastIndexOf('\n', i) + 1, i - s.LastIndexOf('\n', i) - 1).Trim() = "" then
                        first <- w
                        ifs <- 0
                        elses <- 0
                    if w = "if" then ifs <- ifs + 1
                    elif w = "else" then elses <- elses + 1
                push (if keywords.Contains(w.TrimEnd '!') then Word else Operand) i j
                i <- j
            elif Char.IsDigit c then
                let mutable j = i
                while Char.IsLetterOrDigit(at j) || at j = '_' || (at j = '.' && Char.IsDigit(at (j + 1))) do j <- j + 1
                if at j = '.' && at (j + 1) <> '.' then j <- j + 1
                push Operand i j
                i <- j
            elif c = '(' || c = '[' || c = '{' then
                if first = "" then first <- string c
                open'.Push(struct ((if c = '(' then ')' elif c = '[' then ']' else '}'), i))
                push Sign i (i + 1)
                i <- i + 1
            elif c = ')' || c = ']' || c = '}' then
                if open'.Count = 0 then
                    if c = close then go <- false
                    else fail src i $"This {c} closes nothing"
                else
                    let struct (want, opened) = open'.Pop()
                    if want <> c then fail src i $"{want} was expected here, for the bracket in line {src.Line opened}"
                    push Operand i (i + 1)
                    i <- i + 1
            elif c = '<' && r.IsMarkup(i, last) then
                if i > start then pieces.Add(Code(start, i))
                let node = r.Element i
                pieces.Add(Markup node)
                push Operand i node.End
                i <- node.End
                start <- i
            else
                let mutable j = i
                while j < s.Length && "!%&*+-./<=>?@^|~:$,;#".Contains s[j] && not (j > i && (s[j] = '<' && Char.IsLetter(at (j + 1)))) && not (starts "//" j && j > i) do j <- j + 1
                push (if j = i + 1 && (c = '<' || c = '>') && last.Stop = i && last.Kind = Operand then Operand else Sign) i (max j (i + 1))
                i <- max j (i + 1)
        if i > start then pieces.Add(Code(start, i))
        List.ofSeq pieces, i, (first = "for" || (first = "if" && ifs > elses))

    /// Whether the < at i begins an element: it does where F# expects a value.
    member _.IsMarkup(i: int, last: Token) =
        let n = at (i + 1)
        if not (Char.IsLetter n || n = '_' || n = '>') then false
        elif i > 0 && s[i - 1] = '[' then
            // [<Page "/">] is an attribute, [<li>...</li>] a list
            let e = name (i + 1)
            Char.IsLower n && not (s[i + 1 .. e - 1].EndsWith ':')
        else
            match last.Kind with
            | Operand -> if s.IndexOf('\n', last.Stop, i - last.Stop) >= 0 then looks i || at (name (i + 1)) = '\n' || at (name (i + 1)) = '\r' || at (name (i + 1)) = ' ' else last.Stop < i && n <> '>' && looks i
            | _ -> true

    member r.Element(at0: int) : Node =
        let id = next ()
        let line = src.Line at0
        if at (at0 + 1) = '>' then
            let kids, e = r.Kids("", at0, at0 + 2)
            { Id = id; At = at0; End = e; Line = line; Tag = ""; Attrs = []; Kids = kids }
        else
            let tagEnd = name (at0 + 1)
            let tag = s.Substring(at0 + 1, tagEnd - at0 - 1)
            let attrs = List<Attr>()
            let seen = HashSet<string>()
            let mutable i = gap tagEnd
            while i < s.Length && s[i] <> '>' && not (starts "/>" i) do
                if s[i] = '{' then fail src i $"Attributes are written one by one in Lyn: <{tag} title={{x}}>, not {{...x}}"
                let e = name i
                if e = i then fail src i $"An attribute or > was expected in <{tag}>, not {s[i]}"
                let given = s.Substring(i, e - i)
                if not (seen.Add(given.ToLowerInvariant())) then fail src i $"<{tag}> has the attribute {given} twice"
                let eq = gap e
                let value, after =
                    if at eq <> '=' then Alone, e
                    else
                        let v = gap (eq + 1)
                        match at v with
                        | '"' | '\'' ->
                            let e = s.IndexOf(s[v], v + 1)
                            if e < 0 then fail src v $"The text of {given} has no closing {s[v]}"
                            let words = s.Substring(v + 1, e - v - 1)
                            let brace = words.IndexOf '{'
                            if brace >= 0 && words.IndexOf('}', brace) > 0 && not (given = "style" || given.StartsWith "data-") then
                                fail src (v + 1 + brace) $"In quotes braces are only text. Write {given}={{$\"...\"}} for a text with values in it"
                            Words(WebUtility.HtmlDecode words), e + 1
                        | '{' ->
                            let h, e = r.Hole v
                            Expr h, e
                        | _ -> fail src v $"The value of {given} is text in quotes or F# in braces: {given}=\"...\" or {given}={{...}}"
                attrs.Add { Name = given; Pos = i; Value = value }
                i <- gap after
            if i >= s.Length then fail src at0 $"<{tag}> has no end: > is missing"
            let attrs = List.ofSeq attrs
            let make kids e = { Id = id; At = at0; End = e; Line = line; Tag = tag; Attrs = attrs; Kids = kids }
            let low = tag.ToLowerInvariant()
            if starts "/>" i then make [] (i + 2)
            elif voids.Contains low then
                if starts $"</{tag}>" (i + 1) then fail src (i + 1) $"<{tag}> has no content and no </{tag}>"
                make [] (i + 1)
            elif low = "script" || low = "style" then
                let e = s.IndexOf($"</{tag}>", i + 1, StringComparison.OrdinalIgnoreCase)
                if e < 0 then fail src at0 $"<{tag}> is never closed: </{tag}> is missing"
                let inner = s.Substring(i + 1, e - i - 1)
                if low = "style" && inner.Trim().StartsWith '{' && inner.Trim().EndsWith '}' then
                    let kids, e = r.Kids(tag, at0, i + 1)
                    make kids e
                else make [ Bare inner ] (e + tag.Length + 3)
            else
                let kids, e = r.Kids(tag, at0, i + 1)
                make kids e

    /// {...}, which begins at i.
    member r.Hole(i: int) : Hole * int =
        let key = next ()
        let pieces, e, wrap = r.Code(i + 1, '}')
        { Key = key; From = i + 1; To = e; Pieces = pieces; Wrap = wrap }, e + 1

    member r.Kids(tag: string, at0: int, from: int) : Kid list * int =
        let kids = List<Kid>()
        let mutable i = from
        let mutable start = from
        let mutable result = -1
        let text upto =
            // As JSX reads it: line breaks with the space around them go, a space between words on one line stays
            let raw = s.Substring(start, upto - start)
            let lines = raw.Split '\n'
            let kept =
                lines
                |> Array.mapi (fun k l ->
                    let l = l.Replace('\t', ' ').Replace("\r", "")
                    let l = if k > 0 then l.TrimStart ' ' else l
                    if k < lines.Length - 1 then l.TrimEnd ' ' else l)
                |> Array.filter (fun l -> l <> "")
            let t = WebUtility.HtmlDecode(String.Join(" ", kept))
            if t <> "" then kids.Add(Txt t)
        while result < 0 do
            if i >= s.Length then
                fail src at0 (if tag = "" then "<> is never closed: </> is missing" else $"<{tag}> is never closed: </{tag}> is missing")
            elif s[i] = '{' then
                text i
                let e = gap (i + 1)
                if at e = '}' then i <- e + 1
                else
                    let h, e = r.Hole i
                    kids.Add(Hole h)
                    i <- e
                start <- i
            elif s[i] = '}' then fail src i "A single } in markup: write {\"}\"} to show one"
            elif s[i] = '<' then
                text i
                if starts "<!--" i then
                    let e = s.IndexOf("-->", i)
                    if e < 0 then fail src i "This comment is never closed: --> is missing"
                    i <- e + 3
                elif at (i + 1) = '/' then
                    let e = name (i + 2)
                    let closed = s.Substring(i + 2, e - i - 2)
                    let g = space e
                    if closed <> tag then
                        let was = if tag = "" then "<>" else $"<{tag}>"
                        fail src i $"</{closed}> closes {was} from line {src.Line at0}: </{tag}> was expected"
                    if at g <> '>' then fail src i $"</{tag} has no end: > is missing"
                    result <- g + 1
                elif Char.IsLetter(at (i + 1)) || at (i + 1) = '>' || at (i + 1) = '_' then
                    let n = r.Element i
                    kids.Add(Child n)
                    i <- n.End
                else fail src i "A single < in markup: write {\"<\"} to show one"
                start <- i
            else i <- i + 1
        List.ofSeq kids, result

/// The pieces of a file, and the tokens of its code.
let read (src: Source) : Piece list * List<Token> =
    let r = Reader src
    let pieces, _, _ = r.Code(0, '\000')
    r.Tokens.Sort(fun a b -> compare a.Start b.Start)
    pieces, r.Tokens

let rec private kidMarkups k = match k with Hole h -> markups h.Pieces | Child n -> nodes n | _ -> Seq.empty
/// All elements in some pieces, from outside to inside.
and nodes (n: Node) : Node seq =
    seq {
        yield n
        for a in n.Attrs do match a.Value with Expr h -> yield! markups h.Pieces | _ -> ()
        for k in n.Kids do yield! kidMarkups k
    }
and markups (pieces: Piece list) : Node seq = pieces |> Seq.collect (function Markup n -> nodes n | Code _ -> Seq.empty)

/// The part of some pieces between two places.
let rec cut (pieces: Piece list) (a: int) (b: int) : Piece list =
    let inside = pieces |> List.tryPick (function Markup n when n.At <= a && b <= n.End && not (n.At = a && n.End = b) -> Some n | _ -> None)
    match inside with
    | Some n ->
        // In a hole of that element, or of one in it
        let holes = nodes n |> Seq.collect (fun m -> Seq.append (m.Attrs |> Seq.choose (fun x -> match x.Value with Expr h -> Some h | _ -> None)) (m.Kids |> Seq.choose (function Hole h -> Some h | _ -> None)))
        match holes |> Seq.filter (fun h -> h.From <= a && b <= h.To) |> Seq.sortBy (fun h -> h.To - h.From) |> Seq.tryHead with
        | Some h -> cut h.Pieces a b
        | None ->
            match nodes n |> Seq.tryFind (fun m -> m.At = a && m.End = b) with
            | Some m -> [ Markup m ]
            | None -> []
    | None ->
        pieces |> List.choose (function
            | Code(x, y) -> if max x a < min y b then Some(Code(max x a, min y b)) else None
            | Markup n -> if n.At >= a && n.End <= b then Some(Markup n) else None)
