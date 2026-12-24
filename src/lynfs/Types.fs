/// F#'s types as the browser part sees them.
module Lynfs.Types

open System
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text

/// Something that the browser can't do, and where it is.
exception Unsupported of range * string

let commas (l: string seq) = String.Join(", ", l)

let no (at: range) message : 'a = raise (Unsupported(at, message))

let rec strip (t: FSharpType) = if t.IsAbbreviation then strip t.AbbreviatedType else t

let rec entityName (e: FSharpEntity) : string =
    match e.DeclaringEntity with
    | Some d when d.IsNamespace |> not -> entityName d + "." + e.CompiledName
    | _ -> (match e.Namespace with Some n -> n + "." | None -> "") + e.CompiledName

let define (t: FSharpType) = let t = strip t in if t.HasTypeDefinition then Some t.TypeDefinition else None
let nameOf (t: FSharpType) = match define t with Some d -> entityName d | None -> ""
let args (t: FSharpType) = List.ofSeq (strip t).GenericArguments

/// S text, C char, I int, J int64, D float, M decimal, B bool, U unit, H markup, O option, L list, Q array, Y seq, Z set,
/// P map, R record, E a union whose cases have no fields, V any other union, T tuple, F function, X exception,
/// K a call(), W what a handler gets, A an anonymous record, G not known, ? anything else.
let rec kind (t: FSharpType) : char =
    let t = strip t
    if t.IsGenericParameter then 'G'
    elif t.IsFunctionType then 'F'
    elif t.IsTupleType then 'T'
    elif t.IsAnonRecordType then 'A'
    elif not t.HasTypeDefinition then '?'
    else
        let d = t.TypeDefinition
        if d.IsArrayType then 'Q'
        else
            match entityName d with
            | "System.String" -> 'S'
            | "System.Char" -> 'C'
            | "System.Int32" -> 'I'
            | "System.Int64" -> 'J'
            | "System.Double" -> 'D'
            | "System.Decimal" -> 'M'
            | "System.Boolean" -> 'B'
            | "System.Void" | "Microsoft.FSharp.Core.Unit" -> 'U'
            | "LynServer.Runtime.LynNode" -> 'H'
            | "Microsoft.FSharp.Core.FSharpOption`1" -> 'O'
            | "Microsoft.FSharp.Collections.FSharpList`1" -> 'L'
            | "Microsoft.FSharp.Collections.FSharpMap`2" -> 'P'
            | "Microsoft.FSharp.Collections.FSharpSet`1" -> 'Z'
            | "System.Collections.Generic.IEnumerable`1" -> 'Y'
            | "System.Exception" -> 'X'
            | "Lyn.LynCall`1" -> 'K'
            | "Lyn.LynEvent" | "Lyn.LynElement" | "Lyn.LynFile" -> 'W'
            | _ ->
                if d.IsFSharpRecord then 'R'
                elif d.IsFSharpUnion then (if d.UnionCases |> Seq.forall (fun c -> c.Fields.Count = 0) then 'E' else 'V')
                else '?'

let show (t: FSharpType) = Front.words (t.Format FSharpDisplayContext.Empty) |> fun s -> s.Replace("Microsoft.FSharp.Core.", "").Replace("Microsoft.FSharp.Collections.", "")

let isTask (t: FSharpType) = (nameOf t).StartsWith "System.Threading.Tasks.Task"

/// Whether there is markup in a value of this type.
let rec hasMarkup (t: FSharpType) = match kind t with 'H' -> true | 'O' | 'L' | 'Q' | 'Y' -> hasMarkup (args t).Head | _ -> false

/// Whether a value of this type can go to the page.
let rec carried (depth: int) (t: FSharpType) =
    depth > 8
    || match kind t with
       | 'S' | 'C' | 'I' | 'J' | 'D' | 'M' | 'B' | 'U' | 'H' | 'E' -> true
       | 'O' -> (let i = args t in kind i.Head <> 'O' && carried (depth + 1) i.Head)
       | 'L' | 'Q' | 'Y' | 'Z' | 'P' | 'T' -> args t |> List.forall (carried (depth + 1))
       | 'R' | 'V' -> true
       | _ -> false

/// The type with the arguments of its owner in it: the 'T of a generic record.
let fieldType (owner: FSharpType) (f: FSharpField) =
    let o = strip owner
    if o.HasTypeDefinition && o.TypeDefinition.GenericParameters.Count > 0 then f.FieldType.Instantiate(List.ofSeq (Seq.zip o.TypeDefinition.GenericParameters o.GenericArguments)) else f.FieldType

