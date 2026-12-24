// What the server draws and what the browser draws must be the same HTML. The whole part goes away and comes back:
// after two clicks every expression in it was worked out by the browser.
//   node tests/same.mjs [part of an expression]
import { JSDOM } from 'jsdom';
import { app, check, done, open, same, serve } from './lib.mjs';

// The names are state: see PAGE. Whatever markup can show by itself
const TEXT = [
  // numbers
  'text', 'empty', 'n', 'dec', 'neg', 'big', 'huge', 'money', 'c', 'mood', 'none', 'some', 'n + 1', 'n * n', 'n - 100', 'n / 2', '-7 / 2', '-7 % 3', 'n % 4', '-n', 'most + 1', 'most * 2', 'most * most', 'least - 1', 'float n * dec', 'dec / 2.0', '7.0 / 2.0', '1.0', '2.50', '0.1 + 0.2', '1e21', '1e7', '12345678.9',
  '0.000001', '0.00001234', '123456789012345680.0', '1.0 / 0.0', '0.0 / 0.0', '-1.0 / 0.0', '-0.0', '100.0 * 3.0', '1e16', '1e15', '1e17', '99999999999999980.0', '0.0001', '0.00099999', '0.0000999', '1.5e300', '5e-324', '7.5 % 2.0', '-7.5 % 2.0', 'dec ** 3.0', 'pown n 3', '(try pown 2 31 with _ -> -1)', 'int 3e10', 'int nan',
  'int dec', 'int -2.7', 'int neg', 'int c', 'int64 n', 'float n', 'string n', 'char 97', 'int "42" + 1', 'int " 42 "', 'int "-7"', 'float "2.5" * 2.0', 'float "1e3"', 'int64 "9007199254740993"', 'decimal "1.50"', 'int 3.99m', 'float 2.50m',
  'big + 1L', 'big * big', 'huge + 1L', 'huge * 2L', 'huge / 10L', 'huge % 7L', '-huge', 'int64 n * 3000000000L', '5L / 2L', '-5L / 2L', '-5L % 3L', '9223372036854775807L + 1L', 'int huge', 'float huge', 'abs neg', 'abs -n', 'abs -5L', 'abs -1.5m', 'sign neg', 'sign n',
  'money', 'money + 1m', 'money * 2m', 'money * 1.10m', 'money - 20m', 'money / 3m', '10m / 4m', '1m / 3m', '2m / 3m', '1.00m', '1.10m + 2.2m', '7.5m % 2m', '-money', 'round 2.5m', 'round 3.5m', 'Math.Round(money, 1)', 'truncate 2.9m', 'floor -2.5m', 'ceil 2.1m', '0.1m + 0.2m', '100m', '1000000.123m * 1000m', 'decimal n', 'decimal dec', 'decimal 1.1',
  'n <<< 3', '-n >>> 1', 'n &&& 3', 'n ||| 8', 'n ^^^ 5', '~~~n', 'max 1 n', 'min 1.5 dec', 'max "a" "b"', 'max 1.5m money', 'compare 1 2', 'compare "b" "a"', 'round 2.5', 'round 3.5', 'round -2.5', 'floor -2.5', 'ceil 2.1', 'truncate -2.7', 'sqrt 16.0', 'Math.Round 2.5', 'Math.Round(2.345, 2)', 'Math.Abs neg', 'Math.Max(1, n)', 'Math.Min(1.5, dec)', 'Math.Floor neg', 'Math.Ceiling dec', 'Math.Pow(2.0, 10.0)', 'Math.Sqrt 2.0', 'exp 1.0', 'log 10.0', 'Math.PI',
  // texts
  '$"{n} and {dec}"', '$"{c}{n}"', '$"{n + 1}{dec * 2.0}"', '$"{big}"', '$"{huge}"', '$"{money}"', '$"{money:N2}"', '$"{dec:F2}"', '$"{n:D4}"', '$"{1234567.891:N1}"', '$"{1234567:N0}"', '$"{0.256:P0}"', '$"{0.256:P1}"', '$"{n,5}|"', '$"{n,-5}|"', '$"{{{n}}}"', '$"{mood}"', '"" + string n + text', 'string dec', 'string money', 'string c', 'string mood', 'string big',
  'sprintf "%d" n', 'sprintf "%s-%d" text n', 'sprintf "%.2f" dec', 'sprintf "%.0f" 2.5', 'sprintf "%05d" n', 'sprintf "%5d|" n', 'sprintf "%-5d|" n', 'sprintf "%c" c', 'sprintf "%b" (n = 7)', 'sprintf "%%"', 'sprintf "%M" money', '$"%.1f{dec}"', '$"%03d{n}"', 'n.ToString()', 'dec.ToString("F1")', 'money.ToString("0.00")', 'n.ToString("N0")', '(1234567).ToString("N0")',
  'text.Length', 'text.ToUpper()', 'text.ToLower()', 'text.ToUpperInvariant()', 'text.Substring(2, 3)', 'text.Substring 4', 'text[0]', 'text[4..6]', 'text[..2]', 'text[4..]', 'text.IndexOf "cup"', 'text.IndexOf "zz"', "text.IndexOf 'b'", 'text.LastIndexOf "b"', 'text.Replace("cup", "mug")', "text.Replace('a', 'A')", 'text.Replace("$", "x")', 'text.Split(\' \').Length', '"a,b,,c".Split(\',\').Length', '"a,b,,c".Split(\',\', StringSplitOptions.RemoveEmptyEntries).Length', 'text.Remove 3', '"  a b ".Trim() + "|"', '"  a ".TrimStart() + "|"', '"  a ".TrimEnd() + "|"', '"xxaxx".Trim \'x\'', '"7".PadLeft(3, \'0\')', '"7".PadRight 3 + "|"', '"7".PadLeft 3 + "|"', 'String.replicate 3 "ab"', 'String.length text', 'String.concat "-" words', 'String.Join(", ", words)', 'String.map Char.ToUpper text', 'String.filter Char.IsLetter text', 'String.collect (fun x -> string x + ".") "abc"', 'utf.Length', 'utf.ToUpper()', 'utf[..3]', '"straße".ToUpper()', 'text + "!"', '"a\\tb\\n\\"c\\""', '"""a"b"""', '@"a\\b"', '"\\u00e9"', 'Char.ToUpper c', "char (int c + 1)", 'String(\'x\', 3)', 'text |> String.length',
  // choices
  'if n = 7 then "yes" else "no"', 'if n <> 7 then 1 else 2', 'if n > 3 && dec < 5.0 then 1 else 2', 'if n = 1 || n = 7 then 1 else 2', 'if not (n = 7) then 1 else 2', 'if n > 100 then "a" elif text = "" then "b" else "c"',
  'match n with 1 | 2 -> "low" | x when x > 2 && x < 9 -> $"mid {x}" | _ -> "high"', 'match mood with Good -> "g" | Bad -> "b"', 'match n, text with 7, t -> t | _ -> "?"', 'match some with Some s -> s | None -> "none"', 'match none with Some (s: string) -> s | None -> "none"', 'match shape with Circle r -> r * 2.0 | Box(w, h) -> w * h | Dot -> 0.0', 'match shape with Box(w, _) when w > 100.0 -> "wide" | Box _ -> "box" | _ -> "other"', 'match list with [] -> "empty" | [ x ] -> $"one {x}" | x :: rest -> $"{x} and {rest.Length}"', 'match list with [ a; b; c ] -> a * 100 + b * 10 + c | _ -> 0', 'match item with { name = "x" } -> 1 | { id = 1; price = p } -> int p | _ -> 3', 'match c with \'a\' | \'q\' -> "aq" | _ -> "-"', 'match n % 2, n % 3 with 0, 0 -> "both" | 0, _ -> "two" | _, 0 -> "three" | _ -> "none"', '(function 7 -> "seven" | _ -> "?") n',
  'let x = n * 2 in x + 1', 'let a, b = n, dec in $"{a}{b}"', '(let x = n * 2\n     let y = x + 1\n     x * y)',
  // options
  'Option.defaultValue "none" none', 'some |> Option.map String.length', 'some |> Option.map (fun s -> s + "!") |> Option.defaultValue "-"', 'none |> Option.bind (fun s -> Some(s + "x"))', 'defaultArg none "d"', 'some.Value', 'Option.get some', 'none |> Option.orElse (Some "e")', 'some |> Option.filter (fun s -> s.Length > 9)', 'none |> Option.defaultWith (fun () -> "w")', 'Option.count some',
  // lists
  'list.Length', 'list[1]', 'List.head list', 'List.last list', 'List.sum list', 'List.max list', 'List.min list', 'List.average [ 1.5; 2.0 ]', 'List.sumBy (fun x -> x * 2) list', 'List.sumBy (fun x -> float x * 1.5) list', 'List.sumBy (fun x -> decimal x) list', 'List.maxBy (fun x -> -x) list', 'List.minBy (fun x -> -x) list', 'List.fold (fun a x -> a + x) 10 list', 'List.fold (+) 0 list', 'List.foldBack (fun x a -> a + string x) list ""', 'List.reduce (*) list', 'List.averageBy float list', 'list |> List.find (fun x -> x < 3)', 'list |> List.tryFind (fun x -> x > 5)', 'list |> List.findIndex (fun x -> x = 2)', 'List.tryHead list', 'List.tryItem 9 list', 'List.tryLast list', 'List.length (List.filter (fun x -> x > 1) list)', 'list |> List.map string |> String.concat ","', 'list |> List.pick (fun x -> if x = 1 then Some "p" else None)', 'list |> Seq.length', 'array[1]', 'array.Length', 'Array.sum array', 'Seq.sum (seq { 1 .. 4 })', 'List.item 2 list', 'list |> List.partition (fun x -> x > 1) |> fst |> List.length', 'list |> List.groupBy (fun x -> x % 2) |> List.length', 'list |> List.countBy (fun x -> x % 2) |> List.length', 'list |> List.chunkBySize 2 |> List.length', 'list |> List.windowed 2 |> List.length', 'List.exactlyOne [ n ]', 'List.tryPick (fun x -> if x > 9 then Some x else None) list', 'Seq.head list', 'list |> List.indexed |> List.map (fun (i, x) -> i * x) |> List.sum', 'List.zip list [ 1; 2; 3 ] |> List.map (fun (a, b) -> a * b) |> List.sum', 'fst (List.unzip [ 1, "a"; 2, "b" ]) |> List.sum',
  // records, maps, sets
  'item.name', 'item.price', 'item.id + 1', '{ item with price = 9.0 }.price', 'rows.Length', 'rows[1].name', 'rows |> List.sumBy _.price', 'rows |> List.sortByDescending _.price |> List.map _.name |> String.concat ","', 'rows |> List.tryFind (fun r -> r.id = 2) |> Option.map _.name', 'rows |> List.maxBy _.price |> _.name', 'item.tags.Length', 'total item', 'double n', 'greet "Ada" 3', 'server', '$"{server} {n}"', 'server.Length + n', 'secondOf rows',
  'map["x"]', 'Map.find "x" map', 'Map.tryFind "zz" map', 'map.Count', 'map |> Map.toList |> List.map fst |> String.concat ","', 'map |> Map.fold (fun a _ v -> a + v) 0', '(Map.add "q" 2 map).Count', '(Map.remove "x" map).Count', 'map |> Map.map (fun _ v -> v * 2) |> Map.find "x"', 'map |> Map.filter (fun _ v -> v > 2) |> Map.count', 'map |> Map.keys |> String.concat ","', 'map |> Map.values |> Seq.sum', 'numbers |> Map.toSeq |> Seq.map (fun (k, v) -> $"{k}{v}") |> String.concat ","', 'map |> Map.change "x" (Option.map ((+) 1)) |> Map.find "x"', 'words |> List.map (fun w -> w.Length, w) |> Map.ofList |> Map.count', 'set.Count', 'set |> Set.add 9 |> Set.count', 'set |> Set.toList |> List.map string |> String.concat ","', 'Set.union set (Set.ofList [ 1; 50 ]) |> Set.count', 'Set.intersect set (Set.ofList [ 1; 50 ]) |> Set.count', 'Set.difference set (Set.ofList [ 1; 50 ]) |> Set.count',
  'fst (n, text)', 'snd (n, text)', '(let struct (a, b) = struct (1, 2) in a + b)',
  // statements
  '(let mutable t = 0\n     for x in list do t <- t + x\n     t)', '(let mutable t = 0\n     for i in 1 .. 4 do\n         if i <> 3 then t <- t + i\n     t)', '(let mutable i = 0\n     while i < 5 do i <- i + 2\n     i)', '(let mutable s = ""\n     for i in 3 .. -1 .. 1 do s <- s + string i\n     s)', '(let mutable s = ""\n     for i in 0 .. 2 .. 6 do s <- s + string i\n     s)',
  '(let rec fact x = if x <= 1 then 1 else x * fact (x - 1)\n     fact 5)', 'power 2 10', 'collatz n', '(try int "x" with _ -> -1)', '(try list[9] with _ -> -2)', '(try string (n / (n - 7)) with e -> e.Message)', '(try failwith "no" with Failure m -> m)', '(try Map.find "zz" map with _ -> -3)',
];
const BOOL = [
  'n = 7', 'n <> 7', 'text = "Tea & <b>cup</b>"', '"b" > "a"', '"10" < "9"', '"B" < "a"', 'list = [ 3; 1; 2 ]', 'item = { id = 1; name = "<a>"; price = 2.5; tags = [ "t" ] }', 'item = { item with id = 2 }', 'map = Map.ofList [ "x", 1 ]', 'none = None', 'none.IsNone', 'some.IsSome', 'Option.isSome some', '0.0 = -0.0', 'nan = nan', 'big = 123456789012345L', 'huge > big', 'mood = Good', 'mood < Bad', '1.0m = 1.00m', 'money > 12m', '(1, "a") < (1, "b")', '[ 1; 2 ] < [ 1; 3 ]', 'Some 1 > None', 'shape = Box(2.0, 3.5)', 'shape = Circle 1.0', "c = 'q'", "c >= 'a' && c <= 'z'",
  'text.Contains "cup"', 'text.StartsWith "Tea"', 'text.EndsWith "x"', "text.Contains 'T'", 'String.IsNullOrEmpty empty', 'String.IsNullOrWhiteSpace " \\t"', 'String.IsNullOrWhiteSpace text', '"" = empty', 'text |> String.exists Char.IsDigit', 'text |> String.forall (fun x -> x <> \'z\')', 'Char.IsLetter c', "Char.IsDigit '7'", "Char.IsUpper 'A'", "Char.IsWhiteSpace ' '", 'list |> List.exists (fun x -> x > 2)', 'list |> List.forall (fun x -> x > 2)', 'List.contains 2 list', 'List.isEmpty list', 'list.IsEmpty', 'Seq.isEmpty []', 'map.ContainsKey "q"', 'Map.containsKey "x" map', 'Map.isEmpty map', 'Set.contains 3 set', 'set.Contains 77', 'List.contains item rows', 'Set.isSubset (Set.ofList [ 1 ]) set', 'Double.IsNaN nan', 'not (n = 7)', '"a".Equals "a"', 'n > 5 |> not', 'item.price < 3.0 || n = 0',
];
const LIST = [
  'list', 'words', 'array', 'List.map (fun x -> x * 2) list', 'List.filter (fun x -> x > 1) list', 'List.sort list', 'List.sortDescending list', 'List.sort words', 'List.sortBy String.length words', 'List.sortBy (fun (w: string) -> -w.Length, w) words', 'List.sortByDescending id words', 'List.sortWith (fun a b -> compare b a) list', 'List.rev list', 'List.mapi (fun i x -> i * x) list', 'List.collect (fun x -> [ x; x ]) list', 'List.choose (fun x -> if x > 1 then Some(x * 3) else None) list', 'List.append list [ 9 ]', 'list @ [ 8; 9 ]', '0 :: list', 'List.concat [ [ 1 ]; list ]', 'List.distinct [ 1; 1; 2 ]', 'List.distinctBy (fun x -> x % 2) list', 'List.take 2 list', 'List.truncate 9 list', 'List.skip 1 list', 'List.takeWhile (fun x -> x > 2) list', 'List.skipWhile (fun x -> x > 2) list', 'List.tail list', '[ 1 .. 5 ]', '[ 1 .. 3 .. 10 ]', '[ 5 .. -1 .. 1 ]', '[ for x in list -> x + n ]', '[ for x in list do if x > 1 then x ]', '[ for x in 1 .. 3 do for y in 1 .. x do x * y ]', '[ yield 0; yield! list ]', '[ if n = 7 then yield "seven"\n  yield "always" ]', 'List.init 3 (fun i -> i * i)', 'List.replicate 2 "x"', 'List.scan (+) 0 list', 'List.pairwise list |> List.map (fun (a, b) -> a - b)', 'List.zip list words[..2] |> List.map (fun (a, b) -> $"{a}{b}")', 'List.map2 (+) list [ 10; 20; 30 ]', 'List.except [ 1 ] list', 'List.updateAt 0 5 list', 'List.removeAt 0 list', 'List.insertAt 1 7 list', 'list[1..]', 'list[..1]', 'Array.map (fun x -> x + 1) array', 'Array.sort array', 'Array.append array [| 1 |]', '[| for x in array -> x * x |]', 'Array.toList array', 'Seq.map (fun x -> x + 1) list', 'Seq.toList (Seq.truncate 2 list)', 'Seq.sort words', 'seq { 1 .. 3 }', 'text.Split \' \'', '"a, b;c".Split([| \',\'; \';\' |])', 'words |> List.map _.ToUpper()', 'words |> List.groupBy _.Length |> List.map (fun (k, l) -> $"{k}:{l.Length}")', 'words |> List.countBy (fun w -> w.Length > 4) |> List.map (fun (k, c) -> c)', 'rows |> List.map _.name', 'rows |> List.sortBy _.price |> List.map _.id', 'rows |> List.map (fun { name = x; id = i } -> $"{i}{x}")', 'map |> Map.toList |> List.map (fun (k, v) -> $"{k}{v}")', '[ for KeyValue(k, v) in map -> $"{k}={v}" ]', 'Set.toList set', 'set |> Set.map (fun x -> x % 2) |> Set.toList', '[ 2.5; 1.0 ]', 'List.sort [ 1.5m; 1.25m ]', 'list |> List.partition (fun x -> x > 1) |> snd', 'List.splitAt 1 list |> snd', 'fst (List.splitAt 1 list)', '[ Good; Bad ]', 'List.sort [ Bad; Good ]', '[ Some 1; None; Some 3 ]', 'List.choose id [ Some 1; None ]', 'utf |> Seq.toList |> List.truncate 3', 'item.tags',
];
const MARKUP = [
  '<p>{n}{" "}{text}</p>', '<p title={text} class={if n = 7 then "on" else "off"}>x</p>', '<p hidden={n = 7}>x</p>', '<p hidden={n = 8}>x</p>', '<input type="text" value={text} disabled={n > 100} required />', '<input type="checkbox" checked={n = 7} />', '<a href={url}>bad</a>', '<img src={url} alt="" />', '<a href={dataurl}>d</a>', '<p title={none}>w</p>', '<p title={some}>w</p>', '<p title={mood}>w</p>',
  '<ul>{for i, x in List.indexed list -> <li class={$"n{i}"}>{x}{if i = 0 then <b>first</b>}</li>}</ul>', '<table><tbody>{for r in rows do <tr key={r.id}><td>{r.id}</td><td>{r.name}</td><td>{r.price}</td></tr>}</tbody></table>', '<p>{if n = 7 then <b>a</b> else <i>b</i>}</p>', '<p>{if n = 8 then <b>a</b>}</p>', '<p>&amp; &lt; &copy; “x” it\'s // fine</p>', '<><b>1</b><i>2</i></>', '<p style={$"width:{n}px"}>w</p>', '<p style="color: red">w</p>',
  '<select value={pick}><option value="a">A</option><option value="b">B</option></select>', '<p data-n={n} aria-hidden={n = 7}>d</p>', '<textarea value={text}></textarea>', '<p>{server}</p>', '<Tag n={n} label={text}><i>in</i></Tag>', '<Tag n={3} label="static" />', '<Tag n={n} />', '<Tag n={2} label={$"{server} {n + 1}"} />', '<p tabindex={0} lang="en">z</p>', '<p>{if n > 5 then <span>{for x in list -> <b>{x + n}</b>}</span>}</p>', '<svg viewBox="0 0 10 10"><circle cx={n} cy="5" r="2" /></svg>', '<br />', '<p title={1e21} data-x={0.00001}>t</p>', '<details open={n = 7}><summary>s</summary>t</details>', '<p>{match n with 7 -> <b>seven</b> | _ -> <i>other</i>}</p>', '<p>{match some with Some s -> <b>{s}</b> | None -> <i>none</i>}</p>', '<p>{badge n}</p>', '<div html={rawHtml "<b>raw</b>"}></div>', '<Outer n={n}><b>{n}</b></Outer>', '<p>{list |> List.map (fun x -> <b>{x}</b>)}</p>', '<p>{[ <b>1</b>; <i>2</i> ]}</p>', '<p>\n  {for r in rows do\n      let twice = r.price * 2.0\n      if twice > 5.0 then <b title={r.name}>{twice}</b>}</p>', '<p>\n  {n}\n  words {n}, and\n  more <b>b</b> end\n</p>', '<p>{for KeyValue(k, v) in map -> <b title={k}>{v}</b>}</p>', '<p>{(* note *) n // and another\n}</p>',
];
const PAGE = body => `
open System

type Mood = Good | Bad
type Item = { id: int; name: string; price: float; tags: string list }
type Shape = Circle of radius: float | Box of width: float * height: float | Dot

[<Shared>]
let double (x: int) = x * 2
[<Shared>]
let greet (name: string) (times: int) = String.concat ", " [ for _ in 1 .. times -> "Hi " + name ]
[<Shared>]
let total (i: Item) = i.price * float i.id
[<Shared>]
let secondOf (l: Item list) = match l with _ :: x :: _ -> x.name | _ -> "?"
[<Shared>]
let rec power (x: int) (y: int) : int = if y = 0 then 1 else x * power x (y - 1)
[<Shared>]
let collatz (start: int) =
    let mutable x = start
    let mutable steps = 0
    while x <> 1 do
        x <- if x % 2 = 0 then x / 2 else 3 * x + 1
        steps <- steps + 1
    steps
[<Shared>]
let badge (n: int) : LynNode =
    let big = n > 5
    <span class={if big then "big" else "small"}>{n}</span>

let Tag (n: int) (label: string option) (children: LynNode option) = <p class="tag">{defaultArg label "none"} {n * 2}{children}</p>
let Outer (n: int) (children: LynNode) =
    let opened = state true
    <section onClick={fun _ -> opened <- not opened}>{if opened then children}{n}</section>

[<Page "/">]
let Same () =
    let show = state true
    let text = state "Tea & <b>cup</b>"
    let utf = state "ñandú café 😀"
    let empty = state ""
    let n = state 7
    let most = state Int32.MaxValue
    let least = state Int32.MinValue
    let dec = state 2.50
    let neg = state -3.5
    let money = state 12.50m
    let big = state 123456789012345L
    let huge = state 9007199254740993L
    let none = state (None: string option)
    let some = state (Some "some")
    let url = state "javascript:alert(1)"
    let dataurl = state "data:text/html,<script>1</script>"
    let pick = state "b"
    let c = state 'q'
    let mood = state Good
    let list = state [ 3; 1; 2 ]
    let array = state [| 5; 4; 6 |]
    let words = state [ "pear"; "fig"; "apple"; "Kiwi" ]
    let item = state { id = 1; name = "<a>"; price = 2.5; tags = [ "t" ] }
    let rows = state [ { id = 1; name = "<a>"; price = 2.5; tags = [ "t" ] }; { id = 2; name = "b"; price = 4.0; tags = [] } ]
    let map = state (Map.ofList [ "b", 1; "x", 5; "1", 3 ])
    let numbers = state (Map.ofList [ 10, "ten"; 2, "two" ])
    let set = state (Set.ofList [ 3; 1; 20 ])
    let shape = state (Box(2.0, 3.5))
    let server = "from <F#>"
    <main><button onClick={fun _ -> show <- not show}>x</button>
    {if show then <div id="all">
${body}
    </div>}</main>
`;
const only = process.argv[2];
// Code on several lines gets lines of its own in the braces
const hole = e => (e.includes('\n') && e.startsWith('(') ? '\n      ' + e.slice(1, -1).replaceAll('\n     ', '\n      ') + '\n    ' : e.replaceAll('\n', '\n    '));
const all = [
  ...TEXT.map(e => [e, `<p>{${hole(e)}}</p>`]), ...BOOL.map(e => [e, `<p>{if ${e} then "yes" else "no"}</p>`]),
  ...LIST.map(e => [e, `<p>{\n      let all =\n        ${e.replaceAll('\n', '\n        ')}\n      for one in all -> <i>{one}</i>}</p>`]), ...MARKUP.map(e => [e, e]),
].filter(([e]) => !only || e.includes(only)).map(([e, code], i) => [`e${i}`, e, code]);

