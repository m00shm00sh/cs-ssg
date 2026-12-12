using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.RateLimiting;

namespace CsSsg.Test.User;

/// <summary>
/// User routing implementation shared by unit tests.
/// </summary>
internal sealed class UserRouting(PasswordHasherRegistry passwordSvc, IFusionCache cache,
    ILoggerFactory loggerFactory, RateLimitOptions? rateLimitOptions = null)
{
    internal CsSsg.Src.User.RoutingImpl Shared { get; } = new(passwordSvc, cache, loggerFactory,
        new FusionCacheLoginAttemptLimiter(cache, rateLimitOptions ?? new RateLimitOptions(),
            loggerFactory.CreateLogger<FusionCacheLoginAttemptLimiter>()));
}
