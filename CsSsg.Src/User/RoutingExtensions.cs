using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using CsSsg.Src.Auth;
using LanguageExt;
using Microsoft.AspNetCore.Http.HttpResults;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Db;
using CsSsg.Src.Post;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;
using static RepositorySupport;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class RoutingExtensions
{
    extension(WebApplication app)
    {
        public void AddUserRoutes(Features featureFlags, EnvironmentFeature envFlags,
            PasswordHasherRegistry passwordSvc, IFusionCache cache, string apiPrefix)
        {
            var impl = new RoutingImpl(passwordSvc, cache);
            impl.AddUserRoutes(app, featureFlags, envFlags, apiPrefix);
        }
    }

    /// <summary>
    ///     Get the <see cref="UserEntry"/>, which is then usable for a user modification view, if one exists.
    ///     In case of a race condition where user deletion doesn't correctly invalidate credentials,
    ///     a <see cref="ForbidHttpResult"/> is returned instead.
    /// </summary>
    /// <param name="uid">user id to query</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="dbRepo">request's database context</param>
    /// <returns>
    ///     either an <see cref="Ok{UserEntry}"/> on success, or a <see cref="ForbidHttpResult"/> on failure
    /// </returns>
    public static async Task<Results<Ok<UserEntry>, ForbidHttpResult>>
    DoGetUserModifyPageAsync(Guid uid, AppDbContext dbRepo, CancellationToken token)
    {
        var entry = await dbRepo.FindEntryForUserAsync(uid, token);
        // the value can be null if the user was deleted after login without the cookie or token getting invalidated
        if (entry.IsNone)
            return TypedResults.Forbid();
        return TypedResults.Ok((UserEntry)entry);
    }

    /// <summary>
    /// Gets the details of the authenticated user.
    /// </summary>
    /// <param name="auth">requesting user's identity</param>
    /// <param name="dbRepo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     either an <see cref="Ok{UserEntry}"/> on success, or a <see cref="ForbidHttpResult"/> on failure
    /// </returns>
    public static Task<Results<Ok<UserEntry>, ForbidHttpResult>> DoGetUserDetailsAsync(
        ClaimsPrincipal auth, AppDbContext dbRepo, CancellationToken token)
        => DoGetUserModifyPageAsync(auth.RequireUid(), dbRepo, token);

    /// <summary>
    /// Gets the current roles of a user.
    /// </summary>
    /// <param name="auth">requesting user's identity</param>
    /// <param name="targetEmail">target user's email, or <c>null</c> for the requesting user</param>
    /// <param name="dbRepo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the user's roles, or <see cref="NotFound"/> if the user does not exist</returns>
    public static async Task<Results<Ok<IReadOnlyCollection<RoleAssignment>>, NotFound>> DoGetUserRolesAsync(
        ClaimsPrincipal auth, string? targetEmail, AppDbContext dbRepo, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var entry = targetEmail is null
            ? await dbRepo.FindEntryForUserAsync(uid, token)
            : await dbRepo.FindEntryForUserByEmailAsync(targetEmail, token);
        return entry.Match<Results<Ok<IReadOnlyCollection<RoleAssignment>>, NotFound>>(
            e => TypedResults.Ok<IReadOnlyCollection<RoleAssignment>>(
                e.Roles.Select(RoleTokens.ToAssignment).ToList()),
            () => TypedResults.NotFound());
    }

    /// <summary>
    /// Gets the role revision history of a user. Only the user themselves or an admin-users holder may read it.
    /// </summary>
    /// <param name="auth">requesting user's identity</param>
    /// <param name="targetEmail">target user's email, or <c>null</c> for the requesting user</param>
    /// <param name="dbRepo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     the user's role revisions, <see cref="ForbidHttpResult"/> when access is not permitted, or
    ///     <see cref="NotFound"/> if the user does not exist
    /// </returns>
    public static async Task<IResult> DoGetUserRoleHistoryAsync(ClaimsPrincipal auth, string? targetEmail,
        AppDbContext dbRepo, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var targetId = targetEmail is null
            ? Either<Failure, Guid>.Right(uid)
            : await dbRepo.FindUserByEmailAsync(targetEmail, token);
        return await targetId.MatchAsync(async id =>
        {
            if (id != uid && !auth.HasAdminUsersPermission())
                return TypedResults.Forbid();
            var history = await dbRepo.GetRoleHistoryForUserAsync(id, token);
            return history.Match<IResult>(h => TypedResults.Ok(h), FailureExtensions.AsResult);
        }, failure => Task.FromResult(failure.AsResult()));
    }
    
    /// <summary>
    /// Delete a user by email.
    /// </summary>
    /// <param name="auth">deleter's identity</param>
    /// <param name="deleteEmail">email of user to delete</param>
    /// <param name="dbRepo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     <list>
    ///         <item>a <see cref="NoContent"/> on success</item>
    ///         <item>a <see cref="ForbidHttpResult"/> if deletion is not permitted</item>
    ///         <item>a <see cref="NotFound"/> if the new user wasn't found</item>
    ///     </list>
    /// </returns>
    public static async Task<IResult /* 204 | 403 | 404 (transitive: 403 | 404) */>
        DoDeleteUserAsync(ClaimsPrincipal auth, string deleteEmail, AppDbContext dbRepo, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var findDbUidResult = await dbRepo.FindUserByEmailAsync(deleteEmail, token);
        return await findDbUidResult.MatchAsync(async uidForEmail =>
        {
            if (uid != uidForEmail && !auth.HasAdminUsersPermission())
                return TypedResults.Forbid();
            var deleteResult = await dbRepo.DeleteUserAsync(uidForEmail, token);
            return deleteResult.Match(failCode => failCode.AsResult(),
                TypedResults.NoContent);
        }, failCode => failCode.AsResult());
    }

    /// <summary>
    /// Replaces the non-admin roles of a user.
    /// </summary>
    /// <param name="auth">identity of the user requesting the change</param>
    /// <param name="targetEmail">email of the user whose roles will change</param>
    /// <param name="roles">new non-admin roles</param>
    /// <param name="dbRepo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public static Task<Option<Failure>> DoReplaceUserRolesAsync(ClaimsPrincipal auth, string targetEmail,
        IReadOnlyCollection<(RoleNamespace, string)> roles, AppDbContext dbRepo, CancellationToken token)
        => auth.HasAdminUsersPermission()
            ? dbRepo.ReplaceUserRolesAsync(targetEmail, roles, auth.RequireUid(), token)
            : Task.FromResult<Option<Failure>>(Failure.NotPermitted);
}
