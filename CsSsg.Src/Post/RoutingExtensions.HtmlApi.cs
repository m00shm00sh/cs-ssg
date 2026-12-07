using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using KotlinScopeFunctions;
using LanguageExt;
using LanguageExt.UnsafeValueAccess;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using RazorSlices;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Blog;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.Post;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Post;
using static RepositoryExtensionsSharedHelpers;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static partial class RoutingExtensions
{
    // also used by User.RoutingExtensions
    internal const string BLOG_PREFIX = "/blog";
    // also used by Post.RoutingExtensions.JsonApi
    private const string RX_SLUG_WITH_OPT_UUID = @"^\w+(-\w+)*(\.[0-9a-f]{{32}})?$";
    [StringSyntax("Route")] private const string NAME_SLUG = $"/{{name:regex({RX_SLUG_WITH_OPT_UUID})}}";

    private const string EDIT_SUFFIX = "/edit";
    internal const string NEW_SLUG = "/-new";
    private const string MANAGE_SUFFIX = "/manage";
    private const string SUBMIT_RENAME_SUFFIX = "/rename";
    private const string SUBMIT_TAGS_SUFFIX = "/perms";
    private const string SUBMIT_AUTHOR_SUFFIX = "/author";
    private const string SUBMIT_DELETE_SUFFIX = "/delete";

    internal static string LinkForName(string? name)
        => $"{BLOG_PREFIX}/{name}";
    private static string ActionLinkForName(string? name, string action = EDIT_SUFFIX)
        => LinkForName(name) + action;
    private static string ManageLinkForName(string name)
        => LinkForName(name) + MANAGE_SUFFIX;

    extension(WebApplication app)
    {
        private void AddBlogHtmlRoutes()
        {
            app.MapGet(BLOG_PREFIX,
                TryExtractUidFromOptionalClaimsThenInvokeGetAllAvailableBlogEntriesThenTransformResultAsync(
                        (listing, uid) =>
                        {
                            var listingViewModel = new Listing(_makeHeader(uid.HasValue),
                                listing.Select(e =>
                                    new ListingEntry(e.LatestTitle, LinkForName(e.Slug),
                                        e.AuthorHandle, StringListToTags(e.Tags), e.LastModified,
                                        e.RevisionCount,
                                        ManageLinkForName(e.Slug).TakeIf(_ => e.AccessLevel == AccessLevel.FullControl)
                                    ))
                            );

                            return TypedResults.RazorSlice<BlogListing, Listing>(listingViewModel);
                        })
                )
                .UseCookieAuthentication()
                .AllowAnonymous();

            app.MapGet(BLOG_PREFIX + NAME_SLUG, GetBlogEntryHtmlForNameAsync)
                .UseCookieAuthentication()
                .AllowAnonymous()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter()
                .AddIfModifiedSinceFilter(variesByAuthentication: true);

            app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENTS_SUFFIX, PostCommentCreationHtmlAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter();

            app.MapGet(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REVISIONS_SUFFIX,
                    GetCommentRevisionsHtmlAsync)
                .UseCookieAuthentication()
                .AllowAnonymous()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter();

            app.MapGet(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_EDIT_SUFFIX,
                    GetCommentEditorHtmlAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_EDIT_SUFFIX,
                    PostCommentEditorHtmlAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter();

            app.MapGet(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REPLY_SUFFIX,
                    GetCommentReplyHtmlAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REPLY_SUFFIX,
                    PostCommentReplyHtmlAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_REDACT_SUFFIX,
                    PostCommentRedactHtmlAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + COMMENT_ID_SUFFIX + COMMENT_DELETE_SUFFIX,
                    PostCommentDeleteHtmlAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddCommentsAccessPermissionsFilter();

            app.MapGet(BLOG_PREFIX + NAME_SLUG + EDIT_SUFFIX, GetBlogEntryEditorForNameAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWritePermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + EDIT_SUFFIX, PostBlogEntryEditorForNameAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWritePermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG, SubmitBlogEntryEditFormForNameAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWritePermissionsFilter();

            app.MapGet(BLOG_PREFIX + NEW_SLUG, GetBlogEntryCreatorAsync)
                .UseCookieAuthentication()
                .AddWritePermissionsFilter();

            app.MapPost(BLOG_PREFIX + NEW_SLUG, PostBlogEntryCreatorAsync)
                .UseCookieAuthentication()
                .AddWritePermissionsFilter();

            app.MapPost(BLOG_PREFIX, SubmitBlogEntryCreationFormAsync)
                .UseCookieAuthentication()
                .AddWritePermissionsFilter();

            app.MapGet(BLOG_PREFIX + NAME_SLUG + MANAGE_SUFFIX, GetManagePageForNameAsync)
                .UseCookieAuthentication()
                .AllowAnonymous()
                .AddContentAccessPermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_RENAME_SUFFIX, SubmitRenameForNameAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_TAGS_SUFFIX, SubmitChangeTagsForNameAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_AUTHOR_SUFFIX, SubmitChangeAuthorForNameAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter();

            app.MapPost(BLOG_PREFIX + NAME_SLUG + SUBMIT_DELETE_SUFFIX, SubmitDeleteForNameAsync)
                .UseCookieAuthentication()
                .AddContentAccessPermissionsFilter()
                .AddWriteMetadataPermissionsFilter();

            app.MapGet("/", () => Results.Redirect(BLOG_PREFIX));
            app.MapGet("/contact", () => Results.Redirect(LinkForName("contact")));
        }
    }

    private static async Task<Results<RazorSlice<BlogEntry>, NotFound, Conflict>>
    GetBlogEntryHtmlForNameAsync(string name, HttpContext ctx, ClaimsPrincipal? auth, AppDbContext repo,
        IFusionCache cache, IAntiforgery af, CancellationToken token, int revision = 0)
    {
        var uid = auth?.TryGetUid();
        var cToken = ctx.RequireConcurrencyToken();
        var contents = await DoGetRenderedBlogEntryForNameAsync(name, cToken, repo, cache, token, revision);
        return contents.Match<Results<RazorSlice<BlogEntry>, NotFound, Conflict>>(
            content =>
            {
                ctx.SetModifiedSinceValue(content.LastModified);
                return TypedResults.RazorSlice<BlogEntryView, BlogEntry>(
                    _makeBlogEntry(name, ctx, uid, content, ctx.RequireCommentsAccessContext(),
                        af.GetAndStoreTokens(ctx), editingCommentId: null, editContents: null,
                        replyingToCommentId: null));
            },
            failure => failure == Failure.Conflict
                ? TypedResults.Conflict()
                : TypedResults.NotFound());
    }

    private static BlogEntry _makeBlogEntry(string name, HttpContext ctx, Guid? uid, PostContents content,
        CommentsAccessContext accessContext, AntiforgeryTokenSet aft, Guid? editingCommentId, string? editContents,
        Guid? replyingToCommentId)
    {
        var hasWritePermission = ctx.TryGetAccessLevel()?.IsWrite ?? false;
        return new BlogEntry(
            _makeHeader(uid.HasValue),
            Title: content.Title,
            Contents: new HtmlString(content.Body),
            ToEditPage: hasWritePermission ? ActionLinkForName(name) : null,
            Comments: _makeComments(name, content.Comments, accessContext, uid.HasValue, aft,
                editingCommentId, editContents, replyingToCommentId));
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
            SignInLink: User.RoutingExtensions.LOGIN_ENDPOINT,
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

    private static async Task<IResult> GetCommentRevisionsHtmlAsync(string name, Guid commentId, HttpContext ctx,
        ClaimsPrincipal? auth, AppDbContext repo, IFusionCache cache, CancellationToken token)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var result = await DoGetRevisionsForCommentAsync(name, commentId, accessContext, cToken, repo, cache, token);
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

    private static async Task<IResult> GetCommentEditorHtmlAsync(string name, Guid commentId, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, IAntiforgery af, CancellationToken token)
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

        var contents = await DoGetRenderedBlogEntryForNameAsync(name, cToken, repo, cache, token);
        return contents.Match<IResult>(
            content => TypedResults.RazorSlice<BlogEntryView, BlogEntry>(
                _makeBlogEntry(name, ctx, uid, content, accessContext, af.GetAndStoreTokens(ctx), commentId,
                    info.LatestContents, replyingToCommentId: null)),
            FailureExtensions.AsResult);
    }

    private static async Task<IResult> GetCommentReplyHtmlAsync(string name, Guid commentId, HttpContext ctx,
        ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, IAntiforgery af, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var accessContext = ctx.RequireCommentsAccessContext();
        var infoResult = await repo.GetCommentAccessInfoAsync(name, commentId, cToken, token);
        if (infoResult.IsLeft)
            return infoResult.Match<IResult>(_ => throw new InvalidOperationException("unexpected right state"),
                FailureExtensions.AsResult);

        var contents = await DoGetRenderedBlogEntryForNameAsync(name, cToken, repo, cache, token);
        return contents.Match<IResult>(
            content => TypedResults.RazorSlice<BlogEntryView, BlogEntry>(
                _makeBlogEntry(name, ctx, uid, content, accessContext, af.GetAndStoreTokens(ctx),
                    editingCommentId: null, editContents: null, replyingToCommentId: commentId)),
            FailureExtensions.AsResult);
    }

    private static async Task<IResult> PostCommentCreationHtmlAsync(string name,
        [FromForm] CommentContents request, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        var result = await DoSubmitCommentCreationAsync(name, uid, inReplyToId: null, request.Contents, isPublic,
            cToken, repo, cache, logger, token);
        return result.Match(id => Results.Redirect(_commentAnchorLink(name, id)), FailureExtensions.AsResult);
    }

    private static async Task<IResult> PostCommentReplyHtmlAsync(string name, Guid commentId,
        [FromForm] CommentContents request, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        var result = await DoSubmitCommentCreationAsync(name, uid, commentId, request.Contents, isPublic, cToken,
            repo, cache, logger, token);
        return result.Match(id => Results.Redirect(_commentAnchorLink(name, id)), FailureExtensions.AsResult);
    }

    private static async Task<IResult> PostCommentEditorHtmlAsync(string name, Guid commentId,
        [FromForm] CommentContents request, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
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
        return result.Match(FailureExtensions.AsResult,
            () => Results.Redirect(_commentAnchorLink(name, commentId)));
    }

    private static async Task<IResult> PostCommentRedactHtmlAsync(string name, Guid commentId, IFormCollection form,
        HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger,
        CancellationToken token)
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
        return result.Match(FailureExtensions.AsResult,
            () => Results.Redirect(_commentAnchorLink(name, commentId)));
    }

    private static async Task<IResult> PostCommentDeleteHtmlAsync(string name, Guid commentId, IFormCollection form,
        HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, ILogger<Routing> logger,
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

        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        var result = await DoDeleteCommentAsync(name, uid, commentId, isPublic, cToken, repo, cache, logger, token);
        return result.Match(FailureExtensions.AsResult,
            () => Results.Redirect(_commentAnchorLink(name, commentId)));
    }

    private static Task<Results<NotFound, Conflict, RazorSlice<BlogEntryEdit>>>
    GetBlogEntryEditorForNameAsync(string name, HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo,
        IFusionCache cache, IAntiforgery af, CancellationToken token)
    {
        auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var aft = af.GetAndStoreTokens(ctx);
        return RenderEditPageAsync(name, cToken, null, repo, cache, aft, token);
    }

    private static Task<Results<NotFound, Conflict, RazorSlice<BlogEntryEdit>>>
    PostBlogEntryEditorForNameAsync(string name, [FromForm] EditorFormContents contents, HttpContext ctx,
    ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, IAntiforgery af,
    CancellationToken token)
    {
        auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var aft = af.GetTokens(ctx);
        return RenderEditPageAsync(name, cToken, contents, repo, cache, aft, token);
    }

    // unify the handling for both GET and POST:
    // if both formTitle and formContents are null then GET endpoint was matched and we fetch from cache;
    // if neither are null then POST was matched and use contents. The handler lambda is responsible for CSRF validation
    // When nameSlug is null, then we are rendering the edit for the create page.
    private static async Task<Results<NotFound, Conflict, RazorSlice<BlogEntryEdit>>> RenderEditPageAsync(
        string? nameSlug, RepositoryExtensions.ConcurrencyToken cToken, Contents? formData, AppDbContext repo,
        IFusionCache cache, AntiforgeryTokenSet aft, CancellationToken token)
    {
        var isCreatePage = nameSlug is null;
        Contents? content = formData;
        Failure? failure = null;
        if (content is null && nameSlug is not null)
        {
            var fetched = await FetchMarkdownAsync(nameSlug, cToken, repo, cache, token);
            fetched.IfLeft(f => failure = f);
            fetched.IfRight(c => content = c);
        }
        if (failure is not null && !isCreatePage)
            return failure.Value == Failure.Conflict
                ? TypedResults.Conflict()
                : TypedResults.NotFound();

        // edit page for create; compute name slug
        if (content is not null && isCreatePage)
            nameSlug = content.ComputeSlugName();

        var htmlContents = content?.RenderHtml();
        var toPreviewPage = LinkForName(NEW_SLUG[1..]);
        var toSubmitPage = LinkForName("");
        if (!isCreatePage)
        {
            toPreviewPage = ActionLinkForName(nameSlug);
            toSubmitPage = LinkForName(nameSlug);
        }

        return TypedResults.RazorSlice<BlogEntryEditView, BlogEntryEdit>(
            new BlogEntryEdit(_makeHeader(true), aft,
                PreviewHtml: new HtmlString(htmlContents?.Body),
                EditContents: content,
                ToPreviewPage: toPreviewPage, ToSubmitPage: toSubmitPage,
                CandidateSlugNameForNewPost: isCreatePage ? nameSlug: null,
                IsNewPost: isCreatePage));
    }

    private static async Task<IResult> SubmitBlogEntryEditFormForNameAsync(
        string name, [FromForm] EditorFormContents contents, HttpContext ctx, ClaimsPrincipal auth,
        AppDbContext repo, IFusionCache cache,
        IAntiforgery af, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var isPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        var result = await DoSubmitBlogEntryEditForNameAsync(name, uid, contents, isPublic, cToken,
            repo, cache, logger, token);
        return result.Match(
            FailureExtensions.AsResult,
            () => Results.Redirect(LinkForName(name)));
    }

    private static async Task<RazorSlice<BlogEntryEdit>>
    GetBlogEntryCreatorAsync(HttpContext ctx, ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache,
        IAntiforgery af, CancellationToken token)
    {
        auth.RequireUid();
        var cToken = new RepositoryExtensions.ConcurrencyToken();
        var aft = af.GetAndStoreTokens(ctx);
        var page = await RenderEditPageAsync(null, cToken, null, repo, cache, aft, token);
        return (RazorSlice<BlogEntryEdit>)page.Result;
    }

    private static async Task<RazorSlice<BlogEntryEdit>>
    PostBlogEntryCreatorAsync([FromForm] EditorFormContents contents, HttpContext ctx, ClaimsPrincipal auth,
        AppDbContext repo, IFusionCache cache, IAntiforgery af, CancellationToken token)
    {
        auth.RequireUid();
        var cToken = new RepositoryExtensions.ConcurrencyToken();
        var aft = af.GetTokens(ctx);
        var page = await RenderEditPageAsync(null, cToken, contents, repo, cache, aft, token);
        return (RazorSlice<BlogEntryEdit>)page.Result;
    }

    private static async Task<IResult> SubmitBlogEntryCreationFormAsync(
        [FromForm] EditorFormContents content, ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache,
        IAntiforgery af, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var result = await DoSubmitBlogEntryCreationAsync(content, uid, repo, cache, logger, token);
        return result.Match(insertResult => Results.Redirect(LinkForName(insertResult)),
            FailureExtensions.AsResult);
    }

    private static async Task<Results<RazorSlice<ManageEntry>, NotFound, Conflict>>
    GetManagePageForNameAsync(string name, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IFusionCache cache,
        IAntiforgery af, CancellationToken token)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var aft = af.GetAndStoreTokens(ctx);
        var tags = ctx.TryGetTags() ?? [];
        var perms = StringListToTags(tags);
        var statsResult = await DoGetManagePageForNameAndPermissionAsync(name, perms, cToken, repo, cache, token);
        if (statsResult.IsLeft)
            return statsResult.Match<Results<RazorSlice<ManageEntry>, NotFound, Conflict>>(
                _ => throw new InvalidOperationException("unexpected: right state"),
                failure => failure switch
                {
                    Failure.NotFound => TypedResults.NotFound(),
                    Failure.Conflict => TypedResults.Conflict(),
                    _ => throw UnexpectedEnumValueException.Create(failure)
                });
        var stats = statsResult.Match(
            s => s,
            _ => throw new InvalidOperationException("unexpected: left state"));
        var lastRevision = (Revision)stats.Revisions.First(r => r is Revision);
        var hasWritePermission = ctx.TryGetAccessLevel()?.IsWrite ?? false;

        var editActions = hasWritePermission ? new ManageEntry.EditMetadataActionLinks(aft,
                InitialVisibility: perms.Visibility,
                RenameActionLink: ActionLinkForName(name, SUBMIT_RENAME_SUFFIX),
                PermissionsActionLink: ActionLinkForName(name, SUBMIT_TAGS_SUFFIX),
                AuthorActionLink: ActionLinkForName(name, SUBMIT_AUTHOR_SUFFIX),
                DeleteActionLink: ActionLinkForName(name, SUBMIT_DELETE_SUFFIX))
            : null;

        return TypedResults.RazorSlice<ManageEntryView, ManageEntry>(
            new ManageEntry(_makeHeader(true),
                SlugName: name, Title: lastRevision.Title, Size: lastRevision.ContentLength,
                stats.Revisions,
                EditMetadata: editActions));
    }

    private static async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitRenameForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IFusionCache cache,
        IAntiforgery aft, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var formParseResult = IManageCommand.FromForm(form, IManageCommand.FormFrom.Rename);
        return await formParseResult.MatchAsync(async mc =>
        {
            var renameCommand = (IManageCommand.Rename)mc;
            return (await DoSubmitRenameForNameAsync(name, uid, renameCommand, cToken,
                    repo, cache, logger, token))
                .Match(s => Results.Redirect(LinkForName(s)),
                    FailureExtensions.AsResult);
        }, ex => Results.BadRequest(ex.Message));
    }

    private static async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitChangeTagsForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IFusionCache cache,
        IAntiforgery aft, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var formParseResult = IManageCommand.FromForm(form, IManageCommand.FormFrom.Tags);
        return await formParseResult.MatchAsync(async mc =>
        {
            var setTagsCommand = (IManageCommand.SetTags)mc;
            return (await DoSubmitChangeTagsForNameAsync(name, uid, setTagsCommand, cToken, repo, cache,
                    logger, token))
                .Match(FailureExtensions.AsResult,
                    () => Results.Redirect(BLOG_PREFIX));
        }, ex => Results.BadRequest(ex.Message));
    }

    private static async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitChangeAuthorForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IFusionCache cache,
        IAntiforgery aft, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var initiallyPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        var formParseResult = IManageCommand.FromForm(form, IManageCommand.FormFrom.Author);
        return await formParseResult.MatchAsync(async mc =>
        {
            var authorCommand = (IManageCommand.SetAuthor)mc;
            return (await DoSubmitSetAuthorForNameAsync(name, uid, initiallyPublic, authorCommand, cToken, repo,
                    cache, logger, token))
                .Match(_ => Results.Redirect(BLOG_PREFIX),
                    FailureExtensions.AsResult);
        }, ex => Results.BadRequest(ex.Message));
    }

    private static async Task<IResult /* 400 | (transitive: 403 | 404) | 302 */> SubmitDeleteForNameAsync(
        string name, IFormCollection form, ClaimsPrincipal auth, HttpContext ctx, AppDbContext repo, IFusionCache cache,
        IAntiforgery aft, ILogger<Routing> logger, CancellationToken token)
    {
        var uid = auth.RequireUid();
        var cToken = ctx.RequireConcurrencyToken();
        var initiallyPublic = ctx.TryGetTags()?.Contains(RepositoryExtensions.TAG_PUBLIC) ?? false;
        var formParseResult = IManageCommand.FromForm(form, IManageCommand.FormFrom.Delete);
        return await formParseResult.MatchAsync(async mc =>
        {
            var _ = (IManageCommand.Delete)mc; // type check and discard
            return (await DoDeleteBlogEntryAsync(name, initiallyPublic, uid, cToken, repo, cache, logger, token))
                .Match(FailureExtensions.AsResult,
                    () => Results.Redirect(BLOG_PREFIX));
        }, ex => Results.BadRequest(ex.Message));
    }

    private static PostLayout _makeHeader(bool isLoggedIn)
        => new PostLayout(
            NewPostLink: isLoggedIn ? LinkForName(NEW_SLUG[1..]) : null,
            MediaHomeLink: isLoggedIn
                ? Media.RoutingExtensionsImpl.MEDIA_PREFIX + Media.RoutingExtensionsImpl.LIST_SUFFIX
                : null,
            UserLink: isLoggedIn ? User.RoutingExtensions.USER_PREFIX : User.RoutingExtensions.LOGIN_ENDPOINT
        );
}
