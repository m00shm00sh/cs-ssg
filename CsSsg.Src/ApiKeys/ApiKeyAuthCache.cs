using ZiggyCreatures.Caching.Fusion;

namespace CsSsg.Src.ApiKeys;

/// <summary>
/// Cache keys and tags for authenticated API-key snapshots. Entries are short-lived and explicitly invalidated
/// on key revocation or permit changes; user role changes also clear the whole set.
/// </summary>
internal static class ApiKeyAuthCache
{
    internal static readonly TimeSpan Duration = TimeSpan.FromSeconds(30);
    internal const string AllTag = "apikey-auth";

    internal static string Key(byte[] hash)
        => $"apikey/auth/{Convert.ToHexString(hash)}";

    internal static string KeyTag(byte[] hash)
        => $"apikey/auth/key/{Convert.ToHexString(hash)}";

    internal static Task InvalidateKeyAsync(IFusionCache cache, byte[] hash, CancellationToken token)
        => cache.RemoveByTagAsync([KeyTag(hash)], token: token).AsTask();

    internal static Task InvalidateAllAsync(IFusionCache cache, CancellationToken token)
        => cache.RemoveByTagAsync([AllTag], token: token).AsTask();
}
