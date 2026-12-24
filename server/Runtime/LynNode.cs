namespace Lyn.Runtime;

/// <summary>
/// Represents a rendered HTML fragment returned by a .lynfs component.
/// </summary>
public sealed class LynNode
{
    public string Html { get; }

    public LynNode(string? html)
    {
        Html = html ?? "";
    }

    public override string ToString() => Html;

    public static implicit operator string(LynNode? node) => node?.Html ?? "";
}
