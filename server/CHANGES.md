# The server part

This is Lyn C# 0.9.0 ([lynjsx/lyn-cs](https://github.com/lynjsx/lyn-cs), tag `v0.9.0`, folder `src/Lyn.Cs`), kept in C#
because it is tested there. Lyn F#'s own code is in `src/`. What was changed:

- The namespace is `LynServer`, so that apps see F#'s `Lyn` only.
- `Compiler/` has lost everything that reads or writes C# (`CSharp*`, `Body*`, `JsxParser`, `JsxAst`, `JsEmitter`, `Truths`,
  `RoslynCompiler`), and `Lsp/` is gone. `Compiler/FileCompiler.cs` has the interfaces by which `src/lynfs` takes their
  place: `IHostCompiler`, `IHostValues`, `IPlain`. `Compiler/Analyzer.cs` has only the records that describe an app.
- `LynProject.cs` asks `Host.Compiler`, and can start from what was compiled before (`Load`).
- `ServerRegistry.cs` makes F#'s records, unions, options and lists from what a request brings, through `Host.Values`.
- `Runtime/Session.cs` is new: signing in and out from a page or a server function. `Runtime/LynNode.cs` has `Root`.
- `Http/LynApp.cs`: the start file is `app/AppSetup.fs` with `configure`.
- The command is `lynfs`, the source files are `*.lynfs` and `*.lfs`, plain ones `*.fs`.
- Texts that show code show F#.
