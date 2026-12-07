using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;

using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using MoreLinq;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;

namespace CsSsg.Src.Post;

internal static class RepositoryExtensions
{
    /// <summary>
    /// Filtering flags for listing fetch to facilitate restricting to user and/or public
    /// </summary>
    [Flags]
    internal enum ListingFilter
    {
        /// only fetch user's posts
        UserOnly = 1 << 0,
        /// only fetch public posts
        Tags = 1 << 1,
    }
    internal const string TAG_PUBLIC = "public";
    internal const string TAG_UNLISTED = "unlisted";
    internal const string REDACTED_COMMENT_CONTENTS = "[redacted]";

    internal readonly record struct ConcurrencyToken(int Value)
    {
        // we need the charade of alternate constructor for it to set the field default value as desired
        public ConcurrencyToken()
        : this(1)
        {}

        internal ConcurrencyToken Next()
            => new(Value + 1);
    }

    internal record PostPermissions(Guid AuthorId, IReadOnlyCollection<string> Tags, ConcurrencyToken ConcurrencyToken);

    /// <summary>
    /// The comment fields needed to evaluate per-comment permissions.
    /// </summary>
    /// <param name="AuthorId">comment author id</param>
    /// <param name="IsRedacted">whether the comment has been redacted</param>
    /// <param name="LatestContents">latest raw (markdown) contents</param>
    internal readonly record struct CommentAccessInfo(Guid AuthorId, bool IsRedacted, string LatestContents);

    extension(AppDbContext ctx)
    {

        /// <summary>
        /// Gets permissions (author and tags) for a slug given user id.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>Post's <see cref="PostPermissions"/> if found, otherwise <c>null</c></returns>
        public Task<PostPermissions?> GetPermissionsForContentAsync(string slug, CancellationToken token)
            => ctx.Posts.AsNoTracking()
                .Where(p => p.Slug == slug)
                .Include(p => p.Tags)
                .Select(p => new PostPermissions(
                    p.AuthorId,
                    p.Tags.Select(t => t.Tag).ToList(),
                    new ConcurrencyToken(p.PVer)
                ))
                .SingleOrDefaultAsync(token);

        /// <summary>
        /// Gets revisions for content.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="cToken">permissions concurrency token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns></returns>
        public async Task<Either<Failure, IEnumerable<IRevisionWithAuthor>>> GetRevisionsForContentAsync(
            string slug, ConcurrencyToken cToken, CancellationToken token)
        {
            var meta = await ctx.Posts.AsNoTracking()
                .Where(p => p.Slug == slug)
                .Include(p => p.ContentRevisions)
                .Include(p => p.TagHistories)
                    .ThenInclude(pt => pt.Items)
                .Include(p => p.TagHistories)
                    .ThenInclude(pt => pt.Author)
                .Select(p => new
                {
                    ContentRevisions = p.ContentRevisions
                        .OrderByDescending(r => r.RevisionNumber)
                        .Select(r => new Revision
                        {
                            Number = r.RevisionNumber,
                            Title = r.DisplayTitle,
                            ContentLength = r.Contents.Length,
                            AuthorHandle = r.Author != null ? r.Author.Email : null!,
                            Created = r.CreatedAt
                        } as IRevisionWithAuthor),
                    TagRevisions = p.TagHistories
                        .OrderByDescending(r => r.RevisionNumber)
                        .Select(h => new TagRevision
                        {
                            Number = h.RevisionNumber,
                            Deleted = h.Items
                                .Where(hi => hi.Type == TagHistoryItemType.Del)
                                .Select(hi => hi.Tag)
                                .ToList(),
                            Added = h.Items
                                .Where(hi => hi.Type == TagHistoryItemType.Add)
                                .Select(hi => hi.Tag)
                                .ToList(),
                            AuthorHandle = h.Author != null ? h.Author.Email : null!,
                            Created = h.CreatedAt
                        } as IRevisionWithAuthor),
                    p.PVer
                })
                .SingleOrDefaultAsync(token);
            if (meta == null)
                return Failure.NotFound;
            if (meta.PVer != cToken.Value)
                return Failure.Conflict;
            var revisions = meta.ContentRevisions.SortedMerge(OrderByDirection.Descending,
                RevisionExtensions.Comparer, meta.TagRevisions).Cast<IRevisionWithAuthor>();
            // we don't have this verbose nonsense if we eagerize it to list instead of returning enumerable
            return Either<Failure, IEnumerable<IRevisionWithAuthor>>.Right(revisions);
        }

