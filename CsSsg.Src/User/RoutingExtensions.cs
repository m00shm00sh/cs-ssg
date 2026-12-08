using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using CsSsg.Src.Auth;
using Microsoft.AspNetCore.Http.HttpResults;

using CsSsg.Src.Db;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;
using static RepositoryExtensions;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static partial class RoutingExtensions
{
    private static readonly UserClaims EmptyClaims = new(Guid.Empty, []);
    
    extension(WebApplication app)
    {
        public void AddUserRoutes(Features featureFlags, EnvironmentFeature envFlags,
            PasswordHasherRegistry passwordSvc, string apiPrefix)
        {
            var impl = new RoutingExtensionsImpl(featureFlags, envFlags, passwordSvc);
            impl.AddUserRoutes(app, apiPrefix);
        }
    }

    /// <summary>
    ///     Logs in user by login details, returning a tuple of
    ///     for-status <see cref="IResult"/> and <see cref="UserClaims"/>.
    /// </summary>
    /// <param name="dbRepo">request's database context</param>
    /// <param name="req">user login details</param>
    /// <param name="passwordSvc">password hashing service</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     a tuple <see cref="IResult"/> and <see cref="UserClaims"/>
    ///     <br/>
    ///     The <c>IResult</c> is either a <see cref="TypedResults.Redirect"/> on success
    ///     or <see cref="TypedResults.Forbid"/> on failure
    /// </returns>
    public static async Task<(IResult, UserClaims)> DoPostUserLoginActionAsync(AppDbContext dbRepo, Request req,
        PasswordHasherRegistry passwordSvc, CancellationToken token)
    {
        if (!req.IsValid())
            return (TypedResults.BadRequest(), EmptyClaims);
        return (await dbRepo.LoginUserAsync(req, passwordSvc, token)).Match<(IResult, UserClaims)>(
            uc => (TypedResults.Redirect(Post.RoutingExtensions.BLOG_PREFIX), uc),
            /* Failure */ _ => (TypedResults.Forbid(), EmptyClaims));
    }
    
    /// <summary>
    ///     Signs up a new user given login details, returning a tuple of
    ///     for-status <see cref="IResult"/> and <see cref="UserClaims"/>.
    /// </summary>
    /// <param name="dbRepo">request's database context</param>
    /// <param name="req">new user login details</param>
    /// <param name="passwordSvc">password hashing service</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     a tuple of for-status <see cref="IResult"/> and <see cref="UserClaims"/>
    ///     <br/>
    ///     The <c>IResult</c> is either a <see cref="TypedResults.Redirect"/> on success
    ///     or <see cref="TypedResults.Forbid"/> on failure
    /// </returns>
    public static async Task<(IResult, UserClaims)> DoPostUserSignupActionAsync(AppDbContext dbRepo, Request req,
        PasswordHasherRegistry passwordSvc, CancellationToken token)
    {
        if (!req.IsValid())
            return (TypedResults.BadRequest(), EmptyClaims);
        return (await dbRepo.CreateUserAsync(req, passwordSvc, token)).Match<(IResult, UserClaims)>(
            uc => (TypedResults.Redirect(Post.RoutingExtensions.BLOG_PREFIX), uc),
            failCode => (TypedResults.BadRequest(failCode), EmptyClaims));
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
    /// Commits a modification of user details.
    /// </summary>
    /// <param name="uid">user id to update</param>
    /// <param name="details">new user details</param>
    /// <param name="dbRepo">request's database context</param>
    /// <param name="passwordSvc">password hashing service</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     <list>
    ///         <item>a <see cref="RedirectHttpResult"/> on success</item>
    ///         <item>a <see cref="ForbidHttpResult"/> if modification is not permitted</item>
    ///         <item>a <see cref="BadRequest"/> if the new user details or the user id are invalid</item>
    ///     </list>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">internal error on unhandled failure code</exception>
    public static async Task<Results<RedirectHttpResult, BadRequest, ForbidHttpResult>>
    DoPostUserModifyActionAsync(Guid uid, Request details, AppDbContext dbRepo, PasswordHasherRegistry passwordSvc,
        CancellationToken token)
    {
        var updateResult = await dbRepo.UpdateUserAsync(uid, details, passwordSvc, token);
        // unwrap from monad to nullable so that we get the desired type inference
        return updateResult.ToNullable() switch
        {
            null =>
                TypedResults.Redirect(Post.RoutingExtensions.BLOG_PREFIX),
            Failure.NotPermitted =>
                TypedResults.Forbid(),
            Failure.NotFound or Failure.Conflict or Failure.TooLong =>
                TypedResults.BadRequest(),
            _ => throw new ArgumentOutOfRangeException(null, "unexpected failure code")
        };
    }
    
    /// <summary>
    /// Delete a user by email.
    /// </summary>
    /// <param name="uid">deleter's user id</param>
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
        DoDeleteUserAsync(Guid uid, string deleteEmail, AppDbContext dbRepo, CancellationToken token)
    {
        var findDbUidResult = await dbRepo.FindUserByEmailAsync(deleteEmail, token);
        return await findDbUidResult.MatchAsync(async uidForEmail =>
        {
            if (uid != uidForEmail)
                return TypedResults.Forbid();
            var deleteResult = await dbRepo.DeleteUserAsync(uid, token);
            return deleteResult.Match(failCode => failCode.AsResult(),
                TypedResults.NoContent);
        }, failCode => failCode.AsResult());
    }
}

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingExtensionsImpl(
    Features flags, EnvironmentFeature envGate, PasswordHasherRegistry passwordSvc)
{
    private const string CHECK_AUTH_ENDPOINT = "/user/checkauth";

    internal void AddUserRoutes(WebApplication app, string apiPrefix)
    {
        flags.Gate(Features.HtmlApi, () => AddUserHtmlRoutes(app));
        flags.Gate(Features.JsonApi, () => AddUserJsonRoutes(app, apiPrefix));

        // UnauthorizedHttpResult has no OpenAPI metadata provider, so annotate 401 explicitly
        envGate.Gate(EnvironmentFeature.Dev, () =>
            app.MapGet(CHECK_AUTH_ENDPOINT, CheckAuthentication)
                .Produces(StatusCodes.Status401Unauthorized));
    }

    /// Extract authentication extracted by middleware, if such exists.
    private static Results<UnauthorizedHttpResult, Ok> CheckAuthentication(ClaimsPrincipal? auth)
    {
        var uid = auth.TryGetUid();
        if (uid is null || uid == Guid.Empty)
            return TypedResults.Unauthorized();
        return TypedResults.Ok();
    }
}
