using Microsoft.Extensions.Logging;
using Npgsql;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using MObject = CsSsg.Src.Media.Object;

using CsSsg.Test.Db;
using CsSsg.Test.Post;
using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region blob garbage collection tests

    private static async Task<Guid> _insertBlobAsync(AppDbContext db, byte fill, long length, CancellationToken token)
    {
        await using var stream = new MemoryStream(Enumerable.Repeat(fill, (int)length).ToArray());
        var pgConn = await db.GetPostgresConnectionAsync(token);
        var result = await pgConn.InsertMediaBlobAsync(stream, token);
        return result.Match(
            id => id,
            failure => throw new InvalidOperationException($"failed to insert blob: {failure}"));
    }

    private static async Task _setBlobCreatedAtAsync(AppDbContext db, IReadOnlyCollection<Guid> ids, DateTime createdAt,
        CancellationToken token)
    {
        if (ids.Count == 0)
            return;
        var pgConn = await db.GetPostgresConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            "UPDATE media_blobs SET created_at = @ts WHERE id = ANY(@ids)", pgConn);
        cmd.Parameters.AddWithValue("ts", createdAt);
        cmd.Parameters.AddWithValue("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid,
            ids.ToArray());
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static string _blobLocation(Guid id)
        => $"{Resolver.DbStorageHandler.Prefix}:{id}";

    private static async Task<bool> _blobExistsAsync(AppDbContext db, Guid id, CancellationToken token)
    {
        var pgConn = await db.GetPostgresConnectionAsync(token);
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM media_blobs WHERE id = @id", pgConn);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    [Fact]
    public async Task TestGc_ListsAndDeletesOldOrphans()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);

        var a = await _insertBlobAsync(db, 1, 1, token);
        var b = await _insertBlobAsync(db, 2, 2, token);
        await _setBlobCreatedAtAsync(db, [a, b], now - TimeSpan.FromHours(2), token);

        var pgConn = await db.GetPostgresConnectionAsync(token);
        var candidates = await pgConn.ListOrphanedMediaBlobIdsAsync(cutoff, 500, token);
        Assert.Contains(a, candidates);
        Assert.Contains(b, candidates);

        var deleted = await pgConn.DeleteOrphanedMediaBlobsAsync([a, b], cutoff, token);
        Assert.Contains(a, deleted);
        Assert.Contains(b, deleted);
        Assert.False(await _blobExistsAsync(db, a, token));
        Assert.False(await _blobExistsAsync(db, b, token));
    }

    [Fact]
    public async Task TestGc_FreshOrphanIsNotListed()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);

        var fresh = await _insertBlobAsync(db, 3, 1, token);

        var pgConn = await db.GetPostgresConnectionAsync(token);
        var candidates = await pgConn.ListOrphanedMediaBlobIdsAsync(cutoff, 500, token);
        Assert.DoesNotContain(fresh, candidates);

        var deleted = await pgConn.DeleteOrphanedMediaBlobsAsync([fresh], cutoff, token);
        Assert.DoesNotContain(fresh, deleted);
        Assert.True(await _blobExistsAsync(db, fresh, token));
    }

    [Fact]
    public async Task TestGc_ReferencedBlobIsNotListed()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);
        var (_, user) = await _nextUserAsync(db, token);
        var uid = user.RequireUid();

        var referenced = await _insertBlobAsync(db, 4, 5, token);
        await _setBlobCreatedAtAsync(db, [referenced], now - TimeSpan.FromHours(2), token);
        var createResult = await db.CreateNewMediaAsync(uid, $"gc-ref-{_nextFileId}.a",
            new MObject("a/a", _blobLocation(referenced), 5), token);
        createResult.RequireSuccess(_logger, "create-media");

        var pgConn = await db.GetPostgresConnectionAsync(token);
        var candidates = await pgConn.ListOrphanedMediaBlobIdsAsync(cutoff, 500, token);
        Assert.DoesNotContain(referenced, candidates);

        var deleted = await pgConn.DeleteOrphanedMediaBlobsAsync([referenced], cutoff, token);
        Assert.DoesNotContain(referenced, deleted);
        Assert.True(await _blobExistsAsync(db, referenced, token));
    }

    [Fact]
    public async Task TestGc_DeleteRechecksOrphanStatus()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);
        var (_, user) = await _nextUserAsync(db, token);
        var uid = user.RequireUid();

        // list while the blob is still an orphan
        var blob = await _insertBlobAsync(db, 5, 3, token);
        await _setBlobCreatedAtAsync(db, [blob], now - TimeSpan.FromHours(2), token);
        var pgConn = await db.GetPostgresConnectionAsync(token);
        var candidates = await pgConn.ListOrphanedMediaBlobIdsAsync(cutoff, 500, token);
        Assert.Contains(blob, candidates);

        // a revision starts referencing it before the delete runs
        var createResult = await db.CreateNewMediaAsync(uid, $"gc-race-{_nextFileId}.a",
            new MObject("a/a", _blobLocation(blob), 3), token);
        createResult.RequireSuccess(_logger, "create-media");

        var deleted = await pgConn.DeleteOrphanedMediaBlobsAsync([blob], cutoff, token);
        Assert.DoesNotContain(blob, deleted);
        Assert.True(await _blobExistsAsync(db, blob, token));
    }

    #endregion
}
