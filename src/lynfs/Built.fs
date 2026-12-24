/// `lynfs build`: a folder that runs without the compiler and without the app's sources.
module Lynfs.Built

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open LynServer
open LynServer.Compiler

let private json = JsonSerializerOptions(IncludeFields = true, WriteIndented = false)
let private manifest = "app.json"

let private file (root: string) (path: string) = Path.GetRelativePath(root, path).Replace('\\', '/')

/// What the server has to know of a file, without its code.
let private without (root: string) (f: FileCompiler.CompiledFile) =
    let a = f.Analysis
    let components =
        a.Components |> Seq.map (fun c ->
            Analyzer.CompDef(c.Name, c.Params, "", c.Line, c.Route, c.Auth, c.RateLimit, c.Permissions, c.Middlewares, BodyLine = c.BodyLine, IsInteractive = c.IsInteractive, UsesServer = c.UsesServer))
    let functions =
        a.Functions |> Seq.map (fun f ->
            Analyzer.FnDef(f.ReturnType, f.Name, f.Params, "", f.Line, f.Route, f.Auth, f.RateLimit, f.Service, f.Permissions, f.Middlewares, f.Admin, f.DocSummary, BodyLine = f.BodyLine, IsPrivate = f.IsPrivate, IsAsync = f.IsAsync, CalledFromHandlers = f.CalledFromHandlers))
    FileCompiler.CompiledFile(File = file root f.File, FullClassName = f.FullClassName, Hash = f.Hash, Analysis = Analyzer.Analysis(file root f.File, "", List components, List functions),
                              JsComponents = f.JsComponents, Meta = f.Meta, BrowserCalls = f.BrowserCalls)

/// Runs what build wrote. It takes the place of the compiler, which such a folder doesn't have.
type BuiltCompiler() =
    interface IHostCompiler with
        member _.HasApp = true
        member _.ComponentNames(_, _) = raise (InvalidOperationException "A built app has no compiler")
        member _.Show(_, _, _) = raise (InvalidOperationException "A built app has no compiler")
        member _.Compile(config, _, _, checkOnly, _) =
            let at = Path.Combine(config.Root, manifest)
            if not (File.Exists at) then raise (InvalidOperationException $"No built app in {config.Root}: `lynfs build` makes one, with {manifest} in it")
            let files = JsonSerializer.Deserialize<List<FileCompiler.CompiledFile>>(File.ReadAllText at, json)
            let full = files |> Seq.map (fun f ->
                let path = Path.GetFullPath(Path.Combine(config.Root, f.File))
                FileCompiler.CompiledFile(File = path, FullClassName = f.FullClassName, Hash = f.Hash, Analysis = Analyzer.Analysis(path, "", f.Analysis.Components, f.Analysis.Functions),
                                          JsComponents = f.JsComponents, Meta = f.Meta, BrowserCalls = f.BrowserCalls)) |> List
            if checkOnly then HostBuild(Files = full)
            else
                let assembly, context = Loading.load [ Path.Combine(config.Root, "lib") ] (File.ReadAllBytes(Path.Combine(config.Root, "app.dll")))
                HostBuild(Files = full, Assembly = assembly, LoadContext = context)

let private start = """#!/usr/bin/env sh
# Starts the app for production. It needs the .NET runtime (ASP.NET isn't needed), and APP_KEY in the environment or in .env here.
set -eu
cd "$(dirname -- "$0")"
exec dotnet server/lynfs.dll serve . --prod "$@"
"""

let rec private copy (from: string) (into: string) =
    Directory.CreateDirectory into |> ignore
    for f in Directory.GetFiles from do
        if isNull (FileInfo(f).LinkTarget) then File.Copy(f, Path.Combine(into, Path.GetFileName f), true)
    for d in Directory.GetDirectories from do
        if isNull (DirectoryInfo(d).LinkTarget) then copy d (Path.Combine(into, Path.GetFileName d))

let run (args: string list) : int =
    let out = args |> List.tryPick (fun a -> if a.StartsWith "--out=" then Some a[6..] else None)
    match args |> List.tryFind (fun a -> a.StartsWith '-' && not (a.StartsWith "--out=")) with
    | Some a -> eprintfn "Unknown option %s. Usage: lynfs build [dir] [--out=build]" a; 1
    | None ->
        let dir = args |> List.tryFind (fun a -> not (a.StartsWith '-')) |> Option.defaultValue "."
        let config = LynConfig.Load dir
        let out = Path.GetFullPath(match out with Some o -> o | None -> Path.Combine(config.Root, "build"))
        let mark = Path.Combine(out, manifest)
        if out = config.Root || (config.Root + "/").StartsWith(out + "/") then eprintfn "--out=%s holds the app itself: take another folder" out; 1
        elif Directory.Exists out && Directory.EnumerateFileSystemEntries out |> Seq.isEmpty |> not && not (File.Exists mark) then
            eprintfn "%s has other files in it, and lynfs build made none of them: take a new folder" out; 1
        else
            let text p = struct (p, File.ReadAllText p)
            let mutable bytes: byte[] = null
            match Host.Compiler with
            | :? Lynfs.Compiler.HostCompiler as c -> c.Final <- true
            | _ -> ()
            let made = Host.Compiler.Compile(config, List(config.SourceFiles() |> Seq.map text), List(config.CodeFiles() |> Seq.map text), false, (fun b -> bytes <- b))
            Directory.CreateDirectory out |> ignore
            for part in [ "server"; "public"; "lib" ] do
                let p = Path.Combine(out, part)
                if Directory.Exists p then Directory.Delete(p, true)
            // The server's own files; F#'s compiler isn't one of them
            let server = Path.Combine(out, "server")
            Directory.CreateDirectory server |> ignore
            for f in Directory.GetFiles AppContext.BaseDirectory do
                let n = Path.GetFileName f
                if (n.EndsWith ".dll" && not (n.StartsWith "FSharp.Compiler" || n.StartsWith "FSharp.DependencyManager" || n.StartsWith "Microsoft.Build")) || n = "lynfs.runtimeconfig.json" then
                    File.Copy(f, Path.Combine(server, n), true)
            if Directory.Exists config.PublicDir then copy config.PublicDir (Path.Combine(out, "public"))
            let lib = Path.Combine(config.Root, "lib")
            if Directory.Exists lib then copy lib (Path.Combine(out, "lib"))
            File.WriteAllBytes(Path.Combine(out, "app.dll"), bytes)
            File.WriteAllText(mark, JsonSerializer.Serialize(made.Files |> Seq.map (without config.Root) |> List, json))
            // Its own settings, with public/ where it is now
            let settings = Path.Combine(config.Root, "lyn.json")
            let node = (Nodes.JsonNode.Parse(if File.Exists settings then File.ReadAllText settings else "{}")) :?> Nodes.JsonObject
            node["public"] <- Nodes.JsonValue.Create "public"
            File.WriteAllText(Path.Combine(out, "lyn.json"), node.ToJsonString(JsonSerializerOptions(WriteIndented = true)) + "\n")
            let script = Path.Combine(out, "start")
            File.WriteAllText(script, start)
            if not (OperatingSystem.IsWindows()) then File.SetUnixFileMode(script, enum<UnixFileMode> 0o755)
            let size = Directory.GetFiles(out, "*", SearchOption.AllDirectories) |> Array.sumBy (fun f -> FileInfo(f).Length)
            printfn "Built %s (%d files compiled, %.1f MB)" out made.Files.Count (float size / 1048576.0)
            printfn "Start it with %s; it needs the .NET runtime and APP_KEY. The .env and the database stay here." script
            0
