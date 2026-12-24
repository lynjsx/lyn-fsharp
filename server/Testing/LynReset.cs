using LynServer.Admin;
using LynServer.Auth;
using LynServer.Cache;
using LynServer.Db;
using LynServer.Env;
using LynServer.Events;
using LynServer.Mail;
using LynServer.Queue;
using LynServer.Runtime;
using LynServer.Schedule;
using LynServer.Service;
using LynServer.Storage;

namespace LynServer.Testing;

/// <summary>
/// Puts every process-wide piece of Lyn state back to how a fresh process starts: database connections,
/// permission caches and grants, rate-limit buckets, the RPC guard, the live hub, services, cache, queue, schedule,
/// events, storage disks, mail driver, auth configuration and revocations, context policies, source maps, the
/// config store and production flag, and the notices printed once. Call it between tests that configure Lyn
/// differently, so one test's setup (or a cached grant) can't decide another's result.
/// </summary>
public static class LynReset
{
    public static void All()
    {
        LynDb.Reset();            // also clears the Permissions caches (DatabaseChanged)
        Permissions.Reset();
        ServerRegistry.ClearRateLimits();
        Cache.SharedCounters.Reset();
        ServerRegistry.Configure(null);
        AdminPanel.ClearRateLimits();
        AdminGroups.Reset();
        AdminRegistry.Reset();
        LiveHub.ResetGlobal();
        LynService.Reset();
        LynCache.Reset();
        LynQueue.Reset();
        LynSchedule.Reset();
        Studio.Activity.KeepIn(null);
        LynEvents.Reset();
        LynStorage.Reset();
        LynMail.Reset();
        LynAuth.Reset();
        ContextStore.ResetPolicies();
        LynSourceMap.Clear();
        LynConfig.ResetStore();
        LynConfig.ResetProduction();
        LynConfig.ResetNotices();
        Ui.RemoteRegistry.SetFetcher(null);
        LynEnv.Reset();
    }
}
