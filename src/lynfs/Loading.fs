/// Loads an app's assembly. Nothing here knows F#'s compiler, which a built app doesn't have.
module Lynfs.Loading

open System.IO
open System.Reflection
open System.Runtime.Loader

/// The app's assembly, which can go away again when the next one takes its place.
type private AppContext(folders: string list) =
    inherit AssemblyLoadContext("lyn-app", true)
    override _.Load name =
        match AssemblyLoadContext.Default.Assemblies |> Seq.tryFind (fun a -> a.GetName().Name = name.Name) with
        | Some a -> a
        | None ->
            match folders |> List.map (fun d -> Path.Combine(d, name.Name + ".dll")) |> List.tryFind File.Exists with
            | Some f -> AssemblyLoadContext.Default.LoadFromAssemblyPath f
            | None -> null

let load (folders: string list) (bytes: byte[]) : Assembly * AssemblyLoadContext =
    let context = AppContext folders
    use s = new MemoryStream(bytes)
    context.LoadFromStream s, context
