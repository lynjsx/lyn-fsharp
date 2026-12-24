module Lynfs.Program

open System
open System.Globalization
open System.IO
open LynServer

// (a method of its own: a built app has no compiler, and must not look for it)
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private compiler () : Compiler.IHostCompiler = Lynfs.Compiler.HostCompiler()

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private language () : int = Lynfs.Lsp.run ()

[<EntryPoint>]
let main args =
    CultureInfo.DefaultThreadCurrentCulture <- CultureInfo.InvariantCulture
    CultureInfo.CurrentCulture <- CultureInfo.InvariantCulture
    Compiler.Host.Values <- Lyn.Values.Host()
    let whole = File.Exists(Path.Combine(AppContext.BaseDirectory, "FSharp.Compiler.Service.dll"))
    Compiler.Host.Compiler <- if whole then compiler () else Built.BuiltCompiler()
    match List.ofArray args with
    | "build" :: rest when whole ->
        try Built.run rest
        with
        | :? LynErrors.CompileError as e -> eprintfn "%s" (string e); 1
        | :? IOException | :? UnauthorizedAccessException | :? InvalidOperationException as e -> eprintfn "Error: %s" e.Message; 1
    | "lsp" :: _ when whole -> language ()
    | _ -> Cli.LynCli.Run(args, Console.Out, Console.Error)
