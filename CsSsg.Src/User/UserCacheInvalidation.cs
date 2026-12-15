using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Db;

namespace CsSsg.Src.User;

/// <summary>
/// Invalidates all caches that are scoped to a single user.
/// </summary>
internal static class UserCacheInvalidation
{
    internal static Task InvalidateAllForUserAsync(IFusionCache cache, Guid uid, CancellationToken token)
        => Task.WhenAll(
            UserSnapshotCache.InvalidateAsync(cache, uid, token),
            Post.RoutingImpl.InvalidateListingCachesForUserAsync(cache, uid, token),
            Media.RoutingImpl.InvalidateListingCachesForUserAsync(cache, uid, token),
            ApiKeyAuthCache.InvalidateAllAsync(cache, token));

    internal static async Task InvalidateAllForEmailAsync(IFusionCache cache, AppDbContext repo, string email,
        CancellationToken token)
    {
        var uid = (await repo.FindUserByEmailAsync(email, token))
            .Match(id => id, _ => Guid.Empty);
        if (uid != Guid.Empty)
            await InvalidateAllForUserAsync(cache, uid, token);
    }
}
