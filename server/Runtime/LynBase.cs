using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Db;
using LynServer.Env;
using LynServer.Events;
using LynServer.Queue;

namespace LynServer.Runtime;

/// <summary>
/// Base class extended by every compiled .lynfs file, providing idiomatic C# SSR helpers
/// mirroring runtime/cs.js (__pe.cs.*) 1:1 plus full-stack shortcuts (validate, db, env, config, dispatch, liveNotify).
/// </summary>
public abstract class LynBase
{
    public const string BlockedUrl = "about:invalid#lyn-blocked";

    private static readonly HashSet<string> BoolAttrs = new(StringComparer.OrdinalIgnoreCase)
    {
        "disabled", "checked", "selected", "readonly", "required",
        "multiple", "hidden", "open", "autofocus", "novalidate"
    };

    private static readonly HashSet<string> UrlAttrs = new(StringComparer.OrdinalIgnoreCase)
    {
        "href", "src", "action", "formaction", "xlink:href", "poster", "cite", "background",
        "data", "ping", "manifest", "codebase", "longdesc", "lowsrc", "dynsrc", "srcset", "imagesrcset"
    };

    // Where data:image/ URLs are kept: attributes that load an image, never ones the browser goes to (href, action)
    private static readonly HashSet<string> ImageAttrs = new(StringComparer.OrdinalIgnoreCase)
    {
        "src", "poster", "srcset", "imagesrcset", "lowsrc", "dynsrc"
    };

