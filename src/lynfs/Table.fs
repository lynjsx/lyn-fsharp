/// What of F#'s and .NET's library the browser part knows, and as what. A name that isn't here is a compile error,
/// never something that is nearly the same. __fs is runtime/fsharp.js.
///
/// #0 is the first argument (the object of a method), #1 the next one. #c0 is how what the function in #0 returns is put
/// in order, #o0 how values like #0 are, #i0 how the items of #0 are; #k0 is the kind of what the function in #0 returns,
/// #j0 the kind of the items of #0, #t0 the kind of #0.
module Lynfs.Table

open System
open System.Collections.Generic

/// For List, Array and Seq alike.
let private lists = "
map = #1.map(#0)
mapi = #1.map((x, i) => (#0)(i, x))
indexed = #0.map((x, i) => [i, x])
iter = __fs.each(#1, #0)
iteri = __fs.eachi(#1, #0)
filter = #1.filter(#0)
where = #1.filter(#0)
choose = __fs.choose(#1, #0)
collect = __fs.collect(#1, #0)
concat = #0.flat()
append = #0.concat(#1)
length = #0.length
isEmpty = (#0.length === 0)
head = __fs.head(#0)
tryHead = (#0[0] ?? null)
last = __fs.last(#0)
tryLast = (#0.at(-1) ?? null)
tail = __fs.tail(#0)
item = __fs.item(#1, #0)
tryItem = (#1[#0] ?? null)
nth = __fs.item(#0, #1)
exists = #1.some(#0)
forall = #1.every(#0)
contains = (__fs.index(#1, #0) >= 0)
find = __fs.find(#1, #0)
tryFind = __fs.tryFind(#1, #0)
findIndex = __fs.findIndex(#1, #0)
tryFindIndex = __fs.tryFindIndex(#1, #0)
tryFindBack = __fs.findBack(#1, #0)
pick = __fs.sure(__fs.pick(#1, #0))
tryPick = __fs.pick(#1, #0)
exactlyOne = __fs.exactlyOne(#0)
tryExactlyOne = (#0.length === 1 ? #0[0] : null)
sum = __fs.sum(#0, null, #j0)
sumBy = __fs.sum(#1, #0, #k0)
average = __fs.average(#0, null, #j0)
averageBy = __fs.average(#1, #0, #k0)
min = __fs.best(#0, null, #i0, -1)
max = __fs.best(#0, null, #i0, 1)
minBy = __fs.best(#1, #0, #c0, -1)
maxBy = __fs.best(#1, #0, #c0, 1)
sort = __fs.sorted(#0, #i0)
sortDescending = __fs.sorted(#0, #i0, true)
sortBy = __fs.sortedBy(#1, #0, #c0)
sortByDescending = __fs.sortedBy(#1, #0, #c0, true)
sortWith = __fs.sorted(#1, #0)
rev = #0.slice().reverse()
distinct = __fs.distinct(#0)
distinctBy = __fs.distinct(#1, #0)
groupBy = __fs.groupBy(#1, #0)
countBy = __fs.countBy(#1, #0)
partition = __fs.partition(#1, #0)
fold = __fs.fold(#2, #1, #0)
foldBack = __fs.foldBack(#1, #2, #0)
scan = __fs.scan(#2, #1, #0)
reduce = __fs.reduce(#1, #0)
take = __fs.take(#1, #0, true)
truncate = __fs.take(#1, #0)
skip = __fs.skip(#1, #0)
takeWhile = __fs.takeWhile(#1, #0)
skipWhile = __fs.skipWhile(#1, #0)
splitAt = __fs.splitAt(#1, #0)
chunkBySize = __fs.chunk(#1, #0)
windowed = __fs.windowed(#1, #0)
pairwise = __fs.windowed(#0, 2)
zip = __fs.zip(#0, #1, null, true)
map2 = __fs.zip(#1, #2, #0, true)
except = __fs.except(#1, #0)
init = __fs.init(#0, #1)
replicate = __fs.init(#0, () => #1)
updateAt = __fs.updateAt(#2, #0, #1)
removeAt = __fs.removeAt(#1, #0)
insertAt = __fs.insertAt(#2, #0, #1)
singleton = [#0]
empty = []
ofList = #0
ofArray = #0
ofSeq = #0
toList = #0
toArray = #0
toSeq = #0
unzip = [#0.map((x) => x[0]), #0.map((x) => x[1])]
"

let private others = "
Seq.delay = #0()
Seq.zip = __fs.zip(#0, #1)
Seq.map2 = __fs.zip(#1, #2, #0)
Seq.truncate = __fs.take(#1, #0)
List.get = __fs.item(#0, #1)
Array.get = __fs.at(#0, #1)

FSharpList`1.Length = #0.length
FSharpList`1.IsEmpty = (#0.length === 0)
FSharpList`1.Head = __fs.head(#0)
FSharpList`1.Tail = __fs.tail(#0)
FSharpList`1.Item = __fs.item(#0, #1)
FSharpList`1.Empty = []
Array.Length = #0.length
IntrinsicFunctions.GetArray = __fs.at(#0, #1)
IntrinsicFunctions.GetString = __fs.charAt(#0, #1)
OperatorIntrinsics.GetStringSlice = __fs.slice(#0, #1, #2)
OperatorIntrinsics.GetArraySlice = __fs.slice(#0, #1, #2)
FSharpList`1.GetSlice = __fs.slice(#0, #1, #2)

Option.isSome = (#0 != null)
Option.isNone = (#0 == null)
Option.map = __fs.some(#1, #0)
Option.bind = __fs.some(#1, #0)
Option.defaultValue = (#1 ?? #0)
Option.defaultWith = __fs.orElse(#1, #0)
Option.orElse = (#1 ?? #0)
Option.orElseWith = __fs.orElse(#1, #0)
Option.iter = __fs.some(#1, #0)
Option.exists = !!__fs.some(#1, #0)
Option.forall = (__fs.some(#1, #0) ?? true)
Option.filter = __fs.some(#1, (x) => ((#0)(x) ? x : null))
Option.count = (#0 == null ? 0 : 1)
Option.get = __fs.sure(#0)
Option.toList = (#0 == null ? [] : [#0])
Option.toArray = (#0 == null ? [] : [#0])
Option.contains = __fs.eq(#1, #0)
Option.ofObj = #0
FSharpOption`1.Value = __fs.sure(#0)
FSharpOption`1.IsSome = (#0 != null)
FSharpOption`1.IsNone = (#0 == null)

Map.empty = []
Map.isEmpty = (#0.length === 0)
Map.count = #0.length
Map.add = __fs.mput(#2, #0, #1, #o0)
Map.remove = #1.filter((x) => !__fs.eq(x[0], #0))
Map.tryFind = __fs.mtry(#1, #0)
Map.find = __fs.mget(#1, #0)
Map.containsKey = (__fs.mfind(#1, #0) >= 0)
Map.change = __fs.mchange(#2, #0, #1, #o0)
Map.map = #1.map((x) => [x[0], (#0)(x[0], x[1])])
Map.filter = #1.filter((x) => (#0)(x[0], x[1]))
Map.exists = #1.some((x) => (#0)(x[0], x[1]))
Map.forall = #1.every((x) => (#0)(x[0], x[1]))
Map.iter = #1.forEach((x) => (#0)(x[0], x[1]))
Map.fold = __fs.fold(#2, #1, (a, x) => (#0)(a, x[0], x[1]))
Map.keys = #0.map((x) => x[0])
Map.values = #0.map((x) => x[1])
Map.toList = #0
Map.toSeq = #0
Map.toArray = #0
Map.ofList = __fs.map(#0, #m0)
Map.ofSeq = __fs.map(#0, #m0)
Map.ofArray = __fs.map(#0, #m0)
FSharpMap`2.Count = #0.length
FSharpMap`2.IsEmpty = (#0.length === 0)
FSharpMap`2.Item = __fs.mget(#0, #1)
FSharpMap`2.ContainsKey = (__fs.mfind(#0, #1) >= 0)
FSharpMap`2.TryFind = __fs.mtry(#0, #1)
FSharpMap`2.Add = __fs.mput(#0, #1, #2, #o1)
FSharpMap`2.Remove = #0.filter((x) => !__fs.eq(x[0], #1))
KeyValuePair`2.Key = #0[0]
KeyValuePair`2.Value = #0[1]
Operators.KeyValuePattern = #0

Set.empty = []
Set.isEmpty = (#0.length === 0)
Set.count = #0.length
Set.contains = (__fs.index(#1, #0) >= 0)
Set.add = __fs.set(#1.concat([#0]), #o0)
Set.remove = #1.filter((x) => !__fs.eq(x, #0))
Set.union = __fs.set(#0.concat(#1), #i0)
Set.intersect = #0.filter((x) => __fs.index(#1, x) >= 0)
Set.difference = #0.filter((x) => __fs.index(#1, x) < 0)
Set.isSubset = #0.every((x) => __fs.index(#1, x) >= 0)
Set.filter = #1.filter(#0)
Set.exists = #1.some(#0)
Set.forall = #1.every(#0)
Set.map = __fs.set(#1.map(#0), #c0)
Set.toList = #0
Set.toArray = #0
Set.toSeq = #0
Set.ofList = __fs.set(#0, #i0)
Set.ofSeq = __fs.set(#0, #i0)
Set.ofArray = __fs.set(#0, #i0)
FSharpSet`1.Count = #0.length
FSharpSet`1.IsEmpty = (#0.length === 0)
FSharpSet`1.Contains = (__fs.index(#0, #1) >= 0)
FSharpSet`1.Add = __fs.set(#0.concat([#1]), #o1)
FSharpSet`1.Remove = #0.filter((x) => !__fs.eq(x, #1))
ExtraTopLevelOperators.CreateSet = __fs.set(#0, #i0)
ExtraTopLevelOperators.set = __fs.set(#0, #i0)

String.Length = #0.length
String.ToUpper = __fs.upper(#0)
String.ToLower = __fs.lower(#0)
String.ToUpperInvariant = __fs.upper(#0)
String.ToLowerInvariant = __fs.lower(#0)
String.Trim = __fs.trim(#0, #1)
String.TrimStart = __fs.trimStart(#0, #1)
String.TrimEnd = __fs.trimEnd(#0, #1)
String.StartsWith = #0.startsWith(#1)
String.EndsWith = #0.endsWith(#1)
String.Contains = #0.includes(#1)
String.IndexOf = #0.indexOf(#1, #2)
String.LastIndexOf = #0.lastIndexOf(#1)
String.Substring = __fs.sub(#0, #1, #2)
String.Remove = __fs.sub(#0, 0, #1)
String.Replace = __fs.replace(#0, #1, #2)
String.Split = __fs.split(#0, #1, #2)
String.PadLeft = #0.padStart(#1, #2)
String.PadRight = #0.padEnd(#1, #2)
String.ToCharArray = #0.split(\"\")
String.IsNullOrEmpty = !#0
String.IsNullOrWhiteSpace = __fs.blank(#0)
String.Join = #1.join(#0)
String.Empty = \"\"
String.Chars = __fs.charAt(#0, #1)
Str.length = (#0 ?? \"\").length
Str.concat = #1.join(#0)
Str.replicate = #1.repeat(#0)
Str.map = #1.split(\"\").map(#0).join(\"\")
Str.filter = #1.split(\"\").filter(#0).join(\"\")
Str.exists = #1.split(\"\").some(#0)
Str.forall = #1.split(\"\").every(#0)
Str.collect = #1.split(\"\").map(#0).join(\"\")
Char.IsDigit = __fs.isDigit(#0)
Char.IsLetter = __fs.isLetter(#0)
Char.IsLetterOrDigit = (__fs.isLetter(#0) || __fs.isDigit(#0))
Char.IsWhiteSpace = __fs.isSpace(#0)
Char.IsUpper = /^\\p{Lu}$/u.test(#0)
Char.IsLower = /^\\p{Ll}$/u.test(#0)
Char.ToUpper = __fs.upChar(#0)
Char.ToLower = __fs.lowChar(#0)
Char.ToUpperInvariant = __fs.upChar(#0)
Char.ToLowerInvariant = __fs.lowChar(#0)

Operators.not = !#0
Operators.fst = #0[0]
Operators.snd = #0[1]
Operators.id = #0
Operators.ignore = void #0
Operators.sqrt = Math.sqrt(#0)
Operators.floor = Math.floor(#0)
Operators.ceil = Math.ceil(#0)
Operators.exp = Math.exp(#0)
Operators.log = Math.log(#0)
Operators.sin = Math.sin(#0)
Operators.cos = Math.cos(#0)
Operators.tan = Math.tan(#0)
Operators.Infinity = Infinity
Operators.NaN = NaN
Operators.failwith = __fs.fail(#0)
Operators.invalidArg = __fs.argument(#1 + \" (Parameter '\" + #0 + \"')\")
Exception.Message = #0.message
FailurePattern = (#0.name === \"Failure\" ? #0.message : null)
Double.IsNaN = Number.isNaN(__fs.num(#0))
Math.Sqrt = Math.sqrt(#0)
Math.Pow = Math.pow(#0, #1)
Math.PI = Math.PI

LynEvent.target = #0.target
LynEvent.currentTarget = #0.currentTarget
LynEvent.value = #0.target.value
LynEvent.checked = #0.target.checked
LynEvent.kind = #0.type
LynEvent.key = #0.key
LynEvent.code = #0.code
LynEvent.ctrlKey = #0.ctrlKey
LynEvent.shiftKey = #0.shiftKey
LynEvent.altKey = #0.altKey
LynEvent.metaKey = #0.metaKey
LynEvent.clientX = (#0.clientX | 0)
LynEvent.clientY = (#0.clientY | 0)
LynEvent.preventDefault = #0.preventDefault()
LynEvent.stopPropagation = #0.stopPropagation()
LynEvent.form = __fs.form(#0)
LynEvent.setDragData = __fs.drag(#0, #1)
LynEvent.dragData = __fs.dragged(#0)
LynElement.value = #0.value
LynElement.checked = #0.checked
LynElement.name = #0.name
LynElement.id = #0.id
LynElement.scrollTop = (#0.scrollTop | 0)
LynElement.file = (#0.files?.[0] ?? null)
LynElement.files = Array.from(#0.files ?? [])
LynElement.data = #0.getAttribute(\"data-\" + #1)
LynElement.focus = #0.focus()
LynElement.reset = #0.reset()
LynFile.name = #0.name
LynFile.size = #0.size
LynFile.kind = #0.type
Browser.confirm = window.confirm(#0)
Browser.alert = window.alert(#0)
Browser.navigate = __fs.go(#0)
Browser.visit = __fs.go(#0, true)
Browser.reload = window.location.reload()
Browser.log = console.log(#0)
Browser.focus = __fs.focus(#0)
Browser.copy = __fs.copyText(#0)
Browser.load = __fs.load(#0)
Browser.save = __fs.save(#0, #1)
Browser.forget = __fs.forget(#0)
Browser.after = setTimeout(#1, #0)
Functions.fieldErrors = __fs.fieldErrors(#0)
Functions.urlEncode = __fs.encode(#0)
Functions.fail = __fs.refuse(#0, #1)
Functions.rawHtml = __fs.node({ $h: #0 })
"

let private parse (text: string) =
    [ for l in text.Split '\n' do
        let i = l.IndexOf " = "
        if i > 0 then yield l[.. i - 1], l[i + 3 ..] ]

let private known = Dictionary<string, string>()
do
    for k, v in parse lists do
        for m in [ "List."; "Array."; "Seq." ] do known[m + k] <- v
    for k, v in parse others do known[k] <- v

let names = known.Keys :> seq<string>
let find (name: string) = match known.TryGetValue name with true, t -> Some t | _ -> None
/// What only makes sense in a handler.
let handlerOnly (name: string) = name.StartsWith "Browser." || name.StartsWith "LynEvent." || name.StartsWith "LynElement." || name.StartsWith "LynFile."
