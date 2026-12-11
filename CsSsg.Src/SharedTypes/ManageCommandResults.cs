using System.Security.Claims;
using LanguageExt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

using CsSsg.Src.Auth;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Shared result mapping for manage commands.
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

    internal static async Task<Results<Ok<TStats>, NotFound, Conflict>> ExecuteStatsAsync<TStats>(
        HttpContext context,
        Func<SharedContent.ConcurrencyToken, IManageCommand.PostTags, Task<Either<Failure, TStats>>> fetch)
    {
        var (stats, _) = await FetchManageStatsAsync(context, fetch);
        return stats.Match<Results<Ok<TStats>, NotFound, Conflict>>(
            value => TypedResults.Ok(value),
            failure => failure switch
            {
                Failure.NotFound => TypedResults.NotFound(),
                Failure.Conflict => TypedResults.Conflict(),
                _ => throw UnexpectedEnumValueException.Create(failure)
            });
    }

    internal static async Task<(Either<Failure, TStats> Stats, IManageCommand.PostTags Perms)>
        FetchManageStatsAsync<TStats>(HttpContext context,
            Func<SharedContent.ConcurrencyToken, IManageCommand.PostTags, Task<Either<Failure, TStats>>> fetch)
    {
        var cToken = context.RequireConcurrencyToken();
        var tags = context.TryGetTags() ?? [];
        var perms = RepositorySupport.StringListToTags(tags);
        return (await fetch(cToken, perms), perms);
    }
}
