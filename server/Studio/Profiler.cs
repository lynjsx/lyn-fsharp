using System.Collections;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Compiler;
using LynServer.Db;
using LynServer.Http;
using LynServer.Json;
using LynServer.Runtime;

namespace LynServer.Studio;

/// <summary>
/// The last 80 requests for Lyn Studio's profiler: route, params, headers, active user, response, SQL statements and
/// error. Kept in this process's memory, only while Studio is on.
///
/// Sensitive headers (Cookie, Authorization, ...) and values under sensitive keys (password, token, secret, ...) are
/// hidden before they are kept. A server function's arguments are sent by position, so they are matched to its
/// parameter names first. Text that isn't JSON or a form is searched for password=... and the like. A value hidden in
/// the request is hidden wherever else the entry repeats it: the URL, a header, the answer, an error, SQL and its
/// values. SQL values are also hidden when they go to a sensitive column or look like a password hash.
/// </summary>
public sealed class Profiler
{
    private const int MaxEntries = 80;
    private const int MaxBodyChars = 4096;
    private const int MaxParsedResponse = 256 * 1024;
    private const int MaxQueries = 50;

    private static readonly HashSet<string> RedactHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "cookie", "set-cookie", "authorization", "proxy-authorization", "x-csrf-token", "x-api-key",
        "x-lyn-service-sig", "x-lyn-service-sig-v2", "x-lyn-service-sig-v3"
    };
    // Compared with a name's letters and digits only: api_key, api-key and apiKey are all apikey
    private static readonly string[] RedactKeys =
    {
        "password", "passwd", "pwd", "passphrase", "secret", "token", "apikey", "privatekey", "credential",
        "authorization", "creditcard", "cardnumber", "cvv"
    };
    private const RegexOptions Fast = RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly Regex Ssn = new("(?i:(?<![A-Za-z])ssn(?![a-z]))|Ssn(?![a-z])|(?<![A-Z])SSN(?![A-Za-z])", Fast); // not className
    private static readonly Regex PasswordHash = new(@"\A(?:\$(?:2[abxy]|argon2i|argon2id)\$|pbkdf2\$)", Fast);
    // A sensitive name and its value in plain text: password=x, "api_key": "x", X-Token: x, <secret>x
    private static readonly Regex SecretInText = new(
        @"([\w.-]{0,40}(?:password|passwd|pwd|passphrase|secret|token|credential|api[_-]?key|private[_-]?key|credit[_-]?card|card[_-]?number|cvv|(?<![a-z])ssn(?![a-z])|authorization)[\w.-]{0,40}\\*[""']?\s*[:=>]\s*)"
        + @"(\\*""(?>(?:[^""\\]|\\.)*)""?|'(?>[^']*)'?|(?:Bearer |Basic )?[^\s,;&<>""'{}\[\]]+)", Fast | RegexOptions.IgnoreCase);
    // A list or an object under a name in text: where it ends isn't known
    private static readonly Regex ListInText = new(@"""((?>(?:[^""\\]|\\.)*))""\s*:\s*[\[{]", Fast);
    // A URL's or a form's name=value, whose name may be percent-encoded
    private static readonly Regex PairInText = new(@"((?:^|[?&;\s])([^=&?;\s""<>]{1,200})=)[^&;\s""<>]+", Fast);
    // A page's field or meta tag
    private static readonly Regex FieldInText = new(@"(\bname=""([^""]*)""[^<>]*?\s(?:value|content)="")[^""]+", Fast);
    private static readonly Regex HashOrJwt = new(@"\$(?:2[abxy]|argon2id?)\$[^\s""'<>&]+|\bpbkdf2\$[^\s""'<>&]+|\beyJ[\w-]+\.[\w-]+\.[\w-]*", Fast);

    private readonly LinkedList<Dictionary<string, object?>> _entries = new();
    private volatile Dictionary<string, object?>? _lastCompile;

    /// <summary>What LynApp knows about a request besides the request and its response.</summary>
    public sealed class Details
    {
        /// <summary>kind (page, endpoint or rpc), pattern, handler and params; null when nothing matched.</summary>
        public Dictionary<string, object?>? Route { get; set; }
        public object? User { get; set; }
        public bool Impersonating { get; set; }
        /// <summary>The context values the page set or read.</summary>
        public Dictionary<string, object?> Context { get; set; } = new();
        public List<LynDb.QueryRecord> Queries { get; } = new();
        public string? Error { get; set; }
    }

    public void Record(LynRequest req, LynResponse res, double durationMs, Details d, ServerRegistry? functions)
    {
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        object routeParams = d.Route?.GetValueOrDefault("params") ?? new Dictionary<string, object?>();
        object query = QueryOf(req);
        CollectSecrets(query, null, secrets, 0);
        CollectSecrets(routeParams, null, secrets, 0);
        object? body = BodyOf(req, functions, secrets), rpc = null;
        if (body is Dictionary<string, object?> call && (call.ContainsKey("fn") || call.ContainsKey("batch"))) rpc = body;
        List<LynDb.QueryRecord> ran;
        lock (d.Queries) ran = d.Queries.ToList();

        var e = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(),
            ["time"] = Clock(),
            ["timestamp"] = Now(),
            ["method"] = req.Method,
            ["uri"] = RedactText(req.Path + (req.QueryString.Length == 0 ? "" : "?" + req.QueryString), secrets, 1024),
            ["path"] = Forget(req.Path, secrets),
            ["ip"] = req.ClientIp,
            ["status"] = res.Status,
            ["durationMs"] = Round(durationMs),
            ["memoryMb"] = Round(GC.GetTotalMemory(false) / 1048576.0),
            ["route"] = ForgetIn(Sanitize(d.Route), secrets),
            ["params"] = new Dictionary<string, object?>
            {
                ["query"] = ForgetIn(Sanitize(query), secrets), ["route"] = ForgetIn(Sanitize(routeParams), secrets),
                ["body"] = ForgetIn(body, secrets), ["rpc"] = ForgetIn(rpc, secrets)
            },
            ["headers"] = HeadersOf(req.Headers, secrets),
            ["context"] = new Dictionary<string, object?>
            {
                ["user"] = UserSummary(d.User), ["isImpersonating"] = d.Impersonating, ["values"] = ForgetIn(Sanitize(d.Context), secrets)
            },
            ["response"] = new Dictionary<string, object?>
            {
                ["status"] = res.Status, ["size"] = res.BodyBytes.Length, ["headers"] = HeadersOf(res.Headers, secrets), ["preview"] = Preview(res, secrets)
            },
            ["queryCount"] = ran.Count,
            ["totalSqlMs"] = Round(ran.Sum(q => q.DurationMs)),
            ["queries"] = ran.Take(MaxQueries).Select(q => new Dictionary<string, object?>
            {
                ["connection"] = q.Connection, ["sql"] = Statement(q.Sql, secrets), ["bindings"] = Bindings(q, secrets), ["rows"] = q.Rows,
                ["durationMs"] = Round(q.DurationMs), ["time"] = q.Time
            }).ToList(),
            ["error"] = d.Error is null ? null : Mask.Message(Forget(d.Error, secrets))
        };
        lock (_entries)
        {
            _entries.AddFirst(e);
            while (_entries.Count > MaxEntries) _entries.RemoveLast();
        }
    }

    private const int MaxSql = 100_000;

    /// <summary>A long statement is kept in part, and says so; a secret in it is taken out before that.</summary>
    private static string Statement(string sql, HashSet<string> secrets)
    {
        string whole = Mask.Secrets(Forget(sql, secrets)), kept = Mask.Cut(whole, MaxSql);
        return kept == whole ? whole : kept + " (cut at 100,000 characters)";
    }

    /// <summary>The recorded requests, newest first.</summary>
    public List<Dictionary<string, object?>> Entries()
    {
        lock (_entries) return _entries.ToList();
    }

    public void Clear()
    {
        lock (_entries) _entries.Clear();
    }

    public void RecordCompile(double durationMs, int compiledFiles, int totalFiles) => _lastCompile = new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["durationMs"] = Round(durationMs), ["compiledFiles"] = compiledFiles, ["totalFiles"] = totalFiles, ["time"] = Clock(), ["timestamp"] = Now()
    };

    public Dictionary<string, object?>? LastCompile() => _lastCompile;

    private static string Clock() => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    public static double Round(double ms) => Math.Round(ms, 2);

    private static object QueryOf(LynRequest req)
    {
        try { return req.Query().ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal); }
        catch (LynErrors.HttpError) { return new Dictionary<string, object?>(); } // too many of them
    }

    private static readonly string[] UserFields = { "id", "name", "fullName", "email", "role", "status" };

    private static Dictionary<string, object?>? UserSummary(object? user)
    {
        if (user is not Dictionary<string, object?> u) return null;
        u = Auth.LynAuth.WithId(u);
        var shown = UserFields.Where(u.ContainsKey).ToDictionary(k => k, k => Sanitize(u[k]), StringComparer.Ordinal);
        return shown.Count == 0 ? null : shown;
    }

    private static object? BodyOf(LynRequest req, ServerRegistry? functions, HashSet<string> secrets)
    {
        string ct = (req.Header("content-type") ?? "").ToLowerInvariant();
        if (req.RawBytes.Length == 0) return null;
        try
        {
            if (ct.StartsWith("multipart/form-data", StringComparison.Ordinal) || ct.Contains("application/x-www-form-urlencoded"))
            {
                var form = req.Form().ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal);
                CollectSecrets(form, null, secrets, 0);
                foreach (string name in req.Files.Keys) form[name] = "(file)";
                return Sanitize(form);
            }
            string raw = req.RawBody(), start = raw.TrimStart();
            if (start.Length == 0) return null;
            if (ct.Contains("json") || start[0] is '{' or '[')
            {
                object? parsed = null;
                try { parsed = LynJson.Parse(raw); }
                catch (Exception notJson) when (notJson is System.Text.Json.JsonException or LynErrors.HttpError) { /* searched as text */ }
                if (parsed is Dictionary<string, object?> or List<object?>)
                {
                    CollectSecrets(parsed, null, secrets, 0);
                    // Before anything is cut: a call's arguments are found by their position
                    if (parsed is Dictionary<string, object?> m && (m.ContainsKey("fn") || m.ContainsKey("batch"))) parsed = RedactCall(m, functions, secrets);
                    return Sanitize(parsed);
                }
            }
            return RedactText(raw, secrets, MaxBodyChars);
        }
        catch (LynErrors.HttpError)
        {
            return $"({req.RawBytes.Length} bytes that could not be read as {(ct.Length == 0 ? "text" : Cut(ct, 80))})";
        }
    }

    /// <summary>Text that has no keys to look at: the values of sensitive names in it, and what the request hid, are hidden.</summary>
    internal static string RedactText(string text, HashSet<string> secrets, int max)
    {
        // Some more than is shown, so that a value at the end isn't cut before it is recognized
        string s = Forget(text.Length > max * 2 ? text[..(max * 2)] : text, secrets);
        s = SecretInText.Replace(s, "$1" + Mask.Text);
        // "tokens": [... or "args": [... (those go by position): all that follows
        foreach (Match m in ListInText.Matches(s))
        {
            if (m.Groups[1].Value != "args" && !IsSensitiveKey(m.Groups[1].Value)) continue;
            s = s[..(m.Index + m.Length)] + Mask.Text;
            break;
        }
        s = PairInText.Replace(s, m => Mask.HoldsSecret(m.Value[m.Groups[1].Length..]) ? m.Groups[1].Value + Mask.Text : HideNamed(m)); // (next=/reset?token=... has one of its own)
        s = FieldInText.Replace(s, HideNamed);
        return Cut(Mask.Secrets(HashOrJwt.Replace(s, Mask.Text)), max);
    }

    private static string HideNamed(Match m) => IsSensitiveKey(WebUtility.UrlDecode(m.Groups[2].Value)) ? m.Groups[1].Value + Mask.Text : m.Value;

    /// <summary>Takes out the values hidden elsewhere in this request, however they are escaped (not ones so short that they are in every text).</summary>
    internal static string Forget(string text, HashSet<string> secrets)
    {
        if (secrets.Count == 0) return text;
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (string secret in secrets.Where(s => s.Length >= 4))
        {
            string json = LynJson.Stringify(secret);
            forms.UnionWith(new[] { secret, json[1..^1], WebUtility.UrlEncode(secret), Uri.EscapeDataString(secret), LynProject.EscHtml(secret) });
        }
        foreach (string form in forms.OrderByDescending(f => f.Length)) text = text.Replace(form, Mask.Text, StringComparison.Ordinal);
        return text;
    }

    /// <summary><see cref="Forget"/>, and the passwords of addresses, in every text of a sanitized value.</summary>
    private static object? ForgetIn(object? value, HashSet<string> secrets) => value switch
    {
        string s => Mask.Secrets(Forget(s, secrets)),
        Dictionary<string, object?> d => d.ToDictionary(kv => kv.Key, kv => ForgetIn(kv.Value, secrets), StringComparer.Ordinal),
        List<object?> list => list.Select(v => ForgetIn(v, secrets)).ToList(),
        _ when IsNumber(value) && secrets.Contains(NumberText(value!)) => Mask.Text,
        _ => value
    };

    private static bool IsNumber(object? v) => v is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static string NumberText(object number) => Convert.ToString(number, CultureInfo.InvariantCulture) ?? "";

    /// <summary>A secret's text: a string, or a number long enough to be one (a PIN, a card number).</summary>
    private static void Remember(object? value, HashSet<string> secrets)
    {
        string text = value is string s ? s : IsNumber(value) && NumberText(value!).Length >= 4 ? NumberText(value!) : "";
        if (text.Length > 0) secrets.Add(text);
    }

    private static object? Preview(LynResponse res, HashSet<string> secrets)
    {
        if (res.BodyBytes.Length == 0) return null;
        string ct = (res.Header("Content-Type") ?? "").ToLowerInvariant();
        if (ct.Contains("json") && res.BodyBytes.Length <= MaxParsedResponse)
        {
            try
            {
                if (LynJson.Parse(res.Body()) is { } parsed and (Dictionary<string, object?> or List<object?>)) return ForgetIn(Sanitize(parsed), secrets);
            }
            catch (System.Text.Json.JsonException) { /* shown as text */ }
        }
        if (!ct.Contains("json") && !ct.StartsWith("text/", StringComparison.Ordinal) && !ct.Contains("xml") && !ct.Contains("javascript")) return $"({res.BodyBytes.Length} bytes)";
        return RedactText(Encoding.UTF8.GetString(res.BodyBytes, 0, Math.Min(res.BodyBytes.Length, 4096)), secrets, 512);
    }

    /// <summary>
    /// Hides the arguments of {"fn": ..., "args": [...]} (and of each call of a batch) by the function's parameter
    /// names: the browser sends them by position, so nothing in the call says which one is a password.
    /// </summary>
    private static Dictionary<string, object?> RedactCall(Dictionary<string, object?> payload, ServerRegistry? functions, HashSet<string> secrets)
    {
        var call = new Dictionary<string, object?>(payload, StringComparer.Ordinal);
        if (call.GetValueOrDefault("batch") is List<object?> batch)
        {
            call["batch"] = batch.Select(c => c is Dictionary<string, object?> one ? RedactCall(one, functions, secrets) : c).ToList();
            return call;
        }
        if (call.GetValueOrDefault("args") is not List<object?> args) return call;
        var fn = call.GetValueOrDefault("fn") is string name ? functions?.Get(name) : null;
        // The request itself is a parameter that takes no argument
        var names = fn?.Params.Where(p => !p.Type.TrimEnd('?').EndsWith("LynRequest", StringComparison.Ordinal)).Select(p => p.Name).ToList() ?? new();
        call["args"] = args.Select((value, i) =>
        {
            // A function that isn't known can't be matched by name: keep nothing that could be a secret
            bool hide = fn is null ? value is string : names.Count > 0 && IsSensitiveKey(names[Math.Min(i, names.Count - 1)]);
            if (hide) Remember(value, secrets);
            return hide ? Mask.Text : value;
        }).ToList();
        return call;
    }

    private static List<object?> Bindings(LynDb.QueryRecord q, HashSet<string> secrets)
    {
        if (q.Bindings.Count == 0) return new();
        var columns = SqlPlaceholders.Columns(q.Sql, q.Bindings.Count);
        return q.Bindings.Take(100).Select((v, i) =>
        {
            bool hide = v is not null && columns[i].Any(c => IsSensitiveKey(c) || v is string && c == SqlPlaceholders.Unknown)
                || IsNumber(v) && secrets.Contains(NumberText(v!))
                || v is string s && (secrets.Contains(s) || PasswordHash.IsMatch(s));
            return hide ? Mask.Text : ForgetIn(Sanitize(v), secrets);
        }).ToList();
    }

    /// <summary>Notes the values under sensitive keys, to hide them again where SQL binds them.</summary>
    private static void CollectSecrets(object? value, string? key, HashSet<string> secrets, int depth)
    {
        if (depth > 6) return;
        if (value is Dictionary<string, object?> d) foreach (var kv in d) CollectSecrets(kv.Value, kv.Key, secrets, depth + 1);
        else if (value is Dictionary<string, string> t) foreach (var kv in t) CollectSecrets(kv.Value, kv.Key, secrets, depth + 1);
        else if (value is List<object?> list) foreach (var v in list) CollectSecrets(v, key, secrets, depth + 1);
        else if (key is not null && IsSensitiveKey(key)) Remember(value, secrets);
    }

    // Referer and Location have URLs
    private static Dictionary<string, object?> HeadersOf(Dictionary<string, string> headers, HashSet<string> secrets) =>
        headers.ToDictionary(kv => kv.Key, kv => (object?)(RedactHeaders.Contains(kv.Key) || IsSensitiveKey(kv.Key) ? Mask.Text : RedactText(kv.Value ?? "", secrets, 1024)), StringComparer.Ordinal);

    /// <summary>A copy that is safe to keep and to show: sensitive keys hidden, long and deep values cut.</summary>
    public static object? Sanitize(object? value, int depth = 0)
    {
        if (value is null or bool || IsNumber(value)) return value;
        if (value is string or char) return Mask.Query(Cut(value.ToString()!, 1024)); // (a field can be such an address too)
        if (value is byte[] bytes) return $"({bytes.Length} bytes)";
        if (value is DateTime or DateTimeOffset or Guid) return Convert.ToString(value, CultureInfo.InvariantCulture);
        if (depth > 6) return "…";
        if (value is IDictionary d)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry kv in d)
            {
                if (map.Count >= 100) { map["…"] = $"({d.Count - 100} more)"; break; }
                string k = Convert.ToString(kv.Key, CultureInfo.InvariantCulture) ?? "";
                map[k] = IsSensitiveKey(k) ? Mask.Text : Sanitize(kv.Value, depth + 1);
            }
            return map;
        }
        if (value is IEnumerable many)
        {
            var list = new List<object?>();
            foreach (var v in many)
            {
                if (list.Count >= 100) { list.Add("… (more)"); break; }
                list.Add(Sanitize(v, depth + 1));
            }
            return list;
        }
        return value.GetType().Name;
    }

    internal static bool IsSensitiveKey(string name)
    {
        string plain = string.Concat(name.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
        return RedactKeys.Any(plain.Contains) || Ssn.IsMatch(name);
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)] + "…";
}
