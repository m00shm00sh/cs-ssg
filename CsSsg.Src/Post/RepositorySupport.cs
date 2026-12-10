using System.Diagnostics.CodeAnalysis;

using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.Post.SharedContent;

namespace CsSsg.Src.Post;

/// <summary>
/// Supporting types and helpers for the post repository extensions.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class RepositorySupport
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

    internal record PostPermissions(Guid AuthorId, IReadOnlyCollection<string> Tags, ConcurrencyToken ConcurrencyToken);

    /// <summary>
    /// The comment fields needed to evaluate per-comment permissions.
    /// </summary>
    /// <param name="AuthorId">comment author id</param>
    /// <param name="IsRedacted">whether the comment has been redacted</param>
    /// <param name="LatestContents">latest raw (markdown) contents</param>
    internal readonly record struct CommentAccessInfo(Guid AuthorId, bool IsRedacted, string LatestContents);

    internal static IManageCommand.PostTags StringListToTags(IReadOnlyCollection<string> tags)
    {
        var visibility = IManageCommand.PostVisibility.Tags;
        if (tags.Contains(RepositoryConstants.TAG_UNLISTED))
            visibility = IManageCommand.PostVisibility.Unlisted;
        if (tags.Contains(RepositoryConstants.TAG_PUBLIC))
            visibility = IManageCommand.PostVisibility.Public;
        var otherTags = tags.Except([RepositoryConstants.TAG_PUBLIC, RepositoryConstants.TAG_UNLISTED]);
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

    extension(Src.Db.Post post)
    {
        internal Failure? CheckValidity()
        {
            if (string.IsNullOrEmpty(post.Slug))
                return Failure.Conflict;
            if (post.ContentRevisions.LastOrDefault()?.DisplayTitle.Length
                > RepositoryConstants.POST_DISPLAYTITLE_MAXLEN)
                return Failure.TooLong;
            if (post.Slug.Length > RepositoryConstants.POST_SLUG_MAXLEN)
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
        post.Slug = post.Slug[..Math.Min(RepositoryConstants.POST_SLUG_MAXLEN - uuidStr.Length, post.Slug.Length)]
                    + uuidStr;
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
