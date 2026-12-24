module Lynfs.Program

open System
open System.Globalization
open LynServer

[<EntryPoint>]
let main args =
    CultureInfo.DefaultThreadCurrentCulture <- CultureInfo.InvariantCulture
    CultureInfo.CurrentCulture <- CultureInfo.InvariantCulture
    Compiler.Host.Values <- Lyn.Values.Host()
    Compiler.Host.Compiler <- Lynfs.Compiler.HostCompiler()
    Cli.LynCli.Run(args, Console.Out, Console.Error)
