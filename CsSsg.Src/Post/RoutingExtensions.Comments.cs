using LanguageExt;
using LanguageExt.UnsafeValueAccess;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Blog;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.Post.FilterConfigurationExtensions;
using static CsSsg.Src.Post.RepositoryExtensions;
using static CsSsg.Src.Post.SharedContent;

namespace CsSsg.Src.Post;

internal static partial class RoutingExtensions
{
    internal const string COMMENTS_SUFFIX = "/comments";
    internal const string COMMENT_ID_SUFFIX = COMMENTS_SUFFIX + "/{commentId:guid}";
    internal const string COMMENT_EDIT_SUFFIX = "/edit";
    internal const string COMMENT_REPLY_SUFFIX = "/reply";
    internal const string COMMENT_REVISIONS_SUFFIX = "/revisions";
    internal const string COMMENT_REDACT_SUFFIX = "/redact";
    internal const string COMMENT_DELETE_SUFFIX = "/delete";

    private static partial class CacheHelpers
    {
        internal static string CommentRevisionsKey(Guid commentId)
            => $"post.comment.revisions/{commentId}";

        internal static readonly string[] CommentRevisionTags = ["post.comment.revisions"];
    }

    /// <summary>
    /// Creates a comment on a post.
    /// </summary>
    /// <param name="name">slug name of the post</param>
    /// <param name="uid">comment author id</param>
    /// <param name="request">comment request</param>
    /// <param name="isPublic">whether the post is public (only affects cache invalidations)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the inserted comment id, or the <see cref="Failure"/> that prevented the insert</returns>
    public static async Task<Either<Failure, Guid>> DoSubmitCommentCreationAsync(
        string name, Guid uid, CommentRequest request, bool isPublic, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        RoutingLogging.LogSubmitComment_Create(logger, name, uid);
        var result = await repo.CreateCommentAsync(uid, request, cToken, token);
        RoutingLogging.LogSubmitComment_CreateResult(logger, result);
        if (result.IsRight)
            await _clearCommentCachesAsync(cache, logger, name, uid, isPublic, token);
        return result;
    }

    /// <summary>
    /// Creates a comment (or reply) on the post identified by slug.
    /// </summary>
    /// <param name="name">slug name of the post</param>
    /// <param name="uid">comment author id</param>
    /// <param name="inReplyToId">parent comment id, or <c>null</c> for a root comment</param>
    /// <param name="contents">comment markdown</param>
    /// <param name="isPublic">whether the post is public (only affects cache invalidations)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the inserted comment id, or the <see cref="Failure"/> that prevented the insert</returns>
    public static async Task<Either<Failure, Guid>> DoSubmitCommentCreationAsync(
        string name, Guid uid, Guid? inReplyToId, string contents, bool isPublic, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        RoutingLogging.LogSubmitComment_Create(logger, name, uid);
        var result = await repo.CreateCommentAsync(name, uid, inReplyToId, contents, cToken, token);
        RoutingLogging.LogSubmitComment_CreateResult(logger, result);
        if (result.IsRight)
            await _clearCommentCachesAsync(cache, logger, name, uid, isPublic, token);
        return result;
    }

