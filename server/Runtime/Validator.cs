using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LynServer.Runtime;

/// <summary>
/// Declarative input validator (`validate(data, rules)`) throwing HTTP 422 ValidationError with field errors.
/// </summary>
public static class Validator
{
    // Linear time whatever the input ("a@" followed by thousands of dots is quadratic for a backtracking engine)
    private static readonly Regex EmailRe = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private const int MaxEmailLength = 254; // RFC 5321

    /// <summary>Longest a "regex:" rule may take on one value; a value that takes longer is invalid.</summary>
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public static Dictionary<string, object?> Validate(
        Dictionary<string, object?>? data,
        Dictionary<string, string>? rules)
    {
        var input = data ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        var spec = rules ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var validated = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var kv in spec)
        {
            string field = kv.Key;
            string ruleStr = kv.Value ?? "";
            var ruleList = ruleStr.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            input.TryGetValue(field, out object? val);
            bool nullable = ruleList.Any(r => r.Equals("nullable", StringComparison.OrdinalIgnoreCase));
            bool missing = val is null || (val is string sv && string.IsNullOrWhiteSpace(sv));
            // With integer/numeric among the rules, min and max compare the number, not the text length
            bool numeric = ruleList.Any(r => NumericRules.Contains(RuleName(r)));

            if (nullable && missing)
            {
                validated[field] = val;
                continue;
            }

            foreach (string rawRule in ruleList)
            {
                if (rawRule.Equals("nullable", StringComparison.OrdinalIgnoreCase)) continue;
                int colon = rawRule.IndexOf(':');
                string rName = RuleName(rawRule);
                string rArg = colon >= 0 ? rawRule[(colon + 1)..].Trim() : "";

                string? err = CheckRule(field, val, missing, rName, rArg, input, numeric);
                if (err is not null)
                {
                    errors[field] = err;
                    break;
                }
            }

            if (!errors.ContainsKey(field) && input.ContainsKey(field))
            {
                validated[field] = val;
            }
        }

        if (errors.Count > 0)
            throw new LynErrors.ValidationError(errors);

