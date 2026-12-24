/// What is wrong in F# code only because of what Lyn does with it.
module Lynfs.Checks

open FSharp.Compiler.Symbols
open Lynfs.Types

/// Why markup can't show a value of this type.
let shown (t: FSharpType) =
    match kind t with
    | 'B' -> "A bool shows nothing: write {if x then \"yes\" else \"no\"}"
    | 'F' -> $"This is a function ({show t}), and it isn't called: some arguments are missing"
    | 'R' | 'A' | 'V' | 'T' | 'P' | 'Z' -> $"Markup can't show {show t}: write out which of its values it shows, and how"
    | 'K' -> "This is a call: show its data, error or loading"
    | _ -> $"Markup can't show {show t}: make a text of it"

let rec canShow (t: FSharpType) =
    match kind t with
    | 'S' | 'C' | 'I' | 'J' | 'D' | 'M' | 'H' | 'E' | 'U' | 'G' -> true
    | 'O' | 'L' | 'Q' | 'Y' -> canShow (args t).Head
    | _ -> false
