# Limits

What is missing or different in 0.1.0.

## In the browser part

- Only what [the list](browser-stdlib.md) has works in handlers and in markup that follows state. Anything else is a
  compile error. Compute it on the server: in a `let` that isn't built from state, or in an `[<Rpc>]` function.
- `float32`, unsigned and small whole numbers, dates, `Random`, `Guid`, `Regex`, `StringBuilder`, changing an array's
  items, active patterns, units of measure, computation expressions other than `seq` and lists, classes, and members of
  your own types aren't there. A function with `[<Shared>]` takes a member's place.
- `call` reads records, lists, maps, options, texts, numbers and bools.
- A component's body can't start a server call for the browser: only handlers can, and `call` and `live`.
- `state`, `context`, `live` and `call` stand at the top of a component, as `let name = state ...`.

## Elsewhere

- A text with values in it that goes over several lines can't stand in markup: give it a name in a `let` before the
  markup.
- Two files that use each other are an error, as in F#: put what both need into a third.
- A migration is compiled with the app, so a mistake in one stops the app.
- The source maps of the browser's code go to statements, not to every part of an expression, and names in the browser's
  debugger are those of the JavaScript.
- There is no VS Code extension, no formatter, no NuGet package and no template for `dotnet new`. Libraries go into `lib/`
  as `.dll` files.
- Studio doesn't run demos of components from the internet.
- An endless loop in a page or a server function holds its request until the server ends, and an endless recursion ends the
  server: .NET can stop neither.
- Windows hasn't been tried.
- F# is the one of the .NET SDK that is installed. Lyn F# was made with the SDK 11.0.101; another version may have a
  compiler service that Lyn doesn't fit.
