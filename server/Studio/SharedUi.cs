using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Json;

namespace LynServer.Studio;

/// <summary>
/// Lyn Studio's and the Admin Console's pages: the same files in every Lyn port (lyn-php's <c>src/Dev/ui/</c>), kept
/// unchanged in <c>Studio/Resources/ui/</c>. Never edit a copy here: lyn-php's file is changed and copied again. Only
/// their placeholders are filled, in one pass, so a value that contains another placeholder's name is left alone. What
/// differs between ports comes from the API: see <see cref="PortInfo"/>.
/// </summary>
internal static class SharedUi
{
    private static readonly Regex Placeholder = new("__[A-Z]+(?:_[A-Z]+)*__", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, string> Files = new(StringComparer.Ordinal);

    /// <summary>A shared file as it is: studio.html, studio-graph.js, admin.html, admin-login.html or admin-forbidden.html.</summary>
    public static string File(string name) => Files.GetOrAdd(name, n => Resource("LynServer.Studio.Ui." + n));

    internal static string Resource(string name)
    {
        using var stream = typeof(SharedUi).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"lyn-fsharp is missing its resource {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Replaces the placeholders <paramref name="values"/> names, each where it stands; anything else stays.</summary>
    public static string Fill(string template, Dictionary<string, string> values) =>
        Placeholder.Replace(template, m => values.TryGetValue(m.Value, out string? v) ? v : m.Value);

    /// <summary>JSON that can stand in a &lt;script&gt;: <c>&lt; &gt; &amp; ' "</c> inside strings are \u003C and so on.</summary>
    public static string ScriptJson(object? value)
    {
        string json = LynJson.Stringify(value);
        var sb = new StringBuilder(json.Length + 16);
        for (int i = 0; i < json.Length; i++)
        {
            char c = json[i];
            if (c == '\\' && i + 1 < json.Length)
            {
                char next = json[++i];
                if (next == '"') sb.Append("\\u0022");
                else sb.Append(c).Append(next);
                continue;
            }
            sb.Append(c switch
            {
                '<' => "\\u003C",
                '>' => "\\u003E",
                '&' => "\\u0026",
                '\'' => "\\u0027",
                '\u2028' => "\\u2028",
                '\u2029' => "\\u2029",
                _ => c.ToString()
            });
        }
        return sb.ToString();
    }

    public static string StudioPage() => Fill(File("studio.html"), new() { ["__STUDIO_GRAPH_JS__"] = File("studio-graph.js") });

    private static Dictionary<string, string> Common(string title, string prefix) => new()
    {
        ["__BASE_JSON__"] = ScriptJson(prefix),
        ["__ADMIN_TITLE__"] = LynProject.EscHtml(title),
        ["__ADMIN_PREFIX__"] = LynProject.EscHtml(prefix)
    };

    public static string AdminPage(string title, string prefix) => Fill(File("admin.html"), Common(title, prefix));

    /// <param name="devAccounts">The quick sign-in list (id, name, email, role); empty anywhere but on a developer's localhost.</param>
    /// <param name="openAtLocalhost">For the developer at another name (myapp.test): says where the quick sign-in works.</param>
    public static string AdminLoginPage(string title, string prefix, string? studioUrl, List<Dictionary<string, object?>> devAccounts, bool openAtLocalhost)
    {
        var login = new Dictionary<string, object?> { ["studioUrl"] = studioUrl, ["devAccounts"] = devAccounts };
        if (openAtLocalhost) login["openAtLocalhost"] = true;
        var values = Common(title, prefix);
        values["__LOGIN_JSON__"] = ScriptJson(login);
        return Fill(File("admin-login.html"), values);
    }

    public static string AdminForbiddenPage(string title, string prefix, string reason)
    {
        var values = Common(title, prefix);
        values["__REASON__"] = LynProject.EscHtml(reason);
        return Fill(File("admin-forbidden.html"), values);
    }
}