        /// <summary>
        /// Lists the content entries available for the given user.
        /// </summary>
        /// <param name="user">user identity of listing accessor (null for anonymous)</param>
        /// <param name="flags">fetch filter (see <see cref="ListingFilter"/>)</param>
        /// <param name="filterTags">secondary filtering tags</param>
        /// <param name="beforeOrAt">(pagination) timestamp to not query more recent than</param>
        /// <param name="limit">(pagination) maximum number of posts</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a List of <see cref="Entry"/> </returns>
        public async Task<List<Entry>> GetAvailableContentAsync(ClaimsPrincipal? user, ListingFilter flags,
            ICollection<string> filterTags, DateTimeOffset beforeOrAt, int limit, CancellationToken token)
        {
            if (!user.TryGetUidAndSave(out var userId))
            {
                user = AuthenticationExtensions.NullUser;
                userId = Guid.Empty;
            }
            if (userId == Guid.Empty)
                flags |= ListingFilter.Tags;
            var userOnly = (flags & ListingFilter.UserOnly) == ListingFilter.UserOnly;
            var tagsOnly = (flags & ListingFilter.Tags) == ListingFilter.Tags;
            // no anonymous posts so this will be an empty list
            if (userId == Guid.Empty && userOnly)
                return [];

            IReadOnlyList<IRevisionWithAuthor> emptyRevisions = [];

            var searchGroups = user.GetRoles(RoleNamespace.Search).ToList();
            var writeGroups = user.GetRoles(RoleNamespace.Edit).ToList();

            var tagsTable = ctx.PostTags.AsNoTracking();
            var postsTable = ctx.Posts.AsNoTracking();

            IQueryable<Db.Post> postsQuery;

            if (tagsOnly || filterTags.Count == 0)
            {
                var findPostsByTagQuery = tagsTable
                    .Where(t => searchGroups.Contains(t.Tag))
                    .Select(t => t.PostId);

                if (filterTags.Count > 0)
                    findPostsByTagQuery = findPostsByTagQuery
                        .Intersect(tagsTable
                            .Where(t => filterTags.Contains(t.Tag))
                            .Select(t => t.PostId));

                if (userOnly)
                    postsQuery = postsTable
                        .Where(p =>
                            p.AuthorId == userId
                            && (!tagsOnly || findPostsByTagQuery.Contains(p.Id))
                        );
                else if (filterTags.Count == 0)
                    postsQuery = postsTable
                        .Where(p =>
                            p.AuthorId == userId
                            || findPostsByTagQuery.Contains(p.Id)
                        );
                else
                    postsQuery = postsTable
                        .Where(p => findPostsByTagQuery.Contains(p.Id));
            }
            else // case (!tags && filter) means the filter intersects the "traditional" query
            {
                var findPostsByUserTagQuery = tagsTable
                    .Where(t => searchGroups.Contains(t.Tag))
                    .Select(t => t.PostId);
                var findPostsByFilterTagQuery = tagsTable
                    .Where(t => filterTags.Contains(t.Tag))
                    .Select(t => t.PostId);
                postsQuery = postsTable
                    .Where(p =>
                        (p.AuthorId == userId || findPostsByUserTagQuery.Contains(p.Id))
                        && findPostsByFilterTagQuery.Contains(p.Id)
                    );
            }

            postsQuery = postsQuery
                .Include(p => p.Author)
                .Include(p => p.Tags)
                .Include(p => p.LatestContentRevision)
                .Include(p => p.ContentRevisions)
                .Include(p => p.Comments)
                .Where(p => p.UpdatedAt < beforeOrAt)
                .OrderByDescending(e => e.UpdatedAt)
                .Take(limit);

            var query = postsQuery
                .Select(p => new Entry
                {
                        Slug = p.Slug,
                        LatestTitle = p.LatestContentRevision != null ? p.LatestContentRevision.DisplayTitle : null!,
                        AuthorHandle = p.Author.Email,
                        AccessLevel = p.AuthorId == userId
                            ? AccessLevel.FullControl
                            : writeGroups.Intersect(p.Tags.Select(t => t.Tag)).Any()
                                ? AccessLevel.Write
                                : AccessLevel.Read,
                        Tags = p.Tags.Select(t => t.Tag).ToList(),
                        RevisionCount = p.NumberOfRevisions,
                        Revisions = emptyRevisions,
                        LastModified = p.UpdatedAt,
                        CommentCount = p.Comments.Count,
                });
            var result = await query.ToListAsync(token);
            foreach (var entry in result)
            {
                if (entry.LatestTitle == null)
                    throw new InvalidOperationException($"for slug {entry.Slug} we have a null LatestRevision");
            }
            return result;
        }

        /// <summary>
        /// Queries modify timestamp for slug.
        /// </summary>
        /// <param name="slug">slug name</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>an Optional of <see cref="DateTimeOffset"/> or <c>None</c></returns>
        public async Task<Option<DateTimeOffset>> GetModifyTimeAsync(string slug, CancellationToken token)
        {
            var row = await ctx.Posts.AsNoTracking()
                .Where(p => p.Slug == slug)
                .Select(p => p.UpdatedAt)
                .SingleOrDefaultAsync(token);
            return row != default ? (DateTimeOffset)row.ToUniversalTime() : Option<DateTimeOffset>.None;
        }

