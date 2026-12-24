/// Where the browser's code came from. While it is written, each statement gets a mark: \u0001, the number of its file, its
/// position there, \u0002. `plain` takes the marks out; `debug` makes a source map of them, so that the tools of a browser show
/// the .lynfs file and stop at its lines. Only a visitor at the developer's own computer gets it.
module Lynfs.Maps

open System
open System.Collections.Generic
open System.Text
open System.Text.RegularExpressions
open LynServer
open LynServer.Json
open Lynfs.Scan
open Lynfs.Front

let private marks = Regex(@"\u0001(\d+):(\d+)\u0002", RegexOptions.Compiled)

let mark (file: int) (pos: int) = $"\u0001{file}:{pos}\u0002"
let marked (code: string) = code.StartsWith '\u0001'
let plain (code: string) = marks.Replace(code, "")

let private digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
let private number (sb: StringBuilder) (v: int) =
    let mutable n = if v < 0 then (-v <<< 1) ||| 1 else v <<< 1
    let mutable more = true
    while more do
        let d = n &&& 31
        n <- n >>> 5
        more <- n > 0
        sb.Append digits[if more then d ||| 32 else d] |> ignore

/// The functions that the code came from; the rest of the file is blank, at the same lines and columns.
let private only (u: Unit1) (at: seq<int>) =
    let keep = u.Functions |> List.filter (fun f -> at |> Seq.exists (fun p -> p >= f.At && p < f.End)) |> List.map (fun f -> u.Src.LineStart(u.Src.Line f.NamePos), f.End)
    String.mapi (fun i c -> if c = '\n' || c = '\r' || keep |> List.exists (fun (a, b) -> i >= a && i < b) then c else ' ') u.Src.Text

let debug (files: IReadOnlyList<Unit1>) (name: string) (code: string) : string =
    let used, places = List<int>(), Dictionary<int, List<int>>()
    let out, mappings = StringBuilder(), StringBuilder()
    let last = Array.zeroCreate<int> 4
    let mutable column = 0
    let mutable i = 0
    let put (text: string) =
        for c in text do
            out.Append c |> ignore
            if c = '\n' then
                mappings.Append ';' |> ignore
                column <- 0
                last[0] <- 0
            else column <- column + 1
    for m in marks.Matches code do
        put (code.Substring(i, m.Index - i))
        i <- m.Index + m.Length
        let file, pos = int m.Groups[1].Value, int m.Groups[2].Value
        if not (places.ContainsKey file) then
            used.Add file
            places[file] <- List()
        places[file].Add pos
        let src = files[file].Src
        let here = [| column; used.IndexOf file; src.Line pos - 1; src.Column pos - 1 |]
        if mappings.Length > 0 && mappings[mappings.Length - 1] <> ';' then mappings.Append ',' |> ignore
        for k in 0..3 do
            number mappings (here[k] - last[k])
            last[k] <- here[k]
    put (code.Substring i)
    let map = Dictionary<string, obj>()
    map["version"] <- 3
    map["sources"] <- List<obj>(used |> Seq.map (fun f -> box (Uri files[f].Src.File).AbsoluteUri))
    map["sourcesContent"] <- List<obj>(used |> Seq.map (fun f -> box (only files[f] places[f])))
    map["names"] <- List<obj>()
    map["mappings"] <- mappings.ToString()
    let text: string = LynJson.Stringify map
    let data = Convert.ToBase64String(Encoding.UTF8.GetBytes text)
    $"{out}\n//# sourceURL=lyn:///{name}.js\n//# sourceMappingURL=data:application/json;charset=utf-8;base64,{data}"
