using Microsoft.EntityFrameworkCore;
using Npgsql;

using CsSsg.Src.Db;
using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Db;

/// <summary>
/// Exercises the database-level metadata bookkeeping with direct SQL writes, i.e. writes that bypass the
/// application repositories. These are the paths that could previously miss pver and tag-history updates.
/// </summary>
public class MetadataTriggerTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public MetadataTriggerTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestDirectPostTagWrites_BumpPVerAndRecordHistory()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var slug = $"direct-post-tags-{postId:N}";
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {slug}, {userId})",
            TestContext.Current.CancellationToken);

        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO post_tags (post_id, tag) VALUES ({postId}, 'public')",
            TestContext.Current.CancellationToken);

        var afterInsert = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.PVer, p.NumberOfRevisions })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, afterInsert.PVer),
            () => Assert.Equal(2, afterInsert.NumberOfRevisions));

        var insertHistory = await _latestPostTagHistoryAsync(db, postId);
        Assert.Multiple(
            () => Assert.Equal(2, insertHistory.RevisionNumber),
            () => Assert.Null(insertHistory.AuthorId),
            () => Assert.Collection(insertHistory.Items,
                item => Assert.Equal((TagHistoryItemType.Add, "public"), item)));

        await db.Database.ExecuteSqlAsync(
            $"UPDATE post_tags SET tag = 'unlisted' WHERE post_id = {postId} AND tag = 'public'",
            TestContext.Current.CancellationToken);

        var afterUpdate = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.PVer, p.NumberOfRevisions })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(3, afterUpdate.PVer),
            () => Assert.Equal(3, afterUpdate.NumberOfRevisions));

        var updateHistory = await _latestPostTagHistoryAsync(db, postId);
        Assert.Multiple(
            () => Assert.Equal(3, updateHistory.RevisionNumber),
            () => Assert.Collection(updateHistory.Items,
                item => Assert.Equal((TagHistoryItemType.Add, "unlisted"), item),
                item => Assert.Equal((TagHistoryItemType.Del, "public"), item)));

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM post_tags WHERE post_id = {postId} AND tag = 'unlisted'",
            TestContext.Current.CancellationToken);

        var afterDelete = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.PVer, p.NumberOfRevisions })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(4, afterDelete.PVer),
            () => Assert.Equal(4, afterDelete.NumberOfRevisions));

        var deleteHistory = await _latestPostTagHistoryAsync(db, postId);
        Assert.Multiple(
            () => Assert.Equal(4, deleteHistory.RevisionNumber),
            () => Assert.Collection(deleteHistory.Items,
                item => Assert.Equal((TagHistoryItemType.Del, "unlisted"), item)));
    }

    [Fact]
    public async Task TestDirectMediaTagWrites_BumpPVerAndRecordHistory()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var mediaId = Guid.CreateVersion7();
        var slug = $"direct-media-tags-{mediaId:N}";
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media (id, slug, author_id) VALUES ({mediaId}, {slug}, {userId})",
            TestContext.Current.CancellationToken);

        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media_tags (media_id, tag) VALUES ({mediaId}, 'unlisted')",
            TestContext.Current.CancellationToken);

        var afterInsert = await db.Media.AsNoTracking()
            .Where(m => m.Id == mediaId)
            .Select(m => new { m.PVer, m.NumberOfRevisions })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, afterInsert.PVer),
            () => Assert.Equal(2, afterInsert.NumberOfRevisions));

        var insertHistory = await _latestMediaTagHistoryAsync(db, mediaId);
        Assert.Multiple(
            () => Assert.Equal(2, insertHistory.RevisionNumber),
            () => Assert.Null(insertHistory.AuthorId),
            () => Assert.Collection(insertHistory.Items,
                item => Assert.Equal((TagHistoryItemType.Add, "unlisted"), item)));

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM media_tags WHERE media_id = {mediaId} AND tag = 'unlisted'",
            TestContext.Current.CancellationToken);

        var afterDelete = await db.Media.AsNoTracking()
            .Where(m => m.Id == mediaId)
            .Select(m => new { m.PVer, m.NumberOfRevisions })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(3, afterDelete.PVer),
            () => Assert.Equal(3, afterDelete.NumberOfRevisions));

        var deleteHistory = await _latestMediaTagHistoryAsync(db, mediaId);
        Assert.Multiple(
            () => Assert.Equal(3, deleteHistory.RevisionNumber),
            () => Assert.Collection(deleteHistory.Items,
                item => Assert.Equal((TagHistoryItemType.Del, "unlisted"), item)));
    }

    [Fact]
    public async Task TestDirectAuthorChanges_BumpPVerWithoutAddingRevision()
    {
        await using var db = _contextFactory();
        var originalAuthorId = Guid.CreateVersion7();
        var newAuthorId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var mediaId = Guid.CreateVersion7();
        await _createUserAsync(db, originalAuthorId);
        await _createUserAsync(db, newAuthorId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {postId:N}, {originalAuthorId})",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media (id, slug, author_id) VALUES ({mediaId}, {mediaId:N}, {originalAuthorId})",
            TestContext.Current.CancellationToken);

        await db.Database.ExecuteSqlAsync(
            $"UPDATE posts SET author_id = {newAuthorId} WHERE id = {postId}",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE media SET author_id = {newAuthorId} WHERE id = {mediaId}",
            TestContext.Current.CancellationToken);

        var post = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.AuthorId, p.PVer, p.NumberOfRevisions })
            .SingleAsync(TestContext.Current.CancellationToken);
        var media = await db.Media.AsNoTracking()
            .Where(m => m.Id == mediaId)
            .Select(m => new { m.AuthorId, m.PVer, m.NumberOfRevisions })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(newAuthorId, post.AuthorId),
            () => Assert.Equal(2, post.PVer),
            () => Assert.Equal(1, post.NumberOfRevisions),
            () => Assert.Equal(newAuthorId, media.AuthorId),
            () => Assert.Equal(2, media.PVer),
            () => Assert.Equal(1, media.NumberOfRevisions));
    }

    [Fact]
    public async Task TestDirectUserRoleWrites_BumpPVerOncePerStatement()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);

        // one statement, multiple rows: pver advances once
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO user_roles (user_id, namespace, tag)
             VALUES ({userId}, 'view', 'alpha'), ({userId}, 'edit', 'beta')
             """,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, await _userPVerAsync(db, userId));

        await db.Database.ExecuteSqlAsync(
            $"UPDATE user_roles SET tag = 'gamma' WHERE user_id = {userId} AND namespace = 'edit' AND tag = 'beta'",
            TestContext.Current.CancellationToken);

        Assert.Equal(3, await _userPVerAsync(db, userId));

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM user_roles WHERE user_id = {userId}",
            TestContext.Current.CancellationToken);

        Assert.Equal(4, await _userPVerAsync(db, userId));
    }

    [Fact]
    public async Task TestDirectMetadataHistoryUpdates_AreRejected()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var mediaId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {postId:N}, {userId})",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media (id, slug, author_id) VALUES ({mediaId}, {mediaId:N}, {userId})",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO post_tags (post_id, tag) VALUES ({postId}, 'public')",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media_tags (media_id, tag) VALUES ({mediaId}, 'unlisted')",
            TestContext.Current.CancellationToken);

        var postHistoryId = await db.PostTagHistories.AsNoTracking()
            .Where(h => h.PostId == postId)
            .Select(h => h.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        var mediaHistoryId = await db.MediaTagHistories.AsNoTracking()
            .Where(h => h.MediaId == mediaId)
            .Select(h => h.Id)
            .SingleAsync(TestContext.Current.CancellationToken);

        await _assertUpdateRejectedAsync(db,
            $"UPDATE post_tag_history SET author_id = NULL WHERE id = {postHistoryId}");
        await _assertUpdateRejectedAsync(db,
            $"UPDATE post_tag_history_items SET tag = 'changed' WHERE hist = {postHistoryId}");
        await _assertUpdateRejectedAsync(db,
            $"UPDATE media_tag_history SET author_id = NULL WHERE id = {mediaHistoryId}");
        await _assertUpdateRejectedAsync(db,
            $"UPDATE media_tag_history_items SET tag = 'changed' WHERE hist = {mediaHistoryId}");
    }

    [Fact]
    public async Task TestDirectTagParentChanges_AreRejected()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var otherPostId = Guid.CreateVersion7();
        var mediaId = Guid.CreateVersion7();
        var otherMediaId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO posts (id, slug, author_id)
             VALUES ({postId}, {postId:N}, {userId}),
                    ({otherPostId}, {otherPostId:N}, {userId})
             """,
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO media (id, slug, author_id)
             VALUES ({mediaId}, {mediaId:N}, {userId}),
                    ({otherMediaId}, {otherMediaId:N}, {userId})
             """,
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO post_tags (post_id, tag) VALUES ({postId}, 'move')",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media_tags (media_id, tag) VALUES ({mediaId}, 'move')",
            TestContext.Current.CancellationToken);

        await _assertUpdateRejectedAsync(db,
            $"UPDATE post_tags SET post_id = {otherPostId} WHERE post_id = {postId} AND tag = 'move'");
        await _assertUpdateRejectedAsync(db,
            $"UPDATE media_tags SET media_id = {otherMediaId} WHERE media_id = {mediaId} AND tag = 'move'");

        var postTagParent = await db.PostTags.AsNoTracking()
            .Where(t => t.PostId == postId && t.Tag == "move")
            .Select(t => t.PostId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var mediaTagParent = await db.MediaTags.AsNoTracking()
            .Where(t => t.MediaId == mediaId && t.Tag == "move")
            .Select(t => t.MediaId)
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(postId, postTagParent),
            () => Assert.Equal(mediaId, mediaTagParent));
    }

    private static async Task _assertUpdateRejectedAsync(AppDbContext db, FormattableString sql)
    {
        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(sql,
                TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    private static Task _createUserAsync(AppDbContext db, Guid userId)
        => db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email, pass_v2) VALUES ({userId}, {$"{userId:N}@trigger.test"}, '')",
            TestContext.Current.CancellationToken);

    private static async Task<int> _userPVerAsync(AppDbContext db, Guid userId)
        => await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.PVer)
            .SingleAsync(TestContext.Current.CancellationToken);

    private static async Task<(int RevisionNumber, Guid? AuthorId, List<(TagHistoryItemType, string)> Items)>
        _latestPostTagHistoryAsync(AppDbContext db, Guid postId)
    {
        var history = await db.PostTagHistories.AsNoTracking()
            .Where(h => h.PostId == postId)
            .OrderByDescending(h => h.RevisionNumber)
            .Select(h => new
            {
                h.RevisionNumber,
                h.AuthorId,
                Items = h.Items
                    .OrderBy(i => i.Type)
                    .ThenBy(i => i.Tag)
                    .Select(i => new { i.Type, i.Tag })
                    .ToList()
            })
            .FirstAsync(TestContext.Current.CancellationToken);
        return (history.RevisionNumber, history.AuthorId,
            history.Items.Select(i => (i.Type, i.Tag)).ToList());
    }

    private static async Task<(int RevisionNumber, Guid? AuthorId, List<(TagHistoryItemType, string)> Items)>
        _latestMediaTagHistoryAsync(AppDbContext db, Guid mediaId)
    {
        var history = await db.MediaTagHistories.AsNoTracking()
            .Where(h => h.MediaId == mediaId)
            .OrderByDescending(h => h.RevisionNumber)
            .Select(h => new
            {
                h.RevisionNumber,
                h.AuthorId,
                Items = h.Items
                    .OrderBy(i => i.Type)
                    .ThenBy(i => i.Tag)
                    .Select(i => new { i.Type, i.Tag })
                    .ToList()
            })
            .FirstAsync(TestContext.Current.CancellationToken);
        return (history.RevisionNumber, history.AuthorId,
            history.Items.Select(i => (i.Type, i.Tag)).ToList());
    }
}