        /// <summary>
        /// Fetches the content. Will fail if post is missing.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="revision">optional revision number</param>
        /// <returns>the result of fetching, <see cref="Either"/> <see cref="Failure"/> or <see cref="PostContents"/></returns>
        public async Task<Either<Failure, PostContents>> GetContentAsync(string slug, ConcurrencyToken cToken,
            CancellationToken token, int revision = 0)
        {
            if (revision < 0)
                return Failure.NotFound;
            var query = ctx.Posts.AsNoTracking()
                .Where(p => p.Slug == slug)
                .Include(p => p.ContentRevisions);

            var row = await query.Select(p =>
                new
                {
                    Revision = p.ContentRevisions
                        // projection unfilters the include so have to filter here
                        .Where(r =>
                            revision > 0
                                ? r.RevisionNumber == revision
                                : r.Id == p.LatestContentRevisionId)
                        .Select(r => new
                        {
                            Title = r.DisplayTitle,
                            r.RevisionNumber,
                            Contents = r.Contents,
                            ModifyTime = r.UpdatedAt,
                        }).FirstOrDefault(),
                    CToken = p.PVer,
                    Comments = p.Comments.Select(c => new
                    {
                        c.Id,
                        c.PostId,
                        c.InReplyToId,
                        c.AuthorId,
                        AuthorHandle = c.Author.Email,
                        LatestContents = c.LatestContentRevision != null
                            ? c.LatestContentRevision.Contents
                            : null,
                        c.UpdatedAt,
                        RevisionCount = c.NumberOfRevisions,
                        c.IsRedacted,
                    }).ToList()
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (row.CToken != cToken.Value)
                return Failure.Conflict;

            var data = row.Revision;
            if (data == null)
            {
                if (revision > 0)
                    return Failure.NotFound;
                throw new InvalidOperationException($"for slug {slug} we have a null LatestRevision");
            }

            var comments = row.Comments.Select(c =>
                new Comment(
                    Id: c.Id,
                    PostId: c.PostId,
                    InReplyToId: c.InReplyToId,
                    AuthorId: c.AuthorId,
                    AuthorHandle: c.AuthorHandle,
                    LatestContents: c.LatestContents
                                     ?? throw RepositoryExtensionsHelpers.UnexpectedNullCommentLatestRevision(c.Id),
                    LastModified: c.UpdatedAt,
                    RevisionCount: c.RevisionCount,
                    Revisions: []
                )
                {
                    IsRedacted = c.IsRedacted
                }).ToList();

            return new PostContents(data.Title, data.Contents, comments.ToCommentTree(), data.ModifyTime);
        }

        /// <summary>
        /// Gets the fields needed to evaluate per-comment permissions. The comment must belong to the post
        /// identified by <paramref name="name"/>.
        /// </summary>
        /// <param name="name">slug name of the post</param>
        /// <param name="commentId">comment id</param>
        /// <param name="cToken">permissions concurrency token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the comment's access info, or the <see cref="Failure"/> that prevented the fetch</returns>
        public async Task<Either<Failure, CommentAccessInfo>> GetCommentAccessInfoAsync(string name, Guid commentId,
            ConcurrencyToken cToken, CancellationToken token)
        {
            var row = await ctx.PostComments.AsNoTracking()
                .Where(c => c.Id == commentId && c.Post.Slug == name)
                .Select(c => new
                {
                    PostPVer = c.Post.PVer,
                    c.AuthorId,
                    c.IsRedacted,
                    LatestContents = c.LatestContentRevision != null
                        ? c.LatestContentRevision.Contents
                        : null,
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (row.PostPVer != cToken.Value)
                return Failure.Conflict;
            return new CommentAccessInfo(row.AuthorId, row.IsRedacted,
                row.LatestContents
                ?? throw RepositoryExtensionsHelpers.UnexpectedNullCommentLatestRevision(commentId));
        }

        /// <summary>
        /// Checks whether the given request may read a comment's history. History is readable through post read
        /// access unless the comment is redacted; in that case only a comment editor or the post
        /// write/full-control override may read it.
        /// </summary>
        /// <param name="name">slug name of the post</param>
        /// <param name="id">comment id</param>
        /// <param name="accessContext">request's comment access context</param>
        /// <param name="cToken">permissions concurrency token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns><see cref="Option{T}.None"/> if readable, otherwise the failure to return</returns>
        public async Task<Option<Failure>> CheckCommentHistoryAccessAsync(string name, Guid id,
            CommentsAccessContext accessContext, ConcurrencyToken cToken, CancellationToken token)
        {
            var row = await ctx.PostComments.AsNoTracking()
                .Where(c => c.Id == id && c.Post.Slug == name)
                .Select(c => new
                {
                    PostPVer = c.Post.PVer,
                    c.AuthorId,
                    c.IsRedacted,
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (row.PostPVer != cToken.Value)
                return Failure.Conflict;
            if (row.IsRedacted && !accessContext.CanReadHistory(row.AuthorId, true))
                return Failure.NotPermitted;
            return Option<Failure>.None;
        }

        /// <summary>
        ///     Fetches the comment history.
        /// </summary>
        /// <param name="id">comment id</param>
        /// <param name="cToken">permissions concurrency token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the comment's history, ordered newest first,
        ///     <see cref="Either"/> <see cref="Failure"/> or <see cref="IEnumerable{T}"/> of <see cref="CommentRevision"/>
        /// </returns>
        public async Task<Either<Failure, IEnumerable<CommentRevision>>> GetHistoryForCommentAsync(Guid id,
            ConcurrencyToken cToken, CancellationToken token)
        {
            var postPVer = await RepositoryExtensionsHelpers.GetPostPVerForCommentAsync(ctx, id, token);
            if (postPVer is null)
                return Failure.NotFound;
            if (postPVer != cToken.Value)
                return Failure.Conflict;

            var revisions = await ctx.PostCommentRevisions.AsNoTracking()
                .Where(pcr => pcr.CommentId == id)
                .OrderByDescending(pcr => pcr.RevisionNumber)
                .Select(pcr => new CommentRevision
                {
                    Id = pcr.Id,
                    Number = pcr.RevisionNumber,
                    Created = pcr.CreatedAt,
                    Contents = pcr.Contents,
                })
                .ToListAsync(token);
            if (revisions.Count == 0)
                return Failure.NotFound;

            return Either<Failure, IEnumerable<CommentRevision>>.Right(revisions);
        }

        /// <summary>
        /// Creates a new blog post in the database. On slug name conflict, a second attempt is made by appending
        /// a UUID to the slug name and retrying. Constraint failure errors are propagated in the return value.
        /// </summary>
        /// <param name="userId">user id of author</param>
        /// <param name="contents">post contents</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the result of inserting, <see cref="Either"/> <see cref="Failure"/> or inserted slug name</returns>
        /// <exception cref="InvalidOperationException">if an internal error occurs during duplicate handling</exception>
        public async Task<Either<Failure, InsertResult>> CreateContentAsync(Guid userId, Contents contents,
            CancellationToken token)
        {
            var toInsert = contents.ToDbRow(userId);
            var validity = toInsert.CheckValidity();
            if (validity is not null)
                return validity.Value;

            var didResolveDuplicate = false;

            var insertResult = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                didResolveDuplicate = await DoCreateSlugInsideTransactionAsync(ctx.Posts, userId, toInsert,
                    ctx.TryToInsertContentAsync, RepositoryExtensionsHelpers.AddV7UuidToSlugForConflictResolution,
                    token);
            }, token);

            return insertResult.ToEither(new InsertResult(toInsert.Slug, didResolveDuplicate)).Swap();
        }

        public async Task<Either<Failure, Guid>> CreateCommentAsync(Guid userId, CommentRequest commentRequest,
            ConcurrencyToken cToken, CancellationToken token)
        {
            var toInsert = commentRequest.ToDbRow(userId);
            var insertResult = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                var postRow = await ctx.Posts
                    .Where(p => p.Id == commentRequest.PostId)
                    .ForUpdate()
                    .SingleOrDefaultAsync(token);
                if (postRow is null)
                    throw new FailureException(Failure.NotFound);
                if (postRow.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                // a reply must target a comment on the same post
                if (commentRequest.InReplyToId is { } parentCommentId)
                {
                    var parentPostId = await ctx.PostComments.AsNoTracking()
                        .Where(c => c.Id == parentCommentId)
                        .Select(c => (Guid?)c.PostId)
                        .SingleOrDefaultAsync(token);
                    if (parentPostId != commentRequest.PostId)
                        throw new FailureException(Failure.NotFound);
                }

                ctx.PostComments.Add(toInsert);
                if ((await ctx.TryToCommitChangesAsync(token)).ToNullable() is { } createFailure)
                    throw new FailureException(createFailure);

                // second phase: point the comment at its initial revision now that the id exists
                toInsert.LatestContentRevision = toInsert.ContentRevisions.Last();
                if ((await ctx.TryToCommitChangesAsync(token)).ToNullable() is { } linkFailure)
                    throw new FailureException(linkFailure);
            }, token);
            if (insertResult.Case is Failure f)
                return f;
            return toInsert.Id;
        }

        /// <summary>
        /// Creates a comment on the post identified by slug.
        /// </summary>
        /// <param name="name">slug name of the post</param>
        /// <param name="userId">comment author id</param>
        /// <param name="inReplyToId">parent comment id, or <c>null</c> for a root comment</param>
        /// <param name="contents">comment markdown</param>
        /// <param name="cToken">permissions concurrency token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the inserted comment id, or the <see cref="Failure"/> that prevented the insert</returns>
        public async Task<Either<Failure, Guid>> CreateCommentAsync(string name, Guid userId, Guid? inReplyToId,
            string contents, ConcurrencyToken cToken, CancellationToken token)
        {
            var postId = await ctx.Posts.AsNoTracking()
                .Where(p => p.Slug == name)
                .Select(p => (Guid?)p.Id)
                .SingleOrDefaultAsync(token);
            if (postId is null)
                return Failure.NotFound;
            return await ctx.CreateCommentAsync(userId,
                new CommentRequest(postId.Value, inReplyToId, userId, contents), cToken, token);
        }

        /// <summary>
        ///     Updates the contents of a comment, creating a new revision.
        ///     Will fail if the comment is not found on the post identified by slug.
        /// </summary>
        /// <param name="name">slug name of the post</param>
        /// <param name="request">comment edit request (comment id and new contents)</param>
        /// <param name="cToken">permissions concurrency token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> UpdateCommentAsync(string name, CommentEditRequest request,
            ConcurrencyToken cToken, CancellationToken token)
            => ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                var postRow = await ctx.Posts
                    .Where(p => p.Slug == name && p.Comments.Any(c => c.Id == request.CommentId))
                    .ForUpdate()
                    .SingleOrDefaultAsync(token);
                if (postRow is null)
                    throw new FailureException(Failure.NotFound);
                if (postRow.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                var commentRow = await ctx.PostComments
                    .Where(c => c.Id == request.CommentId)
                    .ForUpdate()
                    .SingleOrDefaultAsync(token);
                if (commentRow is null)
                    throw new FailureException(Failure.NotFound);

                var revRow = new PostCommentRevision
                {
                    Contents = request.Contents,
                    RevisionNumber = commentRow.NumberOfRevisions + 1
                };

                commentRow.ContentRevisions.Add(revRow);
                await ctx.SaveChangesAsync(token);

                commentRow.NumberOfRevisions += 1;
                commentRow.LatestContentRevision = revRow;
                // redaction is one-way: a later edit (including by a post editor) does not clear the flag
                commentRow.IsRedacted |= request.IsRedaction
                                        || request.Contents == REDACTED_COMMENT_CONTENTS;
                await ctx.SaveChangesAsync(token);
            }, token);

        /// <summary>
        ///     Deletes a comment and all comments that reply to it.
        ///     Will fail if the comment is not found on the post identified by slug or the post's permissions changed.
        /// </summary>
        /// <param name="name">slug name of the post</param>
        /// <param name="commentId">comment id</param>
        /// <param name="cToken">permissions concurrency token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> DeleteCommentAsync(string name, Guid commentId, ConcurrencyToken cToken,
            CancellationToken token)
            => ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                var postRow = await ctx.Posts.AsNoTracking()
                    .Where(p => p.Slug == name && p.Comments.Any(c => c.Id == commentId))
                    .ForUpdate()
                    .Select(p => new { p.PVer })
                    .SingleOrDefaultAsync(token);
                if (postRow is null)
                    throw new FailureException(Failure.NotFound);
                if (postRow.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                // use a database-level delete so the reply chain and revisions cascade without EF tracking
                await ctx.Database.ExecuteSqlAsync($"DELETE FROM post_comments WHERE id={commentId}", token);
            }, token);

