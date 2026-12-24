using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LynServer.Json;

/// <summary>
/// Clean JSON serialization &amp; deserialization returning native C# dictionaries and lists (never raw JsonElement).
/// </summary>
public static class LynJson
{
    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    public static string Quote(string? s)
    {
        if (s is null) return "null";
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private const long MaxSafe = 9007199254740991;

    /// <summary>
    /// A row with the whole numbers that JavaScript would round (past 9007199254740991, either way) as texts: large ids, for
    /// example. A <c>long</c> parameter of a server function takes such a text.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(row))]
    public static Dictionary<string, object?>? Exact(Dictionary<string, object?>? row) =>
        row?.ToDictionary(c => c.Key, c => c.Value switch
        {
            long n and (> MaxSafe or < -MaxSafe) => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ulong n and > MaxSafe => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            decimal n when n % 1 == 0 && n is > MaxSafe or < -MaxSafe => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => c.Value
        }, StringComparer.Ordinal);

    /// <summary>The rows as <see cref="Exact(Dictionary{string, object})"/> gives each.</summary>
    public static List<Dictionary<string, object?>> Exact(IEnumerable<Dictionary<string, object?>> rows) => rows.Select(r => Exact(r)).ToList();

    public static string Stringify(object? value, bool pretty = false)
    {
        var sb = new StringBuilder();
        WriteValue(sb, value, pretty ? 0 : -1);
        return sb.ToString();
    }

    private static void WriteValue(StringBuilder sb, object? value, int indent)
    {
        if (value is null)
        {
            sb.Append("null");
            return;
        }
        if (value.GetType() is { IsPrimitive: false } t && t != typeof(string) && Compiler.Host.Values is { } host) value = host.ToJson(value);
        switch (value)
        {
            case null: sb.Append("null"); return;
            case bool b:
                sb.Append(b ? "true" : "false");
                return;
            case string s:
                sb.Append(Quote(s));
                return;
            case char ch:
                sb.Append(Quote(ch.ToString()));
                return;
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            case float f:
                sb.Append(float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "null");
                return;
            case double d:
                sb.Append(double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "null");
                return;
            case decimal dec:
                sb.Append(dec.ToString(CultureInfo.InvariantCulture));
                return;
            case DateTime dt:
                sb.Append(Quote(dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
                return;
            case DateTimeOffset dto:
                sb.Append(Quote(dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
                return;
            case Guid g:
                sb.Append(Quote(g.ToString()));
                return;
            case Runtime.LynNode node:
                sb.Append(Quote(node.Html));
                return;
            case JsonElement je:
                WriteValue(sb, ConvertElement(je), indent);
                return;
            case IDictionary dict:
            {
                sb.Append('{');
                bool first = true;
                foreach (DictionaryEntry entry in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    if (indent >= 0)
                    {
                        sb.Append('\n').Append(' ', (indent + 1) * 2);
                    }
                    sb.Append(Quote(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""));
                    sb.Append(indent >= 0 ? ": " : ":");
                    WriteValue(sb, entry.Value, indent >= 0 ? indent + 1 : -1);
                }
                if (!first && indent >= 0)
                {
                    sb.Append('\n').Append(' ', indent * 2);
                }
                sb.Append('}');
                return;
            }
            case IEnumerable enumerable:
            {
                sb.Append('[');
                bool first = true;
                foreach (object? item in enumerable)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    if (indent >= 0)
                    {
                        sb.Append('\n').Append(' ', (indent + 1) * 2);
                    }
                    WriteValue(sb, item, indent >= 0 ? indent + 1 : -1);
                }
                if (!first && indent >= 0)
                {
                    sb.Append('\n').Append(' ', indent * 2);
                }
                sb.Append(']');
                return;
            }
            default:
                sb.Append(JsonSerializer.Serialize(value, indent >= 0 ? PrettyOptions : CompactOptions));
                return;
        }
    }

    public static object? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return ConvertElement(doc.RootElement);
    }

    private static readonly ConditionalWeakTable<object, string> RawNumbers = new();

    /// <summary>
    /// The text a parsed JSON number was written as ("1.10"), when it says more than the double it became; null
    /// otherwise. Lets a decimal parameter take the exact value.
    /// </summary>
    public static string? NumberText(object? parsed) =>
        parsed is not null && RawNumbers.TryGetValue(parsed, out string? raw) ? raw : null;

    /// <summary>The JSON string literal at the start of raw text ("\"a\": 1" gives "\"a\"").</summary>
    private static string LeadingString(string raw)
    {
        int i = 1;
        while (i < raw.Length && raw[i] != '"') i += raw[i] == '\\' ? 2 : 1;
        return raw[..Math.Min(raw.Length, i + 1)];
    }

    /// <summary>
    /// Decodes a JSON string literal whose \u escapes leave a lone surrogate half (System.Text.Json refuses to
    /// make a string of it): each lone half becomes U+FFFD, as in the browser's TextDecoder and PHP's json_decode
    /// with JSON_INVALID_UTF8_SUBSTITUTE.
    /// </summary>
    private static string DecodeLenient(string literal)
    {
        var sb = new StringBuilder(literal.Length);
        for (int i = 1; i < literal.Length - 1; i++)
        {
            char c = literal[i];
            if (c != '\\') { sb.Append(c); continue; }
            char e = literal[++i];
            switch (e)
            {
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    sb.Append((char)int.Parse(literal.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    i += 4;
                    break;
                default: sb.Append(e); break;
            }
        }
        // Pair up surrogates; a half without its partner is U+FFFD
        var outSb = new StringBuilder(sb.Length);
        for (int i = 0; i < sb.Length; i++)
        {
            char c = sb[i];
            if (char.IsHighSurrogate(c) && i + 1 < sb.Length && char.IsLowSurrogate(sb[i + 1])) { outSb.Append(c).Append(sb[++i]); }
            else if (char.IsSurrogate(c)) outSb.Append('\uFFFD');
            else outSb.Append(c);
        }
        return outSb.ToString();
    }

    public static Dictionary<string, object?> ParseObject(string? json)
    {
        var parsed = Parse(json);
        if (parsed is Dictionary<string, object?> dict) return dict;
        return new Dictionary<string, object?>(StringComparer.Ordinal);
    }

    public static List<object?> ParseArray(string? json)
    {
        var parsed = Parse(json);
        if (parsed is List<object?> list) return list;
        return new List<object?>();
    }

    public static object? ConvertElement(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.String:
                try { return el.GetString(); }
                catch (InvalidOperationException) { return DecodeLenient(el.GetRawText()); }
            case JsonValueKind.Number:
                if (el.TryGetInt64(out long l))
                {
                    return (l >= int.MinValue && l <= int.MaxValue) ? (object)(int)l : l;
                }
                if (el.TryGetDouble(out double d))
                {
                    object boxed = d;
                    string raw = el.GetRawText();
                    // Kept for decimal parameters: 1.10 binds as 1.10m, not as the double nearest to it
                    if (raw != d.ToString("R", CultureInfo.InvariantCulture)) RawNumbers.AddOrUpdate(boxed, raw);
                    return boxed;
                }
                return el.GetDecimal();
            case JsonValueKind.Object:
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in el.EnumerateObject())
                {
                    string name;
                    try { name = prop.Name; }
                    catch (InvalidOperationException) { name = DecodeLenient(LeadingString(prop.ToString())); }
                    map[name] = ConvertElement(prop.Value);
                }
                return map;
            }
            case JsonValueKind.Array:
            {
                var list = new List<object?>();
                foreach (var item in el.EnumerateArray())
                {
                    list.Add(ConvertElement(item));
                }
                return list;
            }
            default:
                return null;
        }
    }
}
