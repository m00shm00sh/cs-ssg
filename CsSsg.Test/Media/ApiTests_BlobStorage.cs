using Microsoft.Extensions.Logging;

using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;

using CsSsg.Test.Post;
using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region blob storage contract tests

    [Fact]
    public async Task TestInsertMediaBlob_Overwrite_ReturnsConflict()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var id = Guid.CreateVersion7();
        var pgConn = await db.GetPostgresConnectionAsync(token);

        await using (var first = new MemoryStream([1, 2, 3]))
        {
            var firstResult = await pgConn.InsertMediaBlobAsync(id, first, token);
            firstResult.RequireSuccess(_logger, "insert-blob-first");
        }

        await using (var second = new MemoryStream([4, 5, 6]))
        {
            var secondResult = await pgConn.InsertMediaBlobAsync(id, second, token);
            secondResult.RequireFailure(_logger, "insert-blob-overwrite", Failure.Conflict);
        }

        // the original contents must not have been replaced
        var fetched = await pgConn.FetchMediaBlobByIdAsync(id, token);
        var saved = fetched.RequireSuccess(_logger, "fetch-blob");
        await using (saved)
            Assert.Equal(new byte[] { 1, 2, 3 }, await saved.SaveToArrayAsync(token));
    }

    [Fact]
    public async Task TestSaveBlob_GeneratesKnownNameAndStores()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var resolver = new Resolver(Features.ParseFeatureFlagsString(Features.DbMediaStorage),
            _loggerFactory.CreateLogger<Resolver>());
        var data = new byte[] { 9, 8, 7 };
        await using var stream = new MemoryStream(data);

        var result = await resolver.SaveBlobAsync(new StorageConnections(db),
            new BlobStoreRequest(data.Length, "a/a"), stream, token);
        var location = result.RequireSuccess(_logger, "save-blob");

        var prefix = $"{Resolver.DbStorageHandler.Prefix}:";
        Assert.StartsWith(prefix, location);
        var id = Guid.Parse(location[prefix.Length..]);
        Assert.True(await _blobExistsAsync(db, id, token));
        Assert.True(await _inflightExistsAsync(db, location, token));

        var pgConn = await db.GetPostgresConnectionAsync(token);
        var fetched = await pgConn.FetchMediaBlobByIdAsync(id, token);
        var saved = fetched.RequireSuccess(_logger, "fetch-blob");
        await using (saved)
            Assert.Equal(data, await saved.SaveToArrayAsync(token));
    }

    #endregion
}
