using Lyn.Admin;
using Lyn.Auth;
using Lyn.Cache;
using Lyn.Db;
using Lyn.Env;
using Lyn.Events;
using Lyn.Mail;
using Lyn.Queue;
using Lyn.Runtime;
using Lyn.Schedule;
using Lyn.Service;
using Lyn.Storage;

namespace Lyn.Testing;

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
