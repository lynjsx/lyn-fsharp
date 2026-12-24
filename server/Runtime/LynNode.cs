namespace LynServer.Runtime;

/// <summary>
/// Represents a rendered HTML fragment returned by a .lynfs component.
/// </summary>
public sealed class LynNode
{
    public string Html { get; }
    /// <summary>Whether this is exactly one element: a component's marks can go on it.</summary>
    public bool Root { get; init; }

    public LynNode(string? html)
    {
        Html = html ?? "";
    }

    public override string ToString() => Html;

    public static implicit operator string(LynNode? node) => node?.Html ?? "";
}
