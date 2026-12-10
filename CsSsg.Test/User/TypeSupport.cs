using System.Security.Claims;
using static CsSsg.Src.Auth.AuthenticationExtensions;
using CsSsg.Src.Db;
using CsSsg.Src.User;
using static CsSsg.Src.User.RepositorySupport;

namespace CsSsg.Test.User;
using Role = (RoleNamespace, string);

internal static class TypeSupport
{
    extension(UserClaims uc)
    {
        internal ClaimsPrincipal ToIdentity(string? scheme = null)
        => new(
                new ClaimsIdentity([
                    new Claim(UID_CLAIM_NAME, uc.Id.ToString()),
                    new Claim(AUTH_VERSION_CLAIM_NAME, uc.PVer.ToString()),
                    ..EncodeRoles(uc.Roles)
                ], scheme)
            );
    }

    extension(AppDbContext db)
    {
        /// <summary>
        /// Mimics a trusted out-of-band role grant by setting the default roles plus the requested roles.
        /// Setting the existing set is a no-op, and the refreshed claims match a subsequent login.
        /// </summary>
        internal async Task<ClaimsPrincipal> GrantRolesAndRefreshClaimsAsync(ClaimsPrincipal user,
            CancellationToken token, params Role[] roles)
        {
            var uid = user.RequireUid();
            var current = (await db.FindEntryForUserAsync(uid, token))
                .Match(e => e.Roles, () => throw new InvalidOperationException("user disappeared"));
            var result = await db.SetUserRolesAsync(uid, [.. current, .. roles], uid, token);
            Assert.True(result.IsNone, $"failed to set roles: {result}");

            var entry = (await db.FindEntryForUserAsync(uid, token))
                .Match(e => e, () => throw new InvalidOperationException("user disappeared after role grant"));
            return new UserClaims(uid, entry.Roles).ToIdentity();
        }

        internal async Task<ClaimsPrincipal> RefreshClaimsAsync(Guid uid, CancellationToken token)
        {
            var entry = (await db.FindEntryForUserAsync(uid, token))
                .Match(e => e, () => throw new InvalidOperationException("user disappeared"));
            return new UserClaims(uid, entry.Roles).ToIdentity();
        }
    }
}

internal class UserClaimsEqualityComparer : IEqualityComparer<UserClaims>
{
    public static UserClaimsEqualityComparer Instance { get; } = new();
    
    public bool Equals(UserClaims? a, UserClaims? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Id != b.Id || a.PVer != b.PVer) return false;
        var aRoles = _sortedRoles(a);
        var bRoles = _sortedRoles(b);
        if (aRoles.Count != bRoles.Count) return false;
        if (aRoles.Except(bRoles).Any()) return false;
        return true;
    }

    public int GetHashCode(UserClaims obj)
        => throw new NotImplementedException();

    private static List<(RoleNamespace, string)> _sortedRoles(UserClaims uc)
    {
        List<(RoleNamespace, string)> roles;
        lock (uc)
        {
            uc.Roles.Sort();
            roles = uc.Roles;
        }
        return roles;
    }
}