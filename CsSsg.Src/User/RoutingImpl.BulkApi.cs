using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

using CsSsg.Src.Auth;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.User.RepositorySupport;
using static CsSsg.Src.User.RoutingConstants;
using static CsSsg.Src.User.RoutingExtensions;

namespace CsSsg.Src.User;

internal partial class RoutingImpl
{
    private void AddUserBulkRoutes(RouteGroupBuilder apiGroup)
    {
        apiGroup.MapPost("/bulk/user/roles/list", BulkUserRolesListAsync)
            .UseJwtBearerAuthentication()
            .AddBulkApi("POST /api/v1/bulk/user/roles/list", RateLimitBuckets.ViewRoles, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/user/roles/replace", BulkUserRolesReplaceAsync)
            .UseJwtBearerAuthentication()
            .AddBulkApi("POST /api/v1/bulk/user/roles/replace", RateLimitBuckets.AdminRoleActions, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/user/delete", BulkUserDeleteAsync)
            .UseJwtBearerAuthentication()
            .AddBulkApi("POST /api/v1/bulk/user/delete", RateLimitBuckets.UserSelfWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);
    }

    private async Task<IResult> BulkUserRolesListAsync(HttpContext http,
        BulkRequest<BulkItem<JsonElement?>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        auth.RequireUid();
        var response = await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (string.IsNullOrWhiteSpace(item.Target?.Email))
                return BulkResults.Invalid(index, item.Id, "target.email is required");
            var entry = await repo.FindEntryForUserByEmailAsync(item.Target.Email, token);
            return entry.Match(
                e => BulkResults.Success(index, item.Id, StatusCodes.Status200OK,
                    new { roles = e.Roles.Select(RoleTokens.ToAssignment).ToList() }),
                () => BulkResults.FromFailure(index, item.Id, Failure.NotFound));
        });
        return Results.Ok(response);
    }

    private async Task<IResult> BulkUserRolesReplaceAsync(HttpContext http,
        BulkRequest<BulkItem<RoleAssignment[]>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        if (!auth.HasAdminUsersPermission())
            return Results.Forbid();
        var response = await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (string.IsNullOrWhiteSpace(item.Target?.Email))
                return BulkResults.Invalid(index, item.Id, "target.email is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var parsed = ReplaceUserRoles.FromAssignments(item.Input);
            if (parsed.IsLeft)
                return BulkResults.Invalid(index, item.Id,
                    parsed.Match(_ => "invalid roles", error => error.Message));
            var command = parsed.Match(c => c, _ => throw new InvalidOperationException());
            var result = await DoReplaceUserRolesAsync(auth, item.Target.Email, command.Roles, repo, token,
                _logger);
            if (result.IsSome)
                return result.Match(failure => BulkResults.FromFailure(index, item.Id, failure),
                    () => BulkResults.Success(index, item.Id));
            await UserCacheInvalidation.InvalidateAllForEmailAsync(_cache, repo, item.Target.Email, token);
            return BulkResults.Success(index, item.Id);
        });
        return Results.Ok(response);
    }

    private async Task<IResult> BulkUserDeleteAsync(HttpContext http,
        BulkRequest<BulkItem<JsonElement?>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        if (!auth.HasAdminUsersPermission())
            return Results.Forbid();
        var response = await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (string.IsNullOrWhiteSpace(item.Target?.Email))
                return BulkResults.Invalid(index, item.Id, "target.email is required");
            var targetUid = (await repo.FindUserByEmailAsync(item.Target.Email, token))
                .Match(uid => uid, _ => Guid.Empty);
            if (targetUid == Guid.Empty)
                return BulkResults.FromFailure(index, item.Id, Failure.NotFound);
            var result = await repo.DeleteUserAsync(targetUid, token);
            if (result.IsSome)
                return result.Match(failure => BulkResults.FromFailure(index, item.Id, failure),
                    () => BulkResults.Success(index, item.Id));
            await UserCacheInvalidation.InvalidateAllForUserAsync(_cache, targetUid, token);
            return BulkResults.Success(index, item.Id);
        });
        return Results.Ok(response);
    }
}
