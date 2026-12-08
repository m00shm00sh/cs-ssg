using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using LanguageExt;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using static CsSsg.Src.Media.FilterConfigurationExtensions;
using CsSsg.Src.Post;
using static CsSsg.Src.Post.RepositoryExtensions;
using static CsSsg.Src.Post.SharedContent;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;

namespace CsSsg.Src.Media;

internal static class RoutingExtensions
{
    extension(WebApplication app)
    {
        public void AddMediaRoutes(Features flags, ILoggerFactory loggerFactory, string apiPrefix)
        {
            var impl = new RoutingExtensionsImpl(flags, loggerFactory);
            impl.AddMediaRoutes(app, apiPrefix);
        }
    }
}

internal partial class RoutingExtensionsImpl(Features flags, ILoggerFactory loggerFactory)
{

    internal const string MEDIA_PREFIX = "/media";
    private const string RX_OPT_UUID = @"(\.[0-9a-f]{{32}})?";
    private const string SLUG = @"\w+(-\w+)*";
    private const string RX_SLUG_WITH_OPT_UUID = $@"^{SLUG}{RX_OPT_UUID}(\.{SLUG})?$";
    [StringSyntax("Route")]
    private const string NAME_SLUG = $"/{{name:regex({RX_SLUG_WITH_OPT_UUID})}}";

    private readonly ILogger<Routing> _logger = loggerFactory.CreateLogger<Routing>();
    private readonly Resolver _resolver = new(flags, loggerFactory.CreateLogger<Resolver>());

    internal void AddMediaRoutes(WebApplication app, string apiPrefix)
    {
        flags.Gate(Features.HtmlApi, () => AddMediaHtmlRoutes(app));
        flags.Gate(Features.JsonApi, () => AddMediaJsonRoutes(app, apiPrefix));
    }

    private static class CacheHelpers
    {
        internal static string ListingKey(Guid? uid, DateTimeOffset dateUtc, int limit)
        {
            return $"listing-media/{uid};{dateUtc};{limit}";
        }

        internal static List<string> ListingTags(Guid? uid, bool isPublic)
        {
            List<string> tags = [];
            if (isPublic) tags.Add("listing-media");
            if (uid is not null) tags.Add($"listing-media/{uid}");
            return tags;
        }

        internal static string LocationKey(string name, int revision)
            => _maybeAppendRevision($"media.location/{name}", revision);

        internal static string SlugTag(string name)
            => $"media.*/{name}";

        internal static readonly string[] LocationTags = ["media"];

        internal static string RevisionsKey(string name)
            => $"media.revisions/{name}";

        private static string _maybeAppendRevision(string s, int revision)
            => revision > 0 ? $"{s}@{revision}" : s;
    }

