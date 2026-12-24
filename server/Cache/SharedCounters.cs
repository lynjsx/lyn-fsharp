using System.Globalization;
using LynServer.Http;

namespace LynServer.Cache;

/// <summary>
/// Counts that must hold across processes (rate limits, console logins, service signatures), kept in the configured
/// cache store. With the default MemoryStore there is nothing to share: callers keep their own count per process.
/// </summary>
internal static class SharedCounters
{
    private const int RetryAfterFailureMs = 10_000;
    private static long _downUntil;

    private static bool HasSharedStore => LynCache.Store is not LynCache.MemoryStore;

    /// <summary>Counts one hit and says whether it is over max for the current window. False without a shared store,
    /// and while the store can't be reached (the caller's count per process still applies).</summary>
    public static bool Over(string key, int max, int perSeconds)
    {
        if (!HasSharedStore || Environment.TickCount64 < Interlocked.Read(ref _downUntil)) return false;
        try { return LynCache.Store.Increment(WindowKey(key, perSeconds), 1, Math.Max(1, perSeconds)) > max; }
        catch (Exception ex)
        {
            // Don't make every request wait for a store that is down
            Interlocked.Exchange(ref _downUntil, Environment.TickCount64 + RetryAfterFailureMs);
            Console.Error.WriteLine("[Lyn] Shared rate limits are unavailable, counting per process: " + LynResponse.LogSafe(ex.Message));
            return false;
        }
    }

    /// <summary>Forgets the hits of the current window.</summary>
    public static void Clear(string key, int perSeconds)
    {
        if (!HasSharedStore) return;
        try { LynCache.Store.Forget(WindowKey(key, perSeconds)); }
        catch (Exception) { /* the window ends by itself */ }
    }

    /// <summary>True when the key was never claimed before, in any process. Refuses when the store can't answer.</summary>
    public static bool Claim(string key, int ttlSeconds)
    {
        if (!HasSharedStore) return true;
        try { return LynCache.Store.Increment(key, 1, ttlSeconds) == 1; }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[Lyn] Refused a signed service call, the cache store can't be reached: " + LynResponse.LogSafe(ex.Message));
            return false;
        }
    }

    internal static void Reset() => Interlocked.Exchange(ref _downUntil, 0);

    private static string WindowKey(string key, int perSeconds) =>
        "lyn:limit:" + key + ":" + (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Math.Max(1, perSeconds)).ToString(CultureInfo.InvariantCulture);
}
