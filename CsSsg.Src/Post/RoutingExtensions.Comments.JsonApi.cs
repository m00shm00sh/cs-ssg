using System.Security.Claims;
using LanguageExt.UnsafeValueAccess;
using Microsoft.AspNetCore.Routing;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Post;
using static RoutingConstants;

internal static partial class RoutingExtensions
{
    private static void AddBlogJsonCommentRoutes(RouteGroupBuilder apiGroup)
    {
        apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENTS_SUFFIX, CreateCommentJsonAsync)
            .UseJwtBearerAuthentication()
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter()
            .Produces<Guid>(StatusCodes.Status201Created)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REPLY_SUFFIX,
                ReplyCommentJsonAsync)
            .UseJwtBearerAuthentication()
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter()
            .Produces<Guid>(StatusCodes.Status201Created)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapPut(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX, EditCommentJsonAsync)
            .UseJwtBearerAuthentication()
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapGet(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REVISIONS_SUFFIX,
                GetCommentRevisionsJsonAsync)
            .UseJwtBearerAuthentication()
            .AllowAnonymous()
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter()
            .Produces<IEnumerable<CommentRevision>>()
            .AnnotateProducesFailure(badRequest: false);

        apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REDACT_SUFFIX,
                RedactCommentJsonAsync)
            .UseJwtBearerAuthentication()
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);

        apiGroup.MapDelete(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX, DeleteCommentJsonAsync)
            .UseJwtBearerAuthentication()
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter()
            .Produces(StatusCodes.Status204NoContent)
            .AnnotateProducesFailure()
            .Produces(StatusCodes.Status401Unauthorized);
    }

    private static async Task<IResult> CreateCommentJsonAsync(string name, CommentContents request, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitCommentCreationAsync(name, uid, inReplyToId: null, request.Contents, isPublic,
            cToken, repo, cache, logger, token);
        return result.Match(id => Results.Created((string?)null, id), FailureExtensions.AsResult);
    }

    private static async Task<IResult> ReplyCommentJsonAsync(string name, Guid commentId, CommentContents request,
        HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitCommentCreationAsync(name, uid, commentId, request.Contents, isPublic, cToken,
            repo, cache, logger, token);
        return result.Match(id => Results.Created((string?)null, id), FailureExtensions.AsResult);
    }

    private static async Task<IResult> EditCommentJsonAsync(string name, Guid commentId, CommentContents request,
        HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var accessFailure = await CheckCommentAccessAsync(name, commentId, CommentAccessLevel.Edit, accessContext,
            cToken, repo, token);
        if (accessFailure.ToNullable() is { } failure)
            return failure.AsResult();

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitCommentEditAsync(name, uid, new CommentEditRequest(commentId, request.Contents),
            isPublic, cToken, repo, cache, logger, token);
        return result.Match(FailureExtensions.AsResult, Results.NoContent);
    }

    private static async Task<IResult> GetCommentRevisionsJsonAsync(string name, Guid commentId, HttpContext ctx,
        AppDbContext repo, IFusionCache cache, CancellationToken token)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var result = await DoGetRevisionsForCommentAsync(name, commentId, accessContext, cToken, repo, cache, token);
        return result.Match<IResult>(revisions => TypedResults.Ok(revisions), FailureExtensions.AsResult);
    }

    private static async Task<IResult> RedactCommentJsonAsync(string name, Guid commentId, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var accessFailure = await CheckCommentAccessAsync(name, commentId, CommentAccessLevel.Redact, accessContext,
            cToken, repo, token);
        if (accessFailure.ToNullable() is { } failure)
            return failure.AsResult();

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitRedactCommentAsync(name, uid, commentId, isPublic, cToken, repo, cache, logger,
            token);
        return result.Match(FailureExtensions.AsResult, Results.NoContent);
    }

    private static async Task<IResult> DeleteCommentJsonAsync(string name, Guid commentId, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var accessFailure = await CheckCommentAccessAsync(name, commentId, CommentAccessLevel.Delete, accessContext,
            cToken, repo, token);
        if (accessFailure.ToNullable() is { } failure)
            return failure.AsResult();

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoDeleteCommentAsync(name, uid, commentId, isPublic, cToken, repo, cache, logger, token);
        return result.Match(FailureExtensions.AsResult, Results.NoContent);
    }
}