    internal static Task InvalidateListingCachesForUserAsync(IFusionCache cache, Guid uid, CancellationToken token)
        => cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, false), token: token).AsTask();

    /// <summary>
    ///     This is a wrapper for DoGetMediaAsync that saves the modify time and re-types `IResult` to `Results&lt;...>`
    ///     for clarity.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     thrown by the resulting function if an internal state was unhandled
    /// </exception>
    private async Task<Results<FileStreamHttpResult, ForbidHttpResult, NotFound, Conflict, StatusCodeHttpResult>>
    InvokeDoGetMediaAsync(
        string name, HttpContext ctx, StorageConnections conns, IFusionCache cache, CancellationToken token,
        int revision = 0)
    {
        var cToken = ctx.RequireConcurrencyToken();
        var result = await DoGetMediaForNameAsync(name, cToken, conns, cache, token, revision);
        return result.Match<Results<FileStreamHttpResult, ForbidHttpResult, NotFound, Conflict, StatusCodeHttpResult>>(
            os =>
            {
                var (o, s) = os;
                // the stream owns a database reader; release it when the response completes
                ctx.Response.RegisterForDispose(s);
                var file = TypedResults.Stream(
                    s,
                    contentType: o.ContentType,
                    lastModified: o.LastModified);
                if (file.LastModified is { } lastModified)
                    ctx.SetModifiedSinceValue(lastModified.UtcDateTime);
                return file;
            },
            failure => failure switch
            {
                Failure.NotFound => TypedResults.NotFound(),
                Failure.NotPermitted => TypedResults.Forbid(),
                Failure.Conflict => TypedResults.Conflict(),
                Failure.NoHandler => TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable),
                _ => throw UnexpectedEnumValueException.Create(failure)
            });
    }

    /// <summary>
    /// Get the media referred to by slug name, if allowed.
    /// </summary>
    /// <param name="slug">slug name</param>
    /// <param name="conns">request's connections</param>
    /// <param name="cache">shared cache</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="revision">optional revision number</param>
    /// <returns>
    ///     <see cref="Either"/> a <see cref="Failure"/> or the <see cref="Object"/> for the slug
    /// </returns>
    /// <remarks>
    ///     Only the metadata location lookup is cached. The blob contents are intentionally not cached and are
    ///     fetched through the resolver on every request.
    /// </remarks>
    public async Task<Either<Failure, (Object, Stream)>> DoGetMediaForNameAsync(string slug, ConcurrencyToken cToken,
        StorageConnections conns, IFusionCache cache, CancellationToken token, int revision = 0)
    {
        var locationResult = await cache.GetOrSetAsync<Either<Failure, Object>>(
            CacheHelpers.LocationKey(slug, revision), async (ctx, _) =>
            {
                var result = await conns.DbContext.GetObjectLocationForSlug(slug, cToken, token, revision);
                // a conflict is a transient state caused by a stale permissions snapshot; caching it would keep
                // answering with the same failure after the access cache entry has been invalidated
                if (result.Match(_ => false, f => f == Failure.Conflict))
                    _skipCacheWrite(ctx.Options);
                return result;
            }, tags: CacheHelpers.LocationTags.Concat([CacheHelpers.SlugTag(slug)]), token: token);

        switch (locationResult.Case)
        {
            case Object o:
            {
                // the blob itself is deliberately not cached; keep the resolver fetch as-is
                var streamResult = await _resolver.FetchBlobAsync(conns, o.ContentLocation, token);
                return streamResult.Case switch
                {
                    Stream s => (o, s),
                    Failure f => f,
                    _ => throw new InvalidOperationException("unexpected state: streamResult == bottom")
                };
            }
            case Failure f:
                return f;
            default:
                throw new InvalidOperationException("unexpected state: locationResult == bottom");
        }
    }

    /// <summary>
    /// Commits an update to media object.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="user">user identity of committer</param>
    /// <param name="contents">new contents</param>
    /// <param name="data">file data stream</param>
    /// <param name="isPublic">whether the post is public (only affects cache invalidations)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="conns">request's connections</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public async Task<Option<Failure>> DoSubmitMediaEditForNameAsync(
        string name, ClaimsPrincipal user, Object contents, Stream data, bool isPublic, ConcurrencyToken cToken,
        StorageConnections conns, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var repo = conns.DbContext;

        var sizeLimit = await repo.GetUserMediaUploadSizeLimitAsync(user, token);
        var uid = user.TryGetUid() ?? Guid.Empty;
        var originalData = data;
        if (await data.BufferIfNotSeekableAsync(sizeLimit, token) is { } o)
            data = o;
        else
        {
            // the drain on the buffering operation failed because reading was done past the configured limit
            return Failure.TooLong;
        }

        try
        {
            var contentLength = data.Length;
            if (sizeLimit < contentLength)
                return Failure.TooLong;
            contents = contents with { Size = contentLength };

            var locResult = await _resolver.SaveBlobAsync(conns,
                new BlobStoreRequest(contentLength, contents.ContentType), data, token);
            switch (locResult.Case)
            {
                case Failure f:
                    RoutingLogging.LogSubmit_OperationFailed(logger, "saveFile", f);
                    return f;
                case string loc:
                    contents = contents with { ContentLocation = loc };
                    break;
            }

            switch ((await repo.UpdateMediaObjectAsync(uid, name, contents, cToken, token)).Case)
            {
                case Failure f:
                    RoutingLogging.LogSubmit_OperationFailed(logger, "update", f);
                    var result = (await _resolver.DeleteBlobsAsync(conns, [contents.ContentLocation], token)).ToList();
                    if (result.Count != 1)
                        throw new InvalidOperationException(
                            $"unexpected: we had one blob to delete but {result.Count} were returned");
                    var delF = result.First().Item2;
                    if (delF != default)
                        RoutingLogging.LogSubmit_OperationFailed(logger, "deleteFile", delF);
                    // retire the journal row when the compensating delete finished; failures stay for the collector
                    await repo.RemoveCompletedInflightBlobsAsync(result, token);
                    return f;
            }

            RoutingLogging.LogUpdater_CommitBySlugName(logger, name);
            RoutingLogging.LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(logger, "updater",
                name, uid, isPublic);
            await Task.WhenAll(
                _clearCacheEntriesAsync(cache, logger, new InsertResult(name, false), token),
                cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, isPublic), token: token).AsTask());
            return Option<Failure>.None;
        }
        finally
        {
            // only dispose the stream when buffering created a new one; the caller owns the original
            if (!ReferenceEquals(data, originalData))
                await data.DisposeAsync();
        }
    }

    /// <summary>
    /// Creates a new media object, resolving duplicate slug name if applicable.
    /// </summary>
    /// <param name="filename">file name</param>
    /// <param name="mEntry">new contents</param>
    /// <param name="data">file data stream</param>
    /// <param name="user">author identity</param>
    /// <param name="conns">request's connections</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the result of creating, <see cref="Either"/> <see cref="Failure"/> or inserted slug name</returns>
    /// <remarks>
    ///     This function slugifies the filename parameter. There is no need to supply a pre-slugified name.
    /// </remarks>
    public async Task<Either<Failure, string>> DoSubmitMediaCreationAsync(string filename, Object mEntry, Stream data,
        ClaimsPrincipal user, StorageConnections conns, IFusionCache cache, ILogger<Routing> logger,
        CancellationToken token)
    {
        var repo = conns.DbContext;

        var uid = user.TryGetUid() ?? Guid.Empty;
        var sizeLimit = await repo.GetUserMediaUploadSizeLimitAsync(user, token);
        var originalData = data;
        if (await data.BufferIfNotSeekableAsync(sizeLimit, token) is { } o)
            data = o;
        else
        {
            // the drain on the buffering operation failed because reading was done past the configured limit
            return Failure.TooLong;
        }

        try
        {
            var contentLength = data.Length;
            if (sizeLimit < contentLength)
                return Failure.TooLong;
            mEntry = mEntry with { Size = contentLength };

            filename = SlugifyFilename(filename);
            RoutingLogging.LogSubmitNew_ForNameWithUidAndPublic(logger, filename, uid);

            var locResult = await _resolver.SaveBlobAsync(conns,
                new BlobStoreRequest(contentLength, mEntry.ContentType), data, token);
            switch (locResult.Case)
            {
                case Failure f:
                    RoutingLogging.LogSubmit_OperationFailed(logger, "saveFile", f);
                    return f;
                case string loc:
                    mEntry = mEntry with { ContentLocation = loc };
                    break;
            }

            var insertStatus = await repo.CreateNewMediaAsync(uid, filename, mEntry, token);
            RoutingLogging.LogSubmitNew_InsertResultByStatus(logger, insertStatus);
            var insertResult = default(InsertResult);

            switch (insertStatus.Case)
            {
                case InsertResult inserted:
                    insertResult = inserted;
                    break;
                case Failure f:
                    var result = (await _resolver.DeleteBlobsAsync(conns, [mEntry.ContentLocation], token)).ToList();
                    if (result.Count != 1)
                        throw new InvalidOperationException(
                            $"unexpected: we had one blob to delete but {result.Count} were returned");
                    var delF = result.First().Item2;
                    if (delF != default)
                        RoutingLogging.LogSubmit_OperationFailed(logger, "deleteFile", delF);
                    // retire the journal row when the compensating delete finished; failures stay for the collector
                    await repo.RemoveCompletedInflightBlobsAsync(result, token);
                    return f;
            }

            await _clearCacheEntriesAsync(cache, logger, insertResult, token);
            if (!insertResult.DidDuplicateResolution)
                await ContentAccessPermissionFilter.InvalidateAccessCacheForKeyAsync(logger, cache,
                    ContentAccessFilterConfig, "insert", insertResult.InsertedName, token);
            // we don't invalidate the listing caches because the insert won't cause the cached snapshot to become invalid
            // (unlike temporal or permissions update)
            return insertResult.InsertedName;
        }
        finally
        {
            // only dispose the stream when buffering created a new one; the caller owns the original
            if (!ReferenceEquals(data, originalData))
                await data.DisposeAsync();
        }
    }

    /// <summary>
    /// Renders <see cref="IManageCommand.Stats"/> for a post.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="tags">medium's current permission tags (to be supplied by caller)</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>the <see cref="Stats"/> for the post referenced by slug</returns>
    /// <exception cref="InvalidOperationException">if there was an internal error due to missing middleware filtering</exception>
    public static async Task<Either<Failure, Stats>> DoGetManagePageForNameAndPermissionAsync(
        string name, IManageCommand.PostTags tags, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, CancellationToken token)
    {
        var xmeta = await cache.GetOrSetAsync(CacheHelpers.RevisionsKey(name),
            _ => repo.GetMetadataForMediaAsync(name, token, expandRevisions: true),
            token: token);
        if (xmeta is null)
            return Failure.NotFound;
        var (meta, actualCToken) = xmeta.Value;
        if (actualCToken != cToken)
            return Failure.Conflict;
        return new Stats
        {
            ContentType = meta.ContentType,
            Size = meta.Size,
            Tags = tags,
            Revisions = meta.Revisions
        };
    }

    /// <summary>
    /// Submits a rename for a medium.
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
        var newSlug = SlugifyFilename(renameCommand.RenameTo);
        RoutingLogging.LogSubmitManage_RenameBySlug(logger, name, uid, newSlug);
        var renameResult = await repo.RenameMediaSlugAsync(uid, name, newSlug, cToken, token);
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
    /// Submits a change of permissions for a medium.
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
    public async Task<Option<Failure>> DoSubmitChangeTagsForNameAsync(
        string name, Guid uid, IManageCommand.SetTags tagsCommand, ConcurrencyToken cToken,
        AppDbContext repo, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var newTags = tagsCommand.Tags;
        if (newTags.Visibility == IManageCommand.PostVisibility.Public)
            throw new ArgumentOutOfRangeException(nameof(tagsCommand), "invalid: media && visibility=public");
        RoutingLogging.LogSubmitManage_ChangeTagsBySlug(logger, name, uid, newTags);
        var changeTagsResult = await repo.UpdateMediaTagsAsync(uid, name, newTags, cToken, token);
        RoutingLogging.LogSubmitManage_ChangeTagsResultByStatus(logger, changeTagsResult);

        if (changeTagsResult.IsNone)
        {
            await ContentAccessPermissionFilter.InvalidateAccessCacheForKeyAsync(logger, cache,
                ContentAccessFilterConfig, "manager:chperm", name, token);
            await cache.RemoveAsync(CacheHelpers.RevisionsKey(name), token: token);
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
    /// Submits a change of author for a medium.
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
        var changeAuthorResult = await repo.UpdateMediaAuthorAsync(uid, name, newAuthor, cToken, token);
        RoutingLogging.LogSubmitManage_ChangeAuthorResultByStatus(logger, changeAuthorResult);
        if (changeAuthorResult.IsRight)
        {
            var newAuthorId = (Guid)changeAuthorResult.Case;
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
    /// Submits a deletion request for a medium.
    /// </summary>
    /// <param name="name">slug name</param>
    /// <param name="isPublic">true if the medium has anonymous read/listable permissions</param>
    /// <param name="uid">author id</param>
    /// <param name="cToken">concurrent change detection token</param>
    /// <param name="conns">request's connections</param>
    /// <param name="cache">shared cache</param>
    /// <param name="logger">routing class logger</param>
    /// <param name="token">async cancellation token</param>
    /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
    public async Task<Option<Failure>> DoDeleteMediumAsync(
        string name, bool isPublic, Guid uid, ConcurrencyToken cToken,
        StorageConnections conns, IFusionCache cache, ILogger<Routing> logger, CancellationToken token)
    {
        var repo = conns.DbContext;
        var resolver = _resolver;

        RoutingLogging.LogSubmitManage_ExecuteDeleteForSlug(logger, name, uid);
        // preflight inside the delete transaction: locations are read before the metadata delete, so an
        // unavailable handler aborts without orphaning the revisions
        var execDeleteResult = await repo.DeleteMediaAsync(uid, name, cToken,
            resolver.CheckHandlersAvailable, token);
        RoutingLogging.LogSubmitManage_DeleteResultByStatus(logger, execDeleteResult);
        switch (execDeleteResult.Case)
        {
            case Failure f:
                return f;
            case IEnumerable<string> toDelete:
                var storageDeleteResult = (await resolver.DeleteBlobsAsync(conns, toDelete, token)).ToList();

                foreach (var (s, f) in storageDeleteResult)
                {
                    // an already-missing blob is not an error
                    if (f != default && f != Failure.NotFound)
                        RoutingLogging.LogSubmit_OperationFailedForUri(logger, "deleteFile", f, s);
                }
                // retire rows whose delete succeeded or found nothing; transient failures remain for the collector
                await repo.RemoveCompletedInflightBlobsAsync(storageDeleteResult, token);
                break;
        }
        RoutingLogging.LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(logger,
            "manager:delete", name, uid, false);
        await Task.WhenAll(
            cache.RemoveByTagAsync(CacheHelpers.ListingTags(uid, isPublic), token: token)
                .AsTask(),
            ContentAccessPermissionFilter.InvalidateAccessCacheAsync(logger, cache,
                ContentAccessFilterConfig,"manager:delete", token),
            _clearCacheEntriesAsync(cache, logger, new InsertResult(name, false), token)
        );
        return Option<Failure>.None;
    }

    // the HtmlApi and JsonApi versions differ only in terms of output rendering and have the same logic in the middle
    // so wrap the unified path in a function
    private static Func<ClaimsPrincipal, AppDbContext, IFusionCache, CancellationToken, int, string?, string[],
            string?, Task<IResult>>
    ExtractUidFromClaimsThenInvokeGetAllAvailableMediaThenTransformResult(
        Func<IEnumerable<Entry>, IResult> renderer)
        => async (ClaimsPrincipal auth, AppDbContext repo, IFusionCache cache, CancellationToken token,
                // suppress CS9099 because ASP.NET's reflection scans the lambda type not the delegate type for binding
                // and optionals
                #pragma warning disable CS9099
                [FromQuery] int limit = 10, [FromQuery] string? beforeOrAt = null, [FromQuery] string[] xtags = null!,
                [FromQuery] string? user = null) =>
                #pragma warning restore CS9099
        {
            xtags ??= [];
            auth.RequireUid();
            var date = beforeOrAt is null
                ? DateTime.UtcNow
                : DateTime.Parse(beforeOrAt, null, DateTimeStyles.RoundtripKind);

            var listing = await DoGetAllAvailableMediaEntriesForUserAsync(auth, limit, date,
                repo, cache, token, xtags, user);
            return listing.Match(renderer, FailureExtensions.AsResult);
        };

    /// <summary>
    /// Lists the media entries owned by the given user.
    /// </summary>
    /// <param name="user">identity of listing accessor</param>
    /// <param name="limit">(pagination) maximum number of posts</param>
    /// <param name="beforeOrAtUtc">(pagination) timestamp to not query more recent than</param>
    /// <param name="repo">request's database context</param>
    /// <param name="cache">shared cache</param>
    /// <param name="token">async cancellation token</param>
    /// <param name="xTags">secondary filtering tags</param>
    /// <param name="userEmail">optional email of the user whose media should be listed</param>
    /// <returns>a List of <see cref="Entry"/></returns>
    public static async Task<Either<Failure, IEnumerable<Entry>>> DoGetAllAvailableMediaEntriesForUserAsync(
        ClaimsPrincipal user, int limit, DateTimeOffset beforeOrAtUtc, AppDbContext repo, IFusionCache cache,
        CancellationToken token, IList<string> xTags = null!, string? userEmail = null)
    {
        var uid = user.RequireUid();
        if (userEmail is not null)
        {
            var targetUid = (await repo.FindUserByEmailAsync(userEmail, token))
                .Match(target => target, _ => Guid.Empty);
            if (targetUid == Guid.Empty)
                return Failure.NotFound;
            if (targetUid != uid)
            {
                // only admin-content may list another user's media
                if (!user.HasAdminContentPermission())
                    return Failure.NotPermitted;
                user = user.WithDifferentUserId(targetUid);
                uid = targetUid;
            }
        }

        xTags ??= [];
        for (var i = 0; i < xTags.Count; i++)
            xTags[i] = xTags[i].ToLower();

        var listing = await cache.GetOrSetAsync(CacheHelpers.ListingKey(uid, beforeOrAtUtc, limit),
            _ => repo.GetAllMediaForOwnerAsync(user, xTags, beforeOrAtUtc, limit, token),
            tags: CacheHelpers.ListingTags(uid, false), token: token);
        return Either<Failure, IEnumerable<Entry>>.Right(listing);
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
        InsertResult insertResult, CancellationToken token)
    {
        var name = insertResult.InsertedName;
        RoutingLogging.LogMediaCacher_ClearForSlug(logger, name);
        await Task.WhenAll(
            cache.RemoveAsync(CacheHelpers.LocationKey(name, 0), token: token).AsTask(),
            // also drop every revision-specific location entry for this slug
            cache.RemoveByTagAsync(CacheHelpers.SlugTag(name), token: token).AsTask(),
            cache.RemoveAsync(CacheHelpers.RevisionsKey(name), token: token).AsTask());
    }

    internal static (string, string) SplitFilenameComponents(string filename)
    {
        var ext = "";
        var dot = filename.LastIndexOf('.');

        if (dot != -1 && filename.Length > dot + 1)
        {
            ext = filename[(dot + 1)..].ToLower();
            filename = filename[..dot];
        }

        filename = Contents.ComputeSlugName(filename);
        if (ext.Length > 0)
            ext = Contents.ComputeSlugName(ext);

        return (filename, ext);
    }

    internal static string SlugifyFilename(string filename)
    {
        var (name, ext) = SplitFilenameComponents(filename);
        return ext.Length > 0 ? name + '.' + ext : name;
    }
}

internal static partial class RoutingLogging
{
    [LoggerMessage(LogLevel.Debug, "content cacher: set slug {name}")]
    internal static partial void LogContentCacher_SetForSlug(ILogger<Routing> logger, string name);

    [LoggerMessage(LogLevel.Debug, "content cacher: clear slug {name}")]
    internal static partial void LogMediaCacher_ClearForSlug(ILogger<Routing> logger, string name);

    [LoggerMessage(LogLevel.Debug, "{context}: slug {name}: invalidate cache: uid={uid} public={isPublic}")]
    internal static partial void LogUpdaterOrManager_SlugNameInvalidateCachesByUidAndPublic(ILogger<Routing> logger,
        string context, string name, Guid uid, bool isPublic);

    [LoggerMessage(LogLevel.Information, "updater: commit slug {name}")]
    internal static partial void LogUpdater_CommitBySlugName(ILogger<Routing> logger, string name);

    [LoggerMessage(LogLevel.Information, "submit new: filename {name} from {uid}")]
    internal static partial void LogSubmitNew_ForNameWithUidAndPublic(ILogger<Routing> logger,
        string name, Guid uid);

    [LoggerMessage(LogLevel.Debug, "{op} failed: {failCode}")]
    internal static partial void LogSubmit_OperationFailed(ILogger<Routing> logger,
        string op, Failure failCode);

    [LoggerMessage(LogLevel.Debug, "{op} failed: {failCode} for uri {uri}")]
    internal static partial void LogSubmit_OperationFailedForUri(ILogger<Routing> logger,
        string op, Failure failCode, string uri);

    [LoggerMessage(LogLevel.Debug, "insert result: {insertStatus}")]
    internal static partial void LogSubmitNew_InsertResultByStatus(ILogger<Routing> logger,
        Either<Failure, InsertResult> insertStatus);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: rename to {newName}")]
    internal static partial void LogSubmitManage_RenameBySlug(ILogger<Routing> logger,
        string name, Guid uid, string newName);

    [LoggerMessage(LogLevel.Debug, "rename result: {renameStatus}")]
    internal static partial void LogSubmitManage_RenameResultByStatus(ILogger<Routing> logger,
        Either<Failure, string> renameStatus);

    [LoggerMessage(LogLevel.Information, "manager: slug {name}: uid={uid}: change permission to {newTags}")]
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
    internal static partial void LogSubmitManage_DeleteResultByStatus(ILogger<Routing> logger,
        Either<Failure, IEnumerable<string>> status);
}

/// <summary>
/// Tag class for logger used for post routing.
/// </summary>
internal abstract class Routing;
