using System.Security.Claims;
using LanguageExt;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Blog;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.Post;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Post;
using static RoutingConstants;

internal partial class RoutingImpl
{
    private void AddBlogHtmlCommentRoutes(WebApplication app)
    {
        app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENTS_SUFFIX, PostCommentCreationHtmlAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.CommentWrites)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter();

        app.MapGet(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REVISIONS_SUFFIX,
                GetCommentRevisionsHtmlAsync)
            .UseCookieAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewCommentHistory)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter();

        app.MapGet(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_EDIT_SUFFIX,
                GetCommentEditorHtmlAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.CommentWrites)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_EDIT_SUFFIX,
                PostCommentEditorHtmlAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.CommentWrites)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter();

        app.MapGet(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REPLY_SUFFIX,
                GetCommentReplyHtmlAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.CommentWrites)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REPLY_SUFFIX,
                PostCommentReplyHtmlAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.CommentWrites)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REDACT_SUFFIX,
                PostCommentRedactHtmlAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.CommentWrites)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter();

        app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_DELETE_SUFFIX,
                PostCommentDeleteHtmlAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.CommentWrites)
            .AddContentAccessPermissionsFilter()
            .AddCommentsAccessPermissionsFilter();
    }

    private static BlogEntryComments _makeComments(string name, CommentTree comments,
        CommentsAccessContext accessContext, bool isAuthenticated, AntiforgeryTokenSet aft,
        Guid? editingCommentId, string? editContents, Guid? replyingToCommentId)
        => new(
            comments.Roots
                .Select(c => _makeComment(name, c, accessContext, isAuthenticated, aft, editingCommentId,
                    editContents, replyingToCommentId))
                .ToList(),
            CreateAction: isAuthenticated ? LinkForName(name) + COMMENTS_SUFFIX : null,
            SignInLink: User.RoutingConstants.LOGIN_ENDPOINT,
            Antiforgery: aft);

    private static CommentView _makeComment(string name, Comment comment, CommentsAccessContext accessContext,
        bool isAuthenticated, AntiforgeryTokenSet aft, Guid? editingCommentId, string? editContents,
        Guid? replyingToCommentId)
    {
        var access = accessContext.GetAccessLevel(comment.AuthorId, comment.IsRedacted);
        var canReadHistory = accessContext.CanReadHistory(comment.AuthorId, comment.IsRedacted);
        var isEditing = editingCommentId == comment.Id;
        var link = _commentLink(name, comment.Id);

        return new CommentView(
            comment.Id, comment.AuthorHandle, comment.LastModified, comment.RevisionCount,
            new HtmlString(comment.LatestContents), comment.IsRedacted, access,
            Replies: comment.Replies
                .Select(r => _makeComment(name, r, accessContext, isAuthenticated, aft, editingCommentId,
                    editContents, replyingToCommentId))
                .ToList(),
            HistoryLink: canReadHistory ? link + COMMENT_REVISIONS_SUFFIX : null,
            EditAction: access.HasFlag(CommentAccessLevel.Edit) ? link + COMMENT_EDIT_SUFFIX : null,
            ReplyAction: isAuthenticated ? link + COMMENT_REPLY_SUFFIX : null,
            RedactAction: access.HasFlag(CommentAccessLevel.Redact) ? link + COMMENT_REDACT_SUFFIX : null,
            DeleteAction: access.HasFlag(CommentAccessLevel.Delete) ? link + COMMENT_DELETE_SUFFIX : null,
            Antiforgery: aft,
            IsEditing: isEditing,
            EditContents: isEditing ? editContents ?? comment.LatestContents : "",
            IsReplying: replyingToCommentId == comment.Id);
    }

    private static string _commentLink(string name, Guid commentId)
        => LinkForName(name) + COMMENTS_SUFFIX + "/" + commentId;

    private static string _commentAnchorLink(string name, Guid commentId)
        => LinkForName(name) + "#comment-" + commentId;

    private async Task<IResult> GetCommentRevisionsHtmlAsync(string name, Guid commentId, HttpContext ctx,
        ClaimsPrincipal? auth, AppDbContext repo, CancellationToken token)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var result = await DoGetRevisionsForCommentAsync(name, commentId, accessContext, cToken, repo, token);
        return result.Match<IResult>(
            revisions => TypedResults.RazorSlice<CommentHistoryView, CommentHistory>(
                new CommentHistory(
                    _makeHeader(auth?.TryGetUid().HasValue ?? false),
                    PostLink: LinkForName(name),
                    CommentId: commentId,
                    Revisions: revisions
                        .Select(r => new CommentRevisionView(r.Number, r.Created,
                            new HtmlString(MarkdownHandler.RenderMarkdownToHtmlArticle(r.Contents))))
                        .ToList())),
            FailureExtensions.AsResult);
    }

    private async Task<IResult> GetCommentEditorHtmlAsync(string name, Guid commentId, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IAntiforgery af, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var infoResult = await repo.GetCommentAccessInfoAsync(name, commentId, cToken, token);
        var accessFailure = infoResult.Match<Option<Failure>>(_ => Option<Failure>.None, f => f);
        if (accessFailure.ToNullable() is { } failure)
            return failure.AsResult();

        var info = infoResult.Match(i => i, _ => throw new InvalidOperationException("unexpected left state"));
        if (!accessContext.GetAccessLevel(info.AuthorId, info.IsRedacted).HasFlag(CommentAccessLevel.Edit))
            return Results.Forbid();

        var contents = await DoGetRenderedBlogEntryForNameAsync(name, cToken, repo, token);
        return contents.Match<IResult>(
            content => TypedResults.RazorSlice<BlogEntryView, BlogEntry>(
                _makeBlogEntry(name, ctx, uid, content, accessContext, af.GetAndStoreTokens(ctx), commentId,
                    info.LatestContents, replyingToCommentId: null)),
            FailureExtensions.AsResult);
    }

    private async Task<IResult> GetCommentReplyHtmlAsync(string name, Guid commentId, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IAntiforgery af, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var infoResult = await repo.GetCommentAccessInfoAsync(name, commentId, cToken, token);
        if (infoResult.IsLeft)
            return infoResult.Match<IResult>(_ => throw new InvalidOperationException("unexpected right state"),
                FailureExtensions.AsResult);

        var contents = await DoGetRenderedBlogEntryForNameAsync(name, cToken, repo, token);
        return contents.Match<IResult>(
            content => TypedResults.RazorSlice<BlogEntryView, BlogEntry>(
                _makeBlogEntry(name, ctx, uid, content, accessContext, af.GetAndStoreTokens(ctx),
                    editingCommentId: null, editContents: null, replyingToCommentId: commentId)),
            FailureExtensions.AsResult);
    }

    private async Task<IResult> PostCommentCreationHtmlAsync(string name,
        [FromForm] CommentContents request, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitCommentCreationAsync(name, uid, inReplyToId: null, request.Contents, isPublic,
            cToken, repo, token);
        return result.Match(id => Results.Redirect(_commentAnchorLink(name, id)), FailureExtensions.AsResult);
    }

    private async Task<IResult> PostCommentReplyHtmlAsync(string name, Guid commentId,
        [FromForm] CommentContents request, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitCommentCreationAsync(name, uid, commentId, request.Contents, isPublic, cToken,
            repo, token);
        return result.Match(id => Results.Redirect(_commentAnchorLink(name, id)), FailureExtensions.AsResult);
    }

    private async Task<IResult> PostCommentEditorHtmlAsync(string name, Guid commentId,
        [FromForm] CommentContents request, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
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
            isPublic, cToken, repo, token);
        return result.Match(FailureExtensions.AsResult,
            () => Results.Redirect(_commentAnchorLink(name, commentId)));
    }

    private async Task<IResult> PostCommentRedactHtmlAsync(string name, Guid commentId, IFormCollection form,
        HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var accessFailure = await CheckCommentAccessAsync(name, commentId, CommentAccessLevel.Redact, accessContext,
            cToken, repo, token);
        if (accessFailure.ToNullable() is { } failure)
            return failure.AsResult();

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoSubmitRedactCommentAsync(name, uid, commentId, isPublic, cToken, repo,
            token);
        return result.Match(FailureExtensions.AsResult,
            () => Results.Redirect(_commentAnchorLink(name, commentId)));
    }

    private async Task<IResult> PostCommentDeleteHtmlAsync(string name, Guid commentId, IFormCollection form,
        HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var confirmed = ((string?)form["cb_delete"])?.ToLowerInvariant() is "on" or "true";
        if (!confirmed)
            return Results.BadRequest("delete not confirmed");

        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var accessFailure = await CheckCommentAccessAsync(name, commentId, CommentAccessLevel.Delete, accessContext,
            cToken, repo, token);
        if (accessFailure.ToNullable() is { } failure)
            return failure.AsResult();

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryConstants.TAG_PUBLIC) ?? false;
        var result = await DoDeleteCommentAsync(name, uid, commentId, isPublic, cToken, repo, token);
        return result.Match(FailureExtensions.AsResult,
            () => Results.Redirect(_commentAnchorLink(name, commentId)));
    }
}
