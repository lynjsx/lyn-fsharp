namespace LynServer;

/// <summary>
/// The names of Lyn's source files. Card.lynfs and Card.lfs are the same kind of file: a project may use either extension, or both
/// side by side. "extension" in lyn.json says which one the generators write.
/// </summary>
internal static class SourceFile
{
    /// <summary>The extensions a source file may have, the default first.</summary>
    public static readonly string[] Extensions = { "lynfs", "lfs" };

    public const string Known = ".lynfs or .lfs";

    public static bool Is(string path) => Name(path) != Base(path);

    /// <summary>The file's name without its folder and extension: ui/pages/index.lfs is "index".</summary>
    public static string Name(string path)
    {
        string name = Base(path);
        foreach (string e in Extensions)
            if (name.Length > e.Length + 1 && name.EndsWith("." + e, StringComparison.Ordinal)) return name[..^(e.Length + 1)];
        return name;
    }

    private static string Base(string path) => path[(path.LastIndexOfAny(Folder) + 1)..];

    private static readonly char[] Folder = OperatingSystem.IsWindows() ? new[] { '/', '\\' } : new[] { '/' };

    /// <summary>The path without its extension.</summary>
    public static string Without(string path) => path[..(path.Length - Base(path).Length)] + Name(path);

    /// <summary>
    /// Where a generator writes a component or page: the file that is there with either extension (a component never gets a second
    /// file beside its first), else a new one with <paramref name="extension"/>. <paramref name="stem"/> is the path without one.
    /// </summary>
    public static string Target(string stem, string? extension) =>
        Extensions.Select(e => $"{stem}.{e}").FirstOrDefault(Exists) ?? $"{stem}.{extension ?? Extensions[0]}";

    public static bool Exists(string path) => File.Exists(path) || new FileInfo(path).LinkTarget is not null;

    /// <summary>The source files under a folder.</summary>
    public static IEnumerable<string> In(string dir) => LynConfig.FilesIn(dir, "*.l*fs").Where(Is);
}
