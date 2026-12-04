using System.Data;
using System.Runtime.CompilerServices;
using System.Security.Claims;

using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using MoreLinq;
using Npgsql;
using NpgsqlTypes;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using static CsSsg.Src.Media.RepositoryExtensionsHelpers;
using CsSsg.Src.Post;
using static CsSsg.Src.Post.IManageCommand;
using static CsSsg.Src.Post.RepositoryExtensions;
using IRevisionWithAuthor = CsSsg.Src.Post.IRevisionWithAuthor;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

internal static class RepositoryExtensions
{
    private const int REFERENCED_LOCATION_CHUNK_SIZE = 1000;

    /// <summary>
    /// The lifecycle columns are <c>timestamp without time zone</c>, so the DateTime kind must be stripped
    /// before Npgsql will write them. Values are produced from <see cref="DateTime.UtcNow"/>, so this
    /// preserves the UTC wall clock.
    /// </summary>
    private static DateTime AsUnspecified(DateTime value)
        => value.Kind == DateTimeKind.Unspecified ? value : DateTime.SpecifyKind(value, DateTimeKind.Unspecified);

    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Gets metadata for a slug given user id.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="resolveAuthor">resolve author handle</param>
        /// <param name="expandRevisions">expand revisions</param>
        /// <returns>Media's <see cref="AccessLevel"/> if found, otherwise <c>null</c></returns>
        public async Task<(Entry, ConcurrencyToken)?> GetMetadataForMediaAsync(string slug, CancellationToken token,
            bool resolveAuthor = true, bool expandRevisions = false)
        {
            IReadOnlyList<IRevisionWithAuthor> emptyRevisions = [];

            IQueryable<Medium> query = ctx.Media.AsNoTracking()
                .Where(m => m.Slug == slug)
                .Include(p => p.Tags)
                .Include(m => m.LatestContentRevision);
            if (resolveAuthor)
                query = query.Include(p => p.Author);
            if (expandRevisions)
                query = query
                        .Include(m => m.ContentRevisions)
                        .ThenInclude(r => r.Author)
                        .Include(m => m.TagHistories)
                        .ThenInclude(h => h.Items)
                        .Include(m => m.TagHistories)
                        .ThenInclude(h => h.Author)
                    ;

            var row = await query.Select(m => new
                {
                    m.AuthorId,
                    AuthorHandle = resolveAuthor ? m.Author.Email : null!,
                    ContentType = m.LatestContentRevision != null ? m.LatestContentRevision.ContentType : null!,
                    Size = m.LatestContentRevision != null ? (long?)m.LatestContentRevision.ContentLength : null,
                    m.UpdatedAt,
                    Tags = m.Tags.Select(t => t.Tag).ToList(),
                    ContentRevisions = expandRevisions
                        ? m.ContentRevisions
                            .OrderByDescending(r => r.RevisionNumber)
                            .Select(r => new Revision
                            {
                                Number = r.RevisionNumber,
                                ContentType = r.ContentType,
                                Size = r.ContentLength,
                                AuthorHandle = r.Author != null ? r.Author.Email : null!,
                                Created = r.CreatedAt
                            } as IRevisionWithAuthor)
                        : emptyRevisions,
                    TagRevisions = expandRevisions
                        ? m.TagHistories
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
                            } as IRevisionWithAuthor)
                        : emptyRevisions,
                    ConcurrencyToken = new ConcurrencyToken(m.PVer)
                })
                .SingleOrDefaultAsync(cancellationToken: token);
            if (row is null)
                return null;

            if (row.ContentType == null || row.Size == null)
                throw new InvalidOperationException($"latest revision is null for slug {slug}");

            var entry = new Entry
            {
                ContentType = row.ContentType,
                // we need AuthorId for the authorization filter but AuthorHandle for listing/stats/manage endpoints
                AuthorId = row.AuthorId,
                AuthorHandle = row.AuthorHandle,
                Size = row.Size.Value,
                Tags = row.Tags,
                LastModified = row.UpdatedAt,
                Revisions = row.ContentRevisions.SortedMerge(OrderByDirection.Descending,
                    RevisionExtensions.Comparer, row.TagRevisions).Cast<IRevisionWithAuthor>()
            };
            return (entry, row.ConcurrencyToken);
        }

        /// <summary>
        /// Queries modify timestamp for slug.
        /// </summary>
        /// <param name="slug">slug name</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>an Optional of <see cref="DateTime"/> or <c>None</c></returns>
        public async Task<Option<DateTimeOffset>> GetModifyTimeForMediaAsync(string slug, CancellationToken token)
        {
            var row = await ctx.Media
                .Where(m => m.Slug == slug)
                .Select(m => m.UpdatedAt)
                .SingleOrDefaultAsync(cancellationToken: token);
            return row != default ? (DateTimeOffset)row.ToUniversalTime() : Option<DateTimeOffset>.None;
        }

        /// <summary>
        /// Lists the content entries owned by the given user.
        /// </summary>
        /// <param name="user">user identity of listing accessor</param>
        /// <param name="filterTags">secondary filtering tags</param>
        /// <param name="beforeOrAt">(pagination) timestamp to not query more recent than</param>
        /// <param name="limit">(pagination) maximum number of posts</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a List of <see cref="Entry"/> </returns>
        public async Task<List<Entry>> GetAllMediaForOwnerAsync(ClaimsPrincipal user, ICollection<string> filterTags,
            DateTimeOffset beforeOrAt, int limit, CancellationToken token)
        {
            if (!user.TryGetUidAndSave(out var userId))
                return [];

            var query = ctx.Media.AsNoTracking()
                    .Include(m => m.Tags)
                    .Include(m => m.Author)
                as IQueryable<Medium>;
            if (filterTags.Count > 0)
                query = query.Where(m => m.Tags.Count(t => filterTags.Contains(t.Tag)) > 0);

            query = query
                .Where(m => m.UpdatedAt < beforeOrAt)
                .Where(m => m.AuthorId == userId)
                .Include(m => m.ContentRevisions)
                .Include(m => m.LatestContentRevision)
                .OrderByDescending(e => e.UpdatedAt)
                .Take(limit);

            var result = await query.Select(m => new Entry
                {
                    Slug = m.Slug,
                    ContentType = m.LatestContentRevision != null ? m.LatestContentRevision.ContentType : null!,
                    Size = m.LatestContentRevision != null ? m.LatestContentRevision.ContentLength : -1,
                    AuthorHandle = m.Author.Email,
                    AccessLevel = AccessLevel.FullControl,
                    Tags = m.Tags.Select(t => t.Tag).ToList(),
                    LastModified = m.UpdatedAt,
                    RevisionCount = m.ContentRevisions.Count
                }
            ).ToListAsync(token);
            foreach (var entry in result)
            {
                if (entry.Size < 0)
                    throw new InvalidOperationException($"for slug {entry.Slug} we have a null LatestRevision");
            }

            return result;
        }

        /// <summary>
        /// Fetches content data location. Will fail if post is missing.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="revision">optional revision number</param>
        /// <returns><see cref="Either"/> <see cref="Failure"/> or the metadata and location</returns>
        public async Task<Either<Failure, Object>> GetObjectLocationForSlug(string slug, ConcurrencyToken cToken,
            CancellationToken token, int revision = 0)
        {
            if (revision < 0)
                return Failure.NotFound;
            var query = ctx.Media.AsNoTracking()
                .Where(m => m.Slug == slug)
                .Include(p => p.ContentRevisions);

            var row = await query.Select(m => new
                {
                    Revision = m.ContentRevisions
                        .Where(r =>
                            revision > 0
                                ? r.RevisionNumber == revision
                                : r.Id == m.LatestContentRevisionId
                        )
                        .Select(r => new
                        {
                            r.Id,
                            r.ContentType,
                            r.ContentLength,
                            r.UpdatedAt,
                            r.Location
                        }).FirstOrDefault(),
                    m.AuthorId,
                    ConcurrencyToken = new ConcurrencyToken(m.PVer)
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (row.ConcurrencyToken != cToken)
                return Failure.Conflict;

            if (row.Revision == null)
            {
                if (revision > 0)
                    return Failure.NotFound;
                throw new InvalidOperationException($"for slug {slug} we have a null LatestRevision");
            }

            var contentType = row.Revision.ContentType;
            var length = row.Revision.ContentLength;
            var location = row.Revision.Location;
            return new Object(contentType, location, length, row.Revision.UpdatedAt);
        }

        /// <summary>
        /// Creates a new media entry in the database. On slug name conflict, a second attempt is made by appending
        /// a UUID to the slug name and retrying. Constraint failure errors are propagated in the return value.
        /// </summary>
        /// <param name="userId">user id of author</param>
        /// <param name="slug">media link slug</param>
        /// <param name="entry">file</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the result of inserting, <see cref="Either"/> <see cref="Failure"/> or inserted slug name</returns>
        /// <exception cref="InvalidOperationException">if an internal error occurs during duplicate handling</exception>
        public async Task<Either<Failure, InsertResult>> CreateNewMediaAsync(Guid userId, string slug, Object entry,
            CancellationToken token)
        {
            var objectValidity = entry.CheckValidity();
            if (objectValidity is not null)
                return objectValidity.Value;

            var toInsert = MakeMediaRow(userId, slug);
            var validity = toInsert.CheckValidity();
            if (validity is not null)
                return validity.Value;
            var revision = entry.ToRevisionRow(userId);
            validity = revision.CheckValidity();
            if (validity is not null)
                return validity.Value;

            // pre-assign ids so the verify predicate can detect an ambiguous commit
            toInsert.Id = Guid.CreateVersion7();
            revision.Id = Guid.CreateVersion7();
            toInsert.NumberOfRevisions = 1;

            var didResolveDuplicate = false;

            var insertResult = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                // a retry must start from a clean tracker so the media and revision are inserted exactly once
                ctx.ChangeTracker.Clear();
                toInsert.ContentRevisions.Clear();
                toInsert.ContentRevisions.Add(revision);

                didResolveDuplicate = await DoCreateSlugInsideTransactionAsync(ctx.Media, userId, toInsert,
                    ctx.TryToInsertMediaRowAsync, AddV7UuidToSlugForConflictResolution,
                    token);

                // invoke an exec-only select to lock the row
                await ctx.Media
                    .Where(m => m.Id == toInsert.Id)
                    .ForUpdate()
                    .SingleAsync(token);

                toInsert.LatestContentRevisionId = revision.Id;
                toInsert.LatestRevisionAuthorId = userId;
                await ctx.SaveChangesAsync(token);

                // the metadata commit and journal completion are one transaction, so a crash cannot leave a
                // committed save looking like an abandoned write
                await ctx.RemoveInflightBlobsAsync([revision.Location], token);
            },
            async ct => await ctx.Media.AsNoTracking()
                .AnyAsync(m => m.Id == toInsert.Id, ct),
            token);
            return insertResult.ToEither(new InsertResult(toInsert.Slug, didResolveDuplicate)).Swap();
        }


        /// <summary>
        /// Tries to insert a Medium (with cancellation) and roll back the entity tracking on failure if desired.
        /// </summary>
        /// <param name="row">the medium to insert</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="rollbackOnFailure">if true, simulate a rollback on failure by discarding the attempt</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        private async Task<Option<Failure>> TryToInsertMediaRowAsync(Medium row, CancellationToken token,
            bool rollbackOnFailure = false)
        {
            var rowMeta = await ctx.Media.AddAsync(row, token);
            var result = await ctx.TryToCommitChangesAsync(token);
            result.IfSome(_ =>
            {
                // if desired, roll back on failure so that the next call to DbContext.SaveChangesAsync doesn't try
                // to insert the failing value again.
                // NOTE: child revisions are intentionally left tracked. The duplicate-slug retry needs them in the
                // principal's collection, and execution-strategy retries start with ChangeTracker.Clear().
                if (rollbackOnFailure)
                    rowMeta.State = EntityState.Detached;
            });
            return result;
        }

        /// <summary>
        ///     Updates object for medium.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id</param>
        /// <param name="slug">slug name</param>
        /// <param name="contents">new contents</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the <see cref="Failure"/>, if one occurred
        /// </returns>
        public Task<Option<Failure>> UpdateMediaObjectAsync(Guid userId, string slug, Object contents,
            ConcurrencyToken cToken, CancellationToken token)
        {
            var objectValidity = contents.CheckValidity();
            if (objectValidity is not null)
                return Task.FromResult<Option<Failure>>(objectValidity.Value);

            var revision = contents.ToRevisionRow(userId);
            var validity = revision.CheckValidity();
            if (validity is not null)
                return Task.FromResult<Option<Failure>>(validity.Value!);

            // pre-assign the id so the verify predicate can detect an ambiguous commit
            revision.Id = Guid.CreateVersion7();
            Guid mediaId = default;

            return ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                // a retry must start from a clean tracker so the revision is inserted exactly once
                ctx.ChangeTracker.Clear();
                var row = await ctx.Media
                    .Where(p => p.Slug == slug)
                    .ForUpdate()
                    .SingleOrDefaultAsync(token);
                if (row == null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                mediaId = row.Id;
                revision.RevisionNumber = row.NumberOfRevisions + 1;
                revision.MediaId = row.Id;
                // explicitly Add so EF treats the pre-assigned key as a new row rather than an update
                ctx.MediaRevisions.Add(revision);
                await ctx.SaveChangesAsync(token);
                row.LatestContentRevisionId = revision.Id;
                row.LatestRevisionAuthorId = userId;
                row.NumberOfRevisions += 1;
                await ctx.SaveChangesAsync(token);

                // clear the in-flight marker in the same transaction as the revision it confirms
                await ctx.RemoveInflightBlobsAsync([revision.Location], token);
            },
            async ct => mediaId != default && await ctx.Media.AsNoTracking()
                .AnyAsync(m => m.Id == mediaId && m.LatestContentRevisionId == revision.Id, ct),
            token);
        }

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
        public Task<Either<Failure, string>> RenameMediaSlugAsync(Guid userId, string oldSlug, string newSlug,
            ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateSlugAsync(ctx.Media, userId, oldSlug, newSlug,
                AddV7UuidToSlugForConflictResolution, cToken, token);

        /// <summary>
        ///     Modifies the permission tags of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="tags">the new <see cref="PostTags"/> to set</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> UpdateMediaTagsAsync(Guid userId, string slug,
            PostTags tags, ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateTagsAsync<Medium, MediaTag, MediaTagHistory, MediaTagHistoryItem, MediaRevision>(
                ctx.Media, userId, slug, tags, cToken, token);

        /// <summary>
        ///     Modifies the author of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// New author is returned on success.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="newUserEmail">email of new author</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of changing author,
        ///     <see cref="Either"/> <see cref="Failure"/> or new author's <see cref="Guid"/>
        /// </returns>
        public Task<Either<Failure, Guid>> UpdateMediaAuthorAsync(Guid userId, string slug,
            string newUserEmail, ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateAuthorAsync(ctx.Media, userId, slug, newUserEmail, cToken, token);

        /// <summary>
        ///     Deletes a media entry by slug.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        ///     Returns an enumerable of locations for other layers to delete.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="preflight">
        ///     optional check run after the locations are read but before metadata is deleted. Returning a failure aborts
        ///     the transaction without deleting anything.
        /// </param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise a list of locations to delete</returns>
        public async Task<Either<Failure, IEnumerable<string>>> DeleteMediaAsync(Guid userId, string slug,
            ConcurrencyToken cToken, Func<IEnumerable<string>, Option<Failure>> preflight, CancellationToken token)
        {
            IEnumerable<string> locations = null!;
            var failure = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                // fetch the row and optimistic concurrency tokens only; we will use raw sql for the delete because
                // EF's change tracker doesn't like the weak circular reference and this will avoid an unnecessary
                // UPDATE whose only role is to set a FK ID to NULL to kill a dependency
                var row = await ctx.Media
                    .AsNoTracking()
                    .Where(p => p.Slug == slug)
                    .ForUpdate()
                    .Include(p => p.ContentRevisions)
                    .Select(p => new
                    {
                        p.Id,
                        p.PVer,
                        Locations = p.ContentRevisions.Select(r => r.Location).ToList()
                    })
                    .SingleOrDefaultAsync(token);

                if (row is null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                locations = row.Locations;
                preflight(locations).IfSome(f => throw new FailureException(f));

                await ctx.Database.ExecuteSqlAsync($"DELETE FROM media WHERE id={row.Id}", token);

                // record the blobs that still need deleting in the same transaction that removed their
                // references; a crash between here and the handler delete leaves rows the collector retries
                await ctx.RegisterInflightDeletesAsync(locations, token);
            }, token);
            if (failure.IsNone && locations is null)
                throw new InvalidOperationException("no failure was detected but no locations were found");
            return failure.ToEither(locations).Swap();
        }

        /// <summary>
        /// Records a blob operation in the transient in-flight journal.
        /// </summary>
        /// <param name="location">blob location returned by the storage handler's naming scheme</param>
        /// <param name="state">whether the operation is a write or a delete</param>
        /// <param name="startedAt">optional backdated start time; defaults to the database clock</param>
        /// <param name="token">async cancellation token</param>
        internal async Task RegisterInflightBlobAsync(string location, InflightBlobState state, DateTime? startedAt,
            CancellationToken token)
        {
            const string query =
                """
                    INSERT INTO inflight_blobs (location, state, started_at)
                    VALUES (@location, @state, COALESCE(@started_at, now()))
                    ON CONFLICT (location) DO NOTHING
                """;
            var pgConn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("location", location);
            cmd.Parameters.AddWithValue("state", state);
            object startedAtValue = startedAt is { } ts
                ? AsUnspecified(ts)
                : DBNull.Value;
            cmd.Parameters.AddWithValue("started_at", NpgsqlDbType.Timestamp, startedAtValue);
            await cmd.ExecuteNonQueryAsync(token);
        }

        /// <summary>
        /// Records a blob write before the blob is stored.
        /// </summary>
        /// <remarks>
        /// The row is removed when the metadata commit succeeds. If the save is abandoned before that, the
        /// collector sees the row after the grace period and deletes the orphaned blob.
        /// </remarks>
        internal Task RegisterInflightWriteAsync(string location, CancellationToken token)
            => ctx.RegisterInflightBlobAsync(location, InflightBlobState.PendingWrite, null, token);

        /// <summary>
        /// Tries to record a blob write, converting database errors into failures.
        /// </summary>
        /// <returns><see cref="Failure"/> when the journal write failed, otherwise <c>null</c></returns>
        internal async Task<Failure?> TryRegisterInflightWriteAsync(string location, CancellationToken token)
        {
            try
            {
                await ctx.RegisterInflightWriteAsync(location, token);
                return null;
            }
            catch (NpgsqlException e)
            {
                var failure = e.AsFailure();
                if (failure != default)
                    return failure;
                throw;
            }
        }

        /// <summary>
        /// Records metadata deletes that still need their blobs removed.
        /// </summary>
        /// <remarks>Call inside the metadata delete transaction so the rows commit or roll back with it.</remarks>
        /// <param name="locations">blob locations from the deleted revisions</param>
        /// <param name="token">async cancellation token</param>
        internal async Task RegisterInflightDeletesAsync(IEnumerable<string> locations, CancellationToken token)
        {
            var distinct = locations.Distinct(StringComparer.Ordinal).ToArray();
            if (distinct.Length == 0)
                return;
            const string query =
                """
                    INSERT INTO inflight_blobs (location, state)
                    SELECT l, @state
                    FROM unnest(@locations) AS l
                    ON CONFLICT (location) DO NOTHING
                """;
            var pgConn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("locations", NpgsqlDbType.Array | NpgsqlDbType.Text, distinct);
            cmd.Parameters.AddWithValue("state", InflightBlobState.PendingDelete);
            await cmd.ExecuteNonQueryAsync(token);
        }

        /// <summary>
        /// Removes journal rows whose operation has completed.
        /// </summary>
        /// <param name="locations">blob locations to forget</param>
        /// <param name="token">async cancellation token</param>
        internal async Task RemoveInflightBlobsAsync(IEnumerable<string> locations, CancellationToken token)
        {
            var distinct = locations.Distinct(StringComparer.Ordinal).ToArray();
            if (distinct.Length == 0)
                return;
            const string query = "DELETE FROM inflight_blobs WHERE location = ANY(@locations)";
            var pgConn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("locations", NpgsqlDbType.Array | NpgsqlDbType.Text, distinct);
            await cmd.ExecuteNonQueryAsync(token);
        }

        /// <summary>
        /// Removes journal rows for handler deletes that succeeded or found the blob already gone.
        /// </summary>
        /// <param name="results">handler delete results</param>
        /// <param name="token">async cancellation token</param>
        internal Task RemoveCompletedInflightBlobsAsync(IEnumerable<(string Location, Failure Failure)> results,
            CancellationToken token)
        {
            var completed = results
                .Where(r => r.Failure == default || r.Failure == Failure.NotFound)
                .Select(r => r.Location)
                .ToArray();
            return ctx.RemoveInflightBlobsAsync(completed, token);
        }

        /// <summary>
        /// Lists a page of journal rows older than <paramref name="cutoff"/> using a keyset cursor.
        /// </summary>
        /// <param name="cutoff">only rows started before this instant are eligible</param>
        /// <param name="afterStartedAt">cursor start time from the previous page</param>
        /// <param name="afterLocation">cursor location from the previous page; empty for the first page</param>
        /// <param name="limit">maximum rows to return</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>rows ordered by start time and location</returns>
        internal async Task<IReadOnlyList<InflightBlobRow>> ListStaleInflightBlobsAsync(DateTime cutoff,
            DateTime afterStartedAt, string afterLocation, int limit, CancellationToken token)
        {
            if (limit <= 0)
                throw new ArgumentOutOfRangeException(nameof(limit));

            // started_at is timestamp without time zone, so Npgsql rejects Kind=Utc parameters
            var normalizedCutoff = AsUnspecified(cutoff);
            var query = ctx.InflightBlobs
                .AsNoTracking()
                .Where(b => b.StartedAt < normalizedCutoff);

            if (afterLocation.Length != 0)
            {
                var normalizedCursor = AsUnspecified(afterStartedAt);
                // keyset predicate equivalent to (started_at, location) > (cursor, location)
                query = query.Where(b => b.StartedAt > normalizedCursor
                    || (b.StartedAt == normalizedCursor
                        && string.Compare(b.Location, afterLocation) > 0));
            }

            return await query
                .OrderBy(b => b.StartedAt)
                .ThenBy(b => b.Location)
                .Take(limit)
                .Select(b => new InflightBlobRow(b.StartedAt, b.Location))
                .ToListAsync(token);
        }

        /// <summary>
        /// Returns which of the supplied locations are still referenced by media revisions.
        /// </summary>
        /// <remarks>
        /// Only the caller's candidate set is queried, in bounded chunks, so the cleaner does not need to load
        /// every referenced location or issue a storage-specific anti-join.
        /// </remarks>
        /// <param name="locations">candidate blob locations</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the subset of <paramref name="locations"/> that revisions still reference</returns>
        internal async Task<System.Collections.Generic.HashSet<string>> ListReferencedLocationsAsync(
            IReadOnlyCollection<string> locations, CancellationToken token)
        {
            var referenced = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in locations.Chunk(REFERENCED_LOCATION_CHUNK_SIZE))
            {
                var found = await ctx.MediaRevisions
                    .AsNoTracking()
                    .Where(r => chunk.Contains(r.Location))
                    .Select(r => r.Location)
                    .Distinct()
                    .ToListAsync(token);
                referenced.UnionWith(found);
            }
            return referenced;
        }

        /// <summary>
        /// Lists the ids of the stored media blobs.
        /// </summary>
        /// <param name="createdBefore">when supplied, only blobs created before this instant are listed</param>
        /// <param name="token">async cancellation token</param>
        internal async IAsyncEnumerable<Guid> ListAllMediaBlobsAsync(DateTime? createdBefore,
            [EnumeratorCancellation] CancellationToken token)
        {
            var query = ctx.MediaBlobs.AsNoTracking();
            if (createdBefore is { } cutoff)
            {
                // created_at is timestamp without time zone, so Npgsql rejects a Kind=Utc parameter
                var normalizedCutoff = AsUnspecified(cutoff);
                query = query.Where(b => b.CreatedAt < normalizedCutoff);
            }

            // project before streaming so the unmapped contents column is never selected
            await foreach (var id in query.Select(b => b.Id).AsAsyncEnumerable().WithCancellation(token))
                yield return id;
        }
    }

    extension(NpgsqlConnection pgConn)
    {
        /// <summary>
        /// Tries to read Medium contents (with cancellation).
        /// </summary>
        /// <param name="id">blob id</param>
        /// <param name="token">async cancellation token</param>
        /// <returns><see cref="Either"/> <see cref="Failure"/> or a read <see cref="Stream"/></returns>
        internal async Task<Either<Failure, Stream>> FetchMediaBlobByIdAsync(Guid id,
            CancellationToken token)
        {
            const string query =
                """
                    SELECT contents
                    FROM media_blobs
                    WHERE id = @id
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("id", id);
            var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            try
            {
                if (!await reader.ReadAsync(token))
                {
                    await reader.DisposeAsync();
                    return Failure.NotFound;
                }

                var stream = await reader.GetStreamAsync(reader.GetOrdinal("contents"), token);
                return new StreamWrappingDataReader(stream, reader);
            }
            catch
            {
                await reader.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// Inserts media blob under a caller-supplied name (with cancellation).
        /// <remarks>It does not insert or update the media or revision metadata row itself.</remarks>
        /// </summary>
        /// <param name="id">the blob save name</param>
        /// <param name="data">data stream</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        /// <see cref="Either"/> <see cref="Failure.Conflict"/> when <paramref name="id"/> already exists,
        /// another <see cref="Failure"/> if one occurred, or the inserted <see cref="Guid"/>
        /// </returns>
        internal async Task<Either<Failure, Guid>> InsertMediaBlobAsync(Guid id, Stream data,
            CancellationToken token)
        {
            if (!data.CanSeek || data.Position != 0)
                throw new ArgumentException("stream must be seekable and rewound", nameof(data));
            const string query =
                """
                    INSERT INTO media_blobs (id, contents)
                    VALUES (@id, @contents)
                    ON CONFLICT (id) DO NOTHING
                    RETURNING id
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("contents", NpgsqlDbType.Bytea, data);
            // no returned row means the id was already taken, i.e. the insert would have overwritten it
            return await PgExecAsync(async static Task<Either<Failure, Guid>>(cmd, ct)
                => await cmd.ExecuteScalarAsync(ct) is Guid result ? result : Failure.Conflict,
                cmd, token);
        }

        /// <summary>
        /// Deletes blobs matching ids.
        /// </summary>
        /// <param name="ids">blob ids to delete</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>list containing ids and their failures (if any)</returns>
        internal async Task<IEnumerable<(Guid, Failure)>> DeleteMediaBlobsAsync(IEnumerable<Guid> ids,
            CancellationToken token)
        {
            const string query =
                """
                    DELETE FROM media_blobs
                    WHERE id = ANY(@ids)
                    RETURNING id
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            var idsArray = ids.ToArray();
            cmd.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, idsArray);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            var matchedIds = new System.Collections.Generic.HashSet<Guid>();
            while (await reader.ReadAsync(token))
            {
                matchedIds.Add(reader.GetGuid(reader.GetOrdinal("id")));
            }

            return idsArray.Select(id =>
                (id, matchedIds.Contains(id) ? default : Failure.NotFound)
            );
        }
    }

    private static async Task<Either<Failure, TR>> PgExecAsync<TR>(
        Func<NpgsqlCommand, CancellationToken, Task<Either<Failure, TR>>> func, NpgsqlCommand cmd,
        CancellationToken token)
    {
        try
        {
            return await func(cmd, token);
        }
        catch (NpgsqlException e)
        {
            var asFailure = e.AsFailure();
            if (asFailure != default)
                return asFailure;
            throw;
        }
    }

    private static async Task<Option<Failure>> PgExecAsync(
        Func<NpgsqlCommand, CancellationToken, Task<Option<Failure>>> func, NpgsqlCommand cmd, CancellationToken token)
    {
        try
        {
            return await func(cmd, token);
        }
        catch (NpgsqlException e)
        {
            var asFailure = e.AsFailure();
            if (asFailure != default)
                return asFailure;
            throw;
        }
    }
}

file static class RepositoryExtensionsHelpers
{
    extension(long l)
    {
        private int AssertLength()
        {
            if (l is < 0 or > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(l));
            return (int)l;
        }
    }

    internal static Medium MakeMediaRow(Guid authorId, string slug)
        => new()
        {
            Slug = slug,
            AuthorId = authorId,
        };

    extension(Object entry)
    {
       internal MediaRevision ToRevisionRow(Guid authorId)
            => new()
            {
                ContentType = entry.ContentType,
                ContentLength = entry.Size.AssertLength(),
                Location = entry.ContentLocation,
                AuthorId = authorId
            };

        /// <summary>
        /// Validates metadata before it is persisted.
        /// </summary>
        /// <returns>a <see cref="Failure"/> describing the invalid field, or <c>null</c> when valid</returns>
        internal Failure? CheckValidity()
        {
            if (entry.Size < 0)
                return Failure.Conflict;
            if (entry.Size > int.MaxValue)
                return Failure.TooLong;
            if (string.IsNullOrWhiteSpace(entry.ContentType))
                return Failure.Conflict;
            if (entry.ContentType.Length > MEDIA_CTYPE_MAXLEN)
                return Failure.TooLong;
            if (string.IsNullOrWhiteSpace(entry.ContentLocation))
                return Failure.Conflict;
            if (entry.ContentLocation.Length > MEDIA_LOCATION_MAXLEN)
                return Failure.TooLong;
            return null;
        }
    }

    extension(Medium medium)
    {
        internal Failure? CheckValidity()
        {
            if (string.IsNullOrEmpty(medium.Slug))
                return Failure.Conflict;
            if (medium.Slug.Length > MEDIA_SLUG_MAXLEN)
                return Failure.TooLong;
            return null;
        }
    }

    extension(MediaRevision revision)
    {
        internal Failure? CheckValidity()
        {
            if (revision.ContentLength < 0)
                return Failure.Conflict;
            if (string.IsNullOrWhiteSpace(revision.ContentType))
                return Failure.Conflict;
            if (revision.ContentType.Length > MEDIA_CTYPE_MAXLEN)
                return Failure.TooLong;
            if (string.IsNullOrWhiteSpace(revision.Location))
                return Failure.Conflict;
            if (revision.Location.Length > MEDIA_LOCATION_MAXLEN)
                return Failure.TooLong;
            return null;
        }
    }

    internal static void AddV7UuidToSlugForConflictResolution(Medium medium)
    {
        var uuid = Guid.CreateVersion7();
        var uuidStr = $".{uuid:N}"; // hex digits, no punctuation

        var (name, ext) = RoutingExtensionsImpl.SplitFilenameComponents(medium.Slug);
        ext = '.' + ext;
        var reserveLen = uuidStr.Length + ext.Length;

        // trim slug enough to prevent DB insert string length error
        // NOTE: this is a short string; no point in complexity of spans to remove just one alloc
        medium.Slug = name[..Math.Min(MEDIA_SLUG_MAXLEN - reserveLen, name.Length)] + uuidStr + ext;
    }

    private const int MEDIA_SLUG_MAXLEN = 245;
    private const int MEDIA_CTYPE_MAXLEN = 255;
    private const int MEDIA_LOCATION_MAXLEN = 255;
}