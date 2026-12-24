namespace LynServer.Compiler;

/// <summary>What the compiler found in a source file: components, functions and what is declared about them.</summary>
public static class Analyzer
{
    public sealed record RouteAnn(string Path, List<string> Methods);
    public sealed record AuthAnn(string? Ability);
    public sealed record RateLimitAnn(int Max, int PerSeconds);
    public sealed record ServiceAnn(string Name);
    public sealed record MiddlewareAnn(string TypeName);

    public sealed class PermissionAnn
    {
        public string Key { get; }
        public string Label { get; }
        public string Group { get; }
        public string Description { get; }
        public string Fallback { get; }
        public bool Enforce { get; }

        public PermissionAnn(string key, string label, string group, string description, string fallback, bool enforce)
        {
            string clean = (key ?? "").Trim();
            if (clean.Length == 0) throw new ArgumentException("[Permission] key cannot be empty");
            Key = clean;
            Label = (label ?? "").Trim();
            Group = (group ?? "").Trim();
            Description = (description ?? "").Trim();
            Fallback = fallback ?? "";
            Enforce = enforce;
        }
    }

    public sealed record Param(string Type, string Name, string? DefaultExpr);
    public sealed record StateVar(string Name, string InitCode);
    public sealed record ContextVar(string Name, string KeyCode, string DefaultCode);
    public sealed record LiveVar(string Name, string? ChannelCode, string InitCode);
    public sealed record CallSpec(string VarName, string TargetCode, Dictionary<string, string> Options, bool IsCallback);

    public sealed class CompDef
    {
        public string Name { get; }
        public List<Param> Params { get; }
        public string Body { get; }
        /// <summary>The .lynfs line the body's text starts on.</summary>
        public int BodyLine { get; set; }
        public int Line { get; }
        public RouteAnn? Route { get; }
        public AuthAnn? Auth { get; }
        public RateLimitAnn? RateLimit { get; }
        public List<PermissionAnn> Permissions { get; }
        public List<MiddlewareAnn> Middlewares { get; }
        public List<StateVar> StateVars { get; } = new();
        public List<ContextVar> ContextVars { get; } = new();
        public List<LiveVar> LiveVars { get; } = new();
        public List<CallSpec> CallSpecs { get; } = new();
        public bool UsesPagePath { get; set; }
        public bool UsesNav { get; set; }
        public bool IsInteractive { get; set; }
        public bool UsesServer { get; set; }

        public CompDef(
            string name, List<Param> parameters, string body, int line,
            RouteAnn? route, AuthAnn? auth, RateLimitAnn? rateLimit,
            List<PermissionAnn> permissions, List<MiddlewareAnn> middlewares)
        {
            Name = name;
            Params = parameters;
            Body = body;
            Line = line;
            Route = route;
            Auth = auth;
            RateLimit = rateLimit;
            Permissions = new List<PermissionAnn>(permissions);
            Middlewares = new List<MiddlewareAnn>(middlewares);
        }
    }

    public sealed class FnDef
    {
        public string ReturnType { get; }
        public string Name { get; }
        public List<Param> Params { get; }
        public string Body { get; }
        public int Line { get; }
        public int BodyLine { get; set; }
        public RouteAnn? Route { get; }
        public AuthAnn? Auth { get; }
        public RateLimitAnn? RateLimit { get; }
        public ServiceAnn? Service { get; }
        public List<PermissionAnn> Permissions { get; }
        public List<MiddlewareAnn> Middlewares { get; }
        public AdminMeta? Admin { get; }
        public string DocSummary { get; }
        public bool CalledFromHandlers { get; set; }
        public bool IsPrivate { get; set; }
        public bool IsAsync { get; set; }

        public FnDef(
            string returnType, string name, List<Param> parameters, string body, int line,
            RouteAnn? route, AuthAnn? auth, RateLimitAnn? rateLimit, ServiceAnn? service,
            List<PermissionAnn> permissions, List<MiddlewareAnn> middlewares,
            AdminMeta? admin, string docSummary)
        {
            ReturnType = returnType;
            Name = name;
            Params = parameters;
            Body = body;
            Line = line;
            Route = route;
            Auth = auth;
            RateLimit = rateLimit;
            Service = service;
            Permissions = new List<PermissionAnn>(permissions);
            Middlewares = new List<MiddlewareAnn>(middlewares);
            Admin = admin;
            DocSummary = docSummary ?? "";
        }
    }

    public sealed record Analysis(
        string File,
        string RawSource,
        List<CompDef> Components,
        List<FnDef> Functions)
    {
        /// <summary>What Studio's component graph shows of this file.</summary>
        public FileGraph Graph { get; init; } = new();
    }

    /// <summary>What a component or function of a file renders, calls, reads and writes.</summary>
    public sealed class FileGraph
    {
        /// <summary>For each component: the components in its markup, with the props they get.</summary>
        public Dictionary<string, List<(string Child, List<string> Props, int Line)>> Renders { get; init; } = new(StringComparer.Ordinal);
        /// <summary>For each component or function: the keys of context() it reads or writes ("read", "write").</summary>
        public Dictionary<string, List<(string Key, string How, string Origin, string? Default, string? Variable)>> Stores { get; init; } = new(StringComparer.Ordinal);
    }
}
