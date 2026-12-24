using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using LynServer.Auth;
using LynServer.Compiler;
using LynServer.Http;
using LynServer.Service;

namespace LynServer.Runtime;

/// <summary>
/// Registry and typed dispatcher for callable server RPC functions, enforcing [Auth], [Permission],
/// [RateLimit], [Service], strict parameter coercion, and global guard hooks.
/// </summary>
public sealed class ServerRegistry
{
    public sealed class Entry
    {
        public string Name { get; }
        public object Target { get; }
        public MethodInfo Method { get; }
        public List<Analyzer.Param> Params { get; }
        public Analyzer.AuthAnn? Auth { get; }
        public Analyzer.RateLimitAnn? RateLimit { get; }
        public Analyzer.ServiceAnn? Service { get; }
        public List<Analyzer.PermissionAnn> Permissions { get; }
        public AdminMeta? Admin { get; }
        public string DocSummary { get; }
        public string File { get; }
        public int Line { get; }
        public IReadOnlyList<ILynMiddleware>? Middlewares { get; }
        /// <summary>Whether browser code calls it: only then can a visitor reach it at /_lyn/rpc.</summary>
        public bool CalledFromBrowser { get; init; }

        public Entry(
            string name, object target, MethodInfo method, List<Analyzer.Param> parameters,
            Analyzer.AuthAnn? auth, Analyzer.RateLimitAnn? rateLimit, Analyzer.ServiceAnn? service,
            List<Analyzer.PermissionAnn> permissions, AdminMeta? admin, string docSummary,
            string file, int line, IReadOnlyList<ILynMiddleware>? middlewares = null)
        {
            Middlewares = middlewares;
            Name = name;
            Target = target;
            Method = method;
            Params = parameters;
            Auth = auth;
            RateLimit = rateLimit;
            Service = service;
            Permissions = permissions;
            Admin = admin;
            DocSummary = docSummary ?? "";
            File = file;
            Line = line;
        }
    }

    private static volatile Func<string, object?, bool>? _globalGuard;
    private sealed class RateBucket
    {
        public readonly Queue<long> Hits = new();
        public long WindowMs;
        public bool Dead;
    }
    private static readonly ConcurrentDictionary<string, RateBucket> RateBuckets = new(StringComparer.Ordinal);
    /// <summary>Above this many tracked (function, client) keys, idle ones are swept on the next check.</summary>
    public const int MaxRateKeys = 10_000;
    private static long _lastSweepMs;
    internal static int RateBucketCount => RateBuckets.Count;

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public static void Configure(Func<string, object?, bool>? guard = null) => _globalGuard = guard;
    public static void ClearRateLimits() => RateBuckets.Clear();

    public void Register(Entry entry) => _entries[entry.Name] = entry;

    public Entry? Get(string name) => _entries.TryGetValue(name, out var e) ? e : null;

    public IReadOnlyCollection<Entry> All() => _entries.Values;

    public int AuthStatus(Analyzer.AuthAnn? auth, object? user)
    {
        if (auth is null) return 0;
        if (user is null) return 401;
        if (!string.IsNullOrWhiteSpace(auth.Ability))
        {
            if (!LynAuth.Can(auth.Ability, user)) return 403;
        }
        return 0;
    }

    public object? InvokeRpc(string fnName, List<object?>? args, object? user, string remoteAddr, LynRequest? req)
    {
        // A visitor reaches only what browser code calls; a signed service-mesh call reaches [Service] functions too.
        // Anything else answers as if it didn't exist.
        if (!_entries.TryGetValue(fnName, out var entry) || !Reachable(entry, req))
            throw new LynErrors.HttpError($"Unknown server function '{fnName}'", 404);

        if (_globalGuard is not null && !_globalGuard(fnName, user))
            throw new LynErrors.HttpError("Forbidden", 403);

        // If annotated with [Service("billing")] and service mesh target registered, forward over signed RPC!
        if (entry.Service is not null && LynService.HasService(entry.Service.Name) && !LynService.IsLocalService(entry.Service.Name))
        {
            // Who is calling is known here only: the signed call carries no user
            Authorize(entry.Auth, entry.Permissions, user);
            // The caller's own limit applies before the call leaves this node
            if (entry.RateLimit is not null)
                CheckRateLimit(fnName, remoteAddr, entry.RateLimit.Max, entry.RateLimit.PerSeconds);
            return AsRpcResult(Wrap(entry.Middlewares, req, _ => LynService.Call(entry.Service.Name, fnName, args ?? new List<object?>())));
        }

