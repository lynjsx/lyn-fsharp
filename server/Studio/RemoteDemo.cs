namespace LynServer.Studio;

/// <summary>
/// The demo of a component from the online registry is somebody else's code. Lyn C# runs one in a sandbox of the system,
/// with a list of what it may use; for F# code there is no such list yet, so Lyn F# doesn't run it: Studio shows the source.
/// </summary>
internal static class RemoteDemo
{
    internal const string NotRun = "Demos of online components aren't run in Lyn F# yet: they are other people's code. The preview shows the source, and the component can be installed all the same";

    public static string Page(string title, string component, string demo) => throw new LynErrors.HttpError(NotRun, 501);
}
