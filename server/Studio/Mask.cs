using System.Text;
using System.Text.RegularExpressions;
using LynServer.Env;

namespace LynServer.Studio;

/// <summary>
/// Takes secrets out of what Lyn Studio and the Admin Console show or keep of an error: a driver's message can repeat the
/// address it was given, password included. It is the one place that does so.
/// </summary>
internal static class Mask
{
    /// <summary>Stands where a secret was.</summary>
    public const string Text = "••••••••";

    private const int Characters = 1000;
    /// <summary>More of a message than this isn't even looked at.</summary>
    private const int MessageBytes = 64 * 1024;

    private static readonly Regex SecretName = new(
        "SECRET|TOKEN|PASS|PWD|KEY|CREDENTIAL|AUTH|PRIVATE|DSN|DATABASE_URL|CONNECTION|SALT|SIGN|COOKIE|SESSION|CERT",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Password = new("""\b(password|passwd|pwd)(\s*=\s*)(?>"[^"]*"?|'[^']*'?|[^\s;,&)]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Whether a setting of this name holds a secret.</summary>
    public static bool IsSecretName(string name) => SecretName.IsMatch(name);

    /// <summary>Whether a setting is a path of the shell's, or a folder: the app's own is in the message of each error in its files.</summary>
    private static bool IsPath(string name, string value) =>
        name is "PWD" or "OLDPWD" or "SSH_AUTH_SOCK" || Path.IsPathFullyQualified(value) && Directory.Exists(value);

    /// <summary>An error's message for a developer, without its secrets, at most 1,000 characters; its type when it has none.</summary>
    public static string Message(Exception e) => Message(Said(e));

    /// <summary>What <see cref="Secrets"/> leaves of an error's message, at most 1,000 characters of it.</summary>
    public static string Message(string? message) => Cut(Secrets(Start(message ?? "", MessageBytes)), Characters);

    private static string Said(Exception e) => string.IsNullOrWhiteSpace(e.Message) ? e.GetType().FullName ?? "Exception" : e.Message;

    /// <summary>
    /// The text without the user and password of an address (up to the last @ of the word: S3cr/et@1 is a password somebody
    /// has), the values of <c>password=</c> and the like, and the values of the secret settings of .env.
    /// </summary>
    public static string Secrets(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        foreach (string value in SecretValues()) text = text.Replace(value, Text, StringComparison.Ordinal);
        if (text.Contains('@')) text = Addresses(text);
        return Password.Replace(text, "$1$2" + Text);
    }

    private static readonly Regex QueryPair = new(@"([?&;])([^=&;?#\s]+)=([^&;#\s]+)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>A text without the secrets of an address in it, also of one in that address: /login?next=/reset?token=. Hidden whole when it is an encoded one.</summary>
    public static string Query(string text)
    {
        string shown = QueryPair.Replace(text, m => Profiler.IsSensitiveKey(Uri.UnescapeDataString(m.Groups[2].Value)) || HoldsSecret(m.Groups[3].Value) ? $"{m.Groups[1].Value}{m.Groups[2].Value}={Text}" : m.Value);
        return shown == text && HoldsSecret(text) ? Text : shown;
    }

    /// <summary>Whether a value is an address with a secret in its query, however often it is encoded.</summary>
    public static bool HoldsSecret(string value)
    {
        for (int i = 0; i < 4; i++)
        {
            if (QueryPair.Matches(value).Any(m => Profiler.IsSensitiveKey(Uri.UnescapeDataString(m.Groups[2].Value)))) return true;
            string plain = Uri.UnescapeDataString(value);
            if (plain == value) return false;
            value = plain;
        }
        return true; // (encoded more often than any program does: what it says isn't known)
    }

    private static volatile Tuple<int, List<string>>? _secretValues;

    /// <summary>The values of .env's secret settings, as they are and as they stand in an address, the longest first.</summary>
    private static List<string> SecretValues()
    {
        int version = LynEnv.Version;
        var known = _secretValues;
        if (known?.Item1 != version) _secretValues = known = Tuple.Create(version, ReadSecretValues());
        return known.Item2;
    }

    private static List<string> ReadSecretValues() =>
        LynEnv.FromFiles().Where(s => s.Value.Length >= 4 && IsSecretName(s.Key) && !IsPath(s.Key, s.Value)) // (a shorter one is in every text)
            .SelectMany(s => new[] { s.Value, Uri.EscapeDataString(s.Value), System.Net.WebUtility.UrlEncode(s.Value) })
            .Distinct(StringComparer.Ordinal).OrderByDescending(v => v.Length).ToList();

    private static string Addresses(string text)
    {
        var shown = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            int from = i;
            bool space = char.IsWhiteSpace(text[i]);
            while (i < text.Length && char.IsWhiteSpace(text[i]) == space) i++;
            shown.Append(space ? text[from..i] : Address(text[from..i]));
        }
        return shown.ToString();
    }

    private static string Address(string word)
    {
        int at = word.LastIndexOf('@');
        if (at < 1) return word;
        int scheme = word.IndexOf("://", 0, at, StringComparison.Ordinal);
        if (scheme >= 0) return word[..(scheme + 3)] + Text + word[at..];
        // Without a scheme too, app:secret@localhost: from the first colon with something behind it. One after a closing quote
        // isn't it, as in {"id":7,"to":"ann@x.example"}
        for (int colon = word.IndexOf(':'); colon >= 0 && colon < at - 1; colon = word.IndexOf(':', colon + 1))
        {
            if (QuoteEnds(word.AsSpan(Math.Max(0, colon - 8), Math.Min(8, colon)))) continue;
            return word[..(colon == 0 ? 0 : word.LastIndexOfAny(BeforeAUser, colon - 1) + 1)] + Text + word[at..];
        }
        return word;
    }

    /// <summary>Whether a text ends with a quote that closes: one at the start, or after a sign (<c>dsn=':secret@host'</c>), opens.</summary>
    private static bool QuoteEnds(ReadOnlySpan<char> text)
    {
        var name = text.TrimEnd("\"'\\"); // (also \", in JSON that is a text of other JSON)
        return text.Length > 0 && text[^1] is '"' or '\'' && name.Length > 0 && !"(<[{=,;:`".Contains(name[^1]);
    }

    private static readonly char[] BeforeAUser = "\"'`(<[{=,;".ToCharArray();

    /// <summary>The start of a text of any size: at most so many bytes of UTF-8, then … when there was more. The rest is never looked at.</summary>
    public static string Start(string text, int bytes)
    {
        int end = StartLength(text, bytes);
        return end == text.Length ? text : text[..end] + "…";
    }

    /// <summary>Whether <see cref="Start"/> leaves something out.</summary>
    public static bool IsLonger(string text, int bytes) => StartLength(text, bytes) < text.Length;

    private static int StartLength(string text, int bytes)
    {
        if (text.Length <= bytes / 3) return text.Length;
        int size = 0, i = 0;
        while (i < text.Length)
        {
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int read); // (half a pair counts as U+FFFD, which it is written as)
            if ((size += rune.Utf8SequenceLength) > bytes) return i;
            i += read;
        }
        return i;
    }

    /// <summary>At most so many characters of a text, then … when there was more. No character is cut in half.</summary>
    public static string Cut(string text, int characters)
    {
        if (text.Length <= characters) return text;
        int i = 0;
        for (int n = 0; n < characters && i < text.Length; n++) i += char.IsSurrogatePair(text, i) ? 2 : 1;
        return i == text.Length ? text : text[..i] + "…";
    }
}
