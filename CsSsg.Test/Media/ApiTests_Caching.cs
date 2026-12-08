using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Media;
using SharedContent = CsSsg.Src.Post.SharedContent;
using Routing = CsSsg.Src.Media.Routing;

using CsSsg.Test.Post;
using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region location lookup caching tests

    [Fact]
    public async Task TestFetchMedia_AfterUpdate_UsesFreshLocation()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = (await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Prime the location cache");
        var firstFetch = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
                new StorageConnections(dbContext), _cache, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "first-fetch");
        await firstFetch.Item2.DisposeAsync();
        Assert.Equal(cType, firstFetch.Item1.ContentType);

        _logger.LogInformation("Update media");
        await using var stream2 = new RepeatingByteStream(2, 2);
        var cType2 = "xxx/bbb";
        var newFile = _makeMediaObject(cType2, stream2);
        (await MediaRouting.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2, false, cToken,
                new StorageConnections(dbContext), _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "update-media");

        _logger.LogInformation("Fetch media again");
        var secondFetch = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
                new StorageConnections(dbContext), _cache, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "second-fetch");
        await secondFetch.Item2.DisposeAsync();
        Assert.Equal(cType2, secondFetch.Item1.ContentType);
    }

    [Fact]
    public async Task TestFetchMedia_AfterOutOfBandMetadataDelete_UsesCachedLocation()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = (await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Prime the location cache");
        var firstFetch = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
                new StorageConnections(dbContext), _cache, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "first-fetch");
        await firstFetch.Item2.DisposeAsync();

        _logger.LogInformation("Delete the metadata row out-of-band so the cache is not invalidated");
        dbContext.ChangeTracker.Clear();
        await dbContext.Media
            .Where(m => m.Slug == slug)
            .ExecuteDeleteAsync(TestContext.Current.CancellationToken);

        _logger.LogInformation("Fetch media again; only the cached location can satisfy this");
        var secondFetch = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken,
                new StorageConnections(dbContext), _cache, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "cached-fetch");
        await secondFetch.Item2.DisposeAsync();
        Assert.Equal(cType, secondFetch.Item1.ContentType);
    }

    #endregion
}
