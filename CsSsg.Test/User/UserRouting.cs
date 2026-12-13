using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Observability;
using CsSsg.Src.RateLimiting;

using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.User;

/// <summary>
/// User routing implementation shared by unit tests.
/// </summary>
internal sealed class UserRouting(PasswordHasherRegistry passwordSvc, IFusionCache cache,
    ILoggerFactory loggerFactory, RateLimitOptions? rateLimitOptions = null, AppMetrics? metrics = null)
{
    internal CsSsg.Src.User.RoutingImpl Shared { get; } = new(passwordSvc, cache, loggerFactory,
        new FusionCacheLoginAttemptLimiter(cache, rateLimitOptions ?? new RateLimitOptions(),
            loggerFactory.CreateLogger<FusionCacheLoginAttemptLimiter>()),
        metrics ?? TestMetrics.Create());
}
