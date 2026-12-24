using System.Collections;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using LynServer.Auth;
using LynServer.Db;

namespace LynServer;

/// <summary>
/// Granular RBAC &amp; Permission Objects Engine for Lyn F# (.lynfs).
///
/// Developers define Permission Objects anywhere in their app:
///   1. JSX element tag:        &lt;div permission="tasks.delete"&gt;...&lt;/div&gt;
///   2. JSX component tag:      &lt;BillingPanel permission="billing.view" /&gt;
///   3. Component/route/RPC:    [Permission("analytics.view", Label = "View Analytics", Group = "Analytics")]
///   4. Body or JSX flow:       isAllowed("tasks.create") / is_allowed("tasks.create")
///   5. Programmatic registry:  Permissions.Define("reports.export", ...)
///
/// Persists Roles, User Groups, Memberships, and Custom Permissions via 7 lyn_* SQL tables
/// when LynDb is connected, with a thread-safe in-memory fallback when no DB is attached.
/// </summary>
public static class Permissions
{
    public const string TablePermissions = "lyn_permission_objects";
    public const string TableRoles = "lyn_roles";
    public const string TableRolePermissions = "lyn_role_permissions";
    public const string TableGroups = "lyn_user_groups";
    public const string TableGroupMembers = "lyn_user_group_members";
    public const string TableGroupRoles = "lyn_group_roles";
    public const string TableUserRoles = "lyn_user_roles";