let js (s: string) =
    let sb = Text.StringBuilder "\""
    for c in s do
        match c with
        | '"' -> sb.Append "\\\"" |> ignore
        | '\\' -> sb.Append "\\\\" |> ignore
        | '\n' -> sb.Append "\\n" |> ignore
        | '\r' -> sb.Append "\\r" |> ignore
        | '\t' -> sb.Append "\\t" |> ignore
        | c when c < ' ' || c = '<' || c = '\u2028' || c = '\u2029' || c = '\u007f' || Char.IsSurrogate c -> sb.Append("\\u").Append((int c).ToString "x4") |> ignore
        | c -> sb.Append c |> ignore
    sb.Append('"').ToString()

/// How values of a type are put in order; None when F# or the browser doesn't.
let rec comparer (at: range) (t: FSharpType) : string =
    match kind t with
    | 'S' | 'I' | 'D' | 'B' | 'C' -> "__fs.order"
    | 'J' -> "__fs.lcmp"
    | 'M' -> "__fs.mcmp"
    | 'E' -> "__fs.by([" + ((define t).Value.UnionCases |> Seq.map (fun c -> js c.Name) |> String.concat ", ") + "])"
    | 'O' -> $"__fs.byOption({comparer at (args t).Head})"
    | 'T' -> "__fs.byTuple([" + (args t |> List.map (comparer at) |> String.concat ", ") + "])"
    | 'L' | 'Y' | 'Z' -> $"__fs.byList({comparer at (args t).Head})"
    | 'Q' -> $"__fs.byArray({comparer at (args t).Head})"
    | 'P' -> $"__fs.byList(__fs.byTuple([{comparer at (args t).[0]}, {comparer at (args t).[1]}]))"
    | 'R' when (define t).Value.MembersFunctionsAndValues |> Seq.exists (fun m -> not m.IsCompilerGenerated && m.DisplayName = "CompareTo") |> not ->
        "__fs.byFields([" + ((define t).Value.FSharpFields |> Seq.map (fun f -> $"[{js f.Name}, {comparer at (fieldType t f)}]") |> String.concat ", ") + "])"
    | _ -> no at $"{show t} can't be put in order in the browser"

/// Whether equality is more than the same digits: 1.0m = 1.00m.
let rec digits depth (t: FSharpType) =
    depth < 6 && (match kind t with
                  | 'M' -> true
                  | 'O' | 'L' | 'Q' | 'Y' | 'Z' | 'P' | 'T' -> args t |> List.exists (digits (depth + 1))
                  | 'R' -> (define t).Value.FSharpFields |> Seq.exists (fun f -> digits (depth + 1) (fieldType t f))
                  | 'V' -> (define t).Value.UnionCases |> Seq.exists (fun c -> c.Fields |> Seq.exists (fun f -> digits (depth + 1) (fieldType t f)))
                  | _ -> false)

/// For the runtime: what the answer of a call() has to be.
let rec shape (at: range) (depth: int) (t: FSharpType) : string =
    if depth > 8 then no at $"{show t} has itself in it, and the answer of call() has to end somewhere"
    let of' i = shape at (depth + 1) (args t).[i]
    match kind t with
    | 'S' | 'C' -> "\"s\""
    | 'I' -> "\"i\""
    | 'J' -> "\"l\""
    | 'D' -> "\"n\""
    | 'M' -> "\"m\""
    | 'B' -> "\"b\""
    | 'O' -> $"[\"?\", {of' 0}]"
    | 'L' | 'Q' | 'Y' -> $"[\"a\", {of' 0}]"
    | 'P' when kind (args t).Head = 'S' -> $"[\"p\", {of' 1}]"
    | 'T' -> "[\"t\", [" + (args t |> List.map (shape at (depth + 1)) |> String.concat ", ") + "]]"
    | 'E' -> "[\"e\", [" + ((define t).Value.UnionCases |> Seq.map (fun c -> js c.Name) |> String.concat ", ") + "]]"
    | 'R' -> "{ " + ((define t).Value.FSharpFields |> Seq.map (fun f -> js f.Name + ": " + shape at (depth + 1) (fieldType t f)) |> String.concat ", ") + " }"
    | _ -> no at $"call() can't read {show t}: records, lists, options, texts, numbers and bools can be read"
