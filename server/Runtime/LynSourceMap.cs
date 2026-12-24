using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LynServer.Runtime;

/// <summary>
/// Maps generated C# class names and 1-based line numbers back to original .lynfs files and lines.
/// </summary>
public static class LynSourceMap
{
    public sealed class Entry
    {
        public string FullClassName { get; }
        public string AbsoluteFile { get; }
        public string DisplayPath { get; }
        public string ClassName => FullClassName[(FullClassName.LastIndexOf('.') + 1)..];
        public int[] LineMap { get; }

        public Entry(string fullClassName, string absoluteFile, string displayPath, int[] lineMap)
        {
            FullClassName = fullClassName;
            AbsoluteFile = absoluteFile;
            DisplayPath = displayPath;
            LineMap = lineMap;
        }

        public int MapLine(int generatedLine) =>
            generatedLine > 0 && generatedLine < LineMap.Length ? LineMap[generatedLine] : 0;
    }

    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.Ordinal);

    public static void Register(string fullClassName, string absoluteFile, string displayPath, int[] lineMap)
    {
        Entries[fullClassName] = new Entry(fullClassName, absoluteFile, displayPath, lineMap);
    }

    private static readonly ConcurrentDictionary<string, string> CodeFiles = new(StringComparer.Ordinal);

    /// <summary>How the app's own C# file is shown.</summary>
    internal static void Register(string codeFile, string displayPath) => CodeFiles[codeFile] = displayPath;

    public static void Unregister(string fullClassName) => Entries.TryRemove(fullClassName, out _);

    public static Entry? Get(string fullClassName) =>
        Entries.TryGetValue(fullClassName, out var e) ? e : null;

    /// <summary>Where an error comes from, as file:line: the innermost place in the app's own files, not in the framework it called.</summary>
    public static string? Location(Exception ex) =>
        ex is not LynErrors.CompileError && Primary(MappedFrames(ex)) is { } f ? $"{f.File}:{f.Line}" : null; // (that one says it itself)

    /// <summary>What went wrong in a task that was waited for, or when a file's static fields got their values: .NET says only that something did.</summary>
    internal static Exception Cause(Exception ex)
    {
        while (ex is TypeInitializationException or AggregateException { InnerExceptions.Count: 1 } && ex.InnerException is { } inner) ex = inner;
        return ex;
    }

    /// <summary>The innermost frame of the app's own code; the innermost of all when there is none.</summary>
    public static MappedFrame? Primary(IReadOnlyList<MappedFrame> frames) => frames.FirstOrDefault(f => f.IsApp) ?? frames.FirstOrDefault();

    /// <param name="IsApp">Whether the file is the app's: one of its .lynfs files, or C# of its own</param>
    public sealed record MappedFrame(string File, string AbsoluteFile, int Line, string Method, bool IsLynSource, bool IsApp = false);

    public static List<MappedFrame> MappedFrames(Exception ex)
    {
        ex = Cause(ex);
        var outList = new List<MappedFrame>();
        var markup = MarkupLines.TryGetValue(ex, out var noted) ? noted : new List<MarkupPlace>();
        int next = 0;
        var st = new StackTrace(ex, true);
        foreach (var frame in st.GetFrames())
        {
            var method = frame.GetMethod();
            // (code in a lambda, or in an async function, is in a class inside the file's)
            var type = method?.DeclaringType;
            string inner = type?.Name ?? "";
            while (type?.DeclaringType is { } outer) type = outer;
            int line = frame.GetFileLineNumber();
            if (type?.FullName is { } fullType && Entries.TryGetValue(fullType, out var entry))
            {
                int srcLine = entry.MapLine(line);
                if (srcLine > 0)
                {
                    int at = markup.FindIndex(next, m => m.Class == entry.ClassName && IsOf(method!.Name, inner, m.Member));
                    if (at >= 0)
                    {
                        next = at + 1;
                        srcLine = Math.Max(srcLine, markup[at].Line); // (before the statement: from another one, caught since)
                    }
                    outList.Add(new MappedFrame(entry.DisplayPath, entry.AbsoluteFile, srcLine, method?.Name ?? "", true, true));
                    continue;
                }
            }
            string? fn = frame.GetFileName();
            if (!string.IsNullOrEmpty(fn))
            {
                outList.Add(new MappedFrame(CodeFiles.GetValueOrDefault(fn, fn), fn, line, method?.Name ?? "", false, type is not null && !IsLibrary(type.Assembly)));
            }
        }
        // .NET keeps only the text of the trace of what went wrong in static fields
        if (outList.Count == 0)
            foreach (Match m in TraceLineRe.Matches(ex.StackTrace ?? ""))
                if (Entries.TryGetValue(m.Groups[1].Value, out var of) && of.MapLine(int.Parse(m.Groups[2].Value)) is > 0 and var srcLine)
                    outList.Add(new MappedFrame(of.DisplayPath, of.AbsoluteFile, srcLine, ".cctor", true, true));
        return outList;
    }

    /// <summary>F#'s own library says its files and lines too, and so does Lyn's: neither is the app's.</summary>
    private static bool IsLibrary(System.Reflection.Assembly a) =>
        a == typeof(LynSourceMap).Assembly || a.GetName().Name is "FSharp.Core" or "Lyn.FSharp";

    private static readonly Regex TraceLineRe = new(@"^\s+at (Lyn\.Compiled\.\w+)\..*:line ([0-9]{1,9})\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static bool IsOf(string method, string type, string member) =>
        method == member || method.StartsWith($"<{member}>", StringComparison.Ordinal) || type.StartsWith($"<{member}>", StringComparison.Ordinal);

    // --- The line in markup ---
    // A stack trace knows the line a statement begins on, and a page's markup is one statement: `return (`. So the compiled
    // markup says at each {expression} which line it is on, and what an error passes on its way out notes where that was.

    [ThreadStatic] private static MarkupPlace _markup;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, List<MarkupPlace>> MarkupLines = new();

    /// <summary>What was being rendered until now.</summary>
    internal static MarkupPlace Render(MarkupPlace place)
    {
        var before = _markup;
        _markup = place;
        return before;
    }

    /// <summary>
    /// Calls a method of a compiled file. An error comes through as it is: where it was is noted while it looks for who
    /// catches it, before the stack is taken down (and nothing is thrown again here).
    /// </summary>
    internal static object? Invoke(System.Reflection.MethodInfo method, object? target, object?[] args)
    {
        var before = Render(default);
        try { return method.Invoke(target, System.Reflection.BindingFlags.DoNotWrapExceptions, null, args, null); }
        catch (Exception e) when (Note(e, method, before)) { throw; }
        finally { _markup = before; }
    }

    private static bool Note(Exception e, System.Reflection.MethodInfo method, MarkupPlace before)
    {
        var places = MarkupLines.GetOrCreateValue(e);
        if (places.Count < 1000) places.Add(_markup.Line > 0 ? _markup : new MarkupPlace(method.DeclaringType?.Name, method.Name, 0));
        _markup = before;
        return false;
    }

    public static void Clear() => Entries.Clear();
}

/// <summary>The line of markup that is being rendered; line 0 is none.</summary>
public readonly record struct MarkupPlace(string? Class, string Member, int Line);
