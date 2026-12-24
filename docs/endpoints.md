# Endpoints

A function with `[<Route>]` answers at an address. What it returns becomes JSON: records, lists, maps, options, numbers,
texts.

```fsharp
// ui/api/items.lynfs
module Items

open System.Collections.Concurrent

type Item = { id: int; name: string; price: float }
type NewItem = { name: string; price: float }

let private items = ConcurrentDictionary [ KeyValuePair(1, { id = 1; name = "Tea"; price = 4.5 }) ]

[<Route "/api/items">]
[<Public>]
let listItems (search: string option) : Item list =
    items.Values |> Seq.filter (fun i -> i.name.Contains(defaultArg search "")) |> Seq.sortBy _.id |> List.ofSeq

[<Route "/api/items/{id}">]
[<Public>]
let showItem (id: int) : Item =
    match items.TryGetValue id with
    | true, item -> item
    | _ -> fail 404 $"There is no item {id}."

[<Route("/api/items", "POST")>]
[<Public>]
[<RateLimit(60, 60)>]
let addItem (input: NewItem) : LynResponse =
    validate [ "name", input.name, "required|min:2|max:80"
               "price", string input.price, "required|numeric|min:0" ]
    let item = { id = items.Count + 1; name = input.name; price = input.price }
    items[item.id] <- item
    LynResponse.Json(item, 201)

[<Route "/api/items.csv">]
[<Public>]
let itemsAsCsv () : LynResponse =
    items.Values |> Seq.map (fun i -> $"{i.id},{i.price}") |> String.concat "\n" |> Answer.file "items.csv" "text/csv; charset=utf-8"
```

- Every endpoint and every `[<Rpc>]` function says who may use it: `[<Public>]`, `[<Auth>]` or `[<Permission>]`. Without
  one it is a compile error.
- Parameters come from the address, the query, a form or a JSON body, by their names. An endpoint with one record as its
  parameter takes the whole body for it. A value of another type is a 400 that names the parameter. An `option` may be
  missing.
- A parameter of the type `LynRequest` is the request: `req.Header "accept"`, `req.Query "page"`, `req.JsonMap()`. One of the
  type `Upload` is a file that somebody sends.
- `[<Route("/api/items", "POST")>]` names the method; without one it is GET. A method that an address doesn't have is a 405.
- A function may return a task: `task { ... }`.

`fail status message` refuses. Any other exception is a 500: its message goes to the log, and to the page only while you
develop on your own computer.

## Checking input

`validate` takes a list of name, value and rules. A rule is a list with `|` between: `required`, `nullable`, `int`,
`numeric`, `email`, `url`, `min:N`, `max:N`, `in:a,b,c`. `min` and `max` are lengths for texts and values for numbers.

Its refusal is a 422 with the problems by field: `{"errors": {"name": "..."}}`. In a handler `fieldErrors e` has them.
