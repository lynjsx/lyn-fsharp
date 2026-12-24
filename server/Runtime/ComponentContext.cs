using System.Text;
using LynServer.Json;

namespace LynServer.Runtime;

/// <summary>
/// Per-request SSR rendering context tracking islands, state scripts, runtime modules, __pe.cs helpers, and user.
/// </summary>
public sealed class ComponentContext
{
    public sealed class IslandRecord
    {
        public string Id { get; }
        public string Component { get; }
        public Dictionary<string, object?> State { get; }
        public Dictionary<string, object?> Props { get; }
        public Dictionary<string, object?> Live { get; }

        public IslandRecord(
            string id,
            string component,
            Dictionary<string, object?> state,
            Dictionary<string, object?> props,
            Dictionary<string, object?> live)
        {
            Id = id;
            Component = component;
            State = state;
            Props = props;
            Live = live;
        }
    }

    private static readonly AsyncLocal<ComponentContext?> CurrentLocal = new();

    public static ComponentContext? Current => CurrentLocal.Value;

    public static T WithContext<T>(ComponentContext ctx, Func<T> action)
    {
        var prev = CurrentLocal.Value;
        CurrentLocal.Value = ctx;
        try
        {
            return action();
        }
        finally
        {
            CurrentLocal.Value = prev;
        }
    }

    public ContextStore ContextStore { get; }
    public LiveHub LiveHub { get; }
    public object? User { get; }
    /// <summary>The request being answered (a page's, an RPC's or an endpoint's); null outside one.</summary>
    public Http.LynRequest? Request { get; init; }
    public List<IslandRecord> Islands { get; } = new();
    public HashSet<string> Modules { get; } = new(StringComparer.Ordinal);
    /// <summary>Whether the page's browser code asks isAllowed().</summary>
    public bool AsksPermissions { get; set; }
    public HashSet<string> UsedComponents { get; } = new(StringComparer.Ordinal);
    private int _islandSeq;

    public ComponentContext(ContextStore? contextStore = null, LiveHub? liveHub = null, object? user = null)
    {
        ContextStore = contextStore ?? new ContextStore();
        LiveHub = liveHub ?? LiveHub.Global;
        User = user;
        LiveFrom = LiveHub.Cursor;
    }

    /// <summary>The number of the newest event when the page began: the browser asks for those after it, so one that came while
    /// the page read its values isn't lost.</summary>
    internal long LiveFrom { get; }

    public string NextIslandId() => "i" + (++_islandSeq);

    public string RegisterIsland(
        string id,
        string component,
        Dictionary<string, object?> state,
        Dictionary<string, object?> props,
        Dictionary<string, object?> live,
        IEnumerable<string> modules,
        bool asksPermissions)
    {
        var isl = new IslandRecord(id, component, state, props, live);
        Islands.Add(isl);
        UsedComponents.Add(component);
        foreach (var m in modules) Modules.Add(m);
        AsksPermissions |= asksPermissions;
        return RenderIslandStateScript(isl);
    }

    public static string RenderIslandStateScript(IslandRecord isl)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["state"] = isl.State,
            ["props"] = isl.Props
        };
        if (isl.Live.Count > 0) payload["live"] = isl.Live;
        string json = BrowserRuntime.EscapeInlineJson(LynJson.Stringify(payload));
        return $"<script type=\"application/json\" data-pe-state=\"{isl.Id}\">{json}</script>";
    }

    public string RenderStateScripts() => "";
}
