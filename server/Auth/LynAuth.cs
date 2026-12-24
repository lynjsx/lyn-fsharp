using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LynServer.Db;
using LynServer.Env;
using LynServer.Json;
using LynServer.Runtime;

namespace LynServer.Auth;

public interface ITokenRevocations
{
    void Revoke(string jti, long expiresAtUnix);
    bool IsRevoked(string jti);
}

/// <summary>A revocation store that can also end every token a user was given before a moment (LynAuth.RevokeUserTokens).</summary>
public interface IUserTokenRevocations : ITokenRevocations
{
    /// <summary>Tokens for this user issued at or before this moment (Unix milliseconds) are refused.</summary>
    void RevokeUser(string userId, long issuedAtOrBeforeUnixMs);
    long UserRevokedAt(string userId);
}

/// <summary>
/// Revoked tokens in a JSON file. Several processes may share it: a change is made under a lock file and replaces the
/// file in one step. A file that can't be read counts every token as revoked, instead of none.
/// </summary>
public sealed class FileTokenRevocations : IUserTokenRevocations
{
    private const string UserPrefix = "user:";
    private readonly string _path;
    private readonly object _lock = new();

    public FileTokenRevocations(string filePath)
    {
        _path = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) LynServer.Util.PrivateFiles.EnsureDir(dir);
    }

    public void Revoke(string jti, long expiresAtUnix)
    {
        Change(map => map[jti] = expiresAtUnix);
    }

    public bool IsRevoked(string jti)
    {
        Dictionary<string, long> map;
        lock (_lock)
        {
            try { map = ReadAll(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[lyn] token revocations can't be read, refusing all tokens: {LynServer.Http.LynResponse.LogSafe(ex.Message)}");
                return true;
            }
        }
        return map.TryGetValue(jti, out long exp) && exp >= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    public void RevokeUser(string userId, long issuedAtOrBeforeUnixMs) =>
        Change(map => map[UserPrefix + userId] = Math.Max(issuedAtOrBeforeUnixMs, map.GetValueOrDefault(UserPrefix + userId)));

    public long UserRevokedAt(string userId)
    {
        lock (_lock)
        {
            try { return ReadAll().GetValueOrDefault(UserPrefix + userId); }
            catch { return long.MaxValue; }
        }
    }

    private void Change(Action<Dictionary<string, long>> change)
    {
        lock (_lock)
        {
            using var held = LynServer.Util.PrivateFiles.Lock(_path + ".lock", TimeSpan.FromSeconds(10));
            var map = ReadAll();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var k in map.Where(kv => kv.Value < now && !kv.Key.StartsWith(UserPrefix, StringComparison.Ordinal)).Select(kv => kv.Key).ToList())
                map.Remove(k);
            change(map);
            LynServer.Util.PrivateFiles.ReplaceAllText(_path, LynJson.Stringify(map));
        }
    }

    // Throws when the file is there but can't be read: the callers refuse, rather than forget what was revoked
    private Dictionary<string, long> ReadAll()
    {
        var outMap = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!File.Exists(_path)) return outMap;
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_path, Encoding.UTF8));
        foreach (var p in doc.RootElement.EnumerateObject()) outMap[p.Name] = p.Value.GetInt64();
        return outMap;
    }
}

/// <summary>
/// Zero-dependency .NET cryptography &amp; auth primitives: PBKDF2-HMAC-SHA256 (600,000 iterations),
/// HMAC-SHA256 signed stateless sessions, constant-time CSRF, revocable Bearer tokens,
/// authorization gates (delegating to Permissions), and OAuth 2.0 PKCE S256.
/// </summary>
public static class LynAuth
{
    public const int DefaultIterations = 600_000;
    private const int MinIterations = 1_000;
    private const int MaxIterations = 10_000_000;

    public sealed record PkcePair(string Verifier, string Challenge, string Method);
    /// <summary>
    /// An OAuth 2.0 provider. <paramref name="EmailsUrl"/> lists the account's addresses with a verified flag
    /// (GitHub's /user/emails).
    /// </summary>
    public sealed record OAuthProvider(string Name, string AuthorizeUrl, string TokenUrl, string UserInfoUrl, string ClientId, string ClientSecret, string RedirectUri, string Scope, string? EmailsUrl = null);

    /// <summary>
    /// The profile OAuthCallback returns. <see cref="Email"/> is an address the provider verified, else null; an
    /// address it gave without verifying is <see cref="UnverifiedEmail"/>: fine to show or prefill, never to find an
    /// account by. Find accounts by (Provider, Id).
    /// </summary>
    public sealed record OAuthUser(string Provider, string Id, string? Email, string? UnverifiedEmail, string? Name, string? Avatar,
        string AccessToken, string? RefreshToken, long? ExpiresIn, Dictionary<string, object?> Raw);

    private static string? _secret;
    private static string? _devSecret;
    private static readonly object SecretLock = new();
    private static bool _warnedDefault;
    private static bool _warnedShort;

    public static string TableName { get; set; } = "users";
    public static string IdColumn { get; set; } = "id";
    public static string PasswordColumn { get; set; } = "password";
    public static string LoginRedirect { get; set; } = "/login";

