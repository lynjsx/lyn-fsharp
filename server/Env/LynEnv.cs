using System.Collections.Concurrent;

namespace LynServer.Env;

/// <summary>
/// Zero-dependency .env file loader and typed environment getter.
/// </summary>
public static class LynEnv
{
    private static readonly ConcurrentDictionary<string, string> Loaded = new(StringComparer.Ordinal);
    /// <summary>The keys of <see cref="Loaded"/> that a .env file gave, not <see cref="Set"/>.</summary>
    private static readonly ConcurrentDictionary<string, bool> InFile = new(StringComparer.Ordinal);
    private static int _version;
    /// <summary>Changes with every value.</summary>
    internal static int Version => Volatile.Read(ref _version);

    public static void Load(string path, bool overrideExisting = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        foreach (string rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal))
                line = line[7..].Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();
            if (ClosingQuote(val) is var end and > 0)
            {
                char q = val[0];
                val = val[1..end];
                if (q == '"')
                {
                    val = Unescape(val);
                }
            }
            else
            {
                int commentIdx = System.Text.RegularExpressions.Regex.Match(val, @"[ \t]#") is { Success: true } m ? m.Index : -1;
                if (commentIdx >= 0) val = val[..commentIdx].Trim();
            }

            if (overrideExisting || (!Loaded.ContainsKey(key) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key))))
            {
                Loaded[key] = val;
                InFile[key] = true;
                Interlocked.Increment(ref _version);
            }
        }
    }

    // Where the quoted text at the start of a value ends; 0 when it isn't one. Only a comment may follow the quote.
    private static int ClosingQuote(string val)
    {
        if (val.Length < 2 || val[0] is not ('"' or '\'')) return 0;
        for (int i = 1; i < val.Length; i++)
        {
            if (val[i] == '\\' && val[0] == '"') { i++; continue; }
            if (val[i] == val[0] && val[(i + 1)..].TrimStart() is ("" or ['#', ..])) return i;
        }
        return val[^1] == val[0] ? val.Length - 1 : 0;
    }

    // \n, \r, \t, \" and \\ of a value in double quotes, read once from left to right; another backslash stays
    private static string Unescape(string v) =>
        System.Text.RegularExpressions.Regex.Replace(v, @"\\([nrt""\\])", m => m.Groups[1].Value switch
        {
            "n" => "\n",
            "r" => "\r",
            "t" => "\t",
            var other => other
        });

    public static void Set(string key, string value)
    {
        Loaded[key] = value;
        InFile.TryRemove(key, out _);
        Interlocked.Increment(ref _version);
    }

    public static string? Get(string key, string? fallback = null)
    {
        string? env = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrEmpty(env)) return env;
        if (Loaded.TryGetValue(key, out string? v) && !string.IsNullOrEmpty(v)) return v;
        return fallback;
    }

    public static int GetInt(string key, int fallback = 0)
    {
        string? raw = Get(key);
        return int.TryParse(raw, out int parsed) ? parsed : fallback;
    }

    public static bool GetBool(string key, bool fallback = false)
    {
        string? raw = Get(key);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string low = raw.Trim().ToLowerInvariant();
        if (low is "1" or "true" or "yes" or "on") return true;
        if (low is "0" or "false" or "no" or "off") return false;
        return fallback;
    }

    public static string Require(string key)
    {
        string? v = Get(key);
        if (string.IsNullOrEmpty(v))
            throw new InvalidOperationException($"Missing required environment variable '{key}'");
        return v;
    }

    public static Dictionary<string, string> AllLoaded() => new(Loaded, StringComparer.Ordinal);

    /// <summary>What .env files gave the app, by name: not the process environment, nor what the app set itself.</summary>
    public static SortedDictionary<string, string> FromFiles()
    {
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in InFile.Keys)
            if (Loaded.TryGetValue(key, out string? v)) values[key] = v;
        return values;
    }

    /// <summary>A value loaded from a .env file (not the process environment), or null.</summary>
    public static string? LoadedValue(string key) => InFile.ContainsKey(key) && Loaded.TryGetValue(key, out string? v) ? v : null;

    /// <summary>
    /// Hides the middle of a value, keeping a few characters at each end so two values can be told apart
    /// (<c>sk_l••••••••3f9a</c>). Values under 8 characters are hidden whole, so the ends never give most of them away.
    /// Counts characters (code points), so a multibyte character is never cut in half.
    /// </summary>
    public static string MaskMiddle(string value)
    {
        var chars = value.EnumerateRunes().Select(r => r.ToString()).ToList();
        if (chars.Count < 8) return "••••••••";
        int keep = chars.Count >= 16 ? 4 : 2;
        return string.Concat(chars.Take(keep)) + "••••••••" + string.Concat(chars.Skip(chars.Count - keep));
    }

    public static void Reset()
    {
        Loaded.Clear();
        InFile.Clear();
        Interlocked.Increment(ref _version);
    }
}
