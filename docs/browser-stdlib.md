# What works in the browser

Handlers, and markup that follows state, run in the browser. Your F# is translated to JavaScript for it, and this is what
the translation knows of F#'s and .NET's library. Anything else is a compile error with the line, never something that is
nearly the same. On the server everything works.

```fsharp
// ui/pages/index.lynfs
[<Page "/">]
let Index () =
    let names = state [ "Ada"; "Grace" ]
    let letters = names |> List.sumBy String.length
    let longest = names |> List.maxBy String.length
    <main>
        <p id="out">{String.concat ", " names}: {letters} letters, longest {longest}</p>
        <button onClick={fun _ -> names <- names @ [ "Linus" ]}>Linus</button>
    </main>
```

Of the language itself these work: `let`, functions and lambdas, `if`, `match` with every pattern on records, unions,
options, lists and tuples, `for`, `while`, `try ... with`, pipes, records and `with`, unions, tuples, list and array
expressions, `$"..."` and `sprintf`, and `int`, `int64`, `float`, `decimal`, `string`, `char` and `bool` with their
arithmetic: `int` overflows as on the server, and `7 / 2` is 3.

<!-- list -->
| | |
| --- | --- |
| .NET's texts | `Chars`, `Contains`, `Empty`, `EndsWith`, `IndexOf`, `IsNullOrEmpty`, `IsNullOrWhiteSpace`, `Join`, `LastIndexOf`, `Length`, `PadLeft`, `PadRight`, `Remove`, `Replace`, `Split`, `StartsWith`, `Substring`, `ToCharArray`, `ToLower`, `ToLowerInvariant`, `ToUpper`, `ToUpperInvariant`, `Trim`, `TrimEnd`, `TrimStart` |
| `String` | `collect`, `concat`, `exists`, `filter`, `forall`, `length`, `map`, `replicate` |
| `Char` | `IsDigit`, `IsLetter`, `IsLetterOrDigit`, `IsLower`, `IsUpper`, `IsWhiteSpace`, `ToLower`, `ToLowerInvariant`, `ToUpper`, `ToUpperInvariant` |
| `List`, `Array` and `Seq` | `append`, `average`, `averageBy`, `choose`, `chunkBySize`, `collect`, `concat`, `contains`, `countBy`, `distinct`, `distinctBy`, `empty`, `exactlyOne`, `except`, `exists`, `filter`, `find`, `findIndex`, `fold`, `foldBack`, `forall`, `groupBy`, `head`, `indexed`, `init`, `insertAt`, `isEmpty`, `item`, `iter`, `iteri`, `last`, `length`, `map`, `map2`, `mapi`, `max`, `maxBy`, `min`, `minBy`, `nth`, `ofArray`, `ofList`, `ofSeq`, `pairwise`, `partition`, `pick`, `reduce`, `removeAt`, `replicate`, `rev`, `scan`, `singleton`, `skip`, `skipWhile`, `sort`, `sortBy`, `sortByDescending`, `sortDescending`, `sortWith`, `splitAt`, `sum`, `sumBy`, `tail`, `take`, `takeWhile`, `toArray`, `toList`, `toSeq`, `truncate`, `tryExactlyOne`, `tryFind`, `tryFindBack`, `tryFindIndex`, `tryHead`, `tryItem`, `tryLast`, `tryPick`, `unzip`, `updateAt`, `where`, `windowed`, `zip` |
| A list, behind a dot | `Empty`, `GetSlice`, `Head`, `IsEmpty`, `Item`, `Length`, `Tail` |
| `Option` | `bind`, `contains`, `count`, `defaultValue`, `defaultWith`, `exists`, `filter`, `forall`, `get`, `isNone`, `isSome`, `iter`, `map`, `ofObj`, `orElse`, `orElseWith`, `toArray`, `toList` |
| An option, behind a dot | `IsNone`, `IsSome`, `Value` |
| `Map` | `add`, `change`, `containsKey`, `count`, `empty`, `exists`, `filter`, `find`, `fold`, `forall`, `isEmpty`, `iter`, `keys`, `map`, `ofArray`, `ofList`, `ofSeq`, `remove`, `toArray`, `toList`, `toSeq`, `tryFind`, `values` |
| A map, behind a dot | `Add`, `ContainsKey`, `Count`, `IsEmpty`, `Item`, `Remove`, `TryFind` |
| `Set` | `add`, `contains`, `count`, `difference`, `empty`, `exists`, `filter`, `forall`, `intersect`, `isEmpty`, `isSubset`, `map`, `ofArray`, `ofList`, `ofSeq`, `remove`, `toArray`, `toList`, `toSeq`, `union` |
| A set, behind a dot | `Add`, `Contains`, `Count`, `IsEmpty`, `Remove` |
| By themselves | `Infinity`, `NaN`, `ceil`, `cos`, `exp`, `failwith`, `floor`, `fst`, `id`, `ignore`, `invalidArg`, `log`, `not`, `sin`, `snd`, `sqrt`, `tan` |
| `Math` | `PI`, `Pow`, `Sqrt` |
| The event, in handlers | `altKey`, `checked`, `clientX`, `clientY`, `code`, `ctrlKey`, `currentTarget`, `dragData`, `form`, `key`, `kind`, `metaKey`, `preventDefault`, `setDragData`, `shiftKey`, `stopPropagation`, `target`, `value` |
| `e.target`, in handlers | `checked`, `data`, `file`, `files`, `focus`, `id`, `name`, `reset`, `scrollTop`, `value` |
| A file, in handlers | `kind`, `name`, `size` |
| `Browser`, in handlers | `after`, `alert`, `confirm`, `copy`, `focus`, `forget`, `load`, `log`, `navigate`, `reload`, `save`, `visit` |
| Lyn's own | `fail`, `fieldErrors`, `rawHtml`, `urlEncode` |
<!-- /list -->

If something is missing, compute it on the server: in a `let` that doesn't depend on state, or in an `[<Rpc>]` function.
What is known to be different is in [Limits](limits.md).