        /// <summary>
        /// Tries to insert a Post (with cancellation) and roll back the entity tracking on failure if desired.
        /// </summary>
        /// <param name="post">the post to insert</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="rollbackOnFailure">if true, simulate a rollback on failure by discarding the attempt</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        private async Task<Option<Failure>> TryToInsertContentAsync(Src.Db.Post post, CancellationToken token,
            bool rollbackOnFailure = false)
        {
            if (post.ContentRevisions.Count != 1)
                throw new InvalidOperationException("an initial revision must be supplied");
            // NOTE: we need two save phases because creation has two phases:
            //       1. insert post and revision (which would be an insert returning inside insert to grab post id)
            //       2. update post's last revision key
            var rowMeta = await ctx.Posts.AddAsync(post, token);
            var result = await ctx.TryToCommitChangesAsync(token);
            if (result.Case != null)
            {
                // if desired, roll back on failure so that the next call to DbContext.SaveChangesAsync doesn't try
                // to insert the failing value again
                if (rollbackOnFailure)
                    rowMeta.State = EntityState.Detached;
                return result;
            }

            // we need a second query to establish the latest revision id without dropping from EF to SQL
            post.LatestContentRevision = post.ContentRevisions.Last();
            await ctx.TryToCommitChangesAsync(token);
            return result;
        }

        /// <summary>
        ///     Updates the display title and/or contents of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="contents">post contents</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> UpdateContentAsync(Guid userId, string slug, Contents contents,
            ConcurrencyToken cToken, CancellationToken token)
            => ctx.ExecuteFailableTransactionAsync(async _ =>
            {

                var postRow = await ctx.Posts.Where(p => p.Slug == slug)
                    .ForUpdate()
                    .SingleOrDefaultAsync(token);
                if (postRow is null)
                    throw new FailureException(Failure.NotFound);
                if (postRow.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                var revRow = new PostRevision
                {
                    DisplayTitle = contents.Title,
                    Contents = contents.Body,
                    AuthorId = userId,
                    RevisionNumber = postRow.NumberOfRevisions + 1
                };

                postRow.ContentRevisions.Add(revRow);
                await ctx.SaveChangesAsync(token);

                postRow.NumberOfRevisions += 1;
                postRow.LatestContentRevision = revRow;
                await ctx.SaveChangesAsync(token);
            }, token);

        /// <summary>
        ///     Renames the slug for a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of post renamer</param>
        /// <param name="oldSlug">old slug name</param>
        /// <param name="newSlug">new slug name</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of updating with duplicate slug resolution,
        ///     <see cref="Either"/> <see cref="Failure"/> or new slug name
        /// </returns>
        public Task<Either<Failure, string>> UpdateSlugAsync(Guid userId, string oldSlug, string newSlug,
            ConcurrencyToken cToken, CancellationToken token)
            =>  ctx.DoUpdateSlugAsync(ctx.Posts, userId, oldSlug, newSlug,
                    RepositoryExtensionsHelpers.AddV7UuidToSlugForConflictResolution, cToken, token);

        internal async Task<Either<Failure, string>> DoUpdateSlugAsync<TTable>(
            DbSet<TTable> table, Guid userId, string oldSlug, string newSlug, Action<TTable> conflictRenamer,
            ConcurrencyToken cToken, CancellationToken token)
            where TTable : class, IHasAuthorAndSlug, IHasPermissionsVersion
        {
            var row = await table.SingleOrDefaultAsync(p => p.Slug == oldSlug, token);
            if (row == null)
                return Failure.NotFound;
            if (row.PVer != cToken.Value)
                return Failure.Conflict;
            row.Slug = newSlug;
            var updateResult = await ctx.TryToCommitChangesAsync(token);
            // same retry-with-uuid logic as with CreateContentAsync, but for update
            if (updateResult.ToNullable() != Failure.Conflict)
                return updateResult.ToEither(newSlug).Swap();
            conflictRenamer(row);
            updateResult = await ctx.TryToCommitChangesAsync(token);
            return updateResult.ToEither(row.Slug).Swap();
        }

        /// <summary>
        ///     Modifies the tags of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="tags">the new <see cref="IManageCommand.PostTags"/> to set</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> UpdatePermissionsAsync(Guid userId, string slug,
            IManageCommand.PostTags tags, ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateTagsAsync<Db.Post, PostTag, PostTagHistory, PostTagHistoryItem, PostRevision>(
                ctx.Posts, userId, slug, tags, cToken, token);

        // TODO: differential tagging as parameter
        internal async Task<Option<Failure>> DoUpdateTagsAsync<TTable, TTag, TTagHistory, TTagHistoryItem, TRevision>(
            DbSet<TTable> table, Guid userId, string slug, IManageCommand.PostTags newTagsP,
            ConcurrencyToken cToken, CancellationToken token)
            where TTable : class, IHasAuthorAndSlug, IHasTag<TTag>, IHasTagHistory<TTagHistory, TTagHistoryItem>,
                IHasRevisionWithAuthor<TRevision>
            where TTag : ITag, new()
            where TTagHistory : ITagHistory<TTagHistoryItem>, new()
            where TTagHistoryItem : ITagHistoryItem, new()
            where TRevision : Db.IRevisionWithAuthor
        {
            IEnumerable<string> groups = newTagsP.LowerToStringList();

            var row = await table
                .Include(post => post.Tags
                    // TODO: uncomment subsequent line when differential tagging is implemented
                    // .Where(prg => groups.Contains(prg.Tag))
                )
                .SingleOrDefaultAsync(p => p.Slug == slug, token);
            if (row == null)
                return Failure.NotFound;
            if (row.PVer !=  cToken.Value)
                return Failure.Conflict;

            // copy to list to clean up logic (we must still call Remove on the navigation object)
            var tags = row.Tags.ToList();

            var toDelete = tags.ExceptBy(groups, t => t.Tag).ToList();
            var toAdd = groups.Except(tags.Select(t => t.Tag)).ToList();

            if (toDelete.Count == 0 && toAdd.Count == 0)
                return Option<Failure>.None;

            foreach (var tag in toAdd)
                row.Tags.Add(new TTag
                {
                    Tag = tag
                });
            foreach (var tag in toDelete)
                row.Tags.Remove(tag);

            row.PVer = cToken.Value + 1;

            row.TagHistories.Add(new TTagHistory
            {
                Items =
                    toAdd.Select(t => new TTagHistoryItem
                        { Tag = t, Type = TagHistoryItemType.Add })
                    .Concat(
                        toDelete.Select(dt => new TTagHistoryItem
                            { Tag = dt.Tag, Type = TagHistoryItemType.Del })
                    ).ToList(),
                AuthorId = userId,
                RevisionNumber = row.NumberOfRevisions + 1
            });

            row.NumberOfRevisions += 1;

            // metadata update increases revision counter so mark last-updated-by
            row.LatestRevisionAuthorId = userId;

            var updateResult = await ctx.TryToCommitChangesAsync(token);
            return updateResult;
        }

        /// <summary>
        ///     Modifies the author of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        ///     New author is returned on success.
        /// </summary>
        /// <param name="userId">user id of author updater</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="newUserEmail">email of new author</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of changing author,
        ///     <see cref="Either"/> <see cref="Failure"/> or new author's <see cref="Guid"/>
        /// </returns>
        public Task<Either<Failure, Guid>> UpdateAuthorAsync(Guid userId, string slug,
            string newUserEmail, ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateAuthorAsync(ctx.Posts, userId, slug, newUserEmail, cToken, token);

        internal async Task<Either<Failure, Guid>> DoUpdateAuthorAsync<TTable>(
            DbSet<TTable> table, Guid userId, string slug, string newUserEmail, ConcurrencyToken cToken,
            CancellationToken token)
            where TTable : class, IHasAuthorAndSlug, IHasPermissionsVersion
        {
            var row = await table.SingleOrDefaultAsync(p => p.Slug == slug, token);
            if (row == null)
                return Failure.NotFound;
            if (row.PVer !=  cToken.Value)
                return Failure.Conflict;

            var newUserId = Guid.Empty;
            var findUserResult = await ctx.FindUserByEmailAsync(newUserEmail, token);
            var failCode = default(Failure);
            findUserResult.Match(
                id => newUserId = id,
                f => failCode = f
            );
            if (newUserId == Guid.Empty)
                return failCode;

            row.AuthorId = newUserId;
            // change of author changes the permissions state so update the permissions version counter here too
            row.PVer = cToken.Value + 1;
            var updateResult = await ctx.TryToCommitChangesAsync(token);
            return updateResult.ToEither(newUserId).Swap();
        }

        /// <summary>
        ///     Deletes a post by slug.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> DeleteContentAsync(Guid userId, string slug, ConcurrencyToken cToken,
            CancellationToken token)
        => ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                // fetch the row and optimistic concurrency tokens only; we will use raw sql for the delete because
                // EF's change tracker doesn't like the weak circular reference and this will avoid an unnecessary
                // UPDATE whose only role is to set a FK ID to NULL to kill a dependency
                var row = await ctx.Posts
                    .AsNoTracking()
                    .Where(p => p.Slug == slug)
                    .ForUpdate()
                    .Select(p => new { p.Id, p.PVer })
                    .SingleOrDefaultAsync(token);

                if (row is null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                await ctx.Database.ExecuteSqlAsync($"DELETE FROM posts WHERE id={row.Id}", token);
            }, token);
    }

    internal static async Task<bool> DoCreateSlugInsideTransactionAsync<TTable>(
        DbSet<TTable> table, Guid authorId, TTable toInsert,
        Func<TTable, CancellationToken, bool, Task<Option<Failure>>> attemptInsert, Action<TTable> conflictRenamer,
        CancellationToken token)
        where TTable : class, IHasAuthorAndSlug
    {
        var insertResult = await attemptInsert(toInsert, token, /* rollBackOnFailure */ true);
        var retryWithUuid = insertResult.Match(
            failCode =>
                failCode switch
                {
                    Failure.Conflict => true,
                    _ => false
                },
            () => false
        );

        if (!retryWithUuid)
        {
            insertResult.IfSome(f => throw new FailureException(f));
            return false;
        }

        conflictRenamer(toInsert);
        insertResult = await attemptInsert(toInsert, token, /* rollBackOnFailure */ false);
        insertResult.IfSome(failCode =>
            {
                var exceptionMessage = failCode switch
                {
                    Failure.Conflict =>
                        "We have a UNIQUE conflict after appending a V7 UUID. This should not happen.",
                    Failure.TooLong =>
                        "We have a string length conflict after appending a UUID. This should not happen.",
                    _ => null
                };
                if (exceptionMessage != null)
                    throw new InvalidOperationException(exceptionMessage);
            }
        );
        return true;
    }

    internal record struct InsertResult(string InsertedName, bool DidDuplicateResolution);
}

