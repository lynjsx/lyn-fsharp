using System.Collections;
using System.Collections.Concurrent;
using LynServer.Http;

namespace LynServer;

public sealed class AdminMeta
{
    public string Group { get; set; } = "General";
    public string Type { get; set; } = AdminType.Action;
    public string? Title { get; set; }
    public string Description { get; set; } = "";
    public string Icon { get; set; } = "";
    public int Order { get; set; } = 100;
    public int? GroupOrder { get; set; }
    public string? Ability { get; set; }
    public Dictionary<string, Dictionary<string, object?>> Fields { get; set; } = new(StringComparer.Ordinal);
    public List<string> Columns { get; set; } = new();
    public string? Confirm { get; set; }
    public bool Danger { get; set; }
    public bool? AutoLoad { get; set; }
    public string? SubmitLabel { get; set; }
    public bool Hidden { get; set; }

    public static bool DefaultAutoLoad(string type) =>
        type is AdminType.Table or AdminType.Stats or AdminType.Chart or AdminType.Log or AdminType.Detail;

    /// <summary>A select's choices as value and label, from texts ("member", "member=Member", "=All" for an empty value) or
    /// from maps that already have them.</summary>
    internal static List<Dictionary<string, object?>> Options(object? choices)
    {
        var options = new List<Dictionary<string, object?>>();
        if (choices is null or string || choices is not IEnumerable all) return options;
        foreach (object? choice in all)
        {
            string text = choice?.ToString() ?? "";
            int eq = text.IndexOf('=');
            var (value, label) = choice is IDictionary map ? (map["value"]?.ToString() ?? "", (map["label"] ?? map["value"])?.ToString() ?? "")
                : eq < 0 ? (text, text) : (text[..eq], text[(eq + 1)..]);
            options.Add(new Dictionary<string, object?> { ["value"] = value, ["label"] = label });
        }
        return options;
    }
}

public static class AdminGroups
{
    public sealed record GroupMeta(string Name, string Icon, int Order, string Description);

    private static readonly ConcurrentDictionary<string, GroupMeta> GroupsMap = new(StringComparer.OrdinalIgnoreCase);

    public static void Group(string name, string icon = "", int order = 100, string description = "")
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        string clean = name.Trim();
        GroupsMap[clean] = new GroupMeta(clean, icon ?? "", order, description ?? "");
    }

    public static Dictionary<string, GroupMeta> Groups() =>
        new(GroupsMap, StringComparer.OrdinalIgnoreCase);

    public static void Reset() => GroupsMap.Clear();
}

public static class AdminRegistry
{
    public sealed record ParamSpec(
        string Name,
        string CsType = "string",
        bool Required = true,
        bool Nullable = false,
        object? DefaultValue = null);

    public sealed class RegisteredItem
    {
        public string Id { get; }
        public AdminMeta Meta { get; }
        public List<ParamSpec> Params { get; }
        public Func<Dictionary<string, object?>, LynRequest, object?> Handler { get; }
        public string Source { get; }

        public RegisteredItem(
            string id,
            AdminMeta meta,
            List<ParamSpec> parameters,
            Func<Dictionary<string, object?>, LynRequest, object?> handler,
            string source = "AdminRegistry")
        {
            Id = id;
            Meta = meta;
            Params = parameters;
            Handler = handler;
            Source = source;
        }
    }

    private static readonly ConcurrentDictionary<string, RegisteredItem> Items = new(StringComparer.Ordinal);

    public static void Register(RegisteredItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id))
            throw new ArgumentException("Admin item id cannot be empty");
        Items[item.Id.Trim()] = item;
    }

    /// <summary>
    /// Adds a lambda or method to the Admin Console: it takes the arguments (by name) and the request. <paramref name="fields"/>
    /// says how a parameter is asked for: type, label, options, placeholder, help, default, required, min, max, step, rows.
    /// </summary>
    public static void Register(
        string id,
        string group,
        string type,
        string title,
        Func<Dictionary<string, object?>, LynRequest, object?> handler,
        List<ParamSpec>? parameters = null,
        string? description = null,
        string? ability = null,
        List<string>? columns = null,
        string? confirm = null,
        bool danger = false,
        int order = 100,
        string icon = "",
        Dictionary<string, Dictionary<string, object?>>? fields = null,
        bool? autoLoad = null,
        string? submitLabel = null,
        int? groupOrder = null)
    {
        var meta = new AdminMeta
        {
            Group = group,
            Type = type,
            Title = title,
            Description = description ?? "",
            Ability = ability,
            Columns = columns ?? new List<string>(),
            Confirm = confirm,
            Danger = danger,
            Order = order,
            Icon = icon,
            Fields = fields ?? new(StringComparer.Ordinal),
            AutoLoad = autoLoad,
            SubmitLabel = submitLabel,
            GroupOrder = groupOrder
        };
        Register(new RegisteredItem(id, meta, parameters ?? new List<ParamSpec>(), handler));
    }

    public static Dictionary<string, RegisteredItem> Registered() => new(Items, StringComparer.Ordinal);

    public static void Reset() => Items.Clear();
}