        return AsRpcResult(InvokeMethod(entry.Name, entry.Target, entry.Method, entry.Params,
            entry.Auth, entry.Permissions, entry.RateLimit, entry.Middlewares,
            args ?? new List<object?>(), null, user, remoteAddr, req));

        object? AsRpcResult(object? result) => Host.Values is { } hv && entry.CalledFromBrowser && req?.ServiceVerified != true ? hv.ToBrowser(RpcResult(result)) : RpcResult(result);

        object? RpcResult(object? result)
        {
            if (entry.Middlewares is not { Count: > 0 } || result is not LynResponse res) return result;
            string body = res.Body().Trim();
            object? json = null;
            try { json = Json.LynJson.Parse(body); } catch (System.Text.Json.JsonException) { /* not JSON */ }
            if (res.Status < 300) return json;
            string? message = json is Dictionary<string, object?> m ? m.GetValueOrDefault("error")?.ToString() : null;
            throw new LynErrors.HttpError(message ?? (res.Status == 401 ? "Authentication required" : "Forbidden"), res.Status < 400 ? 403 : res.Status);
        }
    }

    /// <summary>Whether this request may call the function at /_lyn/rpc.</summary>
    public static bool Reachable(Entry entry, LynRequest? req) =>
        entry.CalledFromBrowser || (entry.Service is not null && req?.ServiceVerified == true);

    /// <summary>The check of Configure(guard), for callers other than the RPC endpoint (the Admin Console).</summary>
    internal static void CheckGlobalGuard(string fnName, object? user)
    {
        if (_globalGuard is not null && !_globalGuard(fnName, user))
            throw new LynErrors.HttpError("Forbidden", 403);
    }

