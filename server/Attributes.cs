namespace LynServer;

public static class AdminType
{
    public const string Table = "table";
    public const string Stats = "stats";
    public const string Form = "form";
    public const string Action = "action";
    public const string Log = "log";
    public const string Detail = "detail";
    public const string Chart = "chart";
    public const string Import = "import";
    public const string Custom = "custom";
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RouteAttribute : Attribute
{
    public string Path { get; }
    public string[] Methods { get; set; }

    public RouteAttribute(string path, params string[] methods)
    {
        Path = path;
        Methods = methods is { Length: > 0 } ? methods : new[] { "GET" };
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class AuthAttribute : Attribute
{
    public string? Ability { get; }

    public AuthAttribute(string? ability = null)
    {
        Ability = string.IsNullOrWhiteSpace(ability) ? null : ability.Trim();
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RateLimitAttribute : Attribute
{
    public int Max { get; set; } = 60;
    public int Per { get; set; } = 60;

    public RateLimitAttribute() { }
    public RateLimitAttribute(int max, int per = 60)
    {
        Max = max;
        Per = per;
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class PermissionAttribute : Attribute
{
    public string Key { get; }
    public string Label { get; set; } = "";
    public string Group { get; set; } = "";
    public string Description { get; set; } = "";
    public string Fallback { get; set; } = "";
    public bool Enforce { get; set; } = true;

    public PermissionAttribute(string key)
    {
        Key = key?.Trim() ?? "";
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class AdminAttribute : Attribute
{
    public string Group { get; set; } = "General";
    public string Type { get; set; } = AdminType.Action;
    public string? Title { get; set; }
    public string Description { get; set; } = "";
    public string Icon { get; set; } = "";
    public int Order { get; set; } = 100;
    public int GroupOrder { get; set; } = int.MinValue;
    public string? Ability { get; set; }
    public string[] Columns { get; set; } = Array.Empty<string>();
    public string? Confirm { get; set; }
    public bool Danger { get; set; }
    public string? AutoLoad { get; set; }
    public string? SubmitLabel { get; set; }
    public bool Hidden { get; set; }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class AdminFieldAttribute : Attribute
{
    public string Name { get; }
    public string Type { get; set; } = "";
    public string Label { get; set; } = "";
    public string Placeholder { get; set; } = "";
    public string Help { get; set; } = "";
    public string? DefaultValue { get; set; }
    public string? Required { get; set; }
    public string? Min { get; set; }
    public string? Max { get; set; }
    public string? Step { get; set; }
    public int Rows { get; set; } = 3;
    public string[] Options { get; set; } = Array.Empty<string>();

    public AdminFieldAttribute(string name)
    {
        Name = name;
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ServiceAttribute : Attribute
{
    public string Name { get; }

    public ServiceAttribute(string name)
    {
        Name = name?.Trim() ?? "";
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class MiddlewareAttribute : Attribute
{
    public Type MiddlewareType { get; }

    public MiddlewareAttribute(Type middlewareType)
    {
        MiddlewareType = middlewareType;
    }
}
