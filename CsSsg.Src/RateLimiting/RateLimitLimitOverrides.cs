using CsSsg.Src.Auth;
using CsSsg.Src.Db;

namespace CsSsg.Src.RateLimiting;

/// <summary>
/// Optional per-subject limit overrides. This is the seam for API-key/bulk-worker-specific bucketing.
/// </summary>
internal interface IRateLimitLimitOverrides
{
    /// <summary>
    /// Returns the effective limits for the request and bucket, or <c>null</c> to use the bucket defaults.
    /// </summary>
    BucketLimitOptions? Resolve(HttpContext context, string bucket, RateLimitSubject subject);
}

/// <summary>
/// Stub implementation: performs no overrides, preserving the configured bucket defaults.
/// </summary>
internal sealed class NoopRateLimitLimitOverrides : IRateLimitLimitOverrides
{
    internal static readonly NoopRateLimitLimitOverrides Instance = new();

    public BucketLimitOptions? Resolve(HttpContext context, string bucket, RateLimitSubject subject) => null;
}

/// <summary>
/// Applies a key's explicit per-bucket limit. Keys with <c>inherit</c> permits fall through to the configured
/// bucket default; the permit filter has already rejected permits the key does not hold.
/// </summary>
internal sealed class ApiKeyRateLimitOverrides : IRateLimitLimitOverrides
{
    public BucketLimitOptions? Resolve(HttpContext context, string bucket, RateLimitSubject subject)
    {
        if (subject.Tier != RateLimitTier.BulkWorker)
            return null;
        if (context.TryGetApiKeyContext() is not { } apiKey
            || !apiKey.TryGetPermit(bucket, out var permit)
            || permit.Mode != ApiKeyPermitMode.Limit
            || permit.PermitLimit is not { } permitLimit
            || permit.WindowSeconds is not { } windowSeconds)
        {
            return null;
        }

        return new BucketLimitOptions
        {
            PermitLimit = permitLimit,
            AdminPermitLimit = permitLimit,
            GlobalPermitLimit = 0,
            WindowSeconds = windowSeconds
        };
    }
}
