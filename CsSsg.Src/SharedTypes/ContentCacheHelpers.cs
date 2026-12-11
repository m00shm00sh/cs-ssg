using ZiggyCreatures.Caching.Fusion;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Cache key and tag helpers shared by the post and media slices.
/// </summary>
internal static class ContentCacheHelpers
{
    internal static string MaybeAppendRevision(string key, int revision)
        => revision > 0 ? $"{key}@{revision}" : key;

    internal static List<string> ListingTags(string prefix, Guid? uid, bool isPublic)
    {
        List<string> tags = [];
        if (isPublic) tags.Add(prefix);
        if (uid is not null) tags.Add($"{prefix}/{uid}");
        return tags;
    }

    internal static Task InvalidateListingCachesForUserAsync(IFusionCache cache, string prefix, Guid uid,
        CancellationToken token)
        => cache.RemoveByTagAsync(ListingTags(prefix, uid, false), token: token).AsTask();

    /// <summary>
    /// Prevents the current cache factory invocation from writing its result to any cache level.
    /// </summary>
    internal static void SkipCacheWrite(FusionCacheEntryOptions options)
    {
        options.SkipMemoryCacheWrite = true;
        options.SkipDistributedCacheWrite = true;
    }
}
