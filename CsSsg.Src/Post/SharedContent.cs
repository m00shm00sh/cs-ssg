using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;

namespace CsSsg.Src.Post;

/// <summary>
/// Generic content operations and value types shared by posts and media.
/// </summary>
internal static class SharedContent
{
    internal readonly record struct ConcurrencyToken(int Value)
    {
        // we need the charade of alternate constructor for it to set the field default value as desired
        public ConcurrencyToken()
        : this(1)
        {}

        internal ConcurrencyToken Next()
            => new(Value + 1);
    }

    internal record struct InsertResult(string InsertedName, bool DidDuplicateResolution);

    extension(AppDbContext ctx)
    {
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
}
