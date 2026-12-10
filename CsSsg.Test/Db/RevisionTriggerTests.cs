using Microsoft.EntityFrameworkCore;
using Npgsql;

using CsSsg.Src.Db;
using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Db;

/// <summary>
/// Exercises the revision-table triggers with direct SQL writes, i.e. paths that bypass the application
/// repositories. Revision numbering, num_revs, and latest-revision pointers must stay consistent.
/// </summary>
public class RevisionTriggerTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public RevisionTriggerTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestDirectPostRevisionWrites_MaintainCountersAndLatestPointer()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var firstRevisionId = Guid.CreateVersion7();
        var secondRevisionId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {postId:N}, {userId})",
            TestContext.Current.CancellationToken);

        // one statement, two rows: the BEFORE trigger must number them consecutively
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_revisions (id, display_title, contents, author_id, post_id)
             VALUES ({firstRevisionId}, 'first', 'one', {userId}, {postId}),
                    ({secondRevisionId}, 'second', 'two', {userId}, {postId})
             """,
            TestContext.Current.CancellationToken);

        var post = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.NumberOfRevisions, p.LatestContentRevisionId })
            .SingleAsync(TestContext.Current.CancellationToken);
        var revisions = await db.PostRevisions.AsNoTracking()
            .Where(r => r.PostId == postId)
            .OrderBy(r => r.RevisionNumber)
            .Select(r => new { r.Id, r.RevisionNumber })
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, post.NumberOfRevisions),
            () => Assert.Equal(secondRevisionId, post.LatestContentRevisionId),
            () => Assert.Equal([1, 2], revisions.Select(r => r.RevisionNumber)),
            () => Assert.Equal([firstRevisionId, secondRevisionId], revisions.Select(r => r.Id)));

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM post_revisions WHERE id = {secondRevisionId}",
            TestContext.Current.CancellationToken);

        var afterDelete = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.NumberOfRevisions, p.LatestContentRevisionId })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, afterDelete.NumberOfRevisions),
            () => Assert.Equal(firstRevisionId, afterDelete.LatestContentRevisionId));
    }

    [Fact]
    public async Task TestDirectMediaRevisionWrites_MaintainCountersAndLatestPointer()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var mediaId = Guid.CreateVersion7();
        var firstRevisionId = Guid.CreateVersion7();
        var secondRevisionId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media (id, slug, author_id) VALUES ({mediaId}, {mediaId:N}, {userId})",
            TestContext.Current.CancellationToken);

        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO media_revisions
                 (id, content_length, content_type, location, author_id, media_id)
             VALUES ({firstRevisionId}, 1, 'text/plain', 'one', {userId}, {mediaId}),
                    ({secondRevisionId}, 2, 'text/plain', 'two', {userId}, {mediaId})
             """,
            TestContext.Current.CancellationToken);

        var medium = await db.Media.AsNoTracking()
            .Where(m => m.Id == mediaId)
            .Select(m => new { m.NumberOfRevisions, m.LatestContentRevisionId })
            .SingleAsync(TestContext.Current.CancellationToken);
        var revisions = await db.MediaRevisions.AsNoTracking()
            .Where(r => r.MediaId == mediaId)
            .OrderBy(r => r.RevisionNumber)
            .Select(r => new { r.Id, r.RevisionNumber })
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, medium.NumberOfRevisions),
            () => Assert.Equal(secondRevisionId, medium.LatestContentRevisionId),
            () => Assert.Equal([1, 2], revisions.Select(r => r.RevisionNumber)),
            () => Assert.Equal([firstRevisionId, secondRevisionId], revisions.Select(r => r.Id)));

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM media_revisions WHERE id = {secondRevisionId}",
            TestContext.Current.CancellationToken);

        var afterDelete = await db.Media.AsNoTracking()
            .Where(m => m.Id == mediaId)
            .Select(m => new { m.NumberOfRevisions, m.LatestContentRevisionId })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, afterDelete.NumberOfRevisions),
            () => Assert.Equal(firstRevisionId, afterDelete.LatestContentRevisionId));
    }

    [Fact]
    public async Task TestDirectCommentRevisionWrites_MaintainCountersAndLatestPointer()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var commentId = Guid.CreateVersion7();
        var firstRevisionId = Guid.CreateVersion7();
        var secondRevisionId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {postId:N}, {userId})",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO post_comments (id, post_id, author_id) VALUES ({commentId}, {postId}, {userId})",
            TestContext.Current.CancellationToken);

        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_comment_revisions (id, comment_id, contents)
             VALUES ({firstRevisionId}, {commentId}, 'one'),
                    ({secondRevisionId}, {commentId}, 'two')
             """,
            TestContext.Current.CancellationToken);

        var comment = await db.PostComments.AsNoTracking()
            .Where(c => c.Id == commentId)
            .Select(c => new { c.NumberOfRevisions, c.LatestContentRevisionId })
            .SingleAsync(TestContext.Current.CancellationToken);
        var revisions = await db.PostCommentRevisions.AsNoTracking()
            .Where(r => r.CommentId == commentId)
            .OrderBy(r => r.RevisionNumber)
            .Select(r => new { r.Id, r.RevisionNumber })
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, comment.NumberOfRevisions),
            () => Assert.Equal(secondRevisionId, comment.LatestContentRevisionId),
            () => Assert.Equal([1, 2], revisions.Select(r => r.RevisionNumber)),
            () => Assert.Equal([firstRevisionId, secondRevisionId], revisions.Select(r => r.Id)));

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM post_comment_revisions WHERE id = {secondRevisionId}",
            TestContext.Current.CancellationToken);

        var afterDelete = await db.PostComments.AsNoTracking()
            .Where(c => c.Id == commentId)
            .Select(c => new { c.NumberOfRevisions, c.LatestContentRevisionId })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, afterDelete.NumberOfRevisions),
            () => Assert.Equal(firstRevisionId, afterDelete.LatestContentRevisionId));
    }

    [Fact]
    public async Task TestDirectRevisionUpdates_AreRejected()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var mediaId = Guid.CreateVersion7();
        var commentId = Guid.CreateVersion7();
        var postRevisionId = Guid.CreateVersion7();
        var mediaRevisionId = Guid.CreateVersion7();
        var commentRevisionId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {postId:N}, {userId})",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media (id, slug, author_id) VALUES ({mediaId}, {mediaId:N}, {userId})",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO post_comments (id, post_id, author_id) VALUES ({commentId}, {postId}, {userId})",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_revisions (id, display_title, contents, post_id)
             VALUES ({postRevisionId}, 'title', 'contents', {postId})
             """,
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO media_revisions (id, content_length, content_type, location, media_id)
             VALUES ({mediaRevisionId}, 1, 'text/plain', 'immutable', {mediaId})
             """,
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_comment_revisions (id, comment_id, contents)
             VALUES ({commentRevisionId}, {commentId}, 'contents')
             """,
            TestContext.Current.CancellationToken);

        await _assertUpdateRejectedAsync(db,
            $"UPDATE post_revisions SET contents = 'changed' WHERE id = {postRevisionId}");
        await _assertUpdateRejectedAsync(db,
            $"UPDATE media_revisions SET content_type = 'changed' WHERE id = {mediaRevisionId}");
        await _assertUpdateRejectedAsync(db,
            $"UPDATE post_comment_revisions SET contents = 'changed' WHERE id = {commentRevisionId}");
    }

    private static async Task _assertUpdateRejectedAsync(AppDbContext db, FormattableString sql)
    {
        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(sql,
                TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    private static Task _createUserAsync(AppDbContext db, Guid userId)
    {
        var email = $"{userId:N}@revision-trigger.test";
        return db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email, pass_v2) VALUES ({userId}, {email}, '')",
            TestContext.Current.CancellationToken);
    }
}