    private static readonly Regex AttrNameRe = new(@"^[A-Za-z_:][-A-Za-z0-9_:.]*\z", RegexOptions.Compiled);
    private static readonly Regex SafeDataImageRe = new(@"^data:image/(?:png|gif|jpe?g|webp|avif|bmp|x-icon);", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CamelCaseCssRe = new("([A-Z])", RegexOptions.Compiled);

    // --- Collection Literal Shortcuts ---

    protected static Dictionary<string, object?> dict(params object?[] kv) => _dict(kv);
    protected static Dictionary<string, object?> mapOf(params object?[] kv) => _dict(kv);
    protected static string encodeURIComponent(object? v) => Uri.EscapeDataString(str(v));

    protected static Dictionary<string, object?> _dict(params object?[] kv)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < kv.Length; i += 2)
        {
            string key = Convert.ToString(kv[i], CultureInfo.InvariantCulture) ?? "";
            map[key] = kv[i + 1];
        }
        return map;
    }

    protected static Dictionary<string, string> stringMap(params string[] kv)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < kv.Length; i += 2)
            map[kv[i]] = kv[i + 1];
        return map;
    }

    protected static List<object?> list(params object?[] items) => new(items);
    protected static List<T> listOf<T>(params T[] items) => new(items);

    // --- Core JSX & Rendering Helpers ---

    protected static LynNode rawHtml(string? html) => new(html);

    protected static LynNode renderComponent(string name, Dictionary<string, object?> props) =>
        LynProject.RenderActiveComponent(name, props);

    protected static LynNode renderComponent(MarkupPlace before, string name, Dictionary<string, object?> props)
    {
        var node = LynProject.RenderActiveComponent(name, props);
        LynSourceMap.Render(before);
        return node;
    }

    protected static string _esc(object? val)
    {
        if (val is null or bool) return "";
        if (val is LynNode node) return node.Html;
        string s = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
        return s.Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&#39;");
    }

    protected static string _attrEsc(object? val)
    {
        if (val is null) return "";
        string s = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
        return s.Replace("&", "&amp;")
                .Replace("\"", "&quot;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;");
    }

    /// <summary>A condition the server decides for the browser's code; null when it fails (as it would have when that code ran here).</summary>
    protected static bool? _decide(Func<bool?> cond)
    {
        var before = LynSourceMap.Render(default);
        try { return cond(); }
        catch (Exception) { return null; }
        finally { LynSourceMap.Render(before); }
    }

    /// <summary>Notes that html, which marks something the browser updates, was rendered.</summary>
    protected static string _seen(HashSet<string> seen, string mark, string html)
    {
        seen.Add(mark);
        return html;
    }

    /// <summary>Says which line of the .lynfs file is rendered next, and gives what it was before; the call it is an argument of puts that back.</summary>
    protected static MarkupPlace _at(int line, string cls, [System.Runtime.CompilerServices.CallerMemberName] string member = "") =>
        LynSourceMap.Render(new MarkupPlace(cls, member, line));

    /// <summary>A value that was read at a line of markup (see <see cref="_at"/>).</summary>
    protected static object? _was(MarkupPlace before, object? val)
    {
        LynSourceMap.Render(before);
        return val;
    }

    protected static string _renderChild(MarkupPlace before, object? val)
    {
        string html = _renderChild(val);
        LynSourceMap.Render(before);
        return html;
    }

    protected static string _renderChild(object? val)
    {
        if (val is null or bool) return "";
        if (val is LynNode node) return node.Html;
        if (val is IEnumerable en && val is not string)
        {
            var sb = new StringBuilder();
            foreach (object? item in en) sb.Append(_renderChild(item));
            return sb.ToString();
        }
        return _esc(val);
    }

    /// <summary>
    /// srcset / imagesrcset: each candidate is "URL [descriptor]"; one unsafe URL blanks the whole list.
    /// </summary>
    public static string SanitizeSrcset(string? srcset)
    {
        if (srcset is null) return "";
        foreach (string candidate in srcset.Split(','))
        {
            string first = candidate.Trim().Split(new[] { ' ', '\t', '\n', '\f', '\r' }, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (SanitizeUrl(first, "src") == BlockedUrl) return BlockedUrl;
        }
        return srcset;
    }

    public static string SanitizeUrl(string? url) => SanitizeUrl(url, null);

    /// <summary>
    /// The URL, or the blocked placeholder when its scheme could run script (javascript:, vbscript:) or open a page
    /// of its own (data: other than data:image/ on an attribute that loads an image).
    /// </summary>
    public static string SanitizeUrl(string? url, string? attr)
    {
        if (url is null) return "";
        if (attr is not null && (attr.Equals("srcset", StringComparison.OrdinalIgnoreCase) || attr.Equals("imagesrcset", StringComparison.OrdinalIgnoreCase)))
            return SanitizeSrcset(url);
        var sb = new StringBuilder(url.Length);
        foreach (char c in url)
            if (c > 0x20 && c != 0x7f) sb.Append(c);
        string compact = sb.ToString().ToLowerInvariant();
        if (compact.StartsWith("javascript:", StringComparison.Ordinal) || compact.StartsWith("vbscript:", StringComparison.Ordinal))
            return BlockedUrl;
        if (compact.StartsWith("data:", StringComparison.Ordinal)
            && (!SafeDataImageRe.IsMatch(compact) || (attr is not null && !ImageAttrs.Contains(attr))))
            return BlockedUrl;
        return url;
    }

    /// <summary>What stands in a &lt;textarea value={...}&gt;. A browser leaves out the first line break after the tag, so one that is the
    /// value's own comes twice.</summary>
    protected static string _areaText(object? val)
    {
        string text = _esc(_valueText(val));
        return text.StartsWith('\n') || text.StartsWith('\r') ? "\n" + text : text;
    }

    /// <summary>A value={...} as the browser's code writes it: true is 1.</summary>
    private static string _valueText(object? val) =>
        val is true ? "1" : val is null or false ? "" : Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";

    private static readonly Regex OptionRe = new(@"<option\b([^>]*)>(.*?)(?=</option>|<option\b|</select>|</optgroup>|\z)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex SelectedRe = new(@"\sselected(?:=""[^""]*"")?(?=[\s>/]|\z)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OptionValueRe = new(@"\svalue=""([^""]*)""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TagRe = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex BlanksRe = new("[ \\t\\n\\f\\r]+", RegexOptions.Compiled); // as a browser reads an option's text

    /// <summary>What stands in a &lt;select value={...}&gt;: the option of that value is marked (each one of them, for a list), no other.</summary>
    protected static string _options(object? val, string html)
    {
        bool many = val is IEnumerable and not string;
        var wanted = many ? ((IEnumerable)val!).Cast<object?>().Select(_valueText).ToList() : new List<string> { _valueText(val) };
        bool found = false;
        return OptionRe.Replace(html, m =>
        {
            string attrs = SelectedRe.Replace(m.Groups[1].Value, "");
            var own = OptionValueRe.Match(attrs);
            string value = System.Net.WebUtility.HtmlDecode(own.Success ? own.Groups[1].Value : BlanksRe.Replace(TagRe.Replace(m.Groups[2].Value, ""), " ").Trim(' '));
            if ((many || !found) && wanted.Contains(value))
            {
                found = true;
                attrs += " selected";
            }
            return $"<option{attrs}>{m.Groups[2].Value}";
        });
    }

    protected static string _renderAttr(string name, object? val)
    {
        if (val is null || name is "html" or "key" or "permission") return "";
        string attr = name == "className" ? "class" : (name == "htmlFor" ? "for" : name);
        if (!AttrNameRe.IsMatch(attr)) return "";
        string lowerName = attr.ToLowerInvariant();
        if (lowerName.StartsWith("on", StringComparison.Ordinal) || lowerName == "srcdoc") return "";
        if (BoolAttrs.Contains(lowerName)) return truthy(val) ? $" {attr}" : "";
        if (val is bool b)
        {
            if (lowerName is "draggable" or "spellcheck" or "contenteditable" || lowerName.StartsWith("aria-", StringComparison.Ordinal))
                return $" {attr}=\"{(b ? "true" : "false")}\"";
            return b ? $" {attr}=\"true\"" : "";
        }
        if (lowerName == "style" && val is IDictionary styleDict)
        {
            var parts = new List<string>();
            foreach (DictionaryEntry e in styleDict)
            {
                if (e.Value is null or false) continue;
                string k = CamelCaseCssRe.Replace(Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "", "-$1").ToLowerInvariant();
                parts.Add($"{_cssEsc(k)}: {_cssEsc(Convert.ToString(e.Value, CultureInfo.InvariantCulture) ?? "")}");
            }
            return parts.Count == 0 ? "" : $" style=\"{_attrEsc(string.Join("; ", parts))}\"";
        }
        if (UrlAttrs.Contains(lowerName))
            return $" {attr}=\"{_attrEsc(SanitizeUrl(Convert.ToString(val, CultureInfo.InvariantCulture), lowerName))}\"";
        return $" {attr}=\"{_attrEsc(val)}\"";
    }

    private static readonly Regex CssBreakRe = new(@"\\[\s\S]?|[;{}]", RegexOptions.Compiled);

    // As runtime/lyn.js cssEscape: a value can't end its declaration and add others ("red;position:fixed;inset:0")
    private static string _cssEsc(string css) => CssBreakRe.Replace(css, m => m.Length == 2 ? m.Value : "\\" + m.Value);

    protected static T _prop<T>(Dictionary<string, object?>? props, string name, T defVal)
    {
        if (props is null || !props.TryGetValue(name, out object? raw)) return defVal;
        if (raw is null) return defVal;
        if (raw is T typed) return typed;
        try
        {
            object? coerced = ServerRegistry.Coerce(raw, typeof(T), name);
            return coerced is null ? defVal : (T)coerced;
        }
        catch (LynErrors.HttpError) when (typeof(T) == typeof(string))
        {
            return (T)(object)(Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "");
        }
    }

    protected static T _contextGet<T>(string key, T defVal)
    {
        var ctx = ComponentContext.Current;
        if (ctx is null) return defVal;
        if (!ctx.ContextStore.Has(key)) ctx.ContextStore.Set(key, defVal);
        object? val = ctx.ContextStore.Get(key, defVal);
        if (val is T typed) return typed;
        return defVal;
    }

    protected static Dictionary<string, object?> _liveSpec(string channel, string? rpc, List<object?>? args)
    {
        var ctx = ComponentContext.Current;
        long cur = ctx?.LiveFrom ?? LiveHub.Global.Cursor;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["channels"] = new List<object?> { channel },
            ["rpc"] = rpc,
            ["args"] = args ?? new List<object?>(),
            ["cursor"] = cur
        };
    }

    protected static Dictionary<string, object?> _liveSpecMany(List<string> tracked, string fallbackChannel, string? rpc, List<object?>? args)
    {
        var ctx = ComponentContext.Current;
        long cur = ctx?.LiveFrom ?? LiveHub.Global.Cursor;
        var chs = tracked.Count > 0
            ? tracked.Cast<object?>().ToList()
            : new List<object?> { fallbackChannel };
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["channels"] = chs,
            ["rpc"] = rpc,
            ["args"] = args ?? new List<object?>(),
            ["cursor"] = cur
        };
    }

    // --- Idiomatic Stdlib Helpers (1:1 parity with runtime/cs.js __pe.cs.*) ---

    protected static bool truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        int i => i != 0,
        long l => l != 0,
        double d => d != 0.0 && !double.IsNaN(d),
        float f => f != 0f && !float.IsNaN(f),
        decimal m => m != 0m,
        string s => s.Length > 0,
        _ => true
    };

    // A list or dict is its JSON text (as runtime/cs.js toStr), never a CLR type name
    protected static string str(object? v) => v switch
    {
        null => "",
        string s => s,
        System.Collections.IDictionary or System.Collections.IList => Json.LynJson.Stringify(v),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };

    // A number as it is, true 1 and false 0, a decimal string (" 5 ", ".5", "1e3") its value, anything else 0; NaN is 0
    // (as runtime/cs.js num)
    protected static double num(object? v)
    {
        if (v is bool b) return b ? 1 : 0;
        double d;
        if (v is int or long or short or byte or float or double or decimal)
            d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
        else if (!double.TryParse(str(v).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
            return 0.0;
        return double.IsNaN(d) ? 0.0 : d;
    }

    protected static int toInt(object? v) => (int)Math.Truncate(num(v));
    protected static double toDouble(object? v) => num(v);
    protected static int ceilDiv(object? a, object? b)
    {
        int d = toInt(b);
        return d <= 0 ? 0 : (int)Math.Ceiling(toInt(a) / (double)d);
    }

    protected static bool eq(object? a, object? b)
    {
        if (Equals(a, b)) return true;
        return a is not null && b is not null && str(a) == str(b);
    }

    protected static bool ne(object? a, object? b) => !eq(a, b);

    protected static object? get(object? obj, object? key, object? fallback = null)
    {
        if (obj is null) return fallback;
        if (obj is IDictionary d)
        {
            if (key is not null && d.Contains(key)) return d[key] ?? fallback;
            string ks = str(key);
            if (d.Contains(ks)) return d[ks] ?? fallback;
            return fallback;
        }
        if (obj is IList list)
        {
            int idx = toInt(key);
            return idx >= 0 && idx < list.Count ? list[idx] : fallback;
        }
        return fallback;
    }

    protected static int size(object? v) => v switch
    {
        null => 0,
        string s => s.Length,
        ICollection col => col.Count,
        _ => 0
    };

    protected static int len(object? v) => size(v);
    protected static bool isEmpty(object? v) => size(v) == 0;
    protected static string upper(object? s) => str(s).ToUpperInvariant();
    protected static string lower(object? s) => str(s).ToLowerInvariant();
    protected static string trim(object? s) => str(s).Trim();

    protected static bool contains(object? haystack, object? needle)
    {
        if (haystack is IEnumerable en && haystack is not string)
        {
            foreach (object? item in en) if (eq(item, needle)) return true;
            return false;
        }
        return str(haystack).Contains(str(needle), StringComparison.Ordinal);
    }

    protected static bool startsWith(object? s, object? prefix) => str(s).StartsWith(str(prefix), StringComparison.Ordinal);
    protected static bool endsWith(object? s, object? suffix) => str(s).EndsWith(str(suffix), StringComparison.Ordinal);
    protected static string replace(object? s, object? oldVal, object? newVal) => str(s).Replace(str(oldVal), str(newVal), StringComparison.Ordinal);

    protected static string substring(object? s, int start, int? length = null)
    {
        string text = str(s);
        int a = Math.Clamp(start, 0, text.Length);
        if (length is null) return text[a..];
        int l = Math.Clamp(length.Value, 0, text.Length - a);
        return text.Substring(a, l);
    }

    protected static string join(string sep, IEnumerable? items)
    {
        if (items is null) return "";
        var parts = new List<string>();
        foreach (object? x in items) parts.Add(str(x));
        return string.Join(sep, parts);
    }

    protected static List<string> split(object? s, string sep) => str(s).Split(sep).ToList();

    protected static List<R> map<T, R>(IEnumerable<T>? items, Func<T, R> fn) =>
        items is null ? new List<R>() : items.Select(fn).ToList();

    protected static List<R> map<T, R>(IEnumerable<T>? items, Func<T, int, R> fn) =>
        items is null ? new List<R>() : items.Select(fn).ToList();

    protected static List<T> filter<T>(IEnumerable<T>? items, Func<T, bool> pred) =>
        items is null ? new List<T>() : items.Where(pred).ToList();

    protected static T? find<T>(IEnumerable<T>? items, Func<T, bool> pred)
    {
        if (items is null) return default;
        foreach (var item in items) if (pred(item)) return item;
        return default;
    }

    protected static bool any<T>(IEnumerable<T>? items, Func<T, bool>? pred = null) =>
        items is not null && (pred is null ? items.Any() : items.Any(pred));

    protected static bool all<T>(IEnumerable<T>? items, Func<T, bool> pred) =>
        items is null || items.All(pred);

    protected static int count<T>(IEnumerable<T>? items, Func<T, bool>? pred = null) =>
        items is null ? 0 : (pred is null ? items.Count() : items.Count(pred));

    protected static List<T> sort<T>(IEnumerable<T>? items)
    {
        if (items is null) return new List<T>();
        var copy = items.ToList();
        copy.Sort((a, b) => string.Compare(str(a), str(b), StringComparison.Ordinal));
        return copy;
    }

    protected static List<T> sortBy<T>(IEnumerable<T>? items, string key, bool desc = false)
    {
        if (items is null) return new List<T>();
        var copy = items.ToList();
        int sign = desc ? -1 : 1;
        copy.Sort((x, y) =>
        {
            object? a = get(x, key);
            object? b = get(y, key);
            int cmp;
            if (IsNumericValue(a) && IsNumericValue(b))
                cmp = num(a).CompareTo(num(b));
            else
                cmp = string.Compare(str(a).ToLowerInvariant(), str(b).ToLowerInvariant(), StringComparison.Ordinal);
            return sign * cmp;
        });
        return copy;
    }

    private static bool IsNumericValue(object? v) =>
        v is int or long or short or byte or float or double or decimal
        || (v is string s && !string.IsNullOrWhiteSpace(s) && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _));

    protected static List<T> reverse<T>(IEnumerable<T>? items)
    {
        if (items is null) return new List<T>();
        var copy = items.ToList();
        copy.Reverse();
        return copy;
    }

    protected static List<T> concat<T>(IEnumerable<T>? items, T item)
    {
        var copy = items is null ? new List<T>() : items.ToList();
        copy.Add(item);
        return copy;
    }

    protected static List<T> concat<T>(IEnumerable<T>? a, IEnumerable<T>? b)
    {
        var copy = a is null ? new List<T>() : a.ToList();
        if (b is not null) copy.AddRange(b);
        return copy;
    }

    protected static List<T> slice<T>(IEnumerable<T>? items, int from, int? to = null)
    {
        if (items is null) return new List<T>();
        var list = items.ToList();
        int a = Math.Clamp(from, 0, list.Count);
        int b = to is null ? list.Count : Math.Clamp(to.Value, a, list.Count);
        return list.GetRange(a, b - a);
    }

    protected static List<int> range(int from, int to)
    {
        var outList = new List<int>();
        for (int i = from; i <= to; i++) outList.Add(i);
        return outList;
    }

    protected static List<T> unique<T>(IEnumerable<T>? items)
    {
        var outList = new List<T>();
        if (items is null) return outList;
        foreach (var item in items)
            if (!outList.Any(x => eq(x, item))) outList.Add(item);
        return outList;
    }

    protected static List<object?> flatten(IEnumerable? items)
    {
        var outList = new List<object?>();
        if (items is null) return outList;
        foreach (object? item in items)
        {
            if (item is IEnumerable en && item is not string)
                foreach (object? sub in en) outList.Add(sub);
            else
                outList.Add(item);
        }
        return outList;
    }

    protected static List<List<T>> chunk<T>(IEnumerable<T>? items, int sz)
    {
        var outList = new List<List<T>>();
        if (items is null) return outList;
        var list = items.ToList();
        int step = Math.Max(1, sz);
        for (int i = 0; i < list.Count; i += step)
            outList.Add(list.GetRange(i, Math.Min(step, list.Count - i)));
        return outList;
    }

    protected static List<string> keys(IDictionary? map)
    {
        var outList = new List<string>();
        if (map is not null) foreach (object k in map.Keys) outList.Add(str(k));
        return outList;
    }

    protected static List<object?> values(IDictionary? map)
    {
        var outList = new List<object?>();
        if (map is not null) foreach (object? v in map.Values) outList.Add(v);
        return outList;
    }

    // min(1, 5, 3), or min(list): one list argument gives its items (as runtime/cs.js)
    protected static double min(params object?[] args) => NumArgs(args) is var xs && xs.Count == 0 ? 0 : xs.Min(num);
    protected static double max(params object?[] args) => NumArgs(args) is var xs && xs.Count == 0 ? 0 : xs.Max(num);
    private static List<object?> NumArgs(object?[] args) =>
        args.Length == 1 && args[0] is IEnumerable items && args[0] is not string ? items.Cast<object?>().ToList() : args.ToList();
    protected static double sum(IEnumerable? items)
    {
        if (items is null) return 0;
        double acc = 0;
        foreach (object? x in items) acc += num(x);
        return acc;
    }
    protected static double sum<T>(IEnumerable<T>? items, Func<T, object?> fn) =>
        items is null ? 0 : items.Sum(x => num(fn(x)));

    protected static double abs(object? v) => Math.Abs(num(v));
    protected static double round(object? v, int digits = 0) => Math.Round(num(v), digits, MidpointRounding.AwayFromZero);
    protected static int floor(object? v) => (int)Math.Floor(num(v));
    protected static int ceil(object? v) => (int)Math.Ceiling(num(v));
    protected static string formatNumber(object? v, int decimals = 2) =>
        num(v).ToString("N" + Math.Max(0, decimals), CultureInfo.InvariantCulture);

    protected static Dictionary<string, object?> withKey(Dictionary<string, object?>? m, string key, object? value)
    {
        var copy = m is null ? new Dictionary<string, object?>(StringComparer.Ordinal) : new Dictionary<string, object?>(m, StringComparer.Ordinal);
        copy[key] = value;
        return copy;
    }

    protected static List<T> without<T>(IEnumerable<T>? items, object? item) =>
        items is null ? new List<T>() : items.Where(v => !eq(v, item)).ToList();

    protected static Dictionary<string, string> fieldErrors(Exception? ex) =>
        ex is LynErrors.ValidationError ve ? new Dictionary<string, string>(ve.Errors, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);

    // --- Z-Index, Permissions, Full-Stack Shortcuts ---

    protected static int zIndex(string layer = "base", int offset = 0) => ZIndex.Get(layer, offset);
    protected static int zIndexNext(string layer = "modal") => ZIndex.Next(layer);
    protected static object? zIndexRelease(string layer, int val) => ZIndex.Release(layer, val);

    protected static bool isAllowed(string permission) => Permissions.Allowed(permission);
    protected static bool is_allowed(string permission) => Permissions.Allowed(permission);

    protected static Dictionary<string, object?> validate(Dictionary<string, object?> data, Dictionary<string, string> rules) =>
        Validator.Validate(data, rules);

    protected static LiveHub.LiveEvent liveNotify(string channel, object? payload = null) =>
        (ComponentContext.Current?.LiveHub ?? LiveHub.Global).Notify(channel, payload);

    protected static string dispatch(string jobName, Dictionary<string, object?>? payload = null, long delaySeconds = 0, int priority = 0, string? uniqueKey = null) =>
        LynQueue.Dispatch(jobName, payload, delaySeconds, priority, uniqueKey);

    protected static string dispatchJob(string jobName, Dictionary<string, object?>? payload = null, long delaySeconds = 0) =>
        LynQueue.Dispatch(jobName, payload, delaySeconds);

    protected static Dictionary<string, object?>? jobProgress(string jobId) => LynQueue.Progress(jobId);

    protected static string? env(string key, string? fallback = null) => LynEnv.Get(key, fallback);
    protected static object? config(string key, object? fallback = null) => LynConfig.Get(key, fallback);
    protected static LynDb.Query db(string tableName) => LynDb.Table(tableName);
    protected static void emitEvent(string name, object? payload = null) => LynEvents.Emit(name, payload);
    protected static void navigate(string url, Dictionary<string, object?>? opts = null) => Page.redirect(url);
}
