using System.Data;
using System.Runtime.CompilerServices;

using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

internal static partial class RepositoryExtensions
{
    private const int REFERENCED_LOCATION_CHUNK_SIZE = 1000;

    extension(AppDbContext ctx)
    {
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
