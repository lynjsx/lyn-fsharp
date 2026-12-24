using System.Collections.Concurrent;

namespace LynServer.Runtime;

/// <summary>
/// Request-wide shared context() store with global policy definitions (serverOnly, allow, guard, strict).
/// </summary>
public sealed class ContextStore
{
    public sealed class Policy
    {
        public string Key { get; }
        public object? DefaultValue { get; }
        public bool ServerOnly { get; }
        public Func<object?, bool>? Guard { get; }
        public HashSet<string>? AllowedKeys { get; }

        public Policy(string key, object? defaultValue, bool serverOnly, Func<object?, bool>? guard, IEnumerable<string>? allow)
        {
            Key = key;
            DefaultValue = defaultValue;
            ServerOnly = serverOnly;
            Guard = guard;
            AllowedKeys = allow is not null ? new HashSet<string>(allow, StringComparer.Ordinal) : null;
        }
    }

    private static readonly ConcurrentDictionary<string, Policy> Policies = new(StringComparer.Ordinal);
    private static volatile bool _strictMode;

    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

    public static void Strict(bool enabled = true) => _strictMode = enabled;

    public static void Define(
        string key,
        object? defaultValue = null,
        bool serverOnly = false,
        Func<object?, bool>? guard = null,
        IEnumerable<string>? allow = null)
    {
        Policies[key] = new Policy(key, defaultValue, serverOnly, guard, allow);
    }

    public static void ResetPolicies()
    {
        Policies.Clear();
        _strictMode = false;
    }

    /// <summary>A copy of everything in the store, for Studio's profiler.</summary>
    internal Dictionary<string, object?> All() => new(_values, StringComparer.Ordinal);

    public bool Has(string key) => _values.ContainsKey(key);

    public object? Get(string key, object? fallback = null)
    {
        if (_strictMode && !Policies.ContainsKey(key))
            throw new LynErrors.HttpError($"Context key '{key}' is not defined (strict mode)", 500);

        if (_values.TryGetValue(key, out var val)) return val;
        if (Policies.TryGetValue(key, out var pol)) return pol.DefaultValue ?? fallback;
        return fallback;
    }

    public void Set(string key, object? value)
    {
        if (_strictMode && !Policies.ContainsKey(key))
            throw new LynErrors.HttpError($"Context key '{key}' is not defined (strict mode)", 500);
        _values[key] = value;
    }

    public Dictionary<string, object?> ClientSnapshot(object? user = null)
    {
        var outMap = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kv in _values)
        {
            if (Policies.TryGetValue(kv.Key, out var pol))
            {
                if (pol.ServerOnly) continue;
                if (pol.Guard is not null && !pol.Guard(user)) continue;
                if (pol.AllowedKeys is not null && kv.Value is Dictionary<string, object?> dict)
                {
                    var filtered = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var dk in pol.AllowedKeys)
                    {
                        if (dict.TryGetValue(dk, out var dv)) filtered[dk] = dv;
                    }
                    outMap[kv.Key] = filtered;
                    continue;
                }
            }
            outMap[kv.Key] = kv.Value;
        }
        return outMap;
    }
}
