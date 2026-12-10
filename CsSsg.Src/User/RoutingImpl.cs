using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using CsSsg.Src.Auth;
using Microsoft.AspNetCore.Http.HttpResults;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Db;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;
using static RepositorySupport;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl(PasswordHasherRegistry passwordSvc, IFusionCache cache)
{
    private static readonly UserClaims EmptyClaims = new(Guid.Empty, []);

    private readonly IFusionCache _cache = cache;

    internal void AddUserRoutes(WebApplication app, Features flags, EnvironmentFeature envGate, string apiPrefix)
    {
        flags.Gate(Features.HtmlApi, () => AddUserHtmlRoutes(app, envGate));
        flags.Gate(Features.JsonApi, () => AddUserJsonRoutes(app, envGate, apiPrefix));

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

    /// <summary>
    ///     Logs in and returns the authentication result together with the user's claims.
    /// </summary>
    public async Task<(IResult, UserClaims)> DoPostUserLoginActionAsync(AppDbContext dbRepo, Request req,
        CancellationToken token)
    {
        if (!req.IsValid())
            return (TypedResults.BadRequest(), EmptyClaims);
        return (await dbRepo.LoginUserAsync(req, passwordSvc, token)).Match<(IResult, UserClaims)>(
            uc => (TypedResults.Redirect(Post.RoutingConstants.BLOG_PREFIX), uc),
            /* Failure */ _ => (TypedResults.Forbid(), EmptyClaims));
    }

    /// <summary>
    ///     Signs up and returns the authentication result together with the user's claims.
    /// </summary>
    public async Task<(IResult, UserClaims)> DoPostUserSignupActionAsync(AppDbContext dbRepo, Request req,
        CancellationToken token)
    {
        if (!req.IsValid())
            return (TypedResults.BadRequest(), EmptyClaims);
        return (await dbRepo.CreateUserAsync(req, passwordSvc, token)).Match<(IResult, UserClaims)>(
            uc => (TypedResults.Redirect(Post.RoutingConstants.BLOG_PREFIX), uc),
            failCode => (TypedResults.BadRequest(failCode), EmptyClaims));
    }

    /// <summary>
    /// Commits a modification of user details.
    /// </summary>
    public async Task<Results<RedirectHttpResult, BadRequest, ForbidHttpResult>>
    DoPostUserModifyActionAsync(Guid uid, Request details, AppDbContext dbRepo, CancellationToken token)
    {
        var updateResult = await dbRepo.UpdateUserAsync(uid, details, passwordSvc, token);
        // unwrap from monad to nullable so that we get the desired type inference
        return updateResult.ToNullable() switch
        {
            null =>
                TypedResults.Redirect(Post.RoutingConstants.BLOG_PREFIX),
            Failure.NotPermitted =>
                TypedResults.Forbid(),
            Failure.NotFound or Failure.Conflict or Failure.TooLong =>
                TypedResults.BadRequest(),
            _ => throw new ArgumentOutOfRangeException(null, "unexpected failure code")
        };
    }
}
