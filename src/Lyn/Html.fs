namespace Lyn

open System
open System.Collections
open System.Collections.Generic
open System.Text
open LynServer
open LynServer.Json
open LynServer.Runtime

/// The markup that a component returns.
type LynNode = LynServer.Runtime.LynNode

[<AutoOpen>]
module internal OnlyInBrowser =
    let browser () : 'a = raise (InvalidOperationException "This runs in the browser only: it belongs in a handler")

/// A file that somebody chose, in a handler: `e.target.file`.
type LynFile internal () =
    member _.name: string = browser ()
    member _.size: int64 = browser ()
    member _.kind: string = browser ()

/// An element of the page, in a handler.
type LynElement internal () =
    member _.value: string = browser ()
    member _.``checked``: bool = browser ()
    member _.name: string = browser ()
    member _.id: string = browser ()
    member _.scrollTop: int = browser ()
    /// The chosen file of an <input type="file">.
    member _.file: LynFile option = browser ()
    member _.files: LynFile list = browser ()
    /// The value of data-NAME.
    member _.data(name: string) : string option = browser ()
    member _.focus() : unit = browser ()
    member _.reset() : unit = browser ()

/// What happened, in a handler: `onInput={fun e -> name <- e.target.value}`.
type LynEvent internal () =
    member _.target: LynElement = browser ()
    member _.currentTarget: LynElement = browser ()
    /// The same as target.value.
    member _.value: string = browser ()
    /// The same as target.checked.
    member _.``checked``: bool = browser ()
    member _.kind: string = browser ()
    member _.key: string = browser ()
    member _.code: string = browser ()
    member _.ctrlKey: bool = browser ()
    member _.shiftKey: bool = browser ()
    member _.altKey: bool = browser ()
    member _.metaKey: bool = browser ()
    member _.clientX: int = browser ()
    member _.clientY: int = browser ()
    member _.preventDefault() : unit = browser ()
    member _.stopPropagation() : unit = browser ()
    /// The fields of the form that the event is about, by name.
    member _.form() : Map<string, string> = browser ()
    /// What is dragged: a text of the app's own.
    member _.setDragData(text: string) : unit = browser ()
    member _.dragData() : string = browser ()

/// The server's writers of text and attributes, which every Lyn shares.
[<AbstractClass>]
type internal Base() =
    inherit LynBase()
    static member Esc(v: string) = LynBase._esc (box v)
    static member Child(v: obj) = LynBase._renderChild (Base.Plain v)
    static member Attr(name: string, v: obj) = LynBase._renderAttr (name, Base.Plain v)
    static member Area(v: obj) = LynBase._areaText (Base.Plain v)
    static member Options(v: obj, html: string) = LynBase._options (Base.Plain v, html)
    static member Context<'T>(key: string, value: 'T) : 'T = LynBase._contextGet<'T> (key, value)
    static member Live(channel: string, rpc: string, args: List<obj>) = LynBase._liveSpec (channel, rpc, args)

    /// F#'s own kinds of value as the ones that the writers know.
    static member Plain(v: obj) : obj =
        match v with
        | null | :? string | :? LynNode -> v
        | :? float as d -> box (d.ToString(Globalization.CultureInfo.InvariantCulture))
        | _ when v.GetType().IsPrimitive -> v
        | :? unit -> null
        | :? decimal -> v
        | _ ->
            match Values.shapeOf (v.GetType()) with
            | Values.Option(_, _, value) -> Base.Plain(value v)
            | Values.Union _ -> box (string v)
            | Values.FMap _ ->
                let d = Dict()
                for e in (v :?> IEnumerable) do
                    let t = e.GetType()
                    d[string (t.GetProperty("Key").GetValue e)] <- Base.Plain(t.GetProperty("Value").GetValue e)
                box d
            | Values.FList _ | Values.FArray _ | Values.FSeq _ | Values.FSet _ -> box (List<obj>(seq { for x in (v :?> IEnumerable) -> Base.Plain x }))
            | _ -> v

type internal Field =
    | NoField
    | Value of obj
    | Inner of string

/// How deep this thread is in markup that the browser draws again: no marks of the server's own in there.
type internal Drawn() =
    [<ThreadStatic; DefaultValue>]
    static val mutable private depth: int
    static member Depth with get () = Drawn.depth and set v = Drawn.depth <- v