internal static class RepositoryExtensionsSharedHelpers
{
    internal static IManageCommand.PostTags StringListToTags(IReadOnlyCollection<string> tags)
    {
        var visibility = IManageCommand.PostVisibility.Tags;
        if (tags.Contains(RepositoryExtensions.TAG_UNLISTED))
            visibility = IManageCommand.PostVisibility.Unlisted;
        if (tags.Contains(RepositoryExtensions.TAG_PUBLIC))
            visibility = IManageCommand.PostVisibility.Public;
        var otherTags = tags.Except([RepositoryExtensions.TAG_PUBLIC, RepositoryExtensions.TAG_UNLISTED]);
        return new IManageCommand.PostTags(visibility, otherTags);
    }

    extension(IManageCommand.PostTags pTags)
    {
        internal List<string> LowerToStringList()
        {
            var l = new List<string>();
            switch (pTags.Visibility)
            {
                case IManageCommand.PostVisibility.Public:
                    l.Add("public");
                    break;
                case IManageCommand.PostVisibility.Unlisted:
                    l.Add("unlisted");
                    break;
            }
            l.AddRange(pTags.Tags.Select(s => s.ToLower()));
            return l;
        }
    }
}

[SuppressMessage("ReSharper", "InconsistentNaming")]
file static class RepositoryExtensionsHelpers
{
    extension(Contents contents)
    {
        internal Src.Db.Post ToDbRow(Guid authorId)
            => new()
            {
                Slug = contents.ComputeSlugName(),
                AuthorId = authorId,
                ContentRevisions = [
                    new PostRevision
                    {
                        DisplayTitle = contents.Title,
                        Contents = contents.Body,
                        AuthorId = authorId
                    }
                ]
            };
    }

    extension(CommentRequest commentRequest)
    {
        internal PostComment ToDbRow(Guid authorId)
            => new()
            {
                AuthorId = authorId,
                PostId = commentRequest.PostId,
                InReplyToId = commentRequest.InReplyToId,
                ContentRevisions =
                [
                    new PostCommentRevision
                    {
                        Contents = commentRequest.Contents,
                    }
                ]
            };
    }


    extension(Src.Db.Post post)
    {
        internal Failure? CheckValidity()
        {
            if (string.IsNullOrEmpty(post.Slug))
                return Failure.Conflict;
            if (post.ContentRevisions.LastOrDefault()?.DisplayTitle.Length > POST_DISPLAYTITLE_MAXLEN)
                return Failure.TooLong;
            if (post.Slug.Length > POST_SLUG_MAXLEN)
                throw new InvalidOperationException(
                    "Slug name is computed from DisplayTitle and it ended up being too long.");
            return null;
        }
    }

    internal static void AddV7UuidToSlugForConflictResolution(Db.Post post)
    {
        var uuid = Guid.CreateVersion7();
        var uuidStr = $".{uuid:N}"; // hex digits, no punctuation
        // trim slug enough to prevent DB insert string length error
        // NOTE: this is a short string; no point in complexity of spans to remove just one alloc
        post.Slug = post.Slug[..Math.Min(POST_SLUG_MAXLEN - uuidStr.Length, post.Slug.Length)] + uuidStr;
    }

    private const int POST_SLUG_MAXLEN = 250;
    private const int POST_DISPLAYTITLE_MAXLEN = 250;

    internal static InvalidOperationException UnexpectedNullCommentLatestRevision(Guid id)
        => new($"unexpected: comment {id} has unexpected null latest revision");

    /// <summary>
    /// Gets the permissions version of the post that owns a comment.
    /// </summary>
    /// <returns>the post's <c>PVer</c>, or <c>null</c> if the comment does not exist</returns>
    internal static Task<int?> GetPostPVerForCommentAsync(AppDbContext ctx, Guid commentId, CancellationToken token)
        => ctx.PostComments.AsNoTracking()
            .Where(c => c.Id == commentId)
            .Select(c => (int?)c.Post.PVer)
            .SingleOrDefaultAsync(token);

    extension(IEnumerable<Comment> comments)
    {
        /// <summary>
        /// Builds a comment tree from a flat sequence, using <see cref="Comment.InReplyToId"/> as the parent link.
        /// Comments whose parent is missing are treated as roots.
        /// </summary>
        internal CommentTree ToCommentTree()
        {
            var commentList = comments.ToList();
            var byId = commentList.ToDictionary(c => c.Id);
            var byParent = commentList
                .Where(c => c.InReplyToId is not null)
                .ToLookup(c => c.InReplyToId!.Value);

            var roots = commentList
                .Where(c => c.InReplyToId is not { } parentId || !byId.ContainsKey(parentId))
                .Select(c => AttachReplies(c, byParent, []))
                .ToList();

            return new CommentTree(roots);

            static Comment AttachReplies(Comment comment, ILookup<Guid, Comment> byParent,
                System.Collections.Generic.HashSet<Guid> path)
            {
                // guard against malformed (cyclic) data
                if (!path.Add(comment.Id))
                    return comment with { Replies = [] };

                var replies = byParent[comment.Id]
                    .Select(reply => AttachReplies(reply, byParent, path))
                    .ToList();
                path.Remove(comment.Id);

                return comment with { Replies = replies };
            }
        }
    }
}
