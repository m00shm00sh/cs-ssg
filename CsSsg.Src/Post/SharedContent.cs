using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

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
            var slugConflict = false;
            var updateResult = await ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                var row = await table
                    .Where(p => p.Slug == oldSlug)
                    .ForUpdate()
                    .SingleOrDefaultAsync(ct);
                if (row is null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                row.Slug = newSlug;
                if ((await ctx.TryToCommitChangesAsync(ct)).ToNullable() is { } failure)
                {
                    slugConflict = failure == Failure.Conflict;
                    throw new FailureException(failure);
                }
            }, token);
            // same retry-with-uuid logic as with CreateContentAsync, but for update
            if (updateResult.ToNullable() != Failure.Conflict || !slugConflict)
                return updateResult.ToEither(newSlug).Swap();

            // the unique violation rolled the first transaction back; start a clean second attempt
            ctx.ChangeTracker.Clear();
            var resolvedSlug = newSlug;
            updateResult = await ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                var row = await table
                    .Where(p => p.Slug == oldSlug)
                    .ForUpdate()
                    .SingleOrDefaultAsync(ct);
                if (row is null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                conflictRenamer(row);
                resolvedSlug = row.Slug;
                if ((await ctx.TryToCommitChangesAsync(ct)).ToNullable() is { } failure)
                    throw new FailureException(failure);
            }, token);
            return updateResult.ToEither(resolvedSlug).Swap();
        }

        /// <summary>
        /// Replaces a content item's tag set through the database function that owns the metadata bookkeeping.
        /// The function locks the parent row, checks the supplied permission version, applies the diff, and records
        /// one consolidated tag-history revision with a single pver bump.
        /// </summary>
        /// <param name="functionName">the post/media tag replacement function</param>
        /// <param name="userId">user id of the actor</param>
        /// <param name="slug">slug of the content</param>
        /// <param name="newTagsP">desired tag set</param>
        /// <param name="cToken">expected permissions version</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        internal async Task<Option<Failure>> DoReplaceTagsAsync(string functionName, Guid userId, string slug,
            IManageCommand.PostTags newTagsP, ConcurrencyToken cToken, CancellationToken token)
        {
            if (functionName is not ("csssg_replace_post_tags" or "csssg_replace_media_tags"))
                throw new ArgumentOutOfRangeException(nameof(functionName), functionName,
                    "unknown tag replacement function");

            var tags = newTagsP.LowerToStringList().Distinct().ToArray();
            return await ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                var conn = await ctx.GetPostgresConnectionAsync(ct);
                await using var cmd = new NpgsqlCommand(
                    $"SELECT {functionName}(@slug, @expected_pver, @actor, @tags)", conn);
                cmd.Parameters.AddWithValue("slug", slug);
                cmd.Parameters.AddWithValue("expected_pver", cToken.Value);
                cmd.Parameters.AddWithValue("actor", userId);
                cmd.Parameters.AddWithValue("tags", NpgsqlDbType.Array | NpgsqlDbType.Text, tags);
                var result = await cmd.ExecuteScalarAsync(ct);
                if (result is not int code)
                    throw new InvalidOperationException(
                        $"unexpected result from {functionName}: {result ?? "null"}");
                switch (code)
                {
                    case -1:
                        throw new FailureException(Failure.NotFound);
                    case -2:
                        throw new FailureException(Failure.Conflict);
                }

                // the function changed pver outside EF; drop tracked copies so later operations in this context
                // reload the database version instead of comparing against a stale entity
                ctx.ChangeTracker.Clear();
            }, token);
        }

        internal async Task<Either<Failure, Guid>> DoUpdateAuthorAsync<TTable>(
            DbSet<TTable> table, Guid userId, string slug, string newUserEmail, ConcurrencyToken cToken,
            CancellationToken token)
            where TTable : class, IHasAuthorAndSlug, IHasPermissionsVersion
        {
            Guid newUserId = Guid.Empty;
            var updateResult = await ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                var row = await table
                    .Where(p => p.Slug == slug)
                    .ForUpdate()
                    .SingleOrDefaultAsync(ct);
                if (row == null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                var findUserResult = await ctx.FindUserByEmailAsync(newUserEmail, ct);
                var failCode = default(Failure);
                findUserResult.Match(
                    id => newUserId = id,
                    f => failCode = f
                );
                if (failCode != default)
                    throw new FailureException(failCode);
                if (newUserId == Guid.Empty)
                    throw new FailureException(Failure.NotFound);

                row.AuthorId = newUserId;
                // the author_id trigger bumps pver; the update must commit inside the same locked transaction
                if ((await ctx.TryToCommitChangesAsync(ct)).ToNullable() is { } commitFailure)
                    throw new FailureException(commitFailure);
            }, token);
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
