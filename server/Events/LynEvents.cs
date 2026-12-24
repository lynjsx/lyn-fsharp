using System.Collections.Concurrent;

namespace LynServer.Events;

/// <summary>
/// Synchronous in-process domain event bus.
/// </summary>
public static class LynEvents
{
    private sealed record Listener(Action<object?> Handler, bool Once);
    private static readonly ConcurrentDictionary<string, List<Listener>> Listeners = new(StringComparer.Ordinal);

    public static void On(string eventName, Action<object?> handler)
    {
        var list = Listeners.GetOrAdd(eventName, _ => new List<Listener>());
        lock (list) list.Add(new Listener(handler, false));
    }

    public static void Once(string eventName, Action<object?> handler)
    {
        var list = Listeners.GetOrAdd(eventName, _ => new List<Listener>());
        lock (list) list.Add(new Listener(handler, true));
    }

    public static int Emit(string eventName, object? payload = null)
    {
        if (!Listeners.TryGetValue(eventName, out var list)) return 0;
        List<Listener> snapshot;
        lock (list)
        {
            snapshot = new List<Listener>(list);
            list.RemoveAll(l => l.Once);
        }
        foreach (var l in snapshot) l.Handler(payload);
        return snapshot.Count;
    }

    public static void Off(string eventName) => Listeners.TryRemove(eventName, out _);
    public static void Reset() => Listeners.Clear();
}