    /// <summary>
    /// Updates the contents of a comment.
    /// </summary>
    /// <param name="name">slug name of the post</param>
    /// <param name="uid">comment editor id</param>
    /// <param name="request">comment edit request</param>
    /// <param name="isPublic">whether the post is public (only affects cache invalidations)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public static async Task<Option<Failure>> DoSubmitCommentEditAsync(
        string name, Guid uid, CommentEditRequest request, bool isPublic, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        RoutingLogging.LogSubmitComment_Edit(logger, name, uid);
        var result = await repo.UpdateCommentAsync(name, request, cToken, token);
        RoutingLogging.LogSubmitComment_EditResult(logger, result);
        if (result.IsNone)
            await _clearCommentCachesAsync(cache, logger, name, uid, isPublic, token);
        return result;
    }

    /// <summary>
    /// Checks whether the given request may perform an action on a comment.
    /// </summary>
    /// <param name="name">slug name of the post</param>
    /// <param name="commentId">comment id</param>
    /// <param name="required">required per-comment permission</param>
    /// <param name="accessContext">request's per-comment access context</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="token">async cancellation token</param>
    /// <returns><see cref="Option{T}.None"/> if permitted, otherwise the failure to return</returns>
    public static async Task<Option<Failure>> CheckCommentAccessAsync(string name, Guid commentId,
        CommentAccessLevel required, CommentsAccessContext accessContext, ConcurrencyToken cToken,
        AppDbContext repo, CancellationToken token)
    {
        var info = await repo.GetCommentAccessInfoAsync(name, commentId, cToken, token);
        return info.Match(
            i => accessContext.GetAccessLevel(i.AuthorId, i.IsRedacted).HasFlag(required)
                ? Option<Failure>.None
                : Failure.NotPermitted,
            f => f);
    }

    /// <summary>
    /// Fetches the revision history of a comment.
    /// </summary>
    /// <param name="name">slug name of the post</param>
    /// <param name="commentId">comment id</param>
    /// <param name="accessContext">request's per-comment access context</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the comment's revisions, or the <see cref="Failure"/> that prevented the fetch</returns>
    public static async Task<Either<Failure, IEnumerable<CommentRevision>>> DoGetRevisionsForCommentAsync(
        string name, Guid commentId, CommentsAccessContext accessContext, ConcurrencyToken cToken, AppDbContext repo,
        IFusionCache cache, CancellationToken token)
    {
        // redacted history is per-user, so gate before looking at the user-independent revision cache
        var accessFailure = await repo.CheckCommentHistoryAccessAsync(name, commentId, accessContext, cToken, token);
        if (accessFailure.ToNullable() is { } failure)
            return failure;

        var result = await cache.GetOrSetAsync<Either<Failure, IEnumerable<CommentRevision>>>(
            CacheHelpers.CommentRevisionsKey(commentId), async (ctx, _) =>
            {
                var revisions = await repo.GetHistoryForCommentAsync(commentId, cToken, token);
                if (revisions.Match(_ => false, f => f == Failure.Conflict))
                    _skipCacheWrite(ctx.Options);
                return revisions;
            },
            tags: CacheHelpers.CommentRevisionTags, token: token);
        return result;
    }

    /// <summary>
    /// Redacts a comment by replacing its contents.
    /// </summary>
    /// <param name="name">slug name of the post</param>
    /// <param name="uid">redactor id</param>
    /// <param name="commentId">comment id</param>
    /// <param name="isPublic">whether the post is public (only affects cache invalidations)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public static Task<Option<Failure>> DoSubmitRedactCommentAsync(
        string name, Guid uid, Guid commentId, bool isPublic, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        RoutingLogging.LogSubmitComment_Redact(logger, name, uid, commentId);
        return DoSubmitCommentEditAsync(name, uid,
            new CommentEditRequest(commentId, REDACTED_COMMENT_CONTENTS, IsRedaction: true), isPublic, cToken,
            repo, cache, logger, token);
    }

    /// <summary>
    /// Deletes a comment and all comments that reply to it.
    /// </summary>
    /// <param name="name">slug name of the post</param>
    /// <param name="uid">deleter id</param>
    /// <param name="commentId">comment id</param>
    /// <param name="isPublic">whether the post is public (only affects cache invalidations)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public static async Task<Option<Failure>> DoDeleteCommentAsync(
        string name, Guid uid, Guid commentId, bool isPublic, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        RoutingLogging.LogSubmitComment_Delete(logger, name, uid, commentId);
        var result = await repo.DeleteCommentAsync(name, commentId, cToken, token);
        RoutingLogging.LogSubmitComment_DeleteResult(logger, result);
        if (result.IsNone)
            await _clearCommentCachesAsync(cache, logger, name, uid, isPublic, token);
        return result;
    }

    /// <summary>
    /// Invalidates caches affected by a comment change: the slug's rendered/markdown contents and listing counts,
    /// plus all cached comment revision histories (edits and deletes can affect reply-chain histories).
    /// </summary>
    private static async Task _clearCommentCachesAsync(IFusionCache cache, ILogger<Routing> logger,
        string name, Guid uid, bool isPublic, CancellationToken token)
    {
        RoutingLogging.LogContentCacher_ClearForSlug(logger, name);
        await Task.WhenAll(
            cache.RemoveByTagAsync(CacheHelpers.SlugTag(name), token: token).AsTask(),
            cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, isPublic), token: token).AsTask(),
            cache.RemoveByTagAsync(CacheHelpers.CommentRevisionTags, token: token).AsTask(),
            IfModifiedSinceFilter.InvalidateAccessCacheForKeyAsync(logger, cache, IfModifiedSinceConfig,
                "comment:change", name, token));
    }

    extension(PostContents contentsWithComments)
    {
        private PostContents RenderHtml()
        {
            return contentsWithComments with
            {
                Body = MarkdownHandler.RenderMarkdownToHtmlArticle(contentsWithComments.Body),
                Comments = new CommentTree(
                    contentsWithComments.Comments.Roots.Select(RenderComment).ToList())
            };

            static Comment RenderComment(Comment comment) => comment with
            {
                LatestContents = MarkdownHandler.RenderMarkdownToHtmlArticle(comment.LatestContents),
                Replies = [.. comment.Replies.Select(RenderComment)]
            };
        }
    }
}

internal static partial class RoutingLogging
{
    [LoggerMessage(LogLevel.Information, "comment: slug {name}: uid={uid}: create")]
    internal static partial void LogSubmitComment_Create(ILogger<Routing> logger, string name, Guid uid);

    [LoggerMessage(LogLevel.Debug, "comment create result: {status}")]
    internal static partial void LogSubmitComment_CreateResult(ILogger<Routing> logger,
        Either<Failure, Guid> status);

    [LoggerMessage(LogLevel.Information, "comment: slug {name}: uid={uid}: edit")]
    internal static partial void LogSubmitComment_Edit(ILogger<Routing> logger, string name, Guid uid);

    [LoggerMessage(LogLevel.Debug, "comment edit result: {status}")]
    internal static partial void LogSubmitComment_EditResult(ILogger<Routing> logger, Option<Failure> status);

    [LoggerMessage(LogLevel.Information, "comment: slug {name}: uid={uid}: redact comment {commentId}")]
    internal static partial void LogSubmitComment_Redact(ILogger<Routing> logger, string name, Guid uid,
        Guid commentId);

    [LoggerMessage(LogLevel.Information, "comment: slug {name}: uid={uid}: delete comment {commentId}")]
    internal static partial void LogSubmitComment_Delete(ILogger<Routing> logger, string name, Guid uid,
        Guid commentId);

    [LoggerMessage(LogLevel.Debug, "comment delete result: {status}")]
    internal static partial void LogSubmitComment_DeleteResult(ILogger<Routing> logger, Option<Failure> status);
}
