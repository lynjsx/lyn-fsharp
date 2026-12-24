namespace Lyn

open System
open System.Collections
open System.Collections.Concurrent
open System.Collections.Generic
open System.Globalization
open System.Reflection
open Microsoft.FSharp.Reflection
open LynServer
open LynServer.Runtime

type Dict = Dictionary<string, obj>

/// F#'s values for the server: records, unions, options, tuples, lists and maps from JSON and back.
module Values =
    let private flags = BindingFlags.Public ||| BindingFlags.NonPublic ||| BindingFlags.Instance

    /// A record or union, read once by reflection.
    type internal Shape =
        | Record of make: (obj[] -> obj) * read: (obj -> obj[]) * fields: PropertyInfo[]
        | Union of tag: (obj -> int) * cases: (string * PropertyInfo[] * (obj -> obj[]) * (obj[] -> obj))[]
        | Tuple of make: (obj[] -> obj) * read: (obj -> obj[]) * items: Type[]
        | Option of item: Type * some: (obj -> obj) * value: (obj -> obj)
        | FList of item: Type * make: (obj list -> obj)
        | FArray of item: Type
        | FSeq of item: Type
        | FMap of key: Type * value: Type
        | FSet of item: Type
        | Other

    let private shapes = System.Runtime.CompilerServices.ConditionalWeakTable<Type, Shape ref>()

    let private generic (t: Type) (d: Type) = t.IsGenericType && t.GetGenericTypeDefinition() = d

    let private listOf (item: Type) (values: obj list) : obj =
        let a = Array.CreateInstance(item, values.Length)
        values |> List.iteri (fun i v -> a.SetValue(v, i))
        let m = typeof<list<int>>.Assembly.GetType("Microsoft.FSharp.Collections.ArrayModule").GetMethod("ToList").MakeGenericMethod item
        m.Invoke(null, [| box a |])

    let private compute (t: Type) : Shape =
        if t = typeof<string> || t.IsPrimitive || t = typeof<decimal> then Other
        elif generic t typedefof<option<_>> then
            let item = t.GetGenericArguments()[0]
            let cases = FSharpType.GetUnionCases t
            let some = FSharpValue.PreComputeUnionConstructor(cases |> Array.find (fun c -> c.Name = "Some"))
            let value = t.GetProperty "Value"
            Option(item, (fun v -> some [| v |]), (fun o -> value.GetValue o))
        elif generic t typedefof<list<_>> then FList(t.GetGenericArguments()[0], listOf (t.GetGenericArguments()[0]))
        elif t.IsArray && t.GetArrayRank() = 1 then FArray(t.GetElementType())
        elif generic t typedefof<seq<_>> then FSeq(t.GetGenericArguments()[0])
        elif generic t typedefof<Map<_, _>> then FMap(t.GetGenericArguments()[0], t.GetGenericArguments()[1])
        elif generic t typedefof<Set<_>> then FSet(t.GetGenericArguments()[0])
        elif FSharpType.IsTuple t then Tuple(FSharpValue.PreComputeTupleConstructor t, FSharpValue.PreComputeTupleReader t, FSharpType.GetTupleElements t)
        elif FSharpType.IsRecord(t, flags) then Record(FSharpValue.PreComputeRecordConstructor(t, flags), FSharpValue.PreComputeRecordReader(t, flags), FSharpType.GetRecordFields(t, flags))
        elif FSharpType.IsUnion(t, flags) then
            Union(FSharpValue.PreComputeUnionTagReader(t, flags),
                  FSharpType.GetUnionCases(t, flags) |> Array.map (fun c -> c.Name, c.GetFields(), FSharpValue.PreComputeUnionReader(c, flags), FSharpValue.PreComputeUnionConstructor(c, flags)))
        else Other

    let internal shapeOf (t: Type) : Shape =
        match shapes.TryGetValue t with
        | true, s -> s.Value
        | _ -> shapes.GetValue(t, fun t -> ref (compute t)).Value

    /// The type's name as the compiler writes it in a list of what the browser reads.
    let internal nameOf (t: Type) =
        let t = if t.IsGenericType then t.GetGenericTypeDefinition() else t
        (if isNull t.FullName then t.Name else t.FullName).Replace('+', '.')

    let private safe = 9007199254740991L

    /// How a value goes to the page. reads: for each of the app's records the fields that the browser's code reads;
    /// null: everything goes.
    let rec wire (reads: Dictionary<string, HashSet<string>>) (v: obj) : obj =
        match v with
        | null -> null
        | :? string | :? bool | :? int -> v
        | :? int64 as n -> if n > safe || n < -safe then box (string n) else v
        | :? float as d -> if Double.IsFinite d then v else box (if Double.IsNaN d then "NaN" elif d > 0.0 then "Infinity" else "-Infinity")
        | :? decimal as d -> box (d.ToString CultureInfo.InvariantCulture)
        | :? char as c -> box (string c)
        | :? LynNode as n -> let d = Dict() in d["$h"] <- n.Html; box d
        | :? LynServer.Compiler.IPlain as p -> wire reads p.Plain
        | :? unit -> null
        | :? IDictionary as d when not (generic (v.GetType()) typedefof<Map<_, _>>) ->
            let o = Dict()
            for e in d do
                let e = unbox<DictionaryEntry> e
                o[Convert.ToString(e.Key, CultureInfo.InvariantCulture)] <- wire reads e.Value
            box o
        | _ ->
            match shapeOf (v.GetType()) with
            | Option(_, _, value) -> wire reads (value v)
            | Record(_, read, fields) ->
                let o = Dict()
                let asked = if isNull reads then null else (match reads.TryGetValue(nameOf (v.GetType())) with | true, s -> s | _ -> HashSet())
                let values = read v
                for i in 0 .. fields.Length - 1 do
                    if isNull asked || asked.Contains "*" || asked.Contains fields[i].Name then o[fields[i].Name] <- wire reads values[i]
                box o
            | Union(tag, cases) ->
                let name, fields, read, _ = cases[tag v]
                if cases |> Array.forall (fun (_, f, _, _) -> f.Length = 0) then box name
                else
                    let o = Dict()
                    o["case"] <- name
                    let values = read v
                    fields |> Array.iteri (fun i f -> o[f.Name] <- wire reads values[i])
                    box o
            | Tuple(_, read, _) -> box (List<obj>(read v |> Array.map (wire reads)))
            | FMap _ ->
                let l = List<obj>()
                for e in (v :?> IEnumerable) do
                    let t = e.GetType()
                    l.Add(List<obj>([ wire reads (t.GetProperty("Key").GetValue e); wire reads (t.GetProperty("Value").GetValue e) ]))
                box l
            | FList _ | FArray _ | FSeq _ | FSet _ -> let l = List<obj>() in (for x in (v :?> IEnumerable) do l.Add(wire reads x)); box l
            | Other ->
                match v with
                | :? IEnumerable as e -> let l = List<obj>() in (for x in e do l.Add(wire reads x)); box l
                | _ when v.GetType().IsEnum -> box (Convert.ToInt32 v)
                | :? DateTime as d -> box (d.ToString("O", CultureInfo.InvariantCulture))
                | :? IFormattable as f -> box (f.ToString(null, CultureInfo.InvariantCulture))
                | _ -> v

    /// What the JSON writer writes: the same, but numbers stay numbers and a Map with texts as its keys is an object.
    let rec json (v: obj) : obj =
        match v with
        | null | :? string | :? decimal | :? float | :? int64 | :? int | :? bool -> v
        | :? LynNode | :? DateTime | :? DateTimeOffset | :? Guid | :? System.Text.Json.JsonElement -> v
        | :? unit -> null
        | :? LynServer.Compiler.IPlain as p -> p.Plain
        | :? IDictionary when not (generic (v.GetType()) typedefof<Map<_, _>>) -> v
        | _ ->
            match shapeOf (v.GetType()) with
            | Option(_, _, value) -> json (value v)
            | Record(_, read, fields) ->
                let o = Dict()
                let values = read v
                fields |> Array.iteri (fun i f -> o[f.Name] <- values[i])
                box o
            | Union(tag, cases) ->
                let name, fields, read, _ = cases[tag v]
                if cases |> Array.forall (fun (_, f, _, _) -> f.Length = 0) then box name
                else
                    let o = Dict()
                    o["case"] <- name
                    let values = read v
                    fields |> Array.iteri (fun i f -> o[f.Name] <- values[i])
                    box o
            | Tuple(_, read, _) -> box (List<obj>(read v))
            | FMap(key, _) ->
                let get (e: obj) = let t = e.GetType() in t.GetProperty("Key").GetValue e, t.GetProperty("Value").GetValue e
                if key = typeof<string> || key = typeof<int> || key = typeof<int64> then
                    let o = Dict()
                    for e in (v :?> IEnumerable) do (let k, x = get e in o[Convert.ToString(k, CultureInfo.InvariantCulture)] <- x)
                    box o
                else
                    let l = List<obj>()
                    for e in (v :?> IEnumerable) do (let k, x = get e in l.Add(List<obj>([ k; x ])))
                    box l
            | FSeq _ | FList _ | FArray _ | FSet _ -> let l = List<obj>() in (for x in (v :?> IEnumerable) do l.Add x); box l
            | Other -> v

    let private bad (name: string) (what: string) : exn = LynErrors.HttpError($"Invalid value for '{name}': expected {what}", 400)
    let private missing (name: string) : exn = LynErrors.HttpError($"'{name}' is missing", 400)

    let private items (raw: obj) (name: string) (what: string) =
        match raw with
        | :? string | :? IDictionary -> raise (bad name what)
        | :? IEnumerable as e -> [ for x in e -> x ]
        | _ -> raise (bad name what)

    /// raw, from JSON, a form or an address, as a value of the type; None for the types that the server knows itself.
    let rec private own (raw: obj) (t: Type) (name: string) : obj voption =
        match shapeOf t with
        | Other -> ValueNone
        | _ when not (isNull raw) && t.IsInstanceOfType raw && not (raw :? string) -> ValueSome raw
        | Option(item, some, _) ->
            match raw with
            | null -> ValueSome null
            // (an empty field of a form, or ?page= in an address)
            | :? string as s when s = "" && item <> typeof<string> -> ValueSome null
            | _ -> ValueSome(some (value raw item name))
        | _ when isNull raw -> raise (missing name)
        | Record(make, _, fields) ->
            match raw with
            | :? IDictionary as d -> ValueSome(make (fields |> Array.map (fun f -> field d f.Name f.PropertyType $"{name}.{f.Name}")))
            | _ -> raise (bad name $"a {t.Name}")
        | Union(_, cases) ->
            let find n = cases |> Array.tryFind (fun (c, _, _, _) -> c = n) |> Option.defaultWith (fun () -> raise (bad name (cases |> Array.map (fun (c, _, _, _) -> c) |> String.concat " or ")))
            match raw with
            | :? string as s ->
                let c, fields, _, make = find s
                if fields.Length > 0 then raise (bad name $"{c} with its fields")
                ValueSome(make [||])
            | :? IDictionary as d when d.Contains "case" ->
                let _, fields, _, make = find (string d["case"])
                ValueSome(make (fields |> Array.map (fun f -> field d f.Name f.PropertyType $"{name}.{f.Name}")))
            | _ -> raise (bad name $"a {t.Name}")
        | Tuple(make, _, types) ->
            let l = items raw name $"a list of {types.Length} values"
            if l.Length <> types.Length then raise (bad name $"a list of {types.Length} values")
            ValueSome(make (l |> List.mapi (fun i v -> value v types[i] $"{name}[{i}]") |> Array.ofList))
        | FList(item, make) -> ValueSome(make (items raw name "a list" |> List.mapi (fun i v -> value v item $"{name}[{i}]")))
        | FArray item | FSeq item ->
            let l = items raw name "a list" |> List.mapi (fun i v -> value v item $"{name}[{i}]")
            let a = Array.CreateInstance(item, l.Length)
            l |> List.iteri (fun i v -> a.SetValue(v, i))
            ValueSome(box a)
        | FSet item ->
            let l = listOf item (items raw name "a list" |> List.mapi (fun i v -> value v item $"{name}[{i}]"))
            ValueSome(Activator.CreateInstance(t, l))
        | FMap(k, v) ->
            let pairs =
                match raw with
                | :? IDictionary as d -> [ for e in d -> (let e = unbox<DictionaryEntry> e in e.Key, e.Value) ]
                | _ -> items raw name "a map" |> List.map (fun p -> match items p name "a map" with [ a; b ] -> a, b | _ -> raise (bad name "a map"))
            let pair = typedefof<_ * _>.MakeGenericType(k, v)
            let l = listOf pair (pairs |> List.map (fun (a, b) -> FSharpValue.MakeTuple([| value a k $"{name}'s key"; value b v $"{name}[{a}]" |], pair)))
            ValueSome(Activator.CreateInstance(t, l))

    and private field (d: IDictionary) (key: string) (t: Type) (name: string) : obj =
        if d.Contains key then value d[key] t name
        elif generic t typedefof<option<_>> then null
        else raise (missing name)

    and private value (raw: obj) (t: Type) (name: string) : obj =
        match own raw t name with
        | ValueSome v -> v
        | ValueNone ->
            if isNull raw && t = typeof<obj> then null
            elif t = typeof<char> then (match raw with :? string as s when s.Length = 1 -> box s[0] | _ -> raise (bad name "one character"))
            elif isNull raw then raise (missing name)
            else ServerRegistry.Coerce(raw, t, name, "text")

    /// A row or an answer as a value of the type.
    let read<'T> (raw: obj) : 'T = unbox<'T> (value raw typeof<'T> typeof<'T>.Name)

    type internal Host() =
        interface LynServer.Compiler.IHostValues with
            member _.Coerce(raw, t, name, result) =
                let under = Nullable.GetUnderlyingType t
                if not (isNull under) || t = typeof<Dict> || t = typeof<List<obj>> || generic t typedefof<List<_>> then false
                elif t = typeof<char> && not (isNull raw) then result <- value raw t name; true
                elif isNull raw && not (generic t typedefof<option<_>>) then false
                else
                    match own raw t name with
                    | ValueSome v -> result <- v; true
                    | ValueNone -> false
            member _.ToJson v = json v
            member _.ToBrowser v = wire null v
            member _.TakesWhole t = FSharpType.IsRecord(t, true)
