using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using LanguageExt;
using RazorSlices;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.HttpResults;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.User;
using CsSsg.Src.Slices.ViewModels.User;

namespace CsSsg.Src.User;
using static RoutingExtensions;
using static RepositoryExtensions;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingExtensionsImpl
{
    private const string AUTH_PREFIX = "/auth";
    internal const string USER_PREFIX = "/user";
    private const string SIGNUP_ENDPOINT = AUTH_PREFIX + "/signup";
    
    internal const string LOGIN_ENDPOINT = AUTH_PREFIX + "/login";
    private const string LOGIN_ACTION = LOGIN_ENDPOINT + ".1";
    private const string SIGNUP_ACTION = SIGNUP_ENDPOINT + ".1";
    private const string SIGNOUT_ACTION = AUTH_PREFIX + "/signout";
    private const string UPDATE_ENDPOINT = USER_PREFIX + "/details";
    private const string UPDATE_ACTION = UPDATE_ENDPOINT + ".1";
    private const string DELETE_ACTION = USER_PREFIX + "/delete";
    private const string ROLES_ACTION = USER_PREFIX + "/roles";

    private void AddUserHtmlRoutes(WebApplication app)
    {
        app.MapGet(LOGIN_ENDPOINT, GetUserLoginPageAsync(envGate.Query(EnvironmentFeature.Dev)));

        app.MapPost(LOGIN_ACTION, PostUserLoginHtmlActionAsync);

        envGate.Gate(EnvironmentFeature.Dev, () =>
        {
            app.MapPost(SIGNUP_ACTION, PostUserSignupHtmlActionAsync);
        });

        app.MapGet(USER_PREFIX, GetUserHomePageAsync)
            .UseCookieAuthentication();

        app.MapPost(SIGNOUT_ACTION, SignoutUserActionAsync)
            .UseCookieAuthentication();

        app.MapGet(UPDATE_ENDPOINT, GetUserModifyPageAsync)
            .UseCookieAuthentication();

        app.MapPost(UPDATE_ACTION, PostUserModifyActionAsync)
            .UseCookieAuthentication();

        app.MapPost(DELETE_ACTION, PostDeleteUserActionAsync)
            .UseCookieAuthentication();

        app.MapPost(ROLES_ACTION, PostReplaceUserRolesActionAsync)
            .UseCookieAuthentication();
    }

    private static Func<HttpContext, IAntiforgery, RazorSlice<LoginSignupForm>>
    GetUserLoginPageAsync(bool isDevelopment)
        // curry the isDevelopment state so we can deduce signup destination
        => (ctx, af) =>
        {
            var aft = af.GetAndStoreTokens(ctx);
            var signupDestination = isDevelopment ? SIGNUP_ACTION : null;
            return TypedResults.RazorSlice<LoginView, LoginSignupForm>(
                new LoginSignupForm(LOGIN_ACTION, signupDestination, aft));
        };
    
    private async Task<IResult> PostUserLoginHtmlActionAsync(HttpContext ctx, IAntiforgery af,
        AppDbContext dbRepo, IFusionCache cache, [FromForm] string email, [FromForm] string password,
        CancellationToken token)
    {
        var (result, uc) = await DoPostUserLoginActionAsync(dbRepo, new Request(email, password),
            passwordSvc, token);
        if (result is not RedirectHttpResult)
            return result;
        await UserSnapshotCache.SetAsync(cache, uc.Id, email, uc.Roles, uc.PVer, token);
        await ctx.CreateSignedInUidCookie(uc);
        return result;
    }

    private async Task<IResult> PostUserSignupHtmlActionAsync(HttpContext ctx, IAntiforgery af,
        AppDbContext dbRepo, IFusionCache cache, [FromForm] string email, [FromForm] string password,
        CancellationToken token)
    {
        var (result, uc) = await DoPostUserSignupActionAsync(dbRepo, new Request(email, password),
            passwordSvc, token);
        if (result is not RedirectHttpResult)
            return result;
        await UserSnapshotCache.SetAsync(cache, uc.Id, email, uc.Roles, uc.PVer, token);
        await ctx.CreateSignedInUidCookie(uc);
        return result;
    }

    private static async Task<Results<RazorSlice<UserHome>, ForbidHttpResult>> GetUserHomePageAsync(
        ClaimsPrincipal auth, AppDbContext dbRepo, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var entryResult = await DoGetUserModifyPageAsync(uid, dbRepo, token);
        if (entryResult.Result is ForbidHttpResult _403)
            return _403;
        var entry = ((Ok<UserEntry>)entryResult.Result).Value;
        return TypedResults.RazorSlice<UserHomeView, UserHome>(
            new UserHome(
                CurrentEmail: entry.Email,
                ToManagePage: UPDATE_ENDPOINT,
                ToSignoutPage: SIGNOUT_ACTION));
    }
    
    private static async Task<Results<RazorSlice<UpdateDetails>, ForbidHttpResult>>
    GetUserModifyPageAsync(HttpContext ctx, IAntiforgery af, ClaimsPrincipal auth, AppDbContext dbRepo,
        CancellationToken token, [FromQuery] string? user = null)
    {
        var uid = auth.RequireUid();
        var targetUid = uid;
        if (user is not null)
        {
            var targetResult = await dbRepo.FindUserByEmailAsync(user, token);
            if (targetResult.IsLeft)
                return TypedResults.Forbid();
            targetUid = targetResult.Match(u => u, _ => Guid.Empty);
            if (targetUid != uid && !auth.HasAdminUsersPermission())
                return TypedResults.Forbid();
        }

        var aft = af.GetAndStoreTokens(ctx);
        var entryResult = await DoGetUserModifyPageAsync(targetUid, dbRepo, token);
        if (entryResult.Result is ForbidHttpResult _403)
            return _403;
        var entry = ((Ok<UserEntry>)entryResult.Result).Value;
        var formattedRoles = entry.Roles.Select(RoleTokens.Format).ToList();
        var editableRoles = entry.Roles
            .Where(role => !IsAdminRole(role))
            .Select(RoleTokens.Format)
            .ToList();
        return TypedResults.RazorSlice<UpdateDetailsView, UpdateDetails>(
            new UpdateDetails(aft,
                CurrentEmail: entry.Email,
                CanEditDetails: targetUid == uid,
                Destination: UPDATE_ACTION,
                DeleteActionLink: DELETE_ACTION,
                CanChangeRoles: auth.HasAdminUsersPermission(),
                RoleDestination: ROLES_ACTION,
                Roles: string.Join(", ", formattedRoles),
                EditableRoles: string.Join(' ', editableRoles)));
    }

    private Task<Results<RedirectHttpResult, BadRequest, ForbidHttpResult>>
    PostUserModifyActionAsync(IAntiforgery af, ClaimsPrincipal auth, AppDbContext dbRepo, [FromForm] string email,
            [FromForm] string password, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var details = new Request(email, password);
        return DoPostUserModifyActionAsync(uid, details, dbRepo, passwordSvc, token);
    }

    private static async Task<Results<RedirectHttpResult, BadRequest<string>, ForbidHttpResult>>
    PostDeleteUserActionAsync(IAntiforgery af, HttpContext ctx, ClaimsPrincipal auth, IFormCollection form,
        AppDbContext dbRepo, IFusionCache cache, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var toDelete = FormHelpers.ExtractEmailFromDeleteForm(form);
        if (toDelete is null)
            return TypedResults.BadRequest("missing confirmation or old_email");
        var currentEntry = await dbRepo.FindEntryForUserAsync(uid, token);
        var deletingSelf = currentEntry.Match(
            entry => string.Equals(entry.Email, toDelete, StringComparison.OrdinalIgnoreCase),
            () => false);
        var targetUid = (await dbRepo.FindUserByEmailAsync(toDelete, token))
            .Match(id => id, _ => Guid.Empty);
        var result = await DoDeleteUserAsync(auth, toDelete, dbRepo, token);
        if (result is NoContent && targetUid != Guid.Empty)
            await UserCacheInvalidation.InvalidateAllForUserAsync(cache, targetUid, token);
        if (deletingSelf)
            await ctx.SignOutAsync(CookiesConfigurer.Scheme);
        return result switch
        {
            NoContent => TypedResults.Redirect(deletingSelf ? "/" : USER_PREFIX),
            ForbidHttpResult f => f,
            NotFound => TypedResults.BadRequest("not found"),
            _ => throw new InvalidOperationException($"unhandled result type {result.GetType()}")
        };
    }

    private static async Task<IResult> PostReplaceUserRolesActionAsync(IAntiforgery af, ClaimsPrincipal auth,
        IFormCollection form, AppDbContext dbRepo, IFusionCache cache, CancellationToken token)
    {
        var targetEmail = (string?)form["old_email"] ?? (string?)form["target_email"];
        if (string.IsNullOrWhiteSpace(targetEmail))
            return TypedResults.BadRequest("missing target_email");
        return await ReplaceUserRoles.FromForm(form).MatchAsync(async command =>
        {
            var result = await DoReplaceUserRolesAsync(auth, targetEmail, command.Roles, dbRepo, token);
            if (result.IsNone)
                await UserCacheInvalidation.InvalidateAllForEmailAsync(cache, dbRepo, targetEmail, token);
            return result.Match(FailureExtensions.AsResult,
                () => Results.Redirect($"{UPDATE_ENDPOINT}?user={Uri.EscapeDataString(targetEmail)}"));
        }, error => Task.FromResult<IResult>(TypedResults.BadRequest(error.Message)));
    }
    
    private static async Task<Results<RedirectHttpResult, BadRequest<string>, ForbidHttpResult>>
    SignoutUserActionAsync(IAntiforgery af, HttpContext ctx, ClaimsPrincipal auth, CancellationToken token)
    {
        auth.RequireUid();
        await ctx.SignOutAsync(CookiesConfigurer.Scheme);
        return TypedResults.Redirect("/");
    }
}

file static class FormHelpers
{
    internal static string? ExtractEmailFromDeleteForm(IFormCollection form)
    {
        var confirmDelete = ((string?)form["cb_delete"])?.ToLower() == "on";
        var email = (string?)form["old_email"];
        return confirmDelete ? email : null;
    }
}
