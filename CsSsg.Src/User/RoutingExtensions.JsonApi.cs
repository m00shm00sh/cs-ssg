using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;
using static RoutingExtensions;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingExtensionsImpl
{
    private void AddUserJsonRoutes(WebApplication app, string apiPrefix)
    {
        var apiGroup = app.MapGroup(apiPrefix);
        apiGroup.MapPost(LOGIN_ENDPOINT, PostUserLoginActionAsync)
            .Produces<LoginResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden);
        envGate.Gate(EnvironmentFeature.Dev, () =>
        {
            apiGroup.MapPost(SIGNUP_ENDPOINT, PostUserSignupActionAsync)
                .Produces<LoginResponse>()
                .Produces(StatusCodes.Status400BadRequest);
            apiGroup.MapDelete(USER_PREFIX + "/{name}", DeleteUserActionAsync)
                .UseJwtBearerAuthentication()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);
        });
    }

    private async Task<IResult> PostUserLoginActionAsync(Request req, TokenService tokSvc, AppDbContext dbRepo,
        CancellationToken token)
    {
        var (loginResult, uc) = await DoPostUserLoginActionAsync(dbRepo, req, passwordSvc, token);
        if (loginResult is not RedirectHttpResult)
            return loginResult;
        var response = new LoginResponse(uc.Id, uc.Roles, tokSvc.GenerateToken(uc));
        return TypedResults.Ok(response);
    }

    private async Task<IResult> PostUserSignupActionAsync(Request req, TokenService tokSvc, AppDbContext dbRepo,
        CancellationToken token)
    {
        var (signupResult, uc) = await DoPostUserSignupActionAsync(dbRepo, req, passwordSvc, token);
        if (signupResult is not RedirectHttpResult)
            return signupResult;
        var response = new LoginResponse(uc.Id, uc.Roles, tokSvc.GenerateToken(uc));
        return TypedResults.Ok(response);
    }

    private static Task<IResult> DeleteUserActionAsync(string name, ClaimsPrincipal auth,
        AppDbContext dbRepo, CancellationToken token)
    {
        var uidFromAuth = auth.RequireUid();
        return DoDeleteUserAsync(uidFromAuth, name, dbRepo, token);
        // it is API-user responsibility to invalidate the token since it now refers to stale credentials
    }
}