    private static Func<object?>? _currentUserResolver;
    private static Func<List<Dictionary<string, object?>>>? _accountsResolver;
    private static readonly ConcurrentDictionary<string, Func<object, bool>> Gates = new(StringComparer.Ordinal);
    private static readonly List<Dictionary<string, object?>> RegisteredUsers = new();
    private static readonly object UsersLock = new();
    private static readonly ConcurrentDictionary<string, long> MemRevocations = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> MemUserRevocations = new(StringComparer.Ordinal);
    private static ITokenRevocations? _tokenRevocations;

    private static readonly AsyncLocal<object?> CurrentUserOverride = new();
    private static readonly AsyncLocal<bool> HasOverride = new();

    public static void Configure(
        string? table = null, string? idCol = null, string? pwCol = null,
        string? loginRedirect = null, Func<object?>? userResolver = null,
        Func<List<Dictionary<string, object?>>>? accounts = null)
    {
        if (!string.IsNullOrWhiteSpace(table)) TableName = table.Trim();
        if (!string.IsNullOrWhiteSpace(idCol)) IdColumn = idCol.Trim();
        if (!string.IsNullOrWhiteSpace(pwCol)) PasswordColumn = pwCol.Trim();
        if (!string.IsNullOrWhiteSpace(loginRedirect)) LoginRedirect = loginRedirect.Trim();
        if (userResolver is not null) _currentUserResolver = userResolver;
        if (accounts is not null) _accountsResolver = accounts;
        Permissions.ClearCache();
    }

    public static void SetCurrentUserResolver(Func<object?>? resolver) { _currentUserResolver = resolver; Permissions.ClearCache(); }
    public static void SetAccountsResolver(Func<List<Dictionary<string, object?>>>? resolver) => _accountsResolver = resolver;
    public static void SetTokenRevocations(ITokenRevocations? store) => _tokenRevocations = store;
    public static void SetSecret(string? secret) => _secret = secret;

    public static void RegisterUsers(IEnumerable<Dictionary<string, object?>> users)
    {
        lock (UsersLock)
        {
            RegisteredUsers.Clear();
            foreach (var u in users) RegisteredUsers.Add(new Dictionary<string, object?>(u, StringComparer.Ordinal));
        }
    }

    public static List<Dictionary<string, object?>> RegisteredUsersRaw()
    {
        lock (UsersLock)
            return RegisteredUsers.Select(u => new Dictionary<string, object?>(u, StringComparer.Ordinal)).ToList();
    }

    public static void Login(object? user)
    {
        CurrentUserOverride.Value = user;
        HasOverride.Value = true;
        Permissions.ClearCache();
    }

    public static void Logout()
    {
        CurrentUserOverride.Value = null;
        HasOverride.Value = false;
        Permissions.ClearCache();
    }

    public static void Impersonate(object user) => Login(user);

    public static T WithUser<T>(object? user, Func<T> action)
    {
        var prevUser = CurrentUserOverride.Value;
        bool prevHas = HasOverride.Value;
        CurrentUserOverride.Value = user;
        HasOverride.Value = true;
        try { return action(); }
        finally
        {
            CurrentUserOverride.Value = prevUser;
            HasOverride.Value = prevHas;
        }
    }

    public static object? User()
    {
        if (HasOverride.Value) return CurrentUserOverride.Value;
        var ctx = ComponentContext.Current;
        if (ctx?.User is not null) return ctx.User;
        return _currentUserResolver?.Invoke();
    }

    public static bool Check() => User() is not null;
    public static bool Guest() => User() is null;

    public static Dictionary<string, object?>? Attempt(string identifier, string password, string identifierCol = "email")
    {
        Dictionary<string, object?>? found = null;
        if (LynDb.HasConnection() && LynDb.HasTable(TableName))
        {
            found = LynDb.Table(TableName).Where(identifierCol, identifier).First();
        }
        if (found is null)
        {
            found = RegisteredUsersRaw().FirstOrDefault(u =>
                u.TryGetValue(identifierCol, out var v) && string.Equals(v?.ToString(), identifier, StringComparison.OrdinalIgnoreCase));
        }
        string? stored = found?.GetValueOrDefault(PasswordColumn)?.ToString()
            ?? found?.GetValueOrDefault("password_hash")?.ToString();
        if (found is null || string.IsNullOrEmpty(stored))
        {
            // Same work as a real check, so the time taken doesn't tell which accounts exist
            DummyVerify(password);
            return null;
        }
        if (!VerifyPassword(password, stored)) return null;
        if (NeedsRehash(stored)) RehashStored(found, password);
        var clean = StripPassword(found);
        Login(clean);
        return clean;
    }

