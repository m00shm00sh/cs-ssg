using System.Security.Cryptography;
using System.Text;
using ZiggyCreatures.Caching.Fusion;

namespace CsSsg.Src.RateLimiting;

/// <summary>
/// Tracks failed login attempts per account. Implementations may be process-local (for example FusionCache) or
/// backed by a store with atomic counters (for example Redis).
/// </summary>
internal interface ILoginAttemptLimiter
{
    /// <summary>
    /// Gets the remaining lockout duration, or <c>null</c> if the account is not locked out.
    /// </summary>
    Task<TimeSpan?> GetLockoutRemainingAsync(string email, CancellationToken token);

    /// <summary>
    /// Records a failed attempt and starts/advances the lockout window as needed.
    /// </summary>
    Task RecordFailureAsync(string email, CancellationToken token);

    /// <summary>
    /// Clears the failure counter after a successful login.
    /// </summary>
    Task ClearAsync(string email, CancellationToken token);
}

/// <summary>
/// FusionCache-backed login attempt limiter. Each insert has an explicit per-key TTL, so a lockout expires
/// automatically; if a FusionCache L2 is configured, the same entry options apply there.
/// <para>
/// Counter updates are process-local. A configured L2 shares entries across instances, but FusionCache does not
/// provide an atomic read-modify-write, so this implementation cannot guarantee distributed atomicity. A direct
/// Redis (or equivalent) implementation using atomic <c>INCR</c>/<c>EXPIRE</c> is required for a correct
/// cluster-wide lockout.
/// </para>
/// </summary>
internal sealed partial class FusionCacheLoginAttemptLimiter(
    IFusionCache cache, RateLimitOptions rateLimitOptions, ILogger<FusionCacheLoginAttemptLimiter> logger)
    : ILoginAttemptLimiter
{
    // Serializes updates only within this process. Cross-instance atomicity requires a store such as Redis.
    private static readonly SemaphoreSlim UpdateGate = new(1, 1);

    public async Task<TimeSpan?> GetLockoutRemainingAsync(string email, CancellationToken token)
    {
        var limit = rateLimitOptions.LoginEmail;
        if (!limit.Enabled || limit.FailureLimit <= 0 || limit.FailureWindowSeconds <= 0)
            return null;

        var state = await cache.TryGetAsync<LoginFailureState>(_key(email), token: token);
        if (!state.HasValue || state.Value.Count < limit.FailureLimit)
            return null;

        var remaining = state.Value.FirstFailureAt
                        + TimeSpan.FromSeconds(limit.FailureWindowSeconds)
                        - DateTimeOffset.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    public async Task RecordFailureAsync(string email, CancellationToken token)
    {
        var limit = rateLimitOptions.LoginEmail;
        if (!limit.Enabled || limit.FailureLimit <= 0 || limit.FailureWindowSeconds <= 0)
            return;

        var key = _key(email);
        await UpdateGate.WaitAsync(token);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var state = await cache.TryGetAsync<LoginFailureState>(key, token: token);
            var next = !state.HasValue
                       || now - state.Value.FirstFailureAt >= TimeSpan.FromSeconds(limit.FailureWindowSeconds)
                ? new LoginFailureState(1, now)
                : state.Value with { Count = state.Value.Count + 1 };

            // Anchor the TTL to the first failure so retries cannot extend the lockout indefinitely. This is the
            // per-key insert TTL that a future Redis implementation would replace with atomic INCR + EXPIRE.
            var remaining = next.FirstFailureAt
                            + TimeSpan.FromSeconds(limit.FailureWindowSeconds)
                            - now;
            if (remaining <= TimeSpan.Zero)
                return;

            await cache.SetAsync(key, next,
                new FusionCacheEntryOptions { Duration = remaining }, token: token);
            LogLoginFailureRecorded(logger, email, next.Count,
                (long)Math.Ceiling(remaining.TotalSeconds));
        }
        finally
        {
            UpdateGate.Release();
        }
    }

    public async Task ClearAsync(string email, CancellationToken token)
    {
        if (!rateLimitOptions.LoginEmail.Enabled)
            return;
        await cache.RemoveAsync(_key(email), token: token);
    }

    private static string _key(string email)
    {
        // Never use the raw email as a cache key: hash the normalized value so the cache/L2 stores no PII and
        // casing/whitespace variants map to the same counter.
        var normalized = email.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"security/login-failures/{Convert.ToHexString(hash)}";
    }

    [LoggerMessage(LogLevel.Information,
        "login: failure recorded email={email} count={count} ttl_seconds={ttlSeconds}")]
    private static partial void LogLoginFailureRecorded(ILogger logger, string email, int count, long ttlSeconds);
}

internal sealed record LoginFailureState(int Count, DateTimeOffset FirstFailureAt);
