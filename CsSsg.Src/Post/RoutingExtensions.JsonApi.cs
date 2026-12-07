using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Post;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static partial class RoutingExtensions
{
    private const string STATS_SUFFIX = "/stats";
    private const string RENAME_SUFFIX = "/rename";
    private const string TAGS_SUFFIX = "/tags";
    private const string CHANGE_AUTHOR_SUFFIX = "/chauthor";
    
    extension(WebApplication app)
    {
        private void AddBlogJsonRoutes(string apiPrefix)
        {
            var apiGroup = app.MapGroup(apiPrefix);
            
            apiGroup.MapGet(BLOG_PREFIX,
                    TryExtractUidFromOptionalClaimsThenInvokeGetAllAvailableBlogEntriesThenTransformResultAsync(
                        (listing, _) => listing.ToList()))
                .UseJwtBearerAuthentication()
                .AllowAnonymous();
            
            apiGroup.MapGet(BLOG_PREFIX + NAME_SLUG, GetBlogEntryContentsForNameAsync)
                .UseJwtBearerAuthentication()
                .AllowAnonymous()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter()
                .AddIfModifiedSinceFilter()
                .Produces(StatusCodes.Status304NotModified)
                .AnnotateProducesFailure(badRequest: false);

            apiGroup.MapPut(BLOG_PREFIX + NAME_SLUG, SubmitBlogEntryEditForNameAsync)
                .UseJwtBearerAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWritePermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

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

            apiGroup.MapPost(BLOG_PREFIX, SubmitBlogEntryCreationAsync)
                .UseJwtBearerAuthentication()
                .AddWritePermissionsFilter()
                .Produces<string>(StatusCodes.Status201Created)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            apiGroup.MapGet(BLOG_PREFIX + NAME_SLUG + STATS_SUFFIX, GetStatsForNameAsync)
                .UseJwtBearerAuthentication()
                .AllowAnonymous()
                .AddContentAccessPermissionsFilter()
                .AnnotateProducesFailure(badRequest: false);

            apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + RENAME_SUFFIX, RenameBlogEntryAsync)
                .UseJwtBearerAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + TAGS_SUFFIX, ChangeTagsForNameAsync)
                .UseJwtBearerAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);

            apiGroup.MapPost(BLOG_PREFIX + NAME_SLUG + CHANGE_AUTHOR_SUFFIX, ChangeAuthorForNameAsync)
                .UseJwtBearerAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);
            
            apiGroup.MapDelete(BLOG_PREFIX + NAME_SLUG, DeleteBlogEntryAsync)
                .UseJwtBearerAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter()
                .Produces(StatusCodes.Status204NoContent)
                .AnnotateProducesFailure()
                .Produces(StatusCodes.Status401Unauthorized);
        }
    }

    private static async Task<Results<Ok<PostContents>, NotFound, Conflict>>
    GetBlogEntryContentsForNameAsync(string name, HttpContext ctx, AppDbContext repo, IFusionCache cache,
        CancellationToken token, int revision = 0)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var contents = await FetchMarkdownAsync(name, cToken, repo, cache, token, revision);
        return contents.Match<Results<Ok<PostContents>, NotFound, Conflict>>(
            content =>
            {
                ctx.SetModifiedSinceValue(content.LastModified);
                return TypedResults.Ok(content);
            },
            failure => failure == Failure.Conflict
                ? TypedResults.Conflict()
                : TypedResults.NotFound());
    }

    private static async Task<IResult> CreateCommentJsonAsync(string name, CommentContents request, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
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
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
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

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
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

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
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

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        var result = await DoDeleteCommentAsync(name, uid, commentId, isPublic, cToken, repo, cache, logger, token);
        return result.Match(FailureExtensions.AsResult, Results.NoContent);
    }

    private static async Task<IResult> SubmitBlogEntryEditForNameAsync(string name, Contents contents, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(Post.RepositoryExtensions.TAG_PUBLIC) ?? false;
        var result = await DoSubmitBlogEntryEditForNameAsync(name, uid, contents, isPublic, cToken,
            repo, cache, logger, token);
        return result.Match(FailureExtensions.AsResult,
            Results.NoContent);
    }

    private static async Task<IResult> SubmitBlogEntryCreationAsync(
        Contents content, ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var result = await DoSubmitBlogEntryCreationAsync(content, uid, repo, cache, logger, token);
        return result.Match(insertResult => Results.Created((string?)null, insertResult),
            FailureExtensions.AsResult);
    }

    private static async Task<Results<Ok<IManageCommand.Stats>, NotFound, Conflict>> GetStatsForNameAsync(
        string name, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IFusionCache cache,
        CancellationToken token)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var tags = ctx.TryGetTags() ?? [];
        var perms = RepositoryExtensionsSharedHelpers.StringListToTags(tags);
        var stats = await DoGetManagePageForNameAndPermissionAsync(name, perms, cToken, repo, cache, token);
        return stats.Match<Results<Ok<IManageCommand.Stats>, NotFound, Conflict>>(
            s => TypedResults.Ok(s),
            failure => failure switch
            {
                Failure.NotFound => TypedResults.NotFound(),
                Failure.Conflict => TypedResults.Conflict(),
                _ => throw UnexpectedEnumValueException.Create(failure)
            });
    }

    private static async Task<IResult> RenameBlogEntryAsync(
        string name, IManageCommand.Rename renameCommand, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, 
        IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var result = await DoSubmitRenameForNameAsync(name, uid, renameCommand, cToken,
            repo, cache, logger, token);
        return result.Match(_ => Results.NoContent(),
            FailureExtensions.AsResult);
    }

    private static async Task<IResult> ChangeTagsForNameAsync(
        string name, IManageCommand.SetTags tagsCommand, ClaimsPrincipal auth, HttpContext ctx,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var result = await DoSubmitChangeTagsForNameAsync(name, uid, tagsCommand, cToken,
            repo, cache, logger, token);
        return result.Match(FailureExtensions.AsResult,
            Results.NoContent);
    } 
    
    private static async Task<IResult> ChangeAuthorForNameAsync(
        string name, IManageCommand.SetAuthor authorCommand, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, 
        IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        var result = await DoSubmitSetAuthorForNameAsync(name, uid, isPublic, authorCommand, cToken,
            repo, cache, logger, token);
        return result.Match(_ => Results.NoContent(),
            FailureExtensions.AsResult);
    } 
    
    private static async Task<IResult> DeleteBlogEntryAsync(
        string name, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IFusionCache cache, 
        ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        return await DoDeleteBlogEntryAsync(name, isPublic, uid, cToken, repo, cache, logger, token)
            .Match(FailureExtensions.AsResult,
                Results.NoContent);
    }
}
