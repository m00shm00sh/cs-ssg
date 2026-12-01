using Microsoft.Extensions.Logging;
using Npgsql;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;
using MObject = CsSsg.Src.Media.Object;

using CsSsg.Test.Post;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region blob garbage collection tests

    private Resolver _makeResolver()
        => new(Features.ParseFeatureFlagsString(Features.DbMediaStorage),
            _loggerFactory.CreateLogger<Resolver>());

    private static async Task<Guid> _insertBlobAsync(AppDbContext db, byte fill, long length, CancellationToken token)
    {
        await using var stream = new MemoryStream(Enumerable.Repeat(fill, (int)length).ToArray());
        var pgConn = await db.GetPostgresConnectionAsync(token);
        var id = Guid.CreateVersion7();
        var result = await pgConn.InsertMediaBlobAsync(id, stream, token);
        return result.Match(
            saved => saved,
            failure => throw new InvalidOperationException($"failed to insert blob: {failure}"));
    }

    private static Task _registerInflightAsync(AppDbContext db, string location, DateTime startedAt,
        InflightBlobState state, CancellationToken token)
        => db.RegisterInflightBlobAsync(location, state, startedAt, token);

    private static async Task<bool> _inflightExistsAsync(AppDbContext db, string location, CancellationToken token)
    {
        var pgConn = await db.GetPostgresConnectionAsync(token);
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM inflight_blobs WHERE location = @location", pgConn);
        cmd.Parameters.AddWithValue("location", location);
        return await cmd.ExecuteScalarAsync(token) is not null;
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

    private async Task<int> _sweepAsync(AppDbContext db, DateTime cutoff, CancellationToken token)
        => await MediaBlobGarbageCollector.CleanAsync(_makeResolver(), new StorageConnections(db), cutoff, 500,
            _logger, token);

    private Resolver _resolver => _makeResolver();

    [Fact]
    public async Task TestGc_DeletesOldPendingWrites()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);
        var startedAt = now - TimeSpan.FromHours(2);

        var a = await _insertBlobAsync(db, 1, 1, token);
        var b = await _insertBlobAsync(db, 2, 2, token);
        var aLocation = _blobLocation(a);
        var bLocation = _blobLocation(b);
        await _registerInflightAsync(db, aLocation, startedAt, InflightBlobState.PendingWrite, token);
        await _registerInflightAsync(db, bLocation, startedAt, InflightBlobState.PendingWrite, token);

        var deleted = await _sweepAsync(db, cutoff, token);
        Assert.True(deleted >= 2, $"expected at least 2 deletions, got {deleted}");
        Assert.False(await _blobExistsAsync(db, a, token));
        Assert.False(await _blobExistsAsync(db, b, token));
        Assert.False(await _inflightExistsAsync(db, aLocation, token));
        Assert.False(await _inflightExistsAsync(db, bLocation, token));
    }

    [Fact]
    public async Task TestGc_RetriesOldPendingDelete()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);

        var blob = await _insertBlobAsync(db, 3, 1, token);
        var location = _blobLocation(blob);
        await _registerInflightAsync(db, location, now - TimeSpan.FromHours(2),
            InflightBlobState.PendingDelete, token);

        await _sweepAsync(db, cutoff, token);
        Assert.False(await _blobExistsAsync(db, blob, token));
        Assert.False(await _inflightExistsAsync(db, location, token));
    }

    [Fact]
    public async Task TestGc_FreshInflightRecordIsNotListed()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);

        var fresh = await _insertBlobAsync(db, 4, 1, token);
        var location = _blobLocation(fresh);
        await _registerInflightAsync(db, location, DateTime.UtcNow, InflightBlobState.PendingWrite, token);

        await _sweepAsync(db, cutoff, token);
        Assert.True(await _blobExistsAsync(db, fresh, token));
        Assert.True(await _inflightExistsAsync(db, location, token));
    }

    [Fact]
    public async Task TestGc_ReferencedRecordIsClearedWithoutDeletingBlob()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);
        var (_, user) = await _nextUserAsync(db, token);
        var uid = user.RequireUid();

        var referenced = await _insertBlobAsync(db, 5, 5, token);
        var location = _blobLocation(referenced);
        await _registerInflightAsync(db, location, now - TimeSpan.FromHours(2),
            InflightBlobState.PendingWrite, token);
        var createResult = await db.CreateNewMediaAsync(uid, $"gc-ref-{_nextFileId}.a",
            new MObject("a/a", location, 5), token);
        createResult.RequireSuccess(_logger, "create-media");

        await _sweepAsync(db, cutoff, token);
        Assert.True(await _blobExistsAsync(db, referenced, token));
        Assert.False(await _inflightExistsAsync(db, location, token));
    }

    [Fact]
    public async Task TestGc_IgnoresBlobsWithoutJournalRecord()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);

        var unjournaled = await _insertBlobAsync(db, 6, 1, token);

        await _sweepAsync(db, cutoff, token);
        Assert.True(await _blobExistsAsync(db, unjournaled, token));
    }

    [Fact]
    public async Task TestListBlobs_RespectsOptionalCutoff()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromHours(1);

        var old = await _insertBlobAsync(db, 7, 1, token);
        var fresh = await _insertBlobAsync(db, 8, 1, token);
        await _setBlobCreatedAtAsync(db, [old], now - TimeSpan.FromHours(2), token);

        var conns = new StorageConnections(db);
        var listed = new List<string>();
        await foreach (var uri in _resolver.ListBlobsAsync(conns, cutoff, token))
            listed.Add(uri);

        Assert.Contains(_blobLocation(old), listed);
        Assert.DoesNotContain(_blobLocation(fresh), listed);
    }

    [Fact]
    public async Task TestListStaleInflightBlobs_PagesWithKeyset()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        // use a window well outside the timestamps of the other GC tests so these pages contain only these rows
        var startedAt = DateTime.UtcNow - TimeSpan.FromDays(2);
        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(1);

        var locations = Enumerable.Range(0, 5)
            .Select(_ => _blobLocation(Guid.CreateVersion7()))
            .ToArray();
        foreach (var location in locations)
            await _registerInflightAsync(db, location, startedAt, InflightBlobState.PendingWrite, token);

        // every row shares started_at, so the location tie-breaker drives the page boundary
        var seen = new List<string>();
        var cursorStartedAt = default(DateTime);
        var cursorLocation = string.Empty;
        while (true)
        {
            var page = await db.ListStaleInflightBlobsAsync(cutoff, cursorStartedAt, cursorLocation, 2, token);
            if (page.Count == 0)
                break;
            seen.AddRange(page.Select(r => r.Location));
            cursorStartedAt = page[^1].StartedAt;
            cursorLocation = page[^1].Location;
            Assert.True(seen.Count <= locations.Length,
                "keyset pagination returned too many rows; the cursor predicate is inconsistent with the ordering");
        }

        Assert.Equal(
            locations.OrderBy(l => l, StringComparer.Ordinal),
            seen.OrderBy(l => l, StringComparer.Ordinal));
    }

    #endregion
}