    private static readonly Regex ValidPermKeyRe = new(@"^[a-z0-9][a-z0-9._:*-]{0,188}\z", RegexOptions.Compiled);
    private static readonly Regex JsxPermAttrRe = new(@"<([A-Za-z][A-Za-z0-9_.:-]*)\b[^>]*?\bpermission\s*=\s*(?:""([^""]+)""|'([^']+)')", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex CallPermRe = new(@"(?:\b(?:isAllowed|is_allowed)|Permissions\.Allowed)\s*\(\s*(?:""([^""]+)""|'([^']+)')", RegexOptions.Compiled);
    private static readonly Regex SlugBadRe = new(@"[^a-z0-9]+", RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, Dictionary<string, object?>> DefinedMap = new(StringComparer.Ordinal);
    private static volatile Func<object?, List<string>>? _resolver;
    // Per request / async flow: as one value for the process, a Grant during one request granted it to everyone
    private static readonly AsyncLocal<List<string>?> GrantedOverride = new();
    private static readonly ConcurrentDictionary<string, (List<string> Keys, long At)> Cache = new(StringComparer.Ordinal);
    // Another process may change roles in the shared database: grants read from it are used this long
    private const long CacheTtlMs = 30_000;
    private static volatile bool _tablesEnsured;

    // Thread-safe in-memory fallback store when no LynDb connection is attached
    private static readonly object MemLock = new();
    private static int _memRoleSeq;
    private static int _memGroupSeq;
    private static readonly Dictionary<string, Dictionary<string, object?>> MemPerms = new(StringComparer.Ordinal);
    private static readonly Dictionary<int, MemRole> MemRoles = new();
    private static readonly Dictionary<int, MemGroup> MemGroups = new();
    private static readonly Dictionary<string, HashSet<int>> MemUserRoles = new(StringComparer.Ordinal);

    private sealed class MemRole
    {
        public int Id { get; }
        public string Slug { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public bool IsSystem { get; }
        public HashSet<string> Perms { get; } = new(StringComparer.Ordinal);

        public MemRole(int id, string slug, string name, string description, bool isSystem)
        {
            Id = id; Slug = slug; Name = name; Description = description; IsSystem = isSystem;
        }
    }

    private sealed class MemGroup
    {
        public int Id { get; }
        public string Slug { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public HashSet<int> RoleIds { get; } = new();
        public HashSet<string> MemberIds { get; } = new(StringComparer.Ordinal);

        public MemGroup(int id, string slug, string name, string description)
        {
            Id = id; Slug = slug; Name = name; Description = description;
        }
    }

    // --- Definition, Overrides & Evaluation ---

    public static void Define(string key, string label = "", string category = "", string description = "")
    {
        string clean = NormalizeKey(key);
        if (clean.Length == 0) throw new ArgumentException("Permission key cannot be empty");
        DefinedMap[clean] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["key"] = clean,
            ["label"] = string.IsNullOrWhiteSpace(label) ? HumanizeKey(clean) : label.Trim(),
            ["category"] = string.IsNullOrWhiteSpace(category) ? CategoryOf(clean) : category.Trim(),
            ["description"] = (description ?? "").Trim()
        };
    }

    public static Dictionary<string, Dictionary<string, object?>> Defined() => new(DefinedMap, StringComparer.Ordinal);

    public static void ResolveUsing(Func<object?, List<string>>? customResolver)
    {
        _resolver = customResolver;
        ClearCache();
    }

    /// <summary>Replaces the current user's permissions for the rest of this request (or async flow); null ends it.
    /// For permissions that hold for every request, use ResolveUsing.</summary>
    public static void Grant(params string[]? permissions) =>
        GrantedOverride.Value = permissions is null ? null : NormalizeList(permissions);

    public static void Grant(IEnumerable<string>? permissions) =>
        GrantedOverride.Value = permissions is null ? null : NormalizeList(permissions);

    public static void ClearCache() => Cache.Clear();

    /// <summary>Called when LynDb connects to, registers or drops a database: cached grants and the "tables
    /// ensured" flag came from the previous one.</summary>
    public static void ResetDatabaseCaches()
    {
        Cache.Clear();
        _tablesEnsured = false;
    }

    public static void Reset()
    {
        DefinedMap.Clear();
        _resolver = null;
        GrantedOverride.Value = null;
        Cache.Clear();
        _tablesEnsured = false;
        lock (MemLock)
        {
            _memRoleSeq = 0;
            _memGroupSeq = 0;
            MemPerms.Clear();
            MemRoles.Clear();
            MemGroups.Clear();
            MemUserRoles.Clear();
        }
    }

    public static bool Allowed(string permission) => AllowedInternal(permission, null, false);
    public static bool Allowed(string permission, object? user) => AllowedInternal(permission, user, true);

    private static bool AllowedInternal(string permission, object? user, bool userSpecified)
    {
        var wanted = SplitKeys(permission);
        if (wanted.Count == 0) return false;
        var effective = userSpecified ? EffectivePermissions(user) : EffectivePermissions();
        if (effective.Count == 0) return false;
        foreach (string needle in wanted)
            foreach (string grant in effective)
                if (Matches(grant, needle)) return true;
        return false;
    }

    public static bool AllowedAll(IEnumerable<string> permissions, object? user = null)
    {
        var list = permissions.ToList();
        if (list.Count == 0) return false;
        return user is null ? list.All(Allowed) : list.All(p => Allowed(p, user));
    }

    public static List<string> EffectivePermissions()
    {
        var ov = GrantedOverride.Value;
        if (ov is not null) return new List<string>(ov);
        return EffectivePermissions(LynAuth.User());
    }

    public static List<string> EffectivePermissions(object? user)
    {
        object? target = user ?? LynAuth.User();
        var res = _resolver;
        if (res is not null) return NormalizeList(res(target));
        var ov = GrantedOverride.Value;
        if (ov is not null) return new List<string>(ov);
        if (target is null) return new List<string>();

        object? inline = ExtractField(target, "permissions");
        // Inline grants are part of the user value itself, which the id/role key doesn't capture: not cached
        string? cacheKey = inline is null ? UserCacheKey(target) : null;
        if (cacheKey is not null && Cache.TryGetValue(cacheKey, out var cached) && Environment.TickCount64 - cached.At < CacheTtlMs)
            return new List<string>(cached.Keys);

        var perms = new List<string>();
        if (inline is IEnumerable en && inline is not string)
        {
            foreach (object? p in en)
            {
                string k = NormalizeKey(p?.ToString());
                if (k.Length > 0) perms.Add(k);
            }
        }

        if (UseDb())
        {
            if (HasTables())
            {
                var roleIds = DbUserRoleIds(target);
                if (roleIds.Count > 0)
                {
                    var rows = LynDb.Table(TableRolePermissions).WhereIn("role_id", roleIds.Cast<object?>()).Get();
                    foreach (var row in rows)
                    {
                        string k = NormalizeKey(row.GetValueOrDefault("permission_key")?.ToString());
                        if (k.Length > 0) perms.Add(k);
                    }
                }
            }
        }
        else
        {
            lock (MemLock)
            {
                foreach (int rid in MemUserRoleIds(target))
                    if (MemRoles.TryGetValue(rid, out var r)) perms.AddRange(r.Perms);
            }
        }

        var result = NormalizeList(perms);
        if (cacheKey is not null)
        {
            if (Cache.Count > 10_000) Cache.Clear();
            Cache[cacheKey] = (result, Environment.TickCount64);
        }
        return new List<string>(result);
    }

    public static bool IsActive()
    {
        if (_resolver is not null || GrantedOverride.Value is not null || !DefinedMap.IsEmpty) return true;
        if (UseDb()) return HasTables();
        lock (MemLock) return MemRoles.Count > 0 || MemGroups.Count > 0 || MemPerms.Count > 0;
    }

    private static bool UseDb() => LynDb.HasConnection();

    public static bool HasTables() => UseDb() && LynDb.HasTable(TableRoles) && LynDb.HasTable(TableRolePermissions);

    /// <summary>As <see cref="HasTables"/>, but a database that doesn't answer is an error, not one without roles.</summary>
    private static bool TablesAreThere() => LynDb.Connection() is var db && db.TableIsThere(TableRoles) && db.TableIsThere(TableRolePermissions);

    /// <summary>
    /// Checks and changes roles or groups in one transaction: nobody sees half of a change, and one that fails halfway leaves
    /// nothing. Grants that were read before are forgotten when it is there for everyone.
    /// </summary>
    private static T Change<T>(Func<T> work)
    {
        EnsureTables();
        var db = LynDb.Connection();
        T done = db.Transaction(_ => work(), immediate: db.Dialect == LynDb.SqlDialect.Sqlite && !db.IsAdo);
        db.AfterCommit(ClearCache);
        return done;
    }

    /// <summary>Runs what checks and then changes with the functions here as one change. (Without tables there is nothing to check against.)</summary>
    internal static T Together<T>(Func<T> work)
    {
        if (UseDb()) return TablesAreThere() ? Change(work) : work();
        lock (MemLock) return work();
    }

    /// <summary>Which of these roles or groups there are. Another process can't remove them before this transaction ends.</summary>
    private static HashSet<int> Held(string table, IEnumerable<int> ids)
    {
        var wanted = ids.Distinct().Cast<object?>().ToList();
        return wanted.Count == 0 ? new() : LynDb.Table(table).WhereIn("id", wanted).LockForUpdate().Get().Select(r => Id(r["id"])).ToHashSet();
    }

    /// <summary>An id of the tables; 0, which no role or group has, for one that isn't a whole number of 32 bits.</summary>
    private static int Id(object? v) => int.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out int id) && id > 0 ? id : 0;

    private static ArgumentException NoRole(object id) => new($"Role #{id} not found.");

    private static ArgumentException NoGroup(object id) => new($"User group #{id} not found.");

    private static readonly string[] AllTables = { TablePermissions, TableRoles, TableRolePermissions, TableGroups, TableGroupMembers, TableGroupRoles, TableUserRoles };

    public static void EnsureTables()
    {
        if (!UseDb()) return;
        // A user of the database who may change rows but not make tables: PostgreSQL refuses CREATE TABLE IF NOT EXISTS too
        if (_tablesEnsured ? HasTables() : AllTables.All(t => LynDb.HasTable(t)))
        {
            _tablesEnsured = true;
            return;
        }
        var conn = LynDb.Connection();
        // Through the schema builder: the same tables on SQLite, PostgreSQL, MySQL and SQL Server
        LynDb.Schema.Create(conn, TablePermissions, t => t.Id().String("perm_key", 190).String("label", 190, defaultVal: "")
            .String("category", 120, defaultVal: "General").Text("description").Integer("is_custom", defaultVal: 1).Timestamps().Unique("perm_key"));
        LynDb.Schema.Create(conn, TableRoles, t => t.Id().String("slug", 120).String("name", 160).Text("description")
            .Integer("is_system", defaultVal: 0).Timestamps().Unique("slug"));
        LynDb.Schema.Create(conn, TableRolePermissions, t => t.Id().Integer("role_id").String("permission_key", 190).Unique("role_id", "permission_key"));
        LynDb.Schema.Create(conn, TableGroups, t => t.Id().String("slug", 120).String("name", 160).Text("description").Timestamps().Unique("slug"));
        LynDb.Schema.Create(conn, TableGroupMembers, t => t.Id().Integer("group_id").String("user_id", 120).Unique("group_id", "user_id"));
        LynDb.Schema.Create(conn, TableGroupRoles, t => t.Id().Integer("group_id").Integer("role_id").Unique("group_id", "role_id"));
        LynDb.Schema.Create(conn, TableUserRoles, t => t.Id().String("user_id", 120).Integer("role_id").Unique("user_id", "role_id"));
        _tablesEnsured = true;
    }

    // --- Custom Permissions CRUD ---

    public static Dictionary<string, object?> SaveCustomPermission(string key, string label = "", string category = "", string description = "")
    {
        string clean = NormalizeKey(key);
        if (!ValidPermKeyRe.IsMatch(clean))
            throw new ArgumentException($"Invalid permission key '{key}'");
        string lbl = string.IsNullOrWhiteSpace(label) ? HumanizeKey(clean) : label.Trim();
        string cat = string.IsNullOrWhiteSpace(category) ? CategoryOf(clean) : category.Trim();
        string desc = (description ?? "").Trim();
        string now = NowTs();

        if (UseDb())
        {
            Change(() =>
            {
                var existing = LynDb.Table(TablePermissions).Where("perm_key", clean).First();
                if (existing is not null)
                {
                    LynDb.Table(TablePermissions).Where("perm_key", clean).Update(new Dictionary<string, object?>
                    {
                        ["label"] = lbl, ["category"] = cat, ["description"] = desc, ["updated_at"] = now
                    });
                }
                else
                {
                    LynDb.Table(TablePermissions).Insert(new Dictionary<string, object?>
                    {
                        ["perm_key"] = clean, ["label"] = lbl, ["category"] = cat, ["description"] = desc,
                        ["is_custom"] = 1, ["created_at"] = now, ["updated_at"] = now
                    });
                }
                return true;
            });
        }
        else
        {
            lock (MemLock)
            {
                MemPerms[clean] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["key"] = clean, ["label"] = lbl, ["category"] = cat, ["description"] = desc, ["isCustom"] = true
                };
            }
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["key"] = clean, ["label"] = lbl, ["category"] = cat, ["description"] = desc, ["isCustom"] = true
        };
    }

    /// <summary>Removes a permission object made in the Admin Console, from the roles that hold it too.</summary>
    public static bool DeleteCustomPermission(string key)
    {
        string clean = NormalizeKey(key);
        if (clean.Length == 0) return false;
        if (UseDb())
        {
            if (!HasTables()) return false;
            return Change(() =>
            {
                bool deleted = LynDb.Table(TablePermissions).Where("perm_key", clean).Delete() > 0;
                if (deleted) LynDb.Table(TableRolePermissions).Where("permission_key", clean).Delete();
                return deleted;
            });
        }
        lock (MemLock)
        {
            bool deleted = MemPerms.Remove(clean);
            if (deleted) foreach (var r in MemRoles.Values) r.Perms.Remove(clean);
            ClearCache();
            return deleted;
        }
    }

    // --- Roles CRUD ---

    public static Dictionary<string, object?> CreateRole(string name, string? slug = null, string description = "", IEnumerable<string>? permissions = null, bool isSystem = false)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Role name is required");
        string cleanName = name.Trim();
        string cleanSlug = SlugFor(string.IsNullOrWhiteSpace(slug) ? cleanName : slug, "role");
        var normPerms = NormalizeList(permissions ?? Array.Empty<string>());
        string now = NowTs();

        if (UseDb())
        {
            return Change(() =>
            {
                SlugIsFree(TableRoles, cleanSlug, 0, "Role");
                int id = (int)LynDb.Table(TableRoles).Insert(new Dictionary<string, object?>
                {
                    ["slug"] = cleanSlug, ["name"] = cleanName, ["description"] = description ?? "",
                    ["is_system"] = isSystem ? 1 : 0, ["created_at"] = now, ["updated_at"] = now
                });
                // What an earlier version, or somebody by hand, stored for this id when nothing had it
                LynDb.Table(TableUserRoles).Where("role_id", id).Delete();
                LynDb.Table(TableGroupRoles).Where("role_id", id).Delete();
                WritePermissions(id, normPerms);
                return GetRole(id)!;
            });
        }

        lock (MemLock)
        {
            SlugIsFree(MemRoles.Values.Any(r => r.Slug == cleanSlug), cleanSlug, "Role");
            int id = ++_memRoleSeq;
            var r = new MemRole(id, cleanSlug, cleanName, description ?? "", isSystem);
            foreach (var p in normPerms) r.Perms.Add(p);
            MemRoles[id] = r;
            ClearCache();
            return RoleToMap(r);
        }
    }

    public static Dictionary<string, object?> UpdateRole(int id, string name, string description = "", IEnumerable<string>? permissions = null, string? slug = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Role name is required");
        string cleanName = name.Trim();
        string? cleanSlug = string.IsNullOrWhiteSpace(slug) ? null : SlugFor(slug, "role");
        var normPerms = permissions is not null ? NormalizeList(permissions) : null;

        if (UseDb())
        {
            var upd = new Dictionary<string, object?> { ["name"] = cleanName, ["description"] = description ?? "", ["updated_at"] = NowTs() };
            if (cleanSlug is not null) upd["slug"] = cleanSlug;
            return Change(() =>
            {
                // Permissions written for a role id that doesn't exist yet would go to whichever role gets that id later
                if (!Held(TableRoles, new[] { id }).Contains(id)) throw NoRole(id);
                if (cleanSlug is not null) SlugIsFree(TableRoles, cleanSlug, id, "Role");
                LynDb.Table(TableRoles).Where("id", id).Update(upd);
                if (normPerms is not null) WritePermissions(id, normPerms);
                return GetRole(id)!;
            });
        }

        lock (MemLock)
        {
            if (!MemRoles.TryGetValue(id, out var r)) throw NoRole(id);
            if (cleanSlug is not null)
            {
                SlugIsFree(MemRoles.Values.Any(o => o.Id != id && o.Slug == cleanSlug), cleanSlug, "Role");
                r.Slug = cleanSlug;
            }
            r.Name = cleanName;
            r.Description = description ?? "";
            if (normPerms is not null) { r.Perms.Clear(); foreach (var p in normPerms) r.Perms.Add(p); }
            ClearCache();
            return RoleToMap(r);
        }
    }

    public static void SetRolePermissions(int roleId, IEnumerable<string> permissions)
    {
        var norm = NormalizeList(permissions);
        if (UseDb())
        {
            Change(() =>
            {
                if (!Held(TableRoles, new[] { roleId }).Contains(roleId)) throw NoRole(roleId);
                WritePermissions(roleId, norm);
                return true;
            });
            return;
        }
        lock (MemLock)
        {
            if (!MemRoles.TryGetValue(roleId, out var r)) throw NoRole(roleId);
            r.Perms.Clear();
            r.Perms.UnionWith(norm);
            ClearCache();
        }
    }

    private static void WritePermissions(int roleId, List<string> keys)
    {
        LynDb.Table(TableRolePermissions).Where("role_id", roleId).Delete();
        foreach (string p in keys)
            LynDb.Table(TableRolePermissions).Insert(new Dictionary<string, object?> { ["role_id"] = roleId, ["permission_key"] = p });
    }

    public static bool DeleteRole(int id)
    {
        if (UseDb())
        {
            if (!HasTables()) return false;
            return Change(() =>
            {
                Held(TableRoles, new[] { id }); // nobody assigns it meanwhile
                LynDb.Table(TableRolePermissions).Where("role_id", id).Delete();
                LynDb.Table(TableGroupRoles).Where("role_id", id).Delete();
                LynDb.Table(TableUserRoles).Where("role_id", id).Delete();
                return LynDb.Table(TableRoles).Where("id", id).Delete() > 0;
            });
        }
        lock (MemLock)
        {
            bool ok = MemRoles.Remove(id);
            foreach (var g in MemGroups.Values) g.RoleIds.Remove(id);
            foreach (var set in MemUserRoles.Values) set.Remove(id);
            ClearCache();
            return ok;
        }
    }

    public static Dictionary<string, object?>? GetRole(int id) => ListRoles().FirstOrDefault(r => (int)r["id"]! == id);

    /// <summary>Every role by name: id, slug, name, description, isSystem, permissions, permissionCount, groupIds, groupCount.</summary>
    public static List<Dictionary<string, object?>> ListRoles()
    {
        if (UseDb())
        {
            if (!TablesAreThere()) return new List<Dictionary<string, object?>>();
            var perms = LynDb.Table(TableRolePermissions).Get().ToLookup(r => Id(r["role_id"]), r => r["permission_key"]?.ToString() ?? "");
            var there = LynDb.Table(TableGroups).Get().Select(g => Id(g["id"])).ToHashSet();
            var groups = LynDb.Table(TableGroupRoles).Get().Where(r => there.Contains(Id(r["group_id"]))).ToLookup(r => Id(r["role_id"]), r => Id(r["group_id"]));
            return LynDb.Table(TableRoles).OrderBy("name").Get().Where(r => Id(r["id"]) != 0).Select(r =>
            {
                int id = Id(r["id"]);
                return RoleMap(id, Field(r, "slug"), Field(r, "name"), Field(r, "description"), Convert.ToInt32(r.GetValueOrDefault("is_system") ?? 0) != 0, perms[id], groups[id]);
            }).ToList();
        }
        lock (MemLock) return MemRoles.Values.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(RoleToMap).ToList();
    }

    private static string Field(Dictionary<string, object?> row, string name) => row.GetValueOrDefault(name)?.ToString() ?? "";

    private static Dictionary<string, object?> RoleToMap(MemRole r) =>
        RoleMap(r.Id, r.Slug, r.Name, r.Description, r.IsSystem, r.Perms, MemGroups.Values.Where(g => g.RoleIds.Contains(r.Id)).Select(g => g.Id));

