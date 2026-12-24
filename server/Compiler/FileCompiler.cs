using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

namespace LynServer.Compiler;

/// <summary>What the browser needs of a component.</summary>
public static class JsEmitter
{
    /// <param name="AsksPermissions">Whether its browser code asks isAllowed(): only then is the visitor's list in the page</param>
    public sealed record CompMeta(bool Interactive, List<string> Modules, bool AsksPermissions, int JsBytes);
}

/// <summary>A source file after compiling.</summary>
public static class FileCompiler
{
    public sealed class CompiledFile
    {
        public required string File { get; init; }
        /// <summary>The class that the file's module became (Ui.Pages.Index).</summary>
        public required string FullClassName { get; init; }
        public required string Hash { get; init; }
        public required Analyzer.Analysis Analysis { get; init; }
        public Dictionary<string, string> JsComponents { get; init; } = new(StringComparer.Ordinal);
        /// <summary>The same scripts with a source map, for the developer's own browser.</summary>
        public Dictionary<string, string> JsDebug { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, JsEmitter.CompMeta> Meta { get; init; } = new(StringComparer.Ordinal);
        /// <summary>The server functions (of any file) that this file's browser code calls.</summary>
        public HashSet<string> BrowserCalls { get; init; } = new(StringComparer.Ordinal);
    }

    public static string Sha1Hex(string input) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(input ?? ""))).ToLowerInvariant();
}

/// <summary>A project after compiling. Assembly is null when it was only checked.</summary>
public sealed class HostBuild
{
    public required List<FileCompiler.CompiledFile> Files { get; init; }
    public Assembly? Assembly { get; init; }
    public AssemblyLoadContext? LoadContext { get; init; }
}

/// <summary>The compiler of the app's language. An app that lynfs build made has none: it comes with what was compiled.</summary>
public interface IHostCompiler
{
    /// <summary>Whether it has the whole app without its sources, as in a folder that lynfs build made.</summary>
    bool HasApp { get; }
    /// <summary>The components that one file on its own defines; throws the compiler's error when it can't be read.</summary>
    List<string> ComponentNames(string source, string file);
    /// <summary>What it makes of one file: F#, or the browser's JavaScript.</summary>
    string Show(LynConfig config, string path, bool js);
    /// <summary>Compiles the source files with markup and the app's plain F# files; checkOnly finds mistakes and makes no assembly.</summary>
    HostBuild Compile(LynConfig config, IReadOnlyList<(string Path, string Source)> files, IReadOnlyList<(string Path, string Source)> code, bool checkOnly, Action<byte[]>? inspect);
}

/// <summary>How the app's language makes its values from JSON and shows them, and how its functions are called.</summary>
public interface IHostValues
{
    /// <summary>raw as a value of this type; false for the types that the server knows itself.</summary>
    bool Coerce(object? raw, Type type, string name, out object? value);
    /// <summary>What the JSON writer writes for a value of the language's own; the value itself when it is none.</summary>
    object? ToJson(object value);
    /// <summary>The answer of a server function as the browser's code reads it.</summary>
    object? ToBrowser(object? value);
    /// <summary>A record: an endpoint with one of them takes the whole body for it.</summary>
    bool TakesWhole(Type type);
}

/// <summary>A value of the library's that wraps one that the server knows.</summary>
public interface IPlain { object? Plain { get; } }

public static class Host
{
    public static IHostCompiler? Compiler { get; set; }
    public static IHostValues? Values { get; set; }
}