// Two pages side by side: one function with all of it would keep F#'s compiler busy for long
const half = Math.ceil(all.length / 2);
await Promise.all([all.slice(0, half), all.slice(half)].filter(l => l.length).map(async (part, i) => {
  const s = await serve(app(`same${i}`, { 'ui/pages/index.lynfs': PAGE(part.map(([id, , code]) => `<div id="${id}">${code}</div>`).join('\n')) }));
  const p = await open(s, '/');
  same(p.status, 200, 'the page is there') || console.log(p.html.slice(0, 3000));
  const see = id => { const e = p.find(`#${id}`); return e ? p.bare(e) : null; };
  // What the server sent, before any script of the page has run
  const sent = new JSDOM(p.html).window.document;
  const first = Object.fromEntries(part.map(([id]) => { const e = sent.getElementById(id); return [id, e && p.bare(e)]; }));
  for (const [id, what] of part) same(see(id), first[id], `${what}  (when the page is taken over)`);
  await p.click('button');
  same(p.find('#all'), null, 'it went away');
  await p.click('button');
  check(p.find('#all'), 'it came back', p.errors.join('\n').slice(0, 1500));
  if (p.find('#all')) for (const [id, what] of part) same(see(id), first[id], what);
  same(p.errors, [], 'no errors in the browser');
  check(!Object.values(first).includes(null), 'the server drew them all');
  p.close();
  await s.stop();
}));
done(`same (${all.length} expressions)`);