/// Writes markup on the server. The compiler writes the calls.
type LynHtml internal () =
    let sb = StringBuilder()
    let mutable depth = 0
    let mutable roots = 0
    let mutable other = false
    let tags = Stack<string>()
    let fields = Stack<Field>()
    let starts = Stack<int>()
    let plain = Drawn.Depth > 0
    static let voids = HashSet<string>([ "area"; "base"; "br"; "col"; "embed"; "hr"; "img"; "input"; "link"; "meta"; "param"; "source"; "track"; "wbr" ])

    /// A browser leaves out the line break that a textarea begins with, so one that is the text's own comes twice.
    let area (html: string) =
        if html <> "" && tags.Count > 0 && tags.Peek() = "textarea" && sb[sb.Length - 1] = '>' && html[0] = '\n' then sb.Append '\n' |> ignore

    let filled () =
        fields.Count > 0 && (match fields.Peek() with Inner _ -> true | Value _ -> tags.Peek() = "textarea" | NoField -> false)

    member _.Tag(name: string) =
        if depth = 0 then roots <- roots + 1
        depth <- depth + 1
        tags.Push(name.ToLowerInvariant()); fields.Push NoField; starts.Push 0
        sb.Append('<').Append(name) |> ignore

    member _.Mark(el: int) = if not plain then sb.Append(" data-pe-e=\"").Append(el).Append('"') |> ignore

    member _.Attr(name: string, value: 'T) =
        if name = "value" && (tags.Peek() = "textarea" || tags.Peek() = "select") then
            fields.Pop() |> ignore
            fields.Push(Value(match box value with null -> box "" | v -> v))
        else sb.Append(Base.Attr(name, box value)) |> ignore


    /// HTML that is trusted: what rawHtml made. Text that somebody wrote is never HTML by itself.
    member _.Html(value: LynNode) =
        sb.Append(" data-pe-html=\"\"") |> ignore
        fields.Pop() |> ignore
        fields.Push(Inner(if isNull value then "" else value.Html))

    member _.Open() =
        sb.Append '>' |> ignore
        match fields.Peek() with
        | NoField -> ()
        | Inner html -> sb.Append html |> ignore
        | Value v ->
            if tags.Peek() = "textarea" then sb.Append(Base.Area v) |> ignore
            else
                starts.Pop() |> ignore
                starts.Push sb.Length

    member _.End() =
        let tag, field, from = tags.Pop(), fields.Pop(), starts.Pop()
        match field with
        | Value v when tag = "select" ->
            let options = sb.ToString(from, sb.Length - from)
            sb.Length <- from
            sb.Append(Base.Options(v, options)) |> ignore
        | _ -> ()
        depth <- depth - 1
        if not (voids.Contains tag) then sb.Append("</").Append(tag).Append('>') |> ignore

    member _.Txt(text: string) =
        if depth = 0 then other <- true
        if not (filled ()) then
            let html = Base.Esc text
            area html
            sb.Append html |> ignore

    /// Text as it is: what is written in <script> and <style>.
    member _.Source(text: string) = sb.Append text |> ignore

    member _.Put(value: 'T) =
        if depth = 0 then other <- true
        if not (filled ()) then
            let html = Base.Child(box value)
            area html
            sb.Append html |> ignore

    /// A text that follows state.
    member h.Text(slot: int, value: 'T) =
        if plain then h.Put value
        else
            if depth = 0 then other <- true
            sb.Append("<!--pe:t:").Append(slot).Append("-->").Append(Base.Child(box value)).Append("<!--/pe:t:").Append(slot).Append("-->") |> ignore

    /// Markup that follows state: what is written between From and To is drawn by the browser from then on.
    member _.From(slot: int) =
        if not plain then
            if depth = 0 then other <- true
            sb.Append("<!--pe:b:").Append(slot).Append("-->") |> ignore
        Drawn.Depth <- Drawn.Depth + 1

    member _.To(slot: int) =
        Drawn.Depth <- Drawn.Depth - 1
        if not plain then sb.Append("<!--/pe:b:").Append(slot).Append("-->") |> ignore

    /// For permission="...": whether the visitor has it.
    member _.Allowed(permission: string) = permission.Split('|') |> Array.exists (fun p -> Permissions.Allowed(p.Trim()))

    member _.Comp(name: string, render: unit -> LynNode) =
        let level = Drawn.Depth
        let node = try LynProject.Guarded(name, Func<_>(render)) finally Drawn.Depth <- level
        if depth = 0 then
            if not (isNull node) && node.Root then roots <- roots + 1 else other <- true
        if not (filled ()) then sb.Append(if isNull node then "" else node.Html) |> ignore

    member internal _.Node() = LynNode(sb.ToString(), Root = (roots = 1 && not other))

/// One component while the server draws it. The compiler writes the calls.
type LynScope(name: string) =
    let state = Dict()
    let props = Dict()
    let mutable live: Dict = null
    let inside = Drawn.Depth > 0

    let marked (html: string) (marks: string) =
        let mutable i = 1
        while i < html.Length && html[i] <> ' ' && html[i] <> '>' && html[i] <> '/' do i <- i + 1
        html[.. i - 1] + marks + html[i..]

    member _.State(name: string, value: 'T) = state[name] <- box value

    member _.Call(name: string) =
        for k, v in [ "data", null; "status", box "idle"; "loading", box false; "error", null; "errorData", null; "code", box 0; "progress", box 0 ] do state[$"{name}.{k}"] <- v

    member _.Live(name: string, channel: string, rpc: string, [<ParamArray>] args: obj[]) =
        if isNull live then live <- Dict()
        live[name] <- Base.Live(channel, rpc, List<obj>(args |> Array.map (Values.wire null)))

    /// Something of the server's that the browser part reads.
    member _.Cap(key: string, value: 'T) = props[key] <- box value

    /// Works out such values. What the server can't work out here, its own markup didn't need either.
    member _.Try(key: string, work: unit -> unit) =
        try work ()
        with :? LynErrors.HttpError | :? LynErrors.ValidationError -> reraise () | e -> LynScope.Failed(name, key, e)

    static member internal Failed(name: string, key: string, e: exn) =
        if not (LynConfig.IsProductionEnv()) then eprintfn "[lyn] <%s>: the value %s for the browser can't be computed: %s" name key e.Message

    /// From here on the browser draws the component by itself: what it returns depends on its state.
    member _.Whole(slot: int, render: unit -> LynNode) : LynNode =
        Drawn.Depth <- Drawn.Depth + 1
        let node = try render () finally Drawn.Depth <- Drawn.Depth - 1
        if inside then node else LynNode($"<!--pe:b:{slot}-->" + (if isNull node then "" else node.Html) + $"<!--/pe:b:{slot}-->")

    /// Ends an interactive component: its root gets the marks, its state and what the browser reads go into the page.
    member _.Done(modules: string, reads: string, asks: bool, node: LynNode) : LynNode =
        let html = if isNull node then "" else node.Html
        let root = not (isNull node) && node.Root
        let shapes =
            if reads = "*" then null
            else
                let d = Dictionary<string, HashSet<string>>()
                for part in reads.Split(';', StringSplitOptions.RemoveEmptyEntries) do
                    let i = part.LastIndexOf ':'
                    d[part[.. i - 1]] <- HashSet(part[i + 1 ..].Split ',')
                d
        let wired (d: Dict) (s: Dictionary<string, HashSet<string>>) = let o = Dict() in (for kv in d do o[kv.Key] <- Values.wire s kv.Value); o
        if inside then
            // In markup that the browser draws again: it takes over the state from here
            if state.Count = 0 then node
            else
                let mark = " data-pe-s=\"" + Base.Esc(LynJson.Stringify(wired state null)) + "\""
                LynNode((if root then marked html mark else $"<div{mark} style=\"display:contents\">{html}</div>"), Root = true)
        else
            let ctx = ComponentContext.Current
            let id = if isNull ctx then "i1" else ctx.NextIslandId()
            let marks = $" data-pe-id=\"{id}\" data-pe-comp=\"{name}\""
            let out = if root then marked html marks else $"<div{marks} style=\"display:contents\">{html}</div>"
            if not (isNull ctx) then
                ctx.RegisterIsland(id, name, wired state shapes, wired props shapes, (if isNull live then Dict() else live), modules.Split(',', StringSplitOptions.RemoveEmptyEntries), asks) |> ignore
                let isl = ctx.Islands[ctx.Islands.Count - 1]
                LynNode(LynScope.WithState(out, isl), Root = true)
            else LynNode(out, Root = true)

    static member private WithState(html: string, island: ComponentContext.IslandRecord) = html + ComponentContext.RenderIslandStateScript island

/// What the compiler checks markup with: the same names as LynHtml's, each with the number of its place in the file.
type LynProbe internal () =
    member _.Tag(_id: int, _name: string) = ()
    member _.Attr(_id: int, _name: string, _value: 'T) = ()
    member _.Html(_id: int, _value: LynNode) = ()
    member _.Key(_id: int, _value: 'T) = ()
    member _.On(_id: int, _event: string, _handler: LynEvent -> unit) = ()
    member _.Does(_id: int, _event: string, _handler: 'F) = ()
    member _.Open() = ()
    member _.End() = ()
    member _.Txt(_text: string) = ()
    member _.Source(_text: string) = ()
    member _.Put(_id: int, _value: 'T) = ()
    member _.Allowed(_id: int, _permission: string) = false
    member _.Comp(_id: int, _name: string, _render: unit -> LynNode) = ()
    member _.Keyed(_id: int, _name: string, _key: 'K, _render: unit -> LynNode) = ()

[<AbstractClass; Sealed>]
type LynMarkup private () =
    /// Markup: what the function writes.
    static member node(write: LynHtml -> unit) : LynNode =
        let h = LynHtml()
        write h
        h.Node()
    static member probe(_write: LynProbe -> unit) : LynNode = LynNode ""
    static member may(permission: string) = permission.Split('|') |> Array.exists (fun p -> Permissions.Allowed(p.Trim()))
    static member empty : LynNode = LynNode ""
    /// A value for a parameter that may be left out.
    static member opt(value: 'T option) : 'T option = value

// (as an extension: F# takes it only where the other one doesn't fit, so that an option is never put into another one)
[<AutoOpen>]
module LynOptional =
    type LynMarkup with
        static member opt(value: 'T) : 'T option = Some value