    private static Dictionary<string, object?> RoleMap(int id, string slug, string name, string description, bool isSystem, IEnumerable<string> permissions, IEnumerable<int> groupIds)
    {
        var held = permissions.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var groups = groupIds.Distinct().OrderBy(x => x).ToList();
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = id, ["slug"] = slug, ["name"] = name, ["description"] = description, ["isSystem"] = isSystem,
            ["permissions"] = held, ["permissionCount"] = held.Count, ["groupIds"] = groups, ["groupCount"] = groups.Count
        };
    }

    // "R&D" and "R D" have one slug: a role's or group's slug is the user column value and the address it goes by
    private static void SlugIsFree(string table, string slug, int ownId, string what) =>
        SlugIsFree(LynDb.Table(table).Where("slug", slug).Get().Any(r => Id(r["id"]) != ownId), slug, what);

    private static void SlugIsFree(bool taken, string slug, string what)
    {
        if (taken) throw new ArgumentException($"{what} slug '{slug}' already exists");
    }

    // A name without Latin letters or digits has no slug of its own
    private static string SlugFor(string text, string what)
    {
        string slug = Slugify(text);
        return slug.Length > 0 ? slug : what + "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.Trim())))[..8].ToLowerInvariant();
    }

    // --- User Groups CRUD & Assignments ---

    public static Dictionary<string, object?> CreateUserGroup(string name, string? slug = null, string description = "", IEnumerable<int>? roleIds = null, IEnumerable<string>? memberIds = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Group name is required");
        string cleanName = name.Trim();
        string cleanSlug = SlugFor(string.IsNullOrWhiteSpace(slug) ? cleanName : slug, "group");
        var roles = roleIds?.Distinct().ToList() ?? new();
        var members = Members(memberIds ?? Array.Empty<string>());
        string now = NowTs();

        if (UseDb())
        {
            return Change(() =>
            {
                RolesAreThere(roles);
                SlugIsFree(TableGroups, cleanSlug, 0, "Group");
                int id = (int)LynDb.Table(TableGroups).Insert(new Dictionary<string, object?>
                {
                    ["slug"] = cleanSlug, ["name"] = cleanName, ["description"] = description ?? "",
                    ["created_at"] = now, ["updated_at"] = now
                });
                LynDb.Table(TableGroupRoles).Where("group_id", id).Delete(); // (as for a role: of a group that nothing was)
                LynDb.Table(TableGroupMembers).Where("group_id", id).Delete();
                foreach (int rid in roles) Link(TableGroupRoles, "group_id", id, "role_id", rid);
                foreach (string uid in members) Link(TableGroupMembers, "group_id", id, "user_id", uid);
                return ListUserGroups().First(g => (int)g["id"]! == id);
            });
        }

        lock (MemLock)
        {
            RolesAreThere(roles);
            SlugIsFree(MemGroups.Values.Any(o => o.Slug == cleanSlug), cleanSlug, "Group");
            int id = ++_memGroupSeq;
            var g = new MemGroup(id, cleanSlug, cleanName, description ?? "");
            g.RoleIds.UnionWith(roles);
            g.MemberIds.UnionWith(members);
            MemGroups[id] = g;
            ClearCache();
            return GroupToMap(g);
        }
    }

    public static Dictionary<string, object?> UpdateUserGroup(int id, string name, string description = "", IEnumerable<int>? roleIds = null, IEnumerable<string>? memberIds = null, string? slug = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Group name is required");
        string cleanName = name.Trim();
        string? cleanSlug = string.IsNullOrWhiteSpace(slug) ? null : SlugFor(slug, "group");
        var roles = roleIds?.Distinct().ToList();
        var members = memberIds is null ? null : Members(memberIds);

        if (UseDb())
        {
            var upd = new Dictionary<string, object?> { ["name"] = cleanName, ["description"] = description ?? "", ["updated_at"] = NowTs() };
            if (cleanSlug is not null) upd["slug"] = cleanSlug;
            return Change(() =>
            {
                if (!Held(TableGroups, new[] { id }).Contains(id)) throw NoGroup(id);
                RolesAreThere(roles ?? new());
                if (cleanSlug is not null) SlugIsFree(TableGroups, cleanSlug, id, "Group");
                LynDb.Table(TableGroups).Where("id", id).Update(upd);
                if (roles is not null)
                {
                    LynDb.Table(TableGroupRoles).Where("group_id", id).Delete();
                    foreach (int rid in roles) Link(TableGroupRoles, "group_id", id, "role_id", rid);
                }
                if (members is not null)
                {
                    LynDb.Table(TableGroupMembers).Where("group_id", id).Delete();
                    foreach (string uid in members) Link(TableGroupMembers, "group_id", id, "user_id", uid);
                }
                return ListUserGroups().First(g => (int)g["id"]! == id);
            });
        }

        lock (MemLock)
        {
            if (!MemGroups.TryGetValue(id, out var g)) throw NoGroup(id);
            RolesAreThere(roles ?? new());
            if (cleanSlug is not null)
            {
                SlugIsFree(MemGroups.Values.Any(o => o.Id != id && o.Slug == cleanSlug), cleanSlug, "Group");
                g.Slug = cleanSlug;
            }
            g.Name = cleanName;
            g.Description = description ?? "";
            if (roles is not null) { g.RoleIds.Clear(); g.RoleIds.UnionWith(roles); }
            if (members is not null) { g.MemberIds.Clear(); g.MemberIds.UnionWith(members); }
            ClearCache();
            return GroupToMap(g);
        }
    }

    /// <summary>Gives everyone in a group a role. A role that doesn't exist is refused: it would count as soon as a new
    /// role gets its id. So is a group that doesn't.</summary>
    public static void AssignRoleToGroup(int groupId, int roleId)
    {
        if (UseDb()) Change(() =>
        {
            GroupIsThere(groupId);
            RolesAreThere(new() { roleId });
            Link(TableGroupRoles, "group_id", groupId, "role_id", roleId);
            return true;
        });
        else lock (MemLock)
        {
            var g = MemGroups.GetValueOrDefault(groupId) ?? throw NoGroup(groupId);
            RolesAreThere(new() { roleId });
            g.RoleIds.Add(roleId);
            ClearCache();
        }
    }

    private static List<string> Members(IEnumerable<string> ids) => ids.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Refuses a role that doesn't exist. In the transaction, or the lock, of the change it is for.</summary>
    private static void RolesAreThere(List<int> ids)
    {
        var there = UseDb() ? Held(TableRoles, ids) : MemRoles.Keys.ToHashSet();
        foreach (int id in ids) if (!there.Contains(id)) throw NoRole(id);
    }

    private static void GroupIsThere(int id)
    {
        if (!Held(TableGroups, new[] { id }).Contains(id)) throw NoGroup(id);
    }

    /// <summary>Adds a row to a table of pairs, once.</summary>
    private static void Link(string table, string a, object x, string b, object y)
    {
        if (!LynDb.Table(table).Where(a, x).Where(b, y).Exists()) LynDb.Table(table).Insert(new Dictionary<string, object?> { [a] = x, [b] = y });
    }

    /// <summary>Adds an account to a group; its id isn't looked up. A group that doesn't exist is refused.</summary>
    public static void AddUserToGroup(object userId, int groupId)
    {
        string uid = userId.ToString()!.Trim();
        if (UseDb()) Change(() =>
        {
            GroupIsThere(groupId);
            Link(TableGroupMembers, "group_id", groupId, "user_id", uid);
            return true;
        });
        else lock (MemLock)
        {
            (MemGroups.GetValueOrDefault(groupId) ?? throw NoGroup(groupId)).MemberIds.Add(uid);
            ClearCache();
        }
    }

    public static void AssignRoleToUser(object userId, int roleId)
    {
        string uid = userId.ToString()!.Trim();
        if (UseDb()) Change(() =>
        {
            RolesAreThere(new() { roleId });
            Link(TableUserRoles, "user_id", uid, "role_id", roleId);
            return true;
        });
        else lock (MemLock)
        {
            RolesAreThere(new() { roleId });
            if (!MemUserRoles.TryGetValue(uid, out var set)) MemUserRoles[uid] = set = new HashSet<int>();
            set.Add(roleId);
            ClearCache();
        }
    }

    public static bool DeleteUserGroup(int id)
    {
        if (UseDb())
        {
            if (!HasTables()) return false;
            return Change(() =>
            {
                Held(TableGroups, new[] { id }); // nobody joins it meanwhile
                LynDb.Table(TableGroupRoles).Where("group_id", id).Delete();
                LynDb.Table(TableGroupMembers).Where("group_id", id).Delete();
                return LynDb.Table(TableGroups).Where("id", id).Delete() > 0;
            });
        }
        lock (MemLock)
        {
            bool ok = MemGroups.Remove(id);
            ClearCache();
            return ok;
        }
    }

    /// <summary>Every group by name: id, slug, name, description, roleIds, roles, memberIds, memberCount, effectivePermissions.</summary>
    public static List<Dictionary<string, object?>> ListUserGroups()
    {
        if (UseDb())
        {
            if (!TablesAreThere()) return new List<Dictionary<string, object?>>();
            var byId = ListRoles().ToDictionary(r => (int)r["id"]!);
            // (rows of a role that is gone are nobody's: whichever role gets its id next must not have them)
            var roles = LynDb.Table(TableGroupRoles).Get().Where(x => byId.ContainsKey(Id(x["role_id"]))).ToLookup(x => Id(x["group_id"]), x => Id(x["role_id"]));
            var members = LynDb.Table(TableGroupMembers).Get().ToLookup(x => Id(x["group_id"]), x => x["user_id"]?.ToString() ?? "");
            return LynDb.Table(TableGroups).OrderBy("name").Get().Where(g => Id(g["id"]) != 0).Select(g =>
            {
                int id = Id(g["id"]);
                return GroupMap(id, Field(g, "slug"), Field(g, "name"), Field(g, "description"), roles[id], members[id], byId);
            }).ToList();
        }
        lock (MemLock) return MemGroups.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Select(GroupToMap).ToList();
    }

    private static Dictionary<string, object?> GroupToMap(MemGroup g) =>
        GroupMap(g.Id, g.Slug, g.Name, g.Description, g.RoleIds, g.MemberIds, MemRoles.ToDictionary(r => r.Key, r => RoleToMap(r.Value)));

    private static Dictionary<string, object?> GroupMap(int id, string slug, string name, string description, IEnumerable<int> roleIds, IEnumerable<string> memberIds, Dictionary<int, Dictionary<string, object?>> roles)
    {
        var ids = roleIds.Distinct().OrderBy(x => x).ToList();
        var members = memberIds.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var held = ids.Where(roles.ContainsKey).Select(r => roles[r]).ToList();
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = id, ["slug"] = slug, ["name"] = name, ["description"] = description, ["roleIds"] = ids,
            ["roles"] = held.Select(r => new Dictionary<string, object?> { ["id"] = r["id"], ["slug"] = r["slug"], ["name"] = r["name"], ["permissionCount"] = r["permissionCount"] }).ToList(),
            ["memberIds"] = members, ["memberCount"] = members.Count,
            ["effectivePermissions"] = NormalizeList(held.SelectMany(r => (List<string>)r["permissions"]!))
        };
    }

    // --- Discovery & Inspection ---

    public static List<Dictionary<string, object?>> DiscoverInProject(LynProject? project)
    {
        var catalog = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);

        void Upsert(string key, string label, string category, string desc, Dictionary<string, object?> source, bool isCustom = false)
        {
            string clean = NormalizeKey(key);
            if (clean.Length == 0) return;
            if (!catalog.TryGetValue(clean, out var entry))
            {
                entry = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["key"] = clean,
                    ["label"] = string.IsNullOrWhiteSpace(label) ? HumanizeKey(clean) : label.Trim(),
                    ["category"] = string.IsNullOrWhiteSpace(category) ? CategoryOf(clean) : category.Trim(),
                    ["description"] = desc ?? "",
                    ["isCustom"] = isCustom,
                    ["sources"] = new List<Dictionary<string, object?>>()
                };
                catalog[clean] = entry;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(label) && entry["label"]?.ToString() == HumanizeKey(clean))
                    entry["label"] = label.Trim();
                if (!string.IsNullOrWhiteSpace(desc) && string.IsNullOrEmpty(entry["description"]?.ToString()))
                    entry["description"] = desc;
            }
            if (isCustom) entry["isCustom"] = true;
            var sources = (List<Dictionary<string, object?>>)entry["sources"]!;
            if (!sources.Any(s => s.Count == source.Count && s.All(kv => Equals(kv.Value, source.GetValueOrDefault(kv.Key))))) sources.Add(source);
        }

        void Declared(IEnumerable<Compiler.Analyzer.PermissionAnn> keys, string name, string file, int line)
        {
            foreach (var p in keys) Upsert(p.Key, p.Label, p.Group, p.Description, Source("component_attr", "[Permission]", name, project!.DisplayPath(file), line));
        }

        // 1. Programmatically defined
        foreach (var kv in DefinedMap)
        {
            var d = kv.Value;
            Upsert(kv.Key, d["label"]?.ToString() ?? "", d["category"]?.ToString() ?? "", d["description"]?.ToString() ?? "", Source("custom", "Permissions.Define()"));
        }

        // 2. Stored custom permissions
        if (UseDb())
        {
            if (TablesAreThere()) foreach (var row in LynDb.Table(TablePermissions).Get())
            {
                Upsert(row["perm_key"]?.ToString() ?? "", row.GetValueOrDefault("label")?.ToString() ?? "",
                    row.GetValueOrDefault("category")?.ToString() ?? "", row.GetValueOrDefault("description")?.ToString() ?? "", Source("custom", "Admin Console"), true);
            }
        }
        else lock (MemLock)
        {
            foreach (var kv in MemPerms)
            {
                var d = kv.Value;
                Upsert(kv.Key, d["label"]?.ToString() ?? "", d["category"]?.ToString() ?? "", d["description"]?.ToString() ?? "", Source("custom", "Admin Console"), true);
            }
        }

        // 3. Project .lynfs components, routes, RPCs, JSX tags & isAllowed calls
        if (project is not null)
        {
            foreach (var comp in project.Components.Values) Declared(comp.Permissions, comp.Name, comp.File, comp.Line);
            foreach (var ep in project.Endpoints) Declared(ep.Permissions, ep.Name, ep.File, ep.Line);
            foreach (var rpc in project.ServerRegistry.All()) Declared(rpc.Permissions, rpc.Name, rpc.File, rpc.Line);
            foreach (var fn in project.AdminOnlyFunctions) Declared(fn.Permissions, fn.Name, fn.File, fn.Line);
            foreach (var kv in project.CompiledFiles)
            {
                string file = project.DisplayPath(kv.Key);
                var analysis = kv.Value.Analysis;
                string raw = analysis.RawSource;
                Dictionary<string, object?> Found(string kind, string tag, int at)
                {
                    int line = raw.AsSpan(0, at).Count('\n') + 1;
                    string? within = analysis.Components.Select(c => (c.Name, c.Line)).Concat(analysis.Functions.Select(f => (f.Name, f.Line)))
                        .Where(f => f.Line <= line).OrderByDescending(f => f.Line).Select(f => f.Name).FirstOrDefault();
                    return Source(kind, tag, within, file, line);
                }
                foreach (Match m in JsxPermAttrRe.Matches(raw))
                {
                    string tag = m.Groups[1].Value;
                    foreach (string k in SplitKeys(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value))
                        Upsert(k, "", "", "", Found(char.IsUpper(tag[0]) ? "jsx_component" : "jsx_tag", $"<{tag} permission>", m.Index));
                }
                foreach (Match m in CallPermRe.Matches(raw))
                {
                    // Within what is returned, after the "(" or "<" its JSX starts with
                    int last = raw.LastIndexOf("return", m.Index, StringComparison.Ordinal);
                    bool inJsx = last >= 0 && Regex.IsMatch(raw[last..m.Index], @"\Areturn\s*\(?\s*<");
                    foreach (string k in SplitKeys(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value))
                        Upsert(k, "", "", "", Found(inJsx ? "jsx_flow" : "component_body", m.Value[..m.Value.IndexOf('(')].TrimEnd() + "()", m.Index));
                }
            }
        }

        return catalog.Values
            .OrderBy(x => x["category"]?.ToString(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x["key"]?.ToString(), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Dictionary<string, object?> Source(string kind, string tag, string? component = null, string? file = null, int line = 0)
    {
        var source = new Dictionary<string, object?>(StringComparer.Ordinal) { ["kind"] = kind, ["tag"] = tag };
        if (component is not null) source["component"] = component;
        if (file is not null) (source["file"], source["line"]) = (file, line);
        return source;
    }

    /// <summary>
    /// What a user may do and why: their groups, their roles (each with where it comes from) and the permissions all of it
    /// gives. "user" is null when no account has the id; a role or group may still name it.
    /// </summary>
    public static Dictionary<string, object?> InspectUser(object userId)
    {
        string uid = userId.ToString()!.Trim();
        var account = LynAuth.FindAccount(uid);
        object user = account ?? new Dictionary<string, object?> { ["id"] = uid };

        var from = new Dictionary<int, List<string>>();
        void Holds(int role, string why)
        {
            if (!from.TryGetValue(role, out var whys)) from[role] = whys = new List<string>();
            if (!whys.Contains(why)) whys.Add(why);
        }
        foreach (int role in DirectRoleIds(uid)) Holds(role, "direct assignment");
        var groups = ListUserGroups().Where(g => ((List<string>)g["memberIds"]!).Contains(uid)).ToList();
        foreach (var g in groups)
            foreach (int role in (List<int>)g["roleIds"]!) Holds(role, "group: " + g["name"]);
        var roles = ListRoles();
        string own = (ExtractField(user, "role")?.ToString() ?? "").Trim().ToLowerInvariant();
        foreach (var r in roles.Where(r => own.Length > 0 && own.Equals(r["slug"]))) Holds((int)r["id"]!, $"user.role ({own})");

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["user"] = account,
            ["groups"] = groups.Select(g => new Dictionary<string, object?> { ["id"] = g["id"], ["slug"] = g["slug"], ["name"] = g["name"] }).ToList(),
            ["roles"] = roles.Where(r => from.ContainsKey((int)r["id"]!)).Select(r => new Dictionary<string, object?>
            {
                ["id"] = r["id"], ["slug"] = r["slug"], ["name"] = r["name"], ["sources"] = from[(int)r["id"]!], ["permissions"] = r["permissions"]
            }).ToList(),
            ["permissions"] = EffectivePermissions(user)
        };
    }

    private static List<int> DirectRoleIds(string uid)
    {
        if (UseDb()) return HasTables() ? LynDb.Table(TableUserRoles).Where("user_id", uid).Get().Select(r => Id(r["role_id"])).ToList() : new();
        lock (MemLock) return MemUserRoles.TryGetValue(uid, out var direct) ? direct.ToList() : new();
    }

    // --- Internal Matching & Lookups ---

    private static List<int> DbUserRoleIds(object user)
    {
        var ids = new HashSet<int>();
        string? uid = LynAuth.IdOf(user)?.ToString();
        if (!string.IsNullOrEmpty(uid))
        {
            foreach (var r in LynDb.Table(TableUserRoles).Where("user_id", uid).Get())
                ids.Add(Id(r["role_id"]));
            var gids = LynDb.Table(TableGroupMembers).Where("user_id", uid).Get().Select(x => (object?)Id(x["group_id"])).ToList();
            if (gids.Count > 0) gids = LynDb.Table(TableGroups).WhereIn("id", gids).Get().Select(g => g["id"]).ToList();
            if (gids.Count > 0)
            {
                foreach (var gr in LynDb.Table(TableGroupRoles).WhereIn("group_id", gids).Get())
                    ids.Add(Id(gr["role_id"]));
            }
        }
        string? roleSlug = ExtractField(user, "role")?.ToString();
        if (!string.IsNullOrEmpty(roleSlug))
        {
            var r = LynDb.Table(TableRoles).Where("slug", roleSlug.Trim().ToLowerInvariant()).First();
            if (r is not null) ids.Add(Id(r["id"]));
        }
        // Rows can be left of a role or a group that is gone: they give nobody anything
        return ids.Count == 0 ? new() : LynDb.Table(TableRoles).WhereIn("id", ids.Cast<object?>()).Get().Select(r => Id(r["id"])).Where(id => id != 0).ToList();
    }

    private static HashSet<int> MemUserRoleIds(object user)
    {
        var ids = new HashSet<int>();
        string? uid = LynAuth.IdOf(user)?.ToString();
        if (!string.IsNullOrEmpty(uid))
        {
            if (MemUserRoles.TryGetValue(uid, out var direct)) foreach (int r in direct) ids.Add(r);
            foreach (var g in MemGroups.Values)
                if (g.MemberIds.Contains(uid)) foreach (int r in g.RoleIds) ids.Add(r);
        }
        string? roleSlug = ExtractField(user, "role")?.ToString()?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(roleSlug))
        {
            foreach (var r in MemRoles.Values)
                if (r.Slug.Equals(roleSlug, StringComparison.OrdinalIgnoreCase)) ids.Add(r.Id);
        }
        return ids;
    }

    public static bool Matches(string grant, string needle)
    {
        string g = NormalizeKey(grant);
        string n = NormalizeKey(needle);
        if (g.Length == 0 || n.Length == 0) return false;
        if (g == "*" || g == n) return true;
        if (g.EndsWith(".*", StringComparison.Ordinal) && n.StartsWith(g[..^1], StringComparison.Ordinal)) return true;
        if (g.EndsWith(":*", StringComparison.Ordinal) && n.StartsWith(g[..^1], StringComparison.Ordinal)) return true;
        return false;
    }

    public static string NormalizeKey(string? key) => (key ?? "").Trim().ToLowerInvariant();

    public static List<string> SplitKeys(string? raw) =>
        (raw ?? "").Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeKey).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal).ToList();

    private static List<string> NormalizeList(IEnumerable<string> list) =>
        list.Select(NormalizeKey).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

    internal static object? ExtractField(object target, string field) => HasField(target, field, out object? value) ? value : null;

    /// <summary>Whether a user has this field at all, also when nothing is in it.</summary>
    internal static bool HasField(object target, string field, out object? value)
    {
        value = null;
        if (target is IDictionary d)
        {
            object? key = d.Contains(field) ? field : d.Keys.Cast<object>().FirstOrDefault(k => string.Equals(k.ToString(), field, StringComparison.OrdinalIgnoreCase));
            if (key is null) return false;
            value = d[key];
            return true;
        }
        var prop = target.GetType().GetProperty(field, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
        value = prop?.GetValue(target);
        return prop is not null;
    }

    private static string? UserCacheKey(object user)
    {
        string? id = LynAuth.IdOf(user)?.ToString();
        string? role = ExtractField(user, "role")?.ToString();
        return id is not null ? $"u:{id}:{role}" : null;
    }

    private static string CategoryOf(string key)
    {
        int sep = key.IndexOfAny(new[] { '.', ':' });
        return sep > 0 ? HumanizeKey(key[..sep]) : "General";
    }

    private static string HumanizeKey(string key)
    {
        var parts = key.Split(new[] { '.', ':', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", parts.Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static string Slugify(string s) => SlugBadRe.Replace(s.Trim().ToLowerInvariant(), "-").Trim('-');
    private static string NowTs() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
}
