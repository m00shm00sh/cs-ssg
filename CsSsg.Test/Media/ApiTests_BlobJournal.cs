using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.SharedTypes;
using MObject = CsSsg.Src.Media.Object;

using CsSsg.Test.Post;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region in-flight blob journal tests

    [Fact]
    public async Task TestCreateMedia_ClearsInflightWriteOnCommit()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var data = new byte[] { 1, 2, 3 };
        await using var stream = new MemoryStream(data);

        var saved = await _makeResolver().SaveBlobAsync(new StorageConnections(db),
            new BlobStoreRequest(data.Length, "a/a"), stream, token);
        var location = saved.RequireSuccess(_logger, "save-blob");
        Assert.True(await _inflightExistsAsync(db, location, token));

        var (_, user) = await _nextUserAsync(db, token);
        var createResult = await db.CreateNewMediaAsync(user.RequireUid(), $"journal-create-{_nextFileId}.a",
            new MObject("a/a", location, data.Length), token);
        createResult.RequireSuccess(_logger, "create-media");

        Assert.False(await _inflightExistsAsync(db, location, token));
    }

    [Fact]
    public async Task TestUpdateMedia_ClearsInflightWriteOnCommit()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var (_, user) = await _nextUserAsync(db, token);
        var uid = user.RequireUid();

        var initial = await _insertBlobAsync(db, 1, 4, token);
        var slug = $"journal-update-{_nextFileId}.a";
        var created = await db.CreateNewMediaAsync(uid, slug,
            new MObject("a/a", _blobLocation(initial), 4), token);
        created.RequireSuccess(_logger, "create-media");

        var data = new byte[] { 2, 2, 2, 2, 2 };
        await using var stream = new MemoryStream(data);
        var saved = await _makeResolver().SaveBlobAsync(new StorageConnections(db),
            new BlobStoreRequest(data.Length, "a/a"), stream, token);
        var location = saved.RequireSuccess(_logger, "save-blob");
        Assert.True(await _inflightExistsAsync(db, location, token));

        var cToken = new CsSsg.Src.Post.RepositoryExtensions.ConcurrencyToken();
        var update = await db.UpdateMediaObjectAsync(uid, slug,
            new MObject("a/a", location, data.Length), cToken, token);
        Assert.True(update.IsNone);

        Assert.False(await _inflightExistsAsync(db, location, token));
    }

    [Fact]
    public async Task TestDeleteMedia_RecordsAndClearsInflightDeletes()
    {
        await using var db = _contextFactory();
        var token = CancellationToken.None;
        var (_, user) = await _nextUserAsync(db, token);
        var uid = user.RequireUid();

        var blob = await _insertBlobAsync(db, 3, 3, token);
        var location = _blobLocation(blob);
        var slug = $"journal-delete-{_nextFileId}.a";
        var created = await db.CreateNewMediaAsync(uid, slug, new MObject("a/a", location, 3), token);
        created.RequireSuccess(_logger, "create-media");

        var cToken = new CsSsg.Src.Post.RepositoryExtensions.ConcurrencyToken();
        var deleteResult = await db.DeleteMediaAsync(uid, slug, cToken,
            _ => LanguageExt.Option<Failure>.None, token);
        var toDelete = deleteResult.RequireSuccess(_logger, "delete-media");
        Assert.Contains(location, toDelete);
        // the metadata delete transaction leaves a record for the storage step
        Assert.True(await _inflightExistsAsync(db, location, token));

        var handlerResults = (await _makeResolver()
            .DeleteBlobsAsync(new StorageConnections(db), toDelete, token)).ToList();
        await db.RemoveCompletedInflightBlobsAsync(handlerResults, token);

        Assert.False(await _blobExistsAsync(db, blob, token));
        Assert.False(await _inflightExistsAsync(db, location, token));
    }

    #endregion
}
