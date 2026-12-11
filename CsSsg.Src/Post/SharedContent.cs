using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using static CsSsg.Src.Post.RepositorySupport;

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
            DbSet<TTable> table, Guid userId, string oldSlug, string newSlug,
            ConcurrencyToken cToken, CancellationToken token)
            where TTable : class, IHasAuthorAndSlug, IHasPermissionsVersion, IIdTable
        {
            var resolvedSlug = newSlug;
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
                    throw new FailureException(failure);

                // the database's slug trigger may have appended a V7 UUID; read the final value back
                resolvedSlug = await table
                    .Where(p => p.Id == row.Id)
                    .Select(p => p.Slug)
                    .SingleAsync(ct);
                ctx.ChangeTracker.Clear();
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

    /// <summary>
    /// Inserts a content row, letting the database resolve a conflicting slug.
    /// </summary>
    /// <returns><c>true</c> if the database changed the requested slug</returns>
    internal static async Task<bool> DoCreateSlugInsideTransactionAsync<TTable>(
        TTable toInsert, Func<TTable, CancellationToken, Task<Option<Failure>>> attemptInsert,
        CancellationToken token)
        where TTable : class, IHasAuthorAndSlug
    {
        var requestedSlug = toInsert.Slug;
        var insertResult = await attemptInsert(toInsert, token);
        insertResult.IfSome(f => throw new FailureException(f));
        return toInsert.Slug != requestedSlug;
    }

    /// <summary>
    /// Maps a loaded tag history to the shared revision shape.
    /// </summary>
    internal static TagRevision ToTagRevision<TItem>(ITagHistory<TItem> history)
        where TItem : ITagHistoryItem
        => new(
            history.RevisionNumber,
            history.Author != null ? history.Author.Email : null!,
            history.CreatedAt,
            history.Items
                .Where(item => item.Type == TagHistoryItemType.Del)
                .Select(item => item.Tag)
                .ToList(),
            history.Items
                .Where(item => item.Type == TagHistoryItemType.Add)
                .Select(item => item.Tag)
                .ToList());

    /// <summary>
    /// Locks a content row for update and verifies its permissions version.
    /// </summary>
    internal static async Task<TTable> RequireForUpdateAsync<TTable>(AppDbContext ctx, DbSet<TTable> table,
        string slug, ConcurrencyToken cToken, CancellationToken token)
        where TTable : class, IHasAuthorAndSlug, IHasPermissionsVersion
    {
        var row = await table
            .Where(item => item.Slug == slug)
            .ForUpdate()
            .SingleOrDefaultAsync(token);
        if (row is null)
            throw new FailureException(Failure.NotFound);
        if (row.PVer != cToken.Value)
            throw new FailureException(Failure.Conflict);
        return row;
    }

    /// <summary>
    /// Inserts a content row and reads back the slug after the conflict trigger resolves duplicates.
    /// </summary>
    internal static async Task<Option<Failure>> TryInsertWithSlugReadbackAsync<TTable>(AppDbContext ctx,
        DbSet<TTable> table, TTable row, CancellationToken token)
        where TTable : class, IHasAuthorAndSlug, IIdTable
    {
        await table.AddAsync(row, token);
        var result = await ctx.TryToCommitChangesAsync(token);
        if (result.IsNone)
        {
            // the slug conflict trigger may have changed the slug; read the winning value back
            row.Slug = await table
                .Where(item => item.Id == row.Id)
                .Select(item => item.Slug)
                .SingleAsync(token);
        }

        // the revision insert trigger updates the parent row and its revision counters
        ctx.ChangeTracker.Clear();
        return result;
    }

    /// <summary>
    /// Gets content permissions for a slug and joins the viewer's current auth version into the same query.
    /// </summary>
    internal static async Task<(PostPermissions? Permissions, int? ViewerPVer)> GetPermissionsWithAuthVersionAsync
        <TTable, TTag>(AppDbContext ctx, IQueryable<TTable> table, string slug, Guid viewerUid,
            CancellationToken token)
        where TTable : class, IHasAuthorAndSlug, IHasPermissionsVersion, IHasTag<TTag>
        where TTag : class, ITag
    {
        var row = await table.AsNoTracking()
            .Where(row => row.Slug == slug)
            .Select(row => new
            {
                row.AuthorId,
                Tags = row.Tags.Select(tag => tag.Tag).ToList(),
                row.PVer,
                ViewerPVer = ctx.Users
                    .Where(user => user.Id == viewerUid)
                    .Select(user => (int?)user.PVer)
                    .FirstOrDefault()
            })
            .SingleOrDefaultAsync(token);
        if (row is null)
            return (null, null);
        return (new PostPermissions(row.AuthorId, row.Tags, new ConcurrencyToken(row.PVer)), row.ViewerPVer);
    }

    /// <summary>
    /// Queries the modification timestamp for a slug.
    /// </summary>
    internal static async Task<Option<DateTimeOffset>> GetModifyTimeAsync<TTable>(AppDbContext ctx,
        IQueryable<TTable> table, string slug, CancellationToken token)
        where TTable : class, IHasAuthorAndSlug, IHasUpdatedAt
    {
        var row = await table.AsNoTracking()
            .Where(item => item.Slug == slug)
            .Select(item => item.UpdatedAt)
            .SingleOrDefaultAsync(token);
        return row != default ? (DateTimeOffset)row.ToUniversalTime() : Option<DateTimeOffset>.None;
    }
}
