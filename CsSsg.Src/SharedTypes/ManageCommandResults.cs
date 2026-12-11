using System.Security.Claims;
using LanguageExt;
using Microsoft.AspNetCore.Http;

using CsSsg.Src.Auth;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Shared result mapping for manage commands that return 204 No Content.
/// </summary>
internal static class ManageCommandResults
{
    internal static async Task<IResult> ExecuteNoContentAsync(ClaimsPrincipal auth, HttpContext context,
        Func<Guid, SharedContent.ConcurrencyToken, Task<Option<Failure>>> execute)
    {
        var uid = auth.RequireUid();
        var cToken = context.RequireConcurrencyToken();
        var result = await execute(uid, cToken);
        return result.Match(FailureExtensions.AsResult, Results.NoContent);
    }

    internal static async Task<IResult> ExecuteNoContentAsync<TR>(ClaimsPrincipal auth, HttpContext context,
        Func<Guid, SharedContent.ConcurrencyToken, Task<Either<Failure, TR>>> execute)
    {
        var uid = auth.RequireUid();
        var cToken = context.RequireConcurrencyToken();
        var result = await execute(uid, cToken);
        return result.Match(_ => Results.NoContent(), FailureExtensions.AsResult);
    }
}
