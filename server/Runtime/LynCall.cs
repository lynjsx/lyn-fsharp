namespace LynServer.Runtime;

/// <summary>
/// Server-side representation of a reactive call() wrapper (mirrors browser call.js state slots).
/// </summary>
public sealed class LynCall
{
    public object? data { get; set; }
    /// <summary>Where the call is: "idle" (not run yet), "loading", "success" or "error" (as call.js sets it).</summary>
    public string status { get; set; } = "idle";
    public string? error { get; set; }
    public bool loading { get; set; }
    public int progress { get; set; }
    /// <summary>
    /// What a failed call's response said beyond its message: the server's "data" (a 422's {"errors": {...}} per
    /// field, a server function's RpcError data), or its "errors"; null when it said nothing more, and while a call runs.
    /// </summary>
    public object? errorData { get; set; }
    /// <summary>
    /// The HTTP status of the last response (404, 422, ...; 200 for a callback that resolved to something other than a
    /// Response); 0 before the first response, while a call runs and after a network error.
    /// </summary>
    public int code { get; set; }

    public object? run(params object?[] args) => null;
}