    /// <summary>As <see cref="Attempt"/>, for the Admin Console's one field: an account by its email in any case, or by its username.</summary>
    internal static Dictionary<string, object?>? AttemptByEmailOrUsername(string identifier, string password)
    {
        var registered = RegisteredUsersRaw();
        bool Registered(string column) => registered.Any(u => string.Equals(u.GetValueOrDefault(column)?.ToString(), identifier, StringComparison.OrdinalIgnoreCase));
        var inTable = new List<(string Column, string Value)>();
        if (LynDb.HasConnection() && LynDb.HasTable(TableName))
        {
            var columns = LynDb.Connection().ColumnDetails(TableName).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string column in new[] { "email", "username" }.Where(columns.Contains))
                foreach (string value in new[] { identifier, identifier.ToLowerInvariant() }.Distinct()) inTable.Add((column, value));
            foreach (var (column, value) in inTable)
                if (LynDb.Table(TableName).Where(column, value).Exists()) return Attempt(value, password, column);
            if (!columns.Contains("email") && !Registered("email") && !Registered("username")) // (Attempt would ask for the column)
            {
                DummyVerify(password);
                return null;
            }
        }
        return Attempt(identifier, password, !Registered("email") && Registered("username") ? "username" : "email");
    }

    private static readonly Lazy<string> DummyHashValue = new(() => HashPassword("lyn-dummy-timing-password"));

    /// <summary>Runs a password check against a dummy hash at the default cost (for unknown accounts).</summary>
    public static void DummyVerify(string? password) => VerifyPassword(password ?? "", DummyHashValue.Value);

    // Login with a hash made at a lower cost (or the old format): store a hash at today's cost
    private static void RehashStored(Dictionary<string, object?> found, string password)
    {
        try
        {
            object? id = found.GetValueOrDefault(IdColumn);
            if (id is null) return;
            string col = found.ContainsKey(PasswordColumn) ? PasswordColumn : "password_hash";
            string fresh = HashPassword(password);
            if (LynDb.HasConnection() && LynDb.HasTable(TableName))
            {
                LynDb.Table(TableName).Where(IdColumn, id).Update(new Dictionary<string, object?> { [col] = fresh });
                return;
            }
            // Users registered in memory (RegisterUsers) are upgraded in place
            lock (UsersLock)
            {
                foreach (var u in RegisteredUsers)
                    if (string.Equals(u.GetValueOrDefault(IdColumn)?.ToString(), id.ToString(), StringComparison.Ordinal))
                        u[col] = fresh;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[lyn] password rehash failed: " + LynServer.Http.LynResponse.LogBlock(ex.Message));
        }
    }

    public static void DefineGate(string ability, Func<object, bool>? gate)
    {
        if (string.IsNullOrWhiteSpace(ability)) throw new ArgumentException("Gate ability cannot be empty");
        if (gate is null) Gates.TryRemove(ability.Trim(), out _);
        else Gates[ability.Trim()] = gate;
    }

    public static bool HasGate(string ability) => !string.IsNullOrWhiteSpace(ability) && Gates.ContainsKey(ability.Trim());

    public static bool Can(string ability) => Can(ability, User());

    public static bool Can(string ability, object? targetUser)
    {
        if (string.IsNullOrWhiteSpace(ability) || targetUser is null) return false;
        if (Gates.TryGetValue(ability.Trim(), out var gate)) return gate(targetUser);
        return Permissions.Allowed(ability, targetUser);
    }

    public static void Authorize(string? ability = null)
    {
        var u = User();
        if (u is null) throw new LynErrors.HttpError("Unauthenticated", 401);
        if (!string.IsNullOrWhiteSpace(ability) && !Can(ability, u))
            throw new LynErrors.HttpError("Forbidden", 403);
    }

    /// <summary>Whether the app has a table of accounts. A database that doesn't answer is an error, not "no".</summary>
    internal static bool HasTable() => LynDb.HasConnection() && LynDb.Connection().TableIsThere(TableName);

    /// <summary>The first accounts of the app, without their passwords. Throws when its database can't be read.</summary>
    public static List<Dictionary<string, object?>> ImpersonatableAccounts(int limit = 50)
    {
        int cap = limit <= 0 ? 50 : limit;
        List<Dictionary<string, object?>>? raw = null;
        if (_accountsResolver is not null) raw = _accountsResolver();
        else if (HasTable()) raw = LynDb.Table(TableName).Limit(cap).Get();
        if ((raw is null || raw.Count == 0) && RegisteredUsers.Count > 0)
            raw = RegisteredUsersRaw();
        if (raw is null) return new List<Dictionary<string, object?>>();
        return raw.Take(cap).Select(StripPassword).ToList();
    }

    /// <summary>The accounts with one of these roles (any case), without their passwords: asked for by role, so that customers in front of them don't hide them.</summary>
    internal static List<Dictionary<string, object?>> AccountsWithRole(IReadOnlyCollection<string> roles, int limit)
    {
        var rows = ImpersonatableAccounts(_accountsResolver is null ? limit : int.MaxValue);
        if (_accountsResolver is null && HasColumn("role"))
        {
            var written = roles.SelectMany(r => new[] { r, r.ToUpperInvariant(), char.ToUpperInvariant(r[0]) + r[1..] }).Distinct();
            rows.AddRange(LynDb.Table(TableName).WhereIn("role", written).Limit(limit).Get().Select(StripPassword));
        }
        return rows.Where(a => roles.Contains(a.GetValueOrDefault("role")?.ToString()?.Trim() ?? "", StringComparer.OrdinalIgnoreCase))
            .DistinctBy(a => Convert.ToString(IdOf(a), System.Globalization.CultureInfo.InvariantCulture)).Take(limit).ToList();
    }

    /// <summary>The account with this address (any case), however many there are; null when nobody has it.</summary>
    internal static Dictionary<string, object?>? AccountByEmail(string email)
    {
        bool Has(Dictionary<string, object?> a) => string.Equals(a.GetValueOrDefault("email")?.ToString(), email, StringComparison.OrdinalIgnoreCase);
        if (_accountsResolver is null && HasColumn("email"))
            foreach (string value in new[] { email, email.ToLowerInvariant() }.Distinct())
                if (LynDb.Table(TableName).Where("email", value).First() is { } row) return StripPassword(row);
        return ImpersonatableAccounts(_accountsResolver is null ? 1000 : int.MaxValue).FirstOrDefault(Has);
    }

    private static bool HasColumn(string name) => HasTable() && LynDb.Connection().ColumnDetails(TableName).Any(c => c.Name == name);

    public static Dictionary<string, object?> StripPassword(Dictionary<string, object?>? row)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (row is null) return copy;
        foreach (var kv in row)
        {
            if (IsCredentialColumn(kv.Key)) continue;
            copy[kv.Key] = kv.Value;
        }
        return copy;
    }

    private static readonly HashSet<string> CredentialColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "password_salt", "remember_token", "reset_token", "password_reset_token", "api_token", "api_key",
        "two_factor_recovery_codes", "recovery_codes"
    };

    // Columns that sign someone in: the row goes to the browser (session payloads, Admin, Studio's account list)
    private static bool IsCredentialColumn(string key) =>
        key.Equals(PasswordColumn, StringComparison.OrdinalIgnoreCase)
        || CredentialColumns.Contains(key)
        || key.EndsWith("_hash", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_secret", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The id of a user: what is in <see cref="IdColumn"/>, or "id" when the user has no such field. One that has it with nothing
    /// in it has no id: "id" is something else in that app, and could be another account's.
    /// </summary>
    internal static object? IdOf(object user) => Permissions.HasField(user, IdColumn, out object? id) ? id : Permissions.ExtractField(user, "id");

    /// <summary>The account with its id as "id" too, whatever the app calls that column: Lyn's pages look for it there.</summary>
    internal static Dictionary<string, object?> WithId(Dictionary<string, object?> account) =>
        IdOf(account) is var id && !Equals(id, account.GetValueOrDefault("id")) ? new(account, StringComparer.Ordinal) { ["id"] = id } : account;

    internal static bool HasAccountsResolver => _accountsResolver is not null;

    /// <summary>The stored row of an account, password included; null when there is none.</summary>
    internal static Dictionary<string, object?>? StoredAccount(string id) =>
        AccountRow(id) ?? RegisteredUsersRaw().FirstOrDefault(u => SameId(u, id));

    /// <summary>The account with this id, from the accounts resolver, the users table or the registered users, without its
    /// password; null when none has it.</summary>
    internal static Dictionary<string, object?>? FindAccount(string id)
    {
        var known = _accountsResolver?.Invoke().FirstOrDefault(u => SameId(u, id)) ?? StoredAccount(id);
        return known is null ? null : StripPassword(known);
    }

    // As texts: "7x" is no account 7, which MySQL takes it for
    internal static bool SameId(Dictionary<string, object?> row, string id) =>
        id.Length > 0 && string.Equals(Convert.ToString(row.GetValueOrDefault(IdColumn), System.Globalization.CultureInfo.InvariantCulture), id, StringComparison.Ordinal);

    private static Dictionary<string, object?>? AccountRow(string id)
    {
        if (id.Length == 0 || !LynDb.HasConnection() || !LynDb.HasTable(TableName)) return null;
        // PostgreSQL compares a number column with numbers only, a text column with texts and a uuid column with uuids
        bool number = long.TryParse(id, out long n) && n.ToString(System.Globalization.CultureInfo.InvariantCulture) == id;
        foreach (object key in number ? new object[] { n, id } : Guid.TryParseExact(id, "D", out var guid) ? new object[] { guid, id } : new object[] { id })
        {
            try
            {
                if (LynDb.Table(TableName).Where(IdColumn, key).First() is { } row && SameId(row, id)) return row;
            }
            catch (System.Data.Common.DbException) { /* the other type */ }
        }
        return null;
    }

    /// <summary>Changes when the account's password does; says nothing about it without the app secret.</summary>
    internal static string PasswordFingerprint(Dictionary<string, object?> row)
    {
        string stored = (row.GetValueOrDefault(PasswordColumn) ?? row.GetValueOrDefault("password_hash"))?.ToString() ?? "";
        return HmacHex("password-fingerprint:" + stored, Secret())[..32];
    }

    /// <summary>Whether a key to sign with is configured: SetSecret, LYN_APP_SECRET or APP_KEY.</summary>
    internal static bool HasSecret() => !string.IsNullOrEmpty(_secret) || !string.IsNullOrEmpty(LynEnv.Get("LYN_APP_SECRET")) || !string.IsNullOrEmpty(LynEnv.Get("APP_KEY"));

    public static string Secret()
    {
        string? s = _secret;
        string name = "LYN_APP_SECRET";
        if (string.IsNullOrEmpty(s)) s = LynEnv.Get(name);
        // The name of lyn new's .env, the same in every Lyn port
        if (string.IsNullOrEmpty(s)) s = LynEnv.Get(name = "APP_KEY");
        if (!string.IsNullOrEmpty(s))
        {
            if (Encoding.UTF8.GetByteCount(s) < 32)
            {
                // A short key can be guessed offline from any signed token: refuse it where it matters
                if (LynConfig.IsProductionEnv())
                    throw new InvalidOperationException($"{name} must be at least 32 bytes in production: refusing to sign or verify with a short key");
                if (!_warnedShort)
                {
                    _warnedShort = true;
                    Console.Error.WriteLine($"[lyn] WARNING: {name} is shorter than 32 bytes; use a long random value.");
                }
            }
            return s;
        }
        if (LynConfig.IsProductionEnv())
            throw new InvalidOperationException("LYN_APP_SECRET (or APP_KEY) must be set in production: refusing to sign or verify sessions without it");

        lock (SecretLock)
        {
            _devSecret ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            if (!_warnedDefault)
            {
                _warnedDefault = true;
                Console.Error.WriteLine("[lyn] WARNING: neither LYN_APP_SECRET nor APP_KEY is set; using a random per-process key (sessions end on restart).");
            }
            return _devSecret;
        }
    }

    public static string HashPassword(string password, int iterations = DefaultIterations)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        string saltHex = Convert.ToHexString(salt).ToLowerInvariant();
        string dkHex = Pbkdf2Hex(password, saltHex, iterations);
        return $"pbkdf2${iterations}${saltHex}${dkHex}";
    }

    public static bool NeedsRehash(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return true;
        string[] parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2") return true;
        return !int.TryParse(parts[1], out int iters) || iters < DefaultIterations;
    }

    public static bool VerifyPassword(string? password, string? stored)
    {
        if (password is null || string.IsNullOrEmpty(stored)) return false;
        string[] parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2") return false;
        if (!int.TryParse(parts[1], out int iters) || iters < MinIterations || iters > MaxIterations) return false;
        try
        {
            string dk = Pbkdf2Hex(password, parts[2], iters);
            return SecureCompare(dk, parts[3]);
        }
        catch { return false; }
    }

    private static string Pbkdf2Hex(string password, string saltHex, int iterations)
    {
        byte[] dk = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            Encoding.UTF8.GetBytes(saltHex),
            iterations,
            HashAlgorithmName.SHA256,
            32);
        return Convert.ToHexString(dk).ToLowerInvariant();
    }

    // --- Stateless HMAC-SHA256 tokens with a purpose: sessions, Bearer tokens, the Admin cookie ---

    /// <summary>Purpose of app session tokens (EncodeSession / DecodeSession).</summary>
    public const string SessionPurpose = "session";
    /// <summary>Purpose of Bearer API tokens (IssueToken / VerifyToken).</summary>
    public const string ApiPurpose = "api";
    /// <summary>Purpose of the Lyn Admin session cookie.</summary>
    public const string AdminPurpose = "admin";

    private static readonly HashSet<string> ReservedClaims = new(StringComparer.Ordinal) { "_exp", "_aud", "_jti", "_iat", "_audience" };

    /// <summary>
    /// Signs claims for one purpose ("session", "api", "admin", "password-reset", ...). The token carries the
    /// purpose, an expiry and a random id, so it can be revoked, and a token minted for one purpose is refused
    /// for every other. With an <paramref name="audience"/> (the app or service it is for), VerifyToken accepts it
    /// only when asked for that audience.
    /// </summary>
    public static string SignToken(string purpose, Dictionary<string, object?> claims, long ttlSeconds, string? audience = null)
    {
        if (string.IsNullOrWhiteSpace(purpose)) throw new ArgumentException("Token purpose is required", nameof(purpose));
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kv in claims) if (!ReservedClaims.Contains(kv.Key)) data[kv.Key] = kv.Value;
        data["_aud"] = purpose.Trim();
        if (!string.IsNullOrEmpty(audience)) data["_audience"] = audience;
        data["_jti"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        data["_iat"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        data["_exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Max(1, ttlSeconds);
        string b64 = Base64UrlEncode(Encoding.UTF8.GetBytes(LynJson.Stringify(data)));
        string sig = HmacHex(b64, Secret());
        return $"{b64}.{sig}";
    }

    /// <summary>How many seconds the clocks of two servers sharing tokens may differ by (the leeway VerifyToken can allow).</summary>
    public const int ClockLeeway = 30;
    // The most leeway VerifyToken allows; a revoked token stays refused that long after it expires
    private const int MaxLeeway = 300;

    /// <summary>
    /// The claims of a valid, unexpired, unrevoked token minted for <paramref name="purpose"/>, else null. A token
    /// signed for an audience is accepted only when <paramref name="audience"/> is the same, and one without an
    /// audience only when none is asked for. <paramref name="leewaySeconds"/> accepts a token that expired that
    /// long ago (another server's clock may be behind; see ClockLeeway).
    /// </summary>
    public static Dictionary<string, object?>? VerifyToken(string purpose, string? token, string? audience = null, int leewaySeconds = 0)
    {
        var parsed = DecodeSigned(token, leewaySeconds);
        if (parsed is null) return null;
        if (parsed.GetValueOrDefault("_aud") as string != purpose) return null;
        if (parsed.GetValueOrDefault("_audience") as string != (string.IsNullOrEmpty(audience) ? null : audience)) return null;
        string? jti = parsed.GetValueOrDefault("_jti") as string;
        if (string.IsNullOrEmpty(jti) || IsRevoked(jti) || IsUserRevoked(parsed)) return null;
        foreach (string k in ReservedClaims) parsed.Remove(k);
        return parsed;
    }

    // Signature and expiry only: callers check the purpose and revocation
    private static Dictionary<string, object?>? DecodeSigned(string? token, int leewaySeconds = 0)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 16_384) return null;
        int dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1) return null;
        string b64 = token[..dot];
        string sig = token[(dot + 1)..];
        if (!SecureCompare(sig, HmacHex(b64, Secret()))) return null;
        try
        {
            string json = Encoding.UTF8.GetString(Base64UrlDecode(b64));
            var parsed = LynJson.ParseObject(json);
            if (!parsed.TryGetValue("_exp", out var expObj) || expObj is null) return null;
            long exp = Convert.ToInt64(expObj);
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp + Math.Clamp(leewaySeconds, 0, MaxLeeway)) return null;
            return parsed;
        }
        catch { return null; }
    }

    private static bool IsRevoked(string jti)
    {
        if (_tokenRevocations is not null && _tokenRevocations.IsRevoked(jti)) return true;
        return MemRevocations.TryGetValue(jti, out long exp) && exp >= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>An app session token (purpose "session"), revocable with RevokeToken (logout).</summary>
    public static string EncodeSession(Dictionary<string, object?> payload, long ttlSeconds = 8 * 3600) =>
        SignToken(SessionPurpose, payload, ttlSeconds);

    /// <summary>The claims of a valid app session token; Bearer, Admin and other tokens are refused.</summary>
    public static Dictionary<string, object?>? DecodeSession(string? token) => VerifyToken(SessionPurpose, token);

    /// <summary>A Bearer API token (purpose "api"); its claims also carry its id as "jti".</summary>
    public static string IssueToken(Dictionary<string, object?> claims, long ttlSeconds = 24 * 3600, string? audience = null) =>
        SignToken(ApiPurpose, claims, ttlSeconds, audience);

    /// <summary>The claims of a valid Bearer API token (session and Admin tokens are refused).</summary>
    public static Dictionary<string, object?>? VerifyToken(string? token) => VerifyToken(ApiPurpose, token);

    /// <summary>Revokes any token this app signed (session, Bearer, Admin) until it would have expired.</summary>
    public static void RevokeToken(string? token)
    {
        var claims = DecodeSigned(token, MaxLeeway);
        string? jti = claims?.GetValueOrDefault("_jti") as string;
        if (string.IsNullOrEmpty(jti)) return;
        long exp = Convert.ToInt64(claims!["_exp"]) + MaxLeeway;
        if (_tokenRevocations is not null) _tokenRevocations.Revoke(jti, exp);
        else
        {
            MemRevocations[jti] = exp;
            PruneRevocations();
        }
    }

    /// <summary>
    /// Ends every session, Bearer and Admin token this app signed for a user so far, on every device: call it when the
    /// password changes, the account is blocked or its role is lowered. The user is the token's IdColumn ("id") claim.
    /// Kept in the store set with SetTokenRevocations when that supports it, else in this process only.
    /// </summary>
    public static void RevokeUserTokens(object userId)
    {
        string uid = userId.ToString()!.Trim();
        if (uid.Length == 0) throw new ArgumentException("User id is required", nameof(userId));
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_tokenRevocations is IUserTokenRevocations store) store.RevokeUser(uid, now);
        else
        {
            if (_tokenRevocations is not null)
                Console.Error.WriteLine("[lyn] RevokeUserTokens: the configured store has no IUserTokenRevocations, so this is known to this process only");
            MemUserRevocations[uid] = now;
        }
        // A token signed right after this (the new session of the device that changed the password) counts as newer
        while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() <= now) Thread.Sleep(1);
    }

    private static bool IsUserRevoked(Dictionary<string, object?> claims)
    {
        string? uid = IdOf(claims)?.ToString()?.Trim();
        if (string.IsNullOrEmpty(uid)) return false;
        long at = MemUserRevocations.GetValueOrDefault(uid);
        if (_tokenRevocations is IUserTokenRevocations store) at = Math.Max(at, store.UserRevokedAt(uid));
        if (at == 0) return false;
        // Tokens signed before this version carry no issue time: they count as older
        return claims.GetValueOrDefault("_iat") is not { } iat || Convert.ToInt64(iat) <= at;
    }

    private static void PruneRevocations()
    {
        if (MemRevocations.Count < 10_000) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var kv in MemRevocations)
            if (kv.Value < now) MemRevocations.TryRemove(kv.Key, out _);
    }

    // --- CSRF & OAuth 2.0 PKCE S256 ---

    public static string GenerateCsrfToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public static bool VerifyCsrfToken(string? expected, string? provided) =>
        !string.IsNullOrEmpty(expected) && !string.IsNullOrEmpty(provided) && SecureCompare(expected, provided);

    public static PkcePair GeneratePkce()
    {
        string verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return new PkcePair(verifier, challenge, "S256");
    }

    public static string OAuthAuthorizeUrl(OAuthProvider provider, string state, PkcePair pkce)
    {
        var q = new List<string>
        {
            "response_type=code",
            "client_id=" + Uri.EscapeDataString(provider.ClientId),
            "redirect_uri=" + Uri.EscapeDataString(provider.RedirectUri),
            "scope=" + Uri.EscapeDataString(provider.Scope),
            "state=" + Uri.EscapeDataString(state),
            "code_challenge=" + Uri.EscapeDataString(pkce.Challenge),
            "code_challenge_method=" + Uri.EscapeDataString(pkce.Method)
        };
        string sep = provider.AuthorizeUrl.Contains('?') ? "&" : "?";
        return provider.AuthorizeUrl + sep + string.Join("&", q);
    }

    public static OAuthProvider GitHub(string clientId, string clientSecret, string redirectUri, string scope = "read:user user:email") =>
        new("github", "https://github.com/login/oauth/authorize", "https://github.com/login/oauth/access_token", "https://api.github.com/user", clientId, clientSecret, redirectUri, scope, "https://api.github.com/user/emails");

    public static OAuthProvider Google(string clientId, string clientSecret, string redirectUri, string scope = "openid email profile") =>
        new("google", "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token", "https://openidconnect.googleapis.com/v1/userinfo", clientId, clientSecret, redirectUri, scope);

    public static OAuthProvider Discord(string clientId, string clientSecret, string redirectUri, string scope = "identify email") =>
        new("discord", "https://discord.com/api/oauth2/authorize", "https://discord.com/api/oauth2/token", "https://discord.com/api/users/@me", clientId, clientSecret, redirectUri, scope);

    public static OAuthProvider Microsoft(string clientId, string clientSecret, string redirectUri, string tenant = "common", string scope = "openid email profile") =>
        new("microsoft", $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/authorize", $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token", "https://graph.microsoft.com/oidc/userinfo", clientId, clientSecret, redirectUri, scope);

    /// <summary>The cookie OAuthRedirect keeps the signed state and PKCE verifier in (10 minutes, HttpOnly).</summary>
    public const string OAuthStateCookie = "lyn_oauth_state";
    private const string OAuthStatePurpose = "oauth-state";

    /// <summary>
    /// A 302 to the provider's login page, with a new state and PKCE verifier signed into the HttpOnly
    /// <see cref="OAuthStateCookie"/>. The cookie is Secure when the redirect URI is https.
    /// </summary>
    public static LynServer.Http.LynResponse OAuthRedirect(OAuthProvider provider, bool? secureCookie = null)
    {
        var pkce = GeneratePkce();
        string state = GenerateCsrfToken();
        string cookie = SignToken(OAuthStatePurpose, new Dictionary<string, object?> { ["p"] = provider.Name, ["s"] = state, ["v"] = pkce.Verifier }, 600);
        bool secure = secureCookie ?? provider.RedirectUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        return LynServer.Http.LynResponse.Redirect(OAuthAuthorizeUrl(provider, state, pkce))
            .WithCookie(OAuthStateCookie, cookie, 600, secure: secure)
            .WithHeader("Cache-Control", "no-store");
    }

    /// <summary>
    /// Finishes an OAuthRedirect login: checks the callback's state against the signed state cookie (which then
    /// can't be used again), exchanges the code and PKCE verifier for tokens, and fetches the profile. Throws
    /// InvalidOperationException when the provider sent an error, the state doesn't match or a request fails.
    /// </summary>
    public static OAuthUser OAuthCallback(OAuthProvider provider, LynServer.Http.LynRequest req)
    {
        ThrowOnProviderError(req);
        string? cookie = req.Cookie(OAuthStateCookie);
        var data = VerifyToken(OAuthStatePurpose, cookie);
        if (data is null || data.GetValueOrDefault("p") as string != provider.Name)
            throw new InvalidOperationException("Invalid or expired OAuth state cookie");
        var user = OAuthCallback(provider, req.Query("code"), req.Query("state"), data["s"] as string ?? "", data["v"] as string);
        RevokeToken(cookie);
        return user;
    }

    /// <summary>
    /// The callback with a state and PKCE verifier you stored yourself: <paramref name="state"/> must equal
    /// <paramref name="expectedState"/>, then the code is exchanged for tokens and the profile is fetched.
    /// </summary>
    public static OAuthUser OAuthCallback(OAuthProvider provider, string? code, string? state, string expectedState, string? verifier)
    {
        code = code?.Trim();
        state = state?.Trim();
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
            throw new InvalidOperationException("OAuth callback missing code or state parameter");
        if (string.IsNullOrEmpty(expectedState) || !SecureCompare(expectedState, state))
            throw new InvalidOperationException("OAuth state mismatch (possible CSRF attempt)");

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("client_id", provider.ClientId),
            new("client_secret", provider.ClientSecret),
            new("code", code),
            new("redirect_uri", provider.RedirectUri),
        };
        if (!string.IsNullOrEmpty(verifier)) form.Add(new("code_verifier", verifier));
        var (status, body) = OAuthSend(HttpMethod.Post, provider.TokenUrl, null, new FormUrlEncodedContent(form));
        if (status is < 200 or >= 300) throw new InvalidOperationException($"OAuth token exchange failed (HTTP {status})");
        Dictionary<string, object?> token;
        try { token = LynJson.ParseObject(body); }
        catch (Exception) { throw new InvalidOperationException("OAuth token response was not JSON"); }
        if (token.GetValueOrDefault("access_token") is not string access || access.Length == 0)
            throw new InvalidOperationException("OAuth token response did not include access_token");
        string? refresh = token.GetValueOrDefault("refresh_token") as string;
        long? expiresIn = token.GetValueOrDefault("expires_in") switch
        {
            null => null,
            string str when long.TryParse(str, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long n) => n,
            string => null,
            var v => Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture),
        };

        var (pStatus, pBody) = OAuthSend(HttpMethod.Get, provider.UserInfoUrl, access, null);
        if (pStatus is < 200 or >= 300) throw new InvalidOperationException($"OAuth user profile request failed (HTTP {pStatus})");
        Dictionary<string, object?> raw;
        try { raw = LynJson.ParseObject(pBody); }
        catch (Exception) { throw new InvalidOperationException("OAuth user profile response was not valid JSON"); }

        var (email, unverified) = OAuthEmails(provider, raw, access);
        string id = OAuthId(raw.GetValueOrDefault("sub") ?? raw.GetValueOrDefault("id"));
        string? name = FirstString(raw, "name", "displayName", "global_name", "username", "login");
        string? avatar = provider.Name == "discord" && raw.GetValueOrDefault("avatar") is string av && av.Length > 0 && id.Length > 0
            ? $"https://cdn.discordapp.com/avatars/{id}/{av}.png"
            : FirstString(raw, "avatar_url", "picture", "avatar");
        return new OAuthUser(provider.Name, id, email, unverified, name, avatar, access, refresh, expiresIn, raw);
    }

    /// <summary>The app knows the person by it: with anything else than a text or a whole number, two people could be one.</summary>
    internal static string OAuthId(object? id) => id switch
    {
        string text when text.Trim().Length > 0 => text,
        int or long or ulong or System.Numerics.BigInteger => Convert.ToString(id, System.Globalization.CultureInfo.InvariantCulture)!,
        decimal n when n == decimal.Truncate(n) => n.ToString("0", System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException("OAuth user profile has no id: sign-in refused")
    };

    private static void ThrowOnProviderError(LynServer.Http.LynRequest req)
    {
        string? error = req.Query("error");
        if (!string.IsNullOrEmpty(error))
            throw new InvalidOperationException("OAuth provider error: " + (req.Query("error_description") is { Length: > 0 } d ? d : error));
    }

    private static string? FirstString(Dictionary<string, object?> raw, params string[] keys)
    {
        foreach (string k in keys)
            if (raw.GetValueOrDefault(k) is string v && v.Trim().Length > 0) return v.Trim();
        return null;
    }

    // Only the provider's word makes an address verified: an app that finds accounts by email would otherwise sign
    // in whoever put the victim's address on their own provider account
    private static (string? Verified, string? Unverified) OAuthEmails(OAuthProvider provider, Dictionary<string, object?> raw, string access)
    {
        string? given = FirstString(raw, "email", "mail", "userPrincipalName");
        static bool True(object? claim) => claim is true || claim as string == "true";
        (string?, string?) Split(bool verified) => verified ? (given, null) : (null, given);
        if (provider.EmailsUrl is not null)
        {
            var emails = new List<Dictionary<string, object?>>();
            try
            {
                var (st, body) = OAuthSend(HttpMethod.Get, provider.EmailsUrl, access, null);
                if (st is >= 200 and < 300 && LynJson.Parse(body) is List<object?> list)
                    emails.AddRange(list.OfType<Dictionary<string, object?>>().Where(e => e.GetValueOrDefault("email") is string { Length: > 0 }));
            }
            catch (Exception) { }
            var verified = emails.Where(e => e.GetValueOrDefault("verified") is true).ToList();
            var pick = verified.FirstOrDefault(e => e.GetValueOrDefault("primary") is true) ?? verified.FirstOrDefault();
            if (pick is not null) return ((string)pick["email"]!, null);
            return (null, given ?? emails.Select(e => (string?)e["email"]).FirstOrDefault());
        }
        return provider.Name switch
        {
            "discord" => Split(raw.GetValueOrDefault("verified") is true),
            // Graph's mail and userPrincipalName are set by each tenant's admins: never verified
            "microsoft" => (null, given),
            _ => Split(True(raw.GetValueOrDefault("email_verified"))),
        };
    }

    private static readonly HttpClient OAuthHttp = LynServer.Util.OutboundHttp.Create(TimeSpan.FromSeconds(10));

    private static (int Status, string Body) OAuthSend(HttpMethod method, string url, string? bearer, HttpContent? content)
    {
        using var msg = new HttpRequestMessage(method, url) { Content = content };
        msg.Headers.TryAddWithoutValidation("Accept", "application/json");
        msg.Headers.TryAddWithoutValidation("User-Agent", "Lyn-OAuth/1.0");
        if (bearer is not null) msg.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        try
        {
            using var res = OAuthHttp.Send(msg);
            using var reader = new StreamReader(res.Content.ReadAsStream());
            return ((int)res.StatusCode, reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException($"OAuth request to {new Uri(url).GetLeftPart(UriPartial.Path)} failed: {ex.Message}");
        }
    }

    // --- Crypto Helpers ---

    public static string HmacHex(string data, string secret)
    {
        byte[] mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(data));
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    public static bool SecureCompare(string? a, string? b)
    {
        if (a is null || b is null) return false;
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    public static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Base64UrlDecode(string s)
    {
        string padded = s.Replace('-', '+').Replace('_', '/');
        int mod = padded.Length % 4;
        if (mod > 0) padded += new string('=', 4 - mod);
        return Convert.FromBase64String(padded);
    }

    public static void Reset()
    {
        TableName = "users";
        IdColumn = "id";
        PasswordColumn = "password";
        LoginRedirect = "/login";
        _currentUserResolver = null;
        _accountsResolver = null;
        _tokenRevocations = null;
        Gates.Clear();
        MemRevocations.Clear();
        MemUserRevocations.Clear();
        lock (UsersLock) RegisteredUsers.Clear();
        CurrentUserOverride.Value = null;
        HasOverride.Value = false;
        Permissions.ClearCache();
    }
}
