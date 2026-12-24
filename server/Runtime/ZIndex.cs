namespace LynServer.Runtime;

/// <summary>
/// Semantic z-index layer manager with SSR + browser parity (__pe.cs.zIndex / zIndexNext / zIndexRelease).
/// </summary>
public static class ZIndex
{
    private static readonly Dictionary<string, int> Layers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["base"] = 0,
        ["dropdown"] = 1000,
        ["sticky"] = 1100,
        ["overlay"] = 1200,
        ["modal"] = 1300,
        ["popover"] = 1400,
        ["toast"] = 1500,
        ["tooltip"] = 1600
    };

    private static readonly AsyncLocal<Dictionary<string, int>?> Counters = new();

    private static Dictionary<string, int> Store =>
        Counters.Value ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    public static int Get(string? layer = "base", int offset = 0)
    {
        string key = string.IsNullOrWhiteSpace(layer) ? "base" : layer.Trim();
        return (Layers.TryGetValue(key, out int b) ? b : 0) + offset;
    }

    public static int Next(string? layer = "modal")
    {
        string key = string.IsNullOrWhiteSpace(layer) ? "modal" : layer.Trim();
        var s = Store;
        int cur = s.TryGetValue(key, out int v) ? v : Get(key, 0);
        int next = cur + 1;
        s[key] = next;
        return next;
    }

    public static object? Release(string? layer, int val)
    {
        string key = string.IsNullOrWhiteSpace(layer) ? "modal" : layer.Trim();
        var s = Store;
        if (s.TryGetValue(key, out int cur) && cur == val)
        {
            s[key] = Math.Max(Get(key, 0), val - 1);
        }
        return null;
    }

    public static void Reset() => Counters.Value = null;
}
