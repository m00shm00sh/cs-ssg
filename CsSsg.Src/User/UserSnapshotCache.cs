using Microsoft.EntityFrameworkCore;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Db;

namespace CsSsg.Src.User;
using Role = (RoleNamespace, string);

/// <summary>
/// Cached user identity data needed by the auth fast path.
/// </summary>
internal sealed record UserSnapshot(string Email, List<Role> Roles, int PVer);

/// <summary>
/// Listener-less user snapshot cache. Entries are invalidated by the role-changing API routes; direct
/// out-of-band changes remain stale until the cache entry expires.
/// </summary>
internal static class UserSnapshotCache
{
    internal static Task<UserSnapshot?> GetAsync(IFusionCache cache, AppDbContext repo, Guid uid,
        CancellationToken token)
        => cache.GetOrSetAsync<UserSnapshot?>(
            _key(uid),
            async _ => await _loadAsync(repo, uid, token),
            tags: [_tag(uid)], token: token).AsTask();

    internal static async Task<int?> GetPVerAsync(IFusionCache cache, AppDbContext repo, Guid uid,
        CancellationToken token)
        => (await GetAsync(cache, repo, uid, token))?.PVer;

    internal static async Task SetAsync(IFusionCache cache, Guid uid, string email, IEnumerable<Role> roles,
        int pver, CancellationToken token)
        => await cache.SetAsync(_key(uid), new UserSnapshot(email, roles.ToList(), pver),
            tags: [_tag(uid)], token: token);

    internal static async Task InvalidateAsync(IFusionCache cache, Guid uid, CancellationToken token)
        => await cache.RemoveByTagAsync([_tag(uid)], token: token);

    internal static async Task InvalidateForEmailAsync(IFusionCache cache, AppDbContext repo, string email,
        CancellationToken token)
    {
        var uid = (await repo.FindUserByEmailAsync(email, token))
            .Match(id => id, _ => Guid.Empty);
        if (uid != Guid.Empty)
            await InvalidateAsync(cache, uid, token);
    }

    private static async Task<UserSnapshot?> _loadAsync(AppDbContext repo, Guid uid, CancellationToken token)
    {
        var row = await repo.Users.AsNoTracking()
            .Where(u => u.Id == uid)
            .Select(u => new
            {
                u.Email,
                u.PVer,
                Roles = u.Tags.Select(r => new { r.Namespace, r.Tag }).ToList()
            })
            .SingleOrDefaultAsync(token);
        if (row is null)
            return null;
        return new UserSnapshot(row.Email,
            row.Roles.Select(Role (r) => (r.Namespace, r.Tag)).ToList(),
            row.PVer);
    }

    private static string _key(Guid uid) => $"auth-user/{uid}";

    private static string _tag(Guid uid) => $"auth-user/{uid}";
}
