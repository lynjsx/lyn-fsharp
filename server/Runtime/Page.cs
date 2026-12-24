namespace LynServer.Runtime;

/// <summary>
/// Request-scoped reactive Page metadata helper (title, meta, head, path, status, headers, redirect).
/// </summary>
public static class Page
{
    public sealed class PageState
    {
        public string? Title { get; set; }
        /// <summary>The page has said its title: a layout around it can't change it any more.</summary>
        public bool TitleKept { get; set; }
        public string CurrentPath { get; set; } = "/";
        public int Status { get; set; } = 200;
        public bool IsNotFound { get; set; }
        public string? RedirectUrl { get; set; }
        public int RedirectStatus { get; set; } = 302;
        /// <summary>Set by redirectExternal: the target may be another site.</summary>
        public bool RedirectExternal { get; set; }
        public Dictionary<string, string> Query { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> HeadTags { get; } = new();
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly AsyncLocal<PageState?> Current = new();

    public static PageState? State => Current.Value;

    public static T WithPage<T>(string path, Func<PageState, T> action) =>
        WithPage(path, null, action);

    public static T WithPage<T>(string path, Dictionary<string, string>? query, Func<PageState, T> action)
    {
        var prev = Current.Value;
        var st = new PageState { CurrentPath = string.IsNullOrEmpty(path) ? "/" : path };
        if (query is not null)
            foreach (var kv in query) st.Query[kv.Key] = kv.Value;
        Current.Value = st;
        try
        {
            return action(st);
        }
        finally
        {
            Current.Value = prev;
        }
    }

    public static string query(string key, string fallback = "") =>
        Current.Value is { } st && st.Query.TryGetValue(key, out string? v) ? v : fallback;

    public static string Query(string key, string fallback = "") => query(key, fallback);

    public static void notFound()
    {
        if (Current.Value is { } st)
        {
            st.Status = 404;
            st.IsNotFound = true;
        }
    }

    public static void NotFound() => notFound();

    public static string path => Current.Value?.CurrentPath ?? "/";

    public static string Path() => path;

    public static void title(string? value)
    {
        if (Current.Value is { TitleKept: false } st) st.Title = value;
    }

    public static void Title(string? value) => title(value);

    public static void meta(string name, string content, bool isProperty = false)
    {
        if (Current.Value is { } st)
        {
            string attr = isProperty ? "property" : "name";
            st.HeadTags.Add($"<meta {attr}=\"{Esc(name)}\" content=\"{Esc(content)}\" />");
        }
    }

    public static void Meta(string name, string content, bool isProperty = false) => meta(name, content, isProperty);

    public static void head(string? html)
    {
        if (Current.Value is { } st && !string.IsNullOrWhiteSpace(html))
        {
            st.HeadTags.Add(html);
        }
    }

    public static void Head(string? html) => head(html);

    public static void status(int code)
    {
        if (Current.Value is { } st) st.Status = code;
    }

    public static void Status(int code) => status(code);

    public static void header(string name, string value)
    {
        if (Current.Value is { } st && !string.IsNullOrWhiteSpace(name))
        {
            st.Headers[name] = value;
        }
    }

    public static void Header(string name, string value) => header(name, value);

    public static void redirect(string url, int statusCode = 302)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!IsSafeRedirectUrl(url))
            throw new LynErrors.HttpError("Unsafe redirect URL", 400);
        if (Current.Value is { } st)
        {
            st.RedirectUrl = url;
            st.RedirectStatus = statusCode;
            st.RedirectExternal = false;
        }
    }

    /// <summary>
    /// Page.redirect stays on this site: a local path, or an absolute URL for this request's own host or a host in
    /// lyn.json "redirect_hosts" (anything else is sent to "/" and logged). Use redirectExternal to leave on purpose. An
    /// address with a space in front or a control character anywhere is refused: browsers drop those, so " //evil.example"
    /// is another site.
    /// </summary>
    public static void Redirect(string url, int statusCode = 302) => redirect(url, statusCode);

    /// <summary>Redirects to another site on purpose (http/https only).</summary>
    public static void redirectExternal(string url, int statusCode = 302)
    {
        string trimmed = (url ?? "").Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || HasUnsafeChars(trimmed))
            throw new LynErrors.HttpError("Unsafe redirect URL", 400);
        if (Current.Value is { } st)
        {
            st.RedirectUrl = trimmed;
            st.RedirectStatus = statusCode;
            st.RedirectExternal = true;
        }
    }

    public static void RedirectExternal(string url, int statusCode = 302) => redirectExternal(url, statusCode);

    /// <summary>
    /// Redirects strictly to a same-origin local path (refuses scheme-relative //evil.com, external URLs, and javascript:).
    /// </summary>
    public static void redirectLocal(string? target, string fallback = "/", int statusCode = 302)
    {
        string safe = SanitizeLocalPath(target, fallback);
        redirect(safe, statusCode);
    }

    public static void RedirectLocal(string? target, string fallback = "/", int statusCode = 302) =>
        redirectLocal(target, fallback, statusCode);

    public static string SanitizeLocalPath(string? target, string fallback = "/")
    {
        if (string.IsNullOrWhiteSpace(target)) return fallback;
        // Not trimmed first: a browser drops spaces and control characters before an address, and then " /x" may be anything
        if (HasUnsafeChars(target) || !target.StartsWith('/') || target.StartsWith("//", StringComparison.Ordinal)) return fallback;
        return target;
    }

    // Browsers read "\" as "/" in URLs ("/\evil.example" is "//evil.example") and drop tabs and newlines
    private static bool HasUnsafeChars(string url)
    {
        foreach (char c in url)
            if (c < 0x20 || c == 0x7f || c == '\\') return true;
        return false;
    }

    public static bool IsSafeRedirectUrl(string url)
    {
        if (HasUnsafeChars(url)) return false;
        if (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)) return true;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static string Esc(string s) =>
        s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
}
