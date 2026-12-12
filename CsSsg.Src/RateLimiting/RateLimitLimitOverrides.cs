namespace CsSsg.Src.RateLimiting;

/// <summary>
/// Optional per-subject limit overrides. This is the seam for API-key/bulk-worker-specific bucketing.
/// </summary>
internal interface IRateLimitLimitOverrides
{
    /// <summary>
    /// Returns the effective limits for the subject and bucket, or <c>null</c> to use the bucket defaults.
    /// </summary>
    BucketLimitOptions? Resolve(string bucket, RateLimitSubject subject);
}

/// <summary>
/// Stub implementation: performs no overrides, preserving the configured bucket defaults.
/// </summary>
internal sealed class NoopRateLimitLimitOverrides : IRateLimitLimitOverrides
{
    internal static readonly NoopRateLimitLimitOverrides Instance = new();

    public BucketLimitOptions? Resolve(string bucket, RateLimitSubject subject) => null;
}