        return validated;
    }

    private static readonly HashSet<string> NumericRules = new(StringComparer.Ordinal)
        { "int", "integer", "numeric", "number", "float", "double" };

    private static string RuleName(string rawRule)
    {
        int colon = rawRule.IndexOf(':');
        return (colon >= 0 ? rawRule[..colon] : rawRule).Trim().ToLowerInvariant();
    }

    private static double RuleNumber(string rule, string arg)
    {
        if (!double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || double.IsNaN(v))
            throw new ArgumentException($"Rule '{rule}' needs a number: {rule}:<n> (got '{arg}')");
        return v;
    }

    private static string? CheckRule(
        string field,
        object? val,
        bool missing,
        string rule,
        string arg,
        Dictionary<string, object?> all,
        bool numeric = false)
    {
        // A misspelt rule or argument is a programming error: fail loudly instead of silently passing
        if (rule is "min" or "max") RuleNumber(rule, arg);
        if (rule is "regex" && arg.Length == 0) throw new ArgumentException("Rule 'regex' needs a pattern: regex:<pattern>");
        if (!KnownRules.Contains(rule)) throw new ArgumentException($"Unknown validation rule: '{rule}'");

        if (rule == "required")
            return missing ? $"The {field} field is required." : null;

        if (missing) return null;

        string s = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";

        switch (rule)
        {
            case "string":
                return val is string ? null : $"The {field} must be a string.";
            case "int":
            case "integer":
                return TryInt(val, out _) ? null : $"The {field} must be an integer.";
            case "numeric":
            case "number":
            case "float":
            case "double":
                return TryDouble(val, out _) ? null : $"The {field} must be a number.";
            case "bool":
            case "boolean":
                return val is bool || s.ToLowerInvariant() is "true" or "false" or "1" or "0"
                    ? null : $"The {field} must be a boolean.";
            case "array":
            case "list":
                return val is IList ? null : $"The {field} must be a list.";
            case "email":
                return !HasLineBreak(s) && s.Trim().Length <= MaxEmailLength && EmailRe.IsMatch(s.Trim()) ? null : $"The {field} must be a valid email address.";
            case "url":
                return !HasLineBreak(s) && Uri.TryCreate(s.Trim(), UriKind.Absolute, out var uri)
                    && (uri.Scheme is "http" or "https")
                    ? null : $"The {field} must be a valid http(s) URL.";
            case "min":
            {
                double minVal = RuleNumber(rule, arg);
                if (numeric)
                    return !TryDouble(val, out double n) ? $"The {field} must be a number."
                        : n >= minVal ? null : $"The {field} must be at least {arg}.";
                if (val is string strVal)
                    return strVal.Length >= minVal ? null : $"The {field} must be at least {(int)minVal} characters.";
                if (val is ICollection col)
                    return col.Count >= minVal ? null : $"The {field} must have at least {(int)minVal} items.";
                if (TryDouble(val, out double num))
                    return num >= minVal ? null : $"The {field} must be at least {arg}.";
                return s.Length >= minVal ? null : $"The {field} must be at least {(int)minVal} characters.";
            }
            case "max":
            {
                double maxVal = RuleNumber(rule, arg);
                if (numeric)
                    return !TryDouble(val, out double n) ? $"The {field} must be a number."
                        : n <= maxVal ? null : $"The {field} may not be greater than {arg}.";
                if (val is string strVal)
                    return strVal.Length <= maxVal ? null : $"The {field} may not be greater than {(int)maxVal} characters.";
                if (val is ICollection col)
                    return col.Count <= maxVal ? null : $"The {field} may not have more than {(int)maxVal} items.";
                if (TryDouble(val, out double num))
                    return num <= maxVal ? null : $"The {field} may not be greater than {arg}.";
                return s.Length <= maxVal ? null : $"The {field} may not be greater than {(int)maxVal} characters.";
            }
            case "in":
            {
                var allowed = arg.Split(',', StringSplitOptions.TrimEntries);
                return allowed.Contains(s, StringComparer.Ordinal)
                    ? null : $"The selected {field} is invalid.";
            }
            case "not_in":
            {
                var denied = arg.Split(',', StringSplitOptions.TrimEntries);
                return !denied.Contains(s, StringComparer.Ordinal)
                    ? null : $"The selected {field} is invalid.";
            }
            case "regex":
                try { return Regex.IsMatch(s, s.EndsWith('\n') ? RealEnd(arg) : arg, RegexOptions.None, RegexTimeout) ? null : $"The {field} format is invalid."; }
                catch (RegexMatchTimeoutException) { return $"The {field} format is invalid."; }
            case "confirmed":
            {
                all.TryGetValue(field + "_confirmation", out object? conf);
                return Equals(Convert.ToString(conf, CultureInfo.InvariantCulture), s)
                    ? null : $"The {field} confirmation does not match.";
            }
            default:
                throw new ArgumentException($"Unknown validation rule: '{rule}'");
        }
    }

    private static readonly HashSet<string> KnownRules = new(StringComparer.Ordinal)
    {
        "required", "string", "int", "integer", "numeric", "number", "float", "double", "bool", "boolean",
        "array", "list", "email", "url", "min", "max", "in", "not_in", "regex", "confirmed",
    };

    /// <summary>Spaces around a number or an address are what people type; a line break never is, and ends a header or a line of a file early.</summary>
    private static bool HasLineBreak(string s) => s.AsSpan().IndexOfAny('\r', '\n') >= 0;

    /// <summary>The pattern with $ as the end of the value: .NET's $ also matches before a last line break. One that turns (?m) on keeps its own meaning.</summary>
    private static string RealEnd(string pattern)
    {
        if (Regex.IsMatch(pattern, @"\(\?[a-z]*m", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return pattern;
        var sb = new System.Text.StringBuilder(pattern.Length + 4);
        int depth = 0; // in [...], where $ is a character; a class can hold another: [a-z-[aeiou]]
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length) { sb.Append(c).Append(pattern[++i]); continue; }
            if (c == '$' && depth == 0) { sb.Append(@"\z"); continue; }
            sb.Append(c);
            if (c == '[' && (depth == 0 || pattern[i - 1] == '-'))
            {
                depth++;
                if (i + 1 < pattern.Length && pattern[i + 1] == '^') sb.Append(pattern[++i]);
                if (i + 1 < pattern.Length && pattern[i + 1] == ']') sb.Append(pattern[++i]); // the first ] is a character
            }
            else if (c == ']' && depth > 0) depth--;
        }
        return sb.ToString();
    }

    private static bool TryInt(object? val, out long result)
    {
        if (val is int i) { result = i; return true; }
        if (val is long l) { result = l; return true; }
        if (val is short s) { result = s; return true; }
        if (val is byte b) { result = b; return true; }
        string text = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
        result = 0;
        return !HasLineBreak(text) && long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private static bool TryDouble(object? val, out double result)
    {
        if (val is int or long or short or byte or float or double or decimal)
        {
            result = Convert.ToDouble(val, CultureInfo.InvariantCulture);
            return true;
        }
        // "NaN" and "Infinity" parse as doubles but are not numbers a form means
        string text = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
        result = 0;
        return !HasLineBreak(text) && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result)
            && double.IsFinite(result);
    }
}
