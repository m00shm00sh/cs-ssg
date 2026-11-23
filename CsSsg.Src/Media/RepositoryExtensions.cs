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
using IRevision = CsSsg.Src.Post.IRevision;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

internal static class RepositoryExtensions
{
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
            IReadOnlyList<IRevision> emptyRevisions = [];
            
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
                            } as IRevision)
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
                            } as IRevision)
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
                    RevisionExtensions.Comparer, row.TagRevisions)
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
            }, token);
            if (failure.IsNone && locations is null)
                throw new InvalidOperationException("no failure was detected but no locations were found");
            return failure.ToEither(locations).Swap();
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
        /// Inserts media blob (with cancellation).
        /// <remarks>It does not insert or update the media or revision metadata row itself.</remarks>
        /// </summary>
        /// <param name="data">data stream</param>
        /// <param name="token">async cancellation token</param>
        /// <returns><see cref="Either"/> <see cref="Failure"/>, if any occurred or inserted <see cref="Guid"/></returns>
        internal async Task<Either<Failure, Guid>> InsertMediaBlobAsync(Stream data, CancellationToken token)
        {
            if (!data.CanSeek || data.Position != 0)
                throw new ArgumentException("stream must be seekable and rewound", nameof(data));
            const string query =
                """
                    INSERT INTO media_blobs (contents)
                    VALUES (@contents)
                    RETURNING id
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("contents", NpgsqlDbType.Bytea, data);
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

        internal async IAsyncEnumerable<Guid> ListAllMediaBlobsAsync([EnumeratorCancellation] CancellationToken token)
        {
            const string query = "SELECT id FROM media_blobs";
            await using var cmd = new NpgsqlCommand(query, pgConn);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                yield return reader.GetGuid(reader.GetOrdinal("id"));
        }

        /// <summary>
        /// Lists blobs older than <paramref name="cutoff"/> that no media revision references.
        /// </summary>
        /// <param name="cutoff">only blobs created before this instant are eligible</param>
        /// <param name="limit">maximum number of ids to return</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>orphaned blob ids, oldest first</returns>
        internal async Task<IReadOnlyList<Guid>> ListOrphanedMediaBlobIdsAsync(DateTime cutoff, int limit,
            CancellationToken token)
        {
            const string query =
                """
                    SELECT b.id
                    FROM media_blobs b
                    WHERE b.created_at < @cutoff
                      AND NOT EXISTS (
                          SELECT 1
                          FROM media_revisions r
                          WHERE r.location = @prefix || b.id::text)
                    ORDER BY b.created_at
                    LIMIT @limit
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("cutoff", cutoff);
            cmd.Parameters.AddWithValue("prefix", $"{Resolver.DbStorageHandler.Prefix}:");
            cmd.Parameters.AddWithValue("limit", limit);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            var ids = new List<Guid>();
            while (await reader.ReadAsync(token))
                ids.Add(reader.GetGuid(reader.GetOrdinal("id")));
            return ids;
        }

        /// <summary>
        /// Deletes orphaned blobs, re-checking the orphan condition so a blob referenced after the listing is not removed.
        /// </summary>
        /// <param name="ids">candidate blob ids</param>
        /// <param name="cutoff">only blobs created before this instant are eligible</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>ids that were actually deleted</returns>
        internal async Task<IReadOnlyList<Guid>> DeleteOrphanedMediaBlobsAsync(IReadOnlyCollection<Guid> ids,
            DateTime cutoff, CancellationToken token)
        {
            if (ids.Count == 0)
                return [];

            const string query =
                """
                    DELETE FROM media_blobs b
                    WHERE b.id = ANY(@ids)
                      AND b.created_at < @cutoff
                      AND NOT EXISTS (
                          SELECT 1
                          FROM media_revisions r
                          WHERE r.location = @prefix || b.id::text)
                    RETURNING b.id
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.ToArray());
            cmd.Parameters.AddWithValue("cutoff", cutoff);
            cmd.Parameters.AddWithValue("prefix", $"{Resolver.DbStorageHandler.Prefix}:");
            await using var reader = await cmd.ExecuteReaderAsync(token);
            var deleted = new List<Guid>();
            while (await reader.ReadAsync(token))
                deleted.Add(reader.GetGuid(reader.GetOrdinal("id")));
            return deleted;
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