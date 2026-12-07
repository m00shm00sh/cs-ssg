using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using CsSsg.Src.Auth;
using LanguageExt;
using LanguageExt.UnsafeValueAccess;
using Microsoft.AspNetCore.Mvc;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Blog;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using static CsSsg.Src.Post.FilterConfigurationExtensions;
using static CsSsg.Src.Post.RepositoryExtensions;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;

namespace CsSsg.Src.Post;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static partial class RoutingExtensions
{
    internal const string COMMENTS_SUFFIX = "/comments";
    internal const string COMMENT_ID_SUFFIX = COMMENTS_SUFFIX + "/{commentId:guid}";
    internal const string COMMENT_EDIT_SUFFIX = "/edit";
    internal const string COMMENT_REPLY_SUFFIX = "/reply";
    internal const string COMMENT_REVISIONS_SUFFIX = "/revisions";
    internal const string COMMENT_REDACT_SUFFIX = "/redact";
    internal const string COMMENT_DELETE_SUFFIX = "/delete";

    extension(WebApplication app)
    {
        public void AddBlogRoutes(Features featureFlags, string apiPrefix)
        {
            featureFlags.Gate(Features.HtmlApi, app.AddBlogHtmlRoutes);
            featureFlags.Gate(Features.JsonApi, () => app.AddBlogJsonRoutes(apiPrefix));
        }
    }

    private static class CacheHelpers
    {
        internal static string HtmlBodyKey(string name, int revision)
            => _maybeAppendRevision($"html.body/{name}", revision);

        internal static string MarkdownContentsKey(string name, int revision)
            => _maybeAppendRevision($"md/{name}", revision);

        internal static string RevisionsKey(string name)
            => $"post.revisions/{name}";

        internal static string CommentRevisionsKey(Guid commentId)
            => $"post.comment.revisions/{commentId}";

        private static string _maybeAppendRevision(string s, int revision)
            => revision > 0 ? $"{s}@{revision}" : s;

        internal static string SlugTag(string name)
            => $"post.*/{name}";

        internal static string ListingKey(Guid? uid, ListingFilter flags, DateTimeOffset dateUtc, int limit,
            ICollection<string> xTags)
        {
            var flagUser = (flags & ListingFilter.UserOnly) == ListingFilter.UserOnly ? ";useronly" : "";
            var flagPub = (flags & ListingFilter.Tags) == ListingFilter.Tags ? ";tagonly" : "";
            var flagXtags = xTags.Count > 0 ? ";xtags=" + string.Join(":", xTags) : "";
            return $"listing/{uid}{flagUser}{flagPub}{flagXtags};{dateUtc};{limit}";
        }

        internal static readonly string[] HtmlBodyTags = ["html"];
        internal static readonly string[] MarkdownContentTags = ["md"];
        internal static readonly string[] CommentRevisionTags = ["post.comment.revisions"];
        internal static List<string> ListingTags(Guid? uid, bool isPublic)
        {
            List<string> tags = [];
            if (isPublic) tags.Add("listing");
            if (uid is not null) tags.Add($"listing/{uid}");
            return tags;
        }
    }

    /// <summary>
    /// Get the rendered HTML entry that can be consumed by views, if allowed.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="revision">optional revision number</param>
    /// <returns>the rendered contents, otherwise the <see cref="Failure"/> that prevented the fetch</returns>
    public static async Task<Either<Failure, PostContents>> DoGetRenderedBlogEntryForNameAsync(string name,
        ConcurrencyToken cToken, AppDbContext repo, IFusionCache cache, CancellationToken token, int revision = 0)
    {
        var entry = await cache.GetOrSetAsync<Either<Failure, PostContents>>(
            CacheHelpers.HtmlBodyKey(name, revision), async (ctx, _) =>
        {
            var contents = await FetchMarkdownAsync(name, cToken, repo, cache, token, revision);
            if (contents.Match(_ => false, f => f == Failure.Conflict))
                _skipCacheWrite(ctx.Options);
            return contents.Map(RenderHtml);
        }, tags: CacheHelpers.HtmlBodyTags.Concat([CacheHelpers.SlugTag(name)]), token: token);
        return entry;
    }

    /// <summary>
    /// Commits an update to post contents.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="uid">committer id</param>
    /// <param name="cEntry">new contents</param>
    /// <param name="isPublic">whether the post is public (only affects cache invalidations)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public static async Task<Option<Failure>> DoSubmitBlogEntryEditForNameAsync(
        string name, Guid uid, Contents cEntry, bool isPublic, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        if ((await repo.UpdateContentAsync(uid, name, cEntry, cToken, token)).ToNullable() is { } f)
            return f;
        RoutingLogging.LogUpdater_CommitBySlugName(logger, name);
        await _clearCacheEntriesAsync(cache, logger, new InsertResult(name, false), token);
        RoutingLogging.LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(logger, "updater",
            name, uid, isPublic);
        await cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, isPublic), token: token);
        return Option<Failure>.None;
    }

    /// <summary>
    /// Creates a new post, resolving duplicate slug name if applicable.
    /// </summary>
    /// <param name="cEntry">new contents</param>
    /// <param name="uid">author id</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the result of creating, <see cref="Either"/> <see cref="Failure"/> or inserted slug name</returns>
    public static async Task<Either<Failure, string>> DoSubmitBlogEntryCreationAsync(Contents cEntry, Guid uid,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        RoutingLogging.LogSubmitNew_ForTitleWithUidAndPublic(logger, cEntry.Title, uid);
        var insertStatus = await repo.CreateContentAsync(uid, cEntry, token);
        RoutingLogging.LogSubmitNew_InsertResultByStatus(logger, insertStatus);
        var insertedName = default(InsertResult);
        var failCode = default(Failure);
        insertStatus.Match(
            inserted => insertedName = inserted,
            f => failCode = f
        );
        if (failCode != default)
            return failCode;
        await _clearCacheEntriesAsync(cache, logger, insertedName, token);
        // we don't invalidate the listing caches because the insert won't cause the cached snapshot to become invalid
        // (unlike temporal or permissions update)
        return insertedName.InsertedName;
    }

    /// <summary>
    /// Renders <see cref="IManageCommand.Stats"/> for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="tags">post's current tags (to be supplied by caller)</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the <see cref="IManageCommand.Stats"/> for the post referenced by slug</returns>
    /// <exception cref="InvalidOperationException">if there was an internal error due to missing middleware filtering</exception>
    public static async Task<Either<Failure, IManageCommand.Stats>> DoGetManagePageForNameAndPermissionAsync(
        string name, IManageCommand.PostTags tags, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, CancellationToken token)
    {
        var revisionsResult = await DoGetRevisionsForContentAsync(name, cToken, repo, cache, token);
        return revisionsResult.Map(revisions => new IManageCommand.Stats
        {
            Revisions = revisions,
            Tags = tags
        });
    }

    /// <summary>
    /// Submits a rename for a post.
    /// </summary>
    /// <param name="name">(old) slug name</param>
    /// <param name="uid">author id</param>
    /// <param name="renameCommand">rename destination details</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     the result of renaming with duplicate slug resolution,
    ///     <see cref="Either"/> <see cref="Failure"/> or new slug name
    /// </returns>
    public static async Task<Either<Failure, string>> DoSubmitRenameForNameAsync(
        string name, Guid uid, IManageCommand.Rename renameCommand, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var newSlug = Contents.ComputeSlugName(renameCommand.RenameTo);
        RoutingLogging.LogSubmitManage_RenameBySlug(logger, name, uid, newSlug);
        var renameResult = await repo.UpdateSlugAsync(uid, name, newSlug, cToken, token);
        RoutingLogging.LogSubmitManage_RenameResultByStatus(logger, renameResult);

        if (renameResult.IsRight)
            // invalidate cache entries related to old name
            await Task.WhenAll(
                    ContentAccessPermissionFilter.InvalidateAccessCacheAsync(logger, cache,
                        ContentAccessFilterConfig, "manager:rename", token),
                    _clearCacheEntriesAsync(cache, logger, new InsertResult(name, false), token));
        return renameResult;
    }

    /// <summary>
    /// Submits a change of permissions for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="uid">author id</param>
    /// <param name="tagsCommand">new permissions</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public static async Task<Option<Failure>> DoSubmitChangeTagsForNameAsync(
        string name, Guid uid, IManageCommand.SetTags tagsCommand, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var newTags = tagsCommand.Tags;
        RoutingLogging.LogSubmitManage_ChangeTagsBySlug(logger, name, uid, newTags);
        var changeTagsResult = await repo.UpdatePermissionsAsync(uid, name, newTags, cToken, token);
        RoutingLogging.LogSubmitManage_ChangeTagsResultByStatus(logger, changeTagsResult);

        if (changeTagsResult.IsNone)
        {
            await Task.WhenAll(
                ContentAccessPermissionFilter.InvalidateAccessCacheForKeyAsync(logger, cache, ContentAccessFilterConfig,
                    "manager:chperm", name, token).AsTask(),
                cache.RemoveAsync(CacheHelpers.RevisionsKey(name), token: token).AsTask(),
                IfModifiedSinceFilter.InvalidateAccessCacheForKeyAsync(logger, cache, IfModifiedSinceConfig,
                    "manager:chperm", name, token));
            if (newTags.Visibility != IManageCommand.PostVisibility.Public)
            {
                await Task.WhenAll(
                    cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, false), token: token)
                        .AsTask(),
                    ContentAccessPermissionFilter.InvalidateAccessCacheAsync(logger, cache,
                        ContentAccessFilterConfig, "manager:chperm -public", token)
                );
            }
        }
        return changeTagsResult;
    }

    /// <summary>
    /// Submits a change of author for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="uid">author id</param>
    /// <param name="isPublic">true if the post has anonymous read/listable permissions</param>
    /// <param name="authorCommand">new author details</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>
    ///     the result of changing author,
    ///     <see cref="Either"/> <see cref="Failure"/> or new author's <see cref="Guid"/>
    /// </returns>
    public static async Task<Either<Failure, Guid>> DoSubmitSetAuthorForNameAsync(
        string name, Guid uid, bool isPublic, IManageCommand.SetAuthor authorCommand, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var newAuthor = authorCommand.NewAuthor;
        RoutingLogging.LogSubmitManage_ChangeAuthorBySlug(logger, name, uid, newAuthor);
        var changeAuthorResult = await repo.UpdateAuthorAsync(uid, name, newAuthor, cToken, token);
        RoutingLogging.LogSubmitManage_ChangeAuthorResultByStatus(logger, changeAuthorResult);
        if (changeAuthorResult.IsRight)
        {
            var newAuthorId = (Guid)changeAuthorResult.Case;
            // author changes affect comment access even on public posts (the new author gains full control)
            await IfModifiedSinceFilter.InvalidateAccessCacheForKeyAsync(logger, cache, IfModifiedSinceConfig,
                "manager:chauthor", name, token);
            // we only need to invalidate the perms and listing caches if author changes for private post
            if (!isPublic)
            {
                RoutingLogging.LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(logger,
                    "manager:chauthor", name, uid, false);
                await Task.WhenAll(
                    cache.RemoveByTagAsync(
                    [
                        ..CacheHelpers.ListingTags(uid, false),
                        ..CacheHelpers.ListingTags(newAuthorId, false)
                    ], token: token).AsTask(),
                    ContentAccessPermissionFilter.InvalidateAccessCacheAsync(logger, cache,
                        ContentAccessFilterConfig, "manager:chauthor", token));
            }
        }
        return changeAuthorResult;
    }

    /// <summary>
    /// Submits a deletion request for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="isPublic">true if the post has anonymous read/listable permissions</param>
    /// <param name="uid">author id</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public static async Task<Option<Failure>> DoDeleteBlogEntryAsync(
        string name, bool isPublic, Guid uid, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        RoutingLogging.LogSubmitManage_ExecuteDeleteForSlug(logger, name, uid);
        var execDeleteResult = await repo.DeleteContentAsync(uid, name, cToken, token);
        RoutingLogging.LogSubmitManage_DeleteResultByStatus(logger, execDeleteResult);
        // ReSharper disable once ReturnValueOfPureMethodIsNotUsed
        await execDeleteResult.IfNoneAsync(async () =>
        {
            RoutingLogging.LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(logger,
                "manager:delete", name, uid, false);
            await Task.WhenAll(
                await ContentAccessPermissionFilter.InvalidateAccessCacheForKeyAsync(logger, cache,
                    ContentAccessFilterConfig, "manager:delete", name, token)
                    .AsTask(),
                cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, isPublic), token: token)
                    .AsTask(),
                ContentAccessPermissionFilter.InvalidateAccessCacheAsync(logger, cache,
                    ContentAccessFilterConfig, "manager:delete", token),
                _clearCacheEntriesAsync(cache, logger, new InsertResult(name, false), token, true)
            );
            return default;
        });
        return execDeleteResult;
    }

    // the HtmlApi and JsonApi versions differ only in terms of output rendering and have the same logic in the middle
    // so wrap the unified path in a function and capture the output transformer
    // Query parameters accepted by the returned function:
    //      - user(str?=null) -> user email to query
    //      - limit(int=10) -> entry limit count
    //      - beforeOrAt(str[iso8601]?=null) -> timestamp of latest entry to fetch
    //      - xtags (multiple) -> list of auxiliary tag filters
    private static Func<
            ClaimsPrincipal?, AppDbContext, IFusionCache, CancellationToken,
            string?, int, string?, string[],
            Task<TR>>
    TryExtractUidFromOptionalClaimsThenInvokeGetAllAvailableBlogEntriesThenTransformResultAsync<TR>(
        Func<IEnumerable<Entry>, Guid?, TR> renderer)
        => async (ClaimsPrincipal? auth, AppDbContext repo, IFusionCache cache, CancellationToken token,
            // suppress CS9099 because ASP.NET's reflection scans the lambda type not the delegate type for binding
            // and optionals
            #pragma warning disable CS9099
            [FromQuery] string? user = null, [FromQuery] int limit = 10, [FromQuery] string? beforeOrAt = null,
            [FromQuery] string[] xtags = null!) =>
            #pragma warning restore CS9099
        {
            if (!auth.TryGetUidAndSave(out var uid))
            {
                auth = AuthenticationExtensions.NullUser;
                uid = Guid.Empty;
            }

            var date = beforeOrAt is null
                ? DateTime.UtcNow
                : DateTime.Parse(beforeOrAt, null, DateTimeStyles.RoundtripKind);
            xtags ??= [];

            var flags = default(ListingFilter);
            // anon -> public
            if (uid == Guid.Empty)
                flags |= ListingFilter.Tags;
            if (user is not null)
            {
                flags |= ListingFilter.UserOnly;
                var findResult = await repo.FindUserByEmailAsync(user, token);
                // don't overwrite uid just yet because we'll short circuit an empty listing on failure but still need
                // logged-in state
                var searchUid = findResult.Match(u => u, _ => Guid.Empty);
                if (searchUid == Guid.Empty)
                    return renderer(Enumerable.Empty<Entry>(), uid);
                // different user -> public
                if (searchUid != uid)
                    flags |= ListingFilter.Tags;
                // safe to overwrite now so uid can be the filter parameter
                auth = auth.WithDifferentUserId(searchUid);
            }

            var listing = await DoGetAllAvailableBlogEntriesAsync(auth, flags, limit, date,
                repo, cache, token, xtags);
            return renderer(listing, uid);
        };

    /// <summary>
    /// Lists the content entries available for the given user.
    /// </summary>
    /// <param name="user">user identity (null for anonymous)</param>
    /// <param name="flags">fetch filter (see <see cref="ListingFilter"/>)</param>
    /// <param name="limit">(pagination) maximum number of posts</param>
    /// <param name="beforeOrAtUtc">(pagination) timestamp to not query more recent than</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="xTags">secondary filtering tags</param>
    /// <returns>a List of <see cref="Entry"/></returns>
    public static async Task<IEnumerable<Entry>> DoGetAllAvailableBlogEntriesAsync(
        ClaimsPrincipal? user, ListingFilter flags, int limit, DateTimeOffset beforeOrAtUtc,
        AppDbContext repo, IFusionCache cache, CancellationToken token,
        IList<string> xTags = null!)
    {
        xTags ??= [];
        for (var i = 0; i < xTags.Count; i++)
            xTags[i] = xTags[i].ToLower();

        var listing = await cache.GetOrSetAsync(
            CacheHelpers.ListingKey(user.TryGetUid(), flags, beforeOrAtUtc, limit, xTags),
            _ => repo.GetAvailableContentAsync(user, flags, xTags, beforeOrAtUtc, limit, token),
            tags: CacheHelpers.ListingTags(user.TryGetUid(), true), token: token);
        return listing;
    }

    /// <summary>
    /// Lists the revision metadata for slug.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>an enumerable of revisions</returns>
    public static async Task<Either<Failure, IEnumerable<IRevisionWithAuthor>>> DoGetRevisionsForContentAsync(
        string name, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, CancellationToken token)
    {
        var repos = await cache.GetOrSetAsync<Either<Failure, IEnumerable<IRevisionWithAuthor>>>(
            CacheHelpers.RevisionsKey(name), async (ctx, _) =>
            {
                var result = await repo.GetRevisionsForContentAsync(name, cToken, token);
                if (result.Match(_ => false, f => f == Failure.Conflict))
                    _skipCacheWrite(ctx.Options);
                return result;
            },
            token: token);
        return repos;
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
    /// Fetches markdown contents for slug (at revision).
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="revision">optional revision number</param>
    /// <returns>the contents, or the <see cref="Failure"/> that prevented the fetch</returns>
    public static Task<Either<Failure, PostContents>> FetchMarkdownAsync(string? name, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, CancellationToken token, int revision = 0)
    {
        if (name is null)
            return Task.FromResult<Either<Failure, PostContents>>(Failure.NotFound);

        return cache.GetOrSetAsync<Either<Failure, PostContents>>(
            CacheHelpers.MarkdownContentsKey(name, revision), async (ctx, _) =>
        {
            var contents = await repo.GetContentAsync(name, cToken, token, revision);
            // a conflict is a transient state caused by a stale permissions snapshot; caching it would keep
            // answering with the same failure after the access cache entry has been invalidated
            if (contents.Match(_ => false, f => f == Failure.Conflict))
                _skipCacheWrite(ctx.Options);
            return contents;
        }, tags: CacheHelpers.MarkdownContentTags.Concat([CacheHelpers.SlugTag(name)]), token: token).AsTask();
    }

    /// <summary>
    /// Prevents the current cache factory invocation from writing its result to any cache level.
    /// </summary>
    private static void _skipCacheWrite(FusionCacheEntryOptions options)
    {
        options.SkipMemoryCacheWrite = true;
        options.SkipDistributedCacheWrite = true;
    }

    private static async Task _clearCacheEntriesAsync(IFusionCache cache, ILogger<Routing> logger,
        InsertResult result, CancellationToken token, bool clearRevisions = false)
    {
        var (name, dup) = result;
        RoutingLogging.LogContentCacher_ClearForSlug(logger, name);
        await Task.WhenAll(
            cache.RemoveAsync(CacheHelpers.MarkdownContentsKey(name, 0), token: token).AsTask(),
            cache.RemoveAsync(CacheHelpers.RevisionsKey(name), token: token).AsTask(),
            IfModifiedSinceFilter.InvalidateAccessCacheForKeyAsync(logger, cache, IfModifiedSinceConfig,
                "content:clear", name, token));
        if (!dup)
            await ContentAccessPermissionFilter.InvalidateAccessCacheForKeyAsync(logger, cache,
                ContentAccessFilterConfig, "insert", name, token);
        await cache.RemoveAsync(CacheHelpers.MarkdownContentsKey(name, 0), token: token);
        if (clearRevisions)
            await cache.RemoveByTagAsync(CacheHelpers.MarkdownContentsKey(name, 0), token: token);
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

    extension(Contents contents)
    {
        private Contents RenderHtml() => contents with
        {
            Body = MarkdownHandler.RenderMarkdownToHtmlArticle(contents.Body)
        };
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
    [LoggerMessage(LogLevel.Debug, "content cacher: set slug {name}")]
    internal static partial void LogContentCacher_SetForSlug(ILogger<Routing> logger, string name);

    [LoggerMessage(LogLevel.Debug, "content cacher: clear slug {name}")]
    internal static partial void LogContentCacher_ClearForSlug(ILogger<Routing> logger, string name);

    [LoggerMessage(LogLevel.Debug, "{context}: slug {name}: invalidate cache: uid={uid} public={isPublic}")]
    internal static partial void LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(ILogger<Routing> logger,
        string context, string name, Guid uid, bool isPublic);

    [LoggerMessage(LogLevel.Information, "updater: commit slug {name}")]
    internal static partial void LogUpdater_CommitBySlugName(ILogger<Routing> logger, string name);

    [LoggerMessage(LogLevel.Information, "submit new: title {title} from {uid}")]
    internal static partial void LogSubmitNew_ForTitleWithUidAndPublic(ILogger<Routing> logger,
        string title, Guid uid);

    [LoggerMessage(LogLevel.Debug, "insert result: {insertStatus}")]
    internal static partial void LogSubmitNew_InsertResultByStatus(ILogger<Routing> logger,
        Either<Failure, InsertResult> insertStatus);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: rename to {newName}")]
    internal static partial void LogSubmitManage_RenameBySlug(ILogger<Routing> logger,
        string name, Guid uid, string newName);

    [LoggerMessage(LogLevel.Debug, "rename result: {renameStatus}")]
    internal static partial void LogSubmitManage_RenameResultByStatus(ILogger<Routing> logger,
        Either<Failure, string> renameStatus);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: change tags to {newTags}")]
    internal static partial void LogSubmitManage_ChangeTagsBySlug(ILogger<Routing> logger,
        string name, Guid uid, IManageCommand.PostTags newTags);

    [LoggerMessage(LogLevel.Debug, "change permission result: {status}")]
    internal static partial void LogSubmitManage_ChangeTagsResultByStatus(ILogger<Routing> logger,
        Option<Failure> status);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: change owner to email={newAuthor}")]
    internal static partial void LogSubmitManage_ChangeAuthorBySlug(ILogger<Routing> logger,
        string name, Guid uid, string newAuthor);

    [LoggerMessage(LogLevel.Debug, "change author result: {authorResult}")]
    internal static partial void LogSubmitManage_ChangeAuthorResultByStatus(ILogger<Routing> logger,
        Either<Failure, Guid> authorResult);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: execute delete")]
    internal static partial void LogSubmitManage_ExecuteDeleteForSlug(ILogger<Routing> logger, string name, Guid uid);

    [LoggerMessage(LogLevel.Debug, "delete result: {status}")]
    internal static partial void LogSubmitManage_DeleteResultByStatus(ILogger<Routing> logger, Option<Failure> status);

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

/// <summary>
/// Tag class for logger used for post routing.
/// </summary>
internal abstract class Routing;
