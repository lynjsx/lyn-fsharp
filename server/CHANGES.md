# The server part

This is Lyn C# 0.9.0 ([lynjsx/lyn-cs](https://github.com/lynjsx/lyn-cs), tag `v0.9.0`, folder `src/Lyn.Cs`), kept in C#
because it is tested there. Lyn F#'s own code is in `src/`. `names.sed` changes the names that are the same everywhere:
the namespace is `LynServer`, so that apps see F#'s `Lyn` only, and files, command and language are Lyn F#'s.
`update.sh` merges a newer version of Lyn C# into this folder.

What isn't in the list below is Lyn C#'s file, but for `names.sed`.

## Left out

`Lsp/`, `Studio/DemoCode.cs`, and what reads and writes C# in `Compiler/`: `CSharp*`, `Body*`, `Jsx*`, `JsEmitter`, `Truths`,
`RoslynCompiler`. Lyn F#'s own are in `src/lynfs`.

## New

`Runtime/Session.cs`: signing in and out from a page or a server function. `Ui/Components/*.lynfs`: the kit in F#.

## Changed

| | |
| --- | --- |
| `Compiler/FileCompiler.cs` | The interfaces by which `src/lynfs` takes the compiler's place: `IHostCompiler`, `IHostValues`, `IPlain` |
| `Compiler/Analyzer.cs` | Only the records that describe an app |
| `LynProject.cs`, `LynProject.Graph.cs` | Ask `Host.Compiler`; `Load` starts from what `lynfs build` made; the last component of a file is its page or layout; two pages at one address are an error; `Unsaved` for the editor; messages show F# |
| `Runtime/ServerRegistry.cs`, `Json/LynJson.cs` | Records, unions, options and lists of F# by `Host.Values`; `InvokeComponent` |
| `Http/LynApp.cs` | The start file is `app/AppSetup.fs` with `configure`, and the database is connected before it; sessions of `Runtime/Session.cs`; an endpoint with one record takes the whole body; public files with letters such as ü in their names |
| `Runtime/Page.cs` | The page's title wins over the ones of the layouts around it |
| `Http/LynResponse.cs` | A space in a `Location` is `%20` |
| `Runtime/LynSourceMap.cs` | F#'s library says its files and lines too: they aren't the app's |
| `Runtime/LynNode.cs`, `Runtime/ComponentContext.cs`, `Runtime/BrowserRuntime.cs` | `Root`; whether a page asks for permissions; the script `fsharp.js`; one script for each component with its source map, for a visitor at this computer while developing |
| `Db/LynDb.cs` | A migration is a module with `up` and `down` |
| `Queue/LynQueue.cs` | `AppFolder` and `KeepInFolder`: jobs of an app are kept in `storage/queue` |
| `Cli/LynCli.cs`, `Cli/AppScaffold.cs`, `Ui/CrudScaffold.cs`, `Ui/UiKit.cs`, `Ui/RemoteRegistry.cs` | The command `lynfs`: new apps, pages and components in F#; while developing the worker runs in the same process |
| `LynConfig.cs`, `SourceFile.cs` | The version, the extensions `.lynfs` and `.lfs`, plain files `.fs` |
| `Permissions.cs`, `Studio/PortInfo.cs`, `Studio/Attributes.cs`, `Studio/StudioActivity.cs`, `Studio/Resources/admin-docs.json` | Say and find F# |
| `Studio/RemoteDemo.cs` | Demos of components from the internet aren't run yet: it says so |
