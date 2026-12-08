using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.Post.SharedContent;

namespace CsSsg.Src.Post;

internal static partial class RepositoryExtensions
{
    internal const string REDACTED_COMMENT_CONTENTS = "[redacted]";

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
                ?? throw CommentRepositoryHelpers.UnexpectedNullCommentLatestRevision(commentId));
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
            var postPVer = await CommentRepositoryHelpers.GetPostPVerForCommentAsync(ctx, id, token);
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
    }
}

internal static class CommentRepositoryHelpers
{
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