    /// <summary>
    /// Runs a target inside its [Middleware] classes, the first one outermost. They see an exception as an error
    /// response, and it is thrown again afterwards. Returns the target's own value, or the response when a middleware
    /// answered for it or changed its headers.
    /// </summary>
    internal static object? Wrap(IReadOnlyList<ILynMiddleware>? middlewares, LynRequest? req, Func<LynRequest?, object?> call)
    {
        if (middlewares is not { Count: > 0 }) return call(req);
        object? value = null;
        Exception? thrown = null;
        LynResponse? made = null;
        int headers = 0;
        Func<LynRequest, LynResponse> chain = r =>
        {
            thrown = null;
            try
            {
                value = call(r);
                made = value switch { LynResponse lr => lr, LynNode node => LynResponse.Html(node.Html), _ => LynResponse.Json(value) };
            }
            catch (Exception ex)
            {
                thrown = ex;
                int status = ex is LynErrors.HttpError he ? he.Status : ex is LynErrors.ValidationError ? 422 : 500;
                made = LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = status == 500 ? "Internal Server Error" : ex.Message }, status);
            }
            headers = made.Headers.Count + made.SetCookies.Count;
            return made;
        };
        for (int i = middlewares.Count - 1; i >= 0; i--)
        {
            var mw = middlewares[i];
            var next = chain;
            chain = r => mw.Handle(r, next);
        }
        var res = chain(req ?? new LynRequest("POST", "/_lyn/rpc"));
        if (thrown is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(thrown);
        return ReferenceEquals(res, made) && res.Headers.Count + res.SetCookies.Count == headers ? value : res;
    }

    private void Authorize(Analyzer.AuthAnn? auth, List<Analyzer.PermissionAnn>? permissions, object? user)
    {
        int authSt = AuthStatus(auth, user);
        if (authSt == 401) throw new LynErrors.HttpError("Authentication required", 401);
        if (authSt == 403) throw new LynErrors.HttpError("Forbidden", 403);

        if (permissions is { Count: > 0 })
        {
            foreach (var p in permissions)
            {
                if (!p.Enforce) continue;
                if (!Permissions.Allowed(p.Key, user))
                    throw new LynErrors.HttpError(user is null ? "Authentication required" : $"Missing permission '{p.Key}'", user is null ? 401 : 403);
            }
        }
    }

    public object? InvokeNamed(
        string fnName, object target, MethodInfo method, List<Analyzer.Param> declared,
        Analyzer.AuthAnn? auth, List<Analyzer.PermissionAnn>? permissions, Analyzer.RateLimitAnn? rateLimit,
        Dictionary<string, object?>? namedArgs, object? user, string remoteAddr, LynRequest? req,
        IReadOnlyList<ILynMiddleware>? middlewares = null)
    {
        return InvokeMethod(fnName, target, method, declared, auth, permissions, rateLimit, middlewares,
            null, namedArgs ?? new Dictionary<string, object?>(StringComparer.Ordinal), user, remoteAddr, req);
    }

    private object? InvokeMethod(
        string fnName, object target, MethodInfo method, List<Analyzer.Param> declared,
        Analyzer.AuthAnn? auth, List<Analyzer.PermissionAnn>? permissions, Analyzer.RateLimitAnn? rateLimit,
        IReadOnlyList<ILynMiddleware>? middlewares, List<object?>? positionalArgs, Dictionary<string, object?>? namedArgs,
        object? user, string remoteAddr, LynRequest? req)
    {
        Authorize(auth, permissions, user);

        if (rateLimit is not null)
        {
            CheckRateLimit(fnName, remoteAddr, rateLimit.Max, rateLimit.PerSeconds);
        }

        return Wrap(middlewares, req, r => BindAndInvoke(fnName, target, method, declared, positionalArgs, namedArgs, r));
    }

    private static object? BindAndInvoke(
        string fnName, object target, MethodInfo method, List<Analyzer.Param> declared,
        List<object?>? positionalArgs, Dictionary<string, object?>? namedArgs, LynRequest? req)
    {
        // Positional calls may not send more arguments than the function takes (a typo or a probe, not a call)
        if (namedArgs is null && positionalArgs is not null)
        {
            int accepts = method.GetParameters().Count(p => p.ParameterType != typeof(LynRequest) && p.ParameterType != typeof(UploadedFile));
            if (positionalArgs.Count > accepts)
                throw new LynErrors.HttpError($"Too many arguments for '{fnName}': it takes {accepts}", 400);
        }

        var paramInfos = method.GetParameters();
        var bound = new object?[paramInfos.Length];
        int posIdx = 0;

        for (int i = 0; i < paramInfos.Length; i++)
        {
            var pi = paramInfos[i];
            string pName = i < declared.Count ? declared[i].Name : (pi.Name ?? $"arg{i}");
            Type pt = pi.ParameterType;

            if (pt == typeof(LynRequest))
            {
                bound[i] = req;
                continue;
            }
            if (pt == typeof(UploadedFile))
            {
                UploadedFile? uf = req?.File(pName);
                if (uf is null && req is not null && req.Files.Count > 0)
                    uf = req.Files.Values.FirstOrDefault();
                if (uf is null && namedArgs is not null && namedArgs.TryGetValue(pName, out var nu) && nu is UploadedFile nuf)
                    uf = nuf;
                bound[i] = uf;
                continue;
            }

            bool hasVal = false;
            object? raw = null;

            if (namedArgs is not null)
            {
                if (namedArgs.TryGetValue(pName, out raw)) hasVal = true;
            }
            else if (positionalArgs is not null && posIdx < positionalArgs.Count)
            {
                raw = positionalArgs[posIdx++];
                hasVal = true;
            }

            string? typeText = i < declared.Count ? declared[i].Type : null;
            if (!hasVal)
            {
                if (pi.HasDefaultValue)
                {
                    bound[i] = pi.DefaultValue;
                    continue;
                }
                if (i < declared.Count && declared[i].DefaultExpr is not null)
                {
                    bound[i] = Coerce(ParseDefaultLiteral(declared[i].DefaultExpr!), pt, pName);
                    continue;
                }
                if (Host.Values is { } hv && hv.Coerce(null, pt, pName, out var left))
                {
                    bound[i] = left;
                    continue;
                }
                // Only a parameter that can be null may be left out (string? or int?): string and Dict can't
                if (AllowsNull(pt, typeText))
                {
                    bound[i] = null;
                    continue;
                }
                throw new LynErrors.HttpError($"Missing required parameter '{pName}'", 400);
            }

            bound[i] = Coerce(raw, pt, pName, typeText);
        }

        // The function's own exception comes through as it is, with its stack trace (the .lynfs frames the error
        // page and the log map); a TargetInvocationException caught and rethrown would start the trace here
        object? res = LynSourceMap.Invoke(method, target, bound);
        if (res is Task task)
        {
            task.GetAwaiter().GetResult();
            var tType = task.GetType();
            if (tType.IsGenericType)
                return tType.GetProperty("Result")?.GetValue(task);
            return null;
        }
        return res;
    }

    /// <summary>Draws a component by the names of its parameters: a page with its address and query, a fragment with what a test gives.</summary>
    internal LynNode InvokeComponent(LynProject.CompEntry entry, Dictionary<string, object?> props) =>
        (LynNode)BindAndInvoke(entry.Name, entry.Instance, entry.Method, entry.Params, null, props, ComponentContext.Current?.Request)!;

    public static void CheckRateLimit(string key, string remoteAddr, int max, int perSeconds)
    {
        string bucketKey = $"{key}:{TrustedProxies.RateKey(remoteAddr)}";
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long windowMs = Math.Max(1, perSeconds) * 1000L;
        if (RateBuckets.Count > MaxRateKeys || now - Interlocked.Read(ref _lastSweepMs) > 60_000)
            SweepRateBuckets(now);
        while (true)
        {
            var b = RateBuckets.GetOrAdd(bucketKey, _ => new RateBucket());
            lock (b)
            {
                if (b.Dead) continue; // swept between the lookup and the lock: use the fresh one
                b.WindowMs = Math.Max(b.WindowMs, windowMs);
                var q = b.Hits;
                while (q.Count > 0 && now - q.Peek() >= windowMs) q.Dequeue();
                if (q.Count >= max)
                {
                    // When the oldest hit leaves the window
                    int wait = (int)Math.Max(1, Math.Ceiling((q.Peek() + windowMs - now) / 1000.0));
                    throw new LynErrors.HttpError("Too many requests", 429) { RetryAfter = wait };
                }
                q.Enqueue(now);
                break;
            }
        }
        if (Cache.SharedCounters.Over(bucketKey, max, perSeconds))
            throw new LynErrors.HttpError("Too many requests", 429) { RetryAfter = Math.Max(1, perSeconds) };
    }

    /// <summary>Drops buckets whose every hit has left its window, so one entry per client IP doesn't pile up forever.</summary>
    private static void SweepRateBuckets(long now)
    {
        Interlocked.Exchange(ref _lastSweepMs, now);
        foreach (var kv in RateBuckets)
        {
            var b = kv.Value;
            lock (b)
            {
                while (b.Hits.Count > 0 && now - b.Hits.Peek() >= b.WindowMs) b.Hits.Dequeue();
                if (b.Hits.Count > 0) continue;
                b.Dead = true;
                RateBuckets.TryRemove(new KeyValuePair<string, RateBucket>(kv.Key, b));
            }
        }
    }

    /// <summary>
    /// Whether a parameter of this type takes null: a nullable value type (int?), object, or a reference type written
    /// with ? (string?, Dict?). Without the type as written (typeText null), any reference type does.
    /// </summary>
    internal static bool AllowsNull(Type type, string? typeText)
    {
        if (Nullable.GetUnderlyingType(type) is not null || type == typeof(object)) return true;
        if (type.IsValueType) return false;
        return typeText is null || typeText.TrimEnd().EndsWith('?');
    }

    /// <summary>The element type as written in List&lt;T&gt; (typeText), or null.</summary>
    private static string? ElementTypeText(string? typeText)
    {
        if (typeText is null) return null;
        string t = typeText.Trim().TrimEnd('?');
        int lt = t.IndexOf('<');
        return lt > 0 && t.EndsWith('>') ? t[(lt + 1)..^1].Trim() : null;
    }

    /// <summary>A C# type's name as a client reads it (List`1 is list of int).</summary>
    private static string FriendlyName(Type t)
    {
        if (t == typeof(Dictionary<string, object?>)) return "object";
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)) return "list of " + FriendlyName(t.GetGenericArguments()[0]);
        if (t.IsArray) return "list of " + FriendlyName(t.GetElementType()!);
        return t == typeof(int) ? "int" : t == typeof(long) ? "long" : t == typeof(double) ? "double" : t == typeof(decimal) ? "decimal"
            : t == typeof(bool) ? "bool" : t == typeof(string) ? "string" : t.Name;
    }

    /// <param name="typeText">The parameter's type as written (string? or string): without it, null is taken by every reference type</param>
    public static object? Coerce(object? raw, Type targetType, string paramName, string? typeText = null)
    {
        if (Host.Values is { } hv && hv.Coerce(raw, targetType, paramName, out var own)) return own;
        Type? underlying = Nullable.GetUnderlyingType(targetType);
        Type effective = underlying ?? targetType;

        if (raw is null)
        {
            if (AllowsNull(targetType, typeText)) return null;
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected {FriendlyName(effective)}", 400);
        }

        if (effective.IsInstanceOfType(raw)) return raw;
        if (effective == typeof(object)) return raw;

        if (effective == typeof(string))
        {
            if (raw is string or bool or int or long or double or float or decimal)
                return Convert.ToString(raw, CultureInfo.InvariantCulture);
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected string", 400);
        }

        if (effective == typeof(int))
        {
            if (raw is int i) return i;
            if (raw is long l && l >= int.MinValue && l <= int.MaxValue) return (int)l;
            if (raw is double d && d == Math.Truncate(d) && d >= int.MinValue && d <= int.MaxValue) return (int)d;
            if (raw is string s && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pi)) return pi;
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected int", 400);
        }

        if (effective == typeof(long))
        {
            if (raw is int i) return (long)i;
            if (raw is long l) return l;
            // Outside this range (1e300, Infinity) the cast gives some other number. 2^63 itself doesn't fit a long.
            if (raw is double d && d == Math.Truncate(d) && d >= -9223372036854775808.0 && d < 9223372036854775808.0) return (long)d;
            if (raw is string s && long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long pl)) return pl;
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected long", 400);
        }

        if (effective == typeof(double))
        {
            // NaN and Infinity (also "1e999") pass every comparison a handler makes the wrong way round: not a number here
            double pd = 0;
            bool ok = raw is string s && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out pd);
            if (raw is int or long or float or double or decimal) { pd = Convert.ToDouble(raw, CultureInfo.InvariantCulture); ok = true; }
            if (ok && double.IsFinite(pd)) return pd;
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected double", 400);
        }

        if (effective == typeof(decimal))
        {
            // A JSON number as it was written (1.10 is 1.10m, not the double nearest to it)
            if (raw is double && Json.LynJson.NumberText(raw) is string text
                && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact)) return exact;
            try
            {
                if (raw is double dd) return decimal.Parse(dd.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
                if (raw is int or long or float or decimal) return Convert.ToDecimal(raw, CultureInfo.InvariantCulture);
            }
            catch (FormatException) { /* refused below */ }
            catch (OverflowException) { /* refused below */ }
            if (raw is string s && decimal.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal pm)) return pm;
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected decimal", 400);
        }

        if (effective == typeof(bool))
        {
            if (raw is bool b) return b;
            if (raw is int i) return i != 0;
            if (raw is long l) return l != 0;
            if (raw is string s)
            {
                string low = s.Trim().ToLowerInvariant();
                if (low is "true" or "1" or "yes" or "on") return true;
                if (low is "false" or "0" or "no" or "off") return false;
            }
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected bool", 400);
        }

        if (effective == typeof(Dictionary<string, object?>))
        {
            if (raw is Dictionary<string, object?> d) return d;
            if (raw is string s && s.TrimStart().StartsWith('{')) { if (TryJson(() => Json.LynJson.ParseObject(s)) is { } po) return po; }
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected object", 400);
        }

        if (effective == typeof(List<object?>))
        {
            if (raw is List<object?> list) return list;
            if (raw is System.Collections.IEnumerable en && raw is not string)
                return en.Cast<object?>().ToList();
            if (raw is string s && s.TrimStart().StartsWith('[')) { if (TryJson(() => Json.LynJson.ParseArray(s)) is { } pa) return pa; }
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected list", 400);
        }

        if (effective.IsGenericType && effective.GetGenericTypeDefinition() == typeof(List<>))
        {
            Type elemType = effective.GetGenericArguments()[0];
            string? elemText = ElementTypeText(typeText);
            if (raw is System.Collections.IEnumerable en && raw is not string && raw is not Dictionary<string, object?>)
            {
                var typedList = (System.Collections.IList)Activator.CreateInstance(effective)!;
                int n = 0;
                foreach (object? item in en)
                    typedList.Add(Coerce(item, elemType, $"{paramName}.{n++}", elemText ?? (elemType.IsValueType ? null : "?")));
                return typedList;
            }
            throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected {FriendlyName(effective)}", 400);
        }

        throw new LynErrors.HttpError($"Invalid parameter '{paramName}': expected {FriendlyName(effective)}", 400);
    }

    private static object? TryJson(Func<object?> parse)
    {
        try { return parse(); }
        catch (Exception) { return null; }
    }

    public static object? ParseDefaultLiteral(string expr)
    {
        string t = expr.Trim();
        if (t == "null") return null;
        if (t == "true") return true;
        if (t == "false") return false;
        if (t.Length >= 2 && ((t[0] == '"' && t[^1] == '"') || (t[0] == '\'' && t[^1] == '\'')))
            return t[1..^1];
        if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) return i;
        if (long.TryParse(t.TrimEnd('L', 'l'), NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return l;
        if (double.TryParse(t.TrimEnd('d', 'D', 'f', 'F', 'm', 'M'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
        return null;
    }
}
