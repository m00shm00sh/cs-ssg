using System.Collections.Frozen;

using CsSsg.Src.Auth;
using CsSsg.Src.User;

namespace CsSsg.Src.RateLimiting;

/// <summary>
/// The rate-limit tier selected for a request. API-key/bulk-worker identities will be able to select their own
/// tier without changing the bucket policies.
/// </summary>
internal enum RateLimitTier
{
    Standard,
    AdminUsers,
    AdminContent,
    BulkWorker
}

/// <summary>
/// Identity used to partition and select limits for one bucket.
/// </summary>
/// <param name="PartitionKey">stable key for the per-client counter</param>
/// <param name="Tier">limit tier selected for the subject</param>
internal readonly record struct RateLimitSubject(string PartitionKey, RateLimitTier Tier);

/// <summary>
/// Resolves the rate-limit subject for a bucket. The default implementation preserves the existing user/IP and
/// admin-role behavior; an API-key implementation can replace it later.
/// </summary>
internal interface IRateLimitSubjectResolver
{
    RateLimitSubject Resolve(HttpContext context, string bucket);
}

/// <summary>
/// Default resolver: authenticated users are keyed by UID, anonymous callers by IP, and the existing admin roles
/// select the elevated limit tier per bucket.
/// </summary>
internal sealed class DefaultRateLimitSubjectResolver : IRateLimitSubjectResolver
{
    private static readonly FrozenDictionary<RateLimitTier, string> TierSuffixes =
        new Dictionary<RateLimitTier, string>
        {
            [RateLimitTier.AdminUsers] = "admin-users",
            [RateLimitTier.AdminContent] = "admin-content",
            [RateLimitTier.BulkWorker] = "bulk-worker"
        }.ToFrozenDictionary();

    internal static readonly DefaultRateLimitSubjectResolver Instance = new();

    public RateLimitSubject Resolve(HttpContext context, string bucket)
    {
        if (context.TryGetApiKeyContext() is { } apiKey)
            return new RateLimitSubject($"apikey:{apiKey.KeyId:N}:bulk-worker", RateLimitTier.BulkWorker);

        var adminRole = RateLimitBuckets.AdminRoleFor(bucket);
        var tier = adminRole switch
        {
            RateLimitBuckets.AdminRole.AdminUsers when context.User.HasAdminUsersPermission()
                => RateLimitTier.AdminUsers,
            RateLimitBuckets.AdminRole.AdminContent when context.User.HasAdminContentPermission()
                => RateLimitTier.AdminContent,
            _ => RateLimitTier.Standard
        };

        var suffix = TierSuffixes.GetValueOrDefault(tier, "standard");
        var key = context.User.TryGetUid() is { } uid
            ? $"user:{uid:N}:{suffix}"
            : $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
        return new RateLimitSubject(key, tier);
    }
}
