using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using LanguageExt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MoreLinq;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using RepositoryExtensions = CsSsg.Src.Post.RepositoryExtensions;
using static CsSsg.Src.Post.IManageCommand;
using IRevision = CsSsg.Src.Post.IRevisionWithAuthor;
using static CsSsg.Src.Post.RoutingExtensions;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;

using CsSsg.Test.Db;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.User;

namespace CsSsg.Test.Post;

public partial class ApiTests
{
    #region Comment test scaffolding

    private async Task<(Guid Uid, string Slug, Guid PostId)> _createCommentablePostAsync(
        AppDbContext dbContext, ILogger<Routing> rLogger, CancellationToken token)
    {
        var (_, user) = await _nextUserAsync(dbContext, token);
        var uid = user.RequireUid();
        var post = new Contents($"Comments {_nextPostId}", "# World");
        var slug = (await DoSubmitBlogEntryCreationAsync(post, uid, dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "create-post");
        var postId = await dbContext.Posts
            .Where(p => p.Slug == slug)
            .Select(p => p.Id)
            .SingleAsync(token);
        return (uid, slug, postId);
    }

    private async Task<Guid> _addCommentAsync(string slug, Guid uid, Guid postId, Guid? inReplyToId,
        string contents, AppDbContext dbContext, ILogger<Routing> rLogger, CancellationToken token)
        => (await DoSubmitCommentCreationAsync(slug, uid,
                new CommentRequest(postId, inReplyToId, uid, contents), false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "add-comment");

    private async Task _editCommentAsync(string slug, Guid uid, Guid commentId, string contents,
        AppDbContext dbContext, ILogger<Routing> rLogger, CancellationToken token)
    {
        (await DoSubmitCommentEditAsync(slug, uid, new CommentEditRequest(commentId, contents), false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "edit-comment");
    }

    private async Task<PostContents> _fetchPostContentsAsync(string slug, AppDbContext dbContext,
        CancellationToken token)
        => (await FetchMarkdownAsync(slug, new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, token))
            .RequireSuccess(_logger, "fetch-post");

    private async Task<IReadOnlyList<CommentRevision>> _fetchCommentRevisionsAsync(Guid commentId,
        AppDbContext dbContext, CancellationToken token)
        => (await DoGetRevisionsForCommentAsync(commentId, new RepositoryExtensions.ConcurrencyToken(),
                dbContext, _cache, token))
            .RequireSuccess(_logger, "fetch-comment-revisions")
            .ToList();

    #endregion

    #region Comment creation tests

    [Fact]
    public async Task TestCreateComment()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);

        var row = await dbContext.PostComments
            .Where(c => c.Id == commentId)
            .Select(c => new
            {
                c.PostId,
                c.InReplyToId,
                c.AuthorId,
                c.NumberOfRevisions,
                LatestContents = c.LatestContentRevision!.Contents,
            })
            .SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal(postId, row.PostId),
            () => Assert.Null(row.InReplyToId),
            () => Assert.Equal(uid, row.AuthorId),
            () => Assert.Equal(1, row.NumberOfRevisions),
            () => Assert.Equal("root", row.LatestContents)
        );

        var contents = await _fetchPostContentsAsync(slug, dbContext, token);
        var root = Assert.Single(contents.Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal(commentId, root.Id),
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(1, root.RevisionCount),
            () => Assert.Empty(root.Replies)
        );

        var revisions = await _fetchCommentRevisionsAsync(commentId, dbContext, token);
        var revision = Assert.Single(revisions);
        Assert.Multiple(
            () => Assert.Equal(1, revision.Number),
            () => Assert.Equal("root", revision.Contents)
        );
    }

    [Fact]
    public async Task TestCreateComment_FailsForMissingPost()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext, token);
        var uid = user.RequireUid();

        _logger.LogInformation("Add comment to a nonexistent post");
        var result = await DoSubmitCommentCreationAsync(IMPOSSIBLE_SLUG, uid,
            new CommentRequest(Guid.NewGuid(), null, uid, "root"), false,
            new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger, token);
        result.RequireFailure(_logger, "create-comment", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateComment_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger, token);

        _logger.LogInformation("Add comment with the stale PVer");
        var result = await DoSubmitCommentCreationAsync(slug, uid,
            new CommentRequest(postId, null, uid, "root"), false, cToken,
            dbContext, _cache, rLogger, token);
        result.RequireFailure(_logger, "create-comment", Failure.Conflict);
        Assert.Equal(0, await dbContext.PostComments.CountAsync(c => c.PostId == postId, token));
    }

    #endregion

    #region Comment update tests

    [Fact]
    public async Task TestCreateComment_ThenUpdateIt()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);

        var beforeEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        Assert.Equal("root", beforeEdit.LatestContents);

        _logger.LogInformation("Edit comment");
        await _editCommentAsync(slug, uid, commentId, "root edited", dbContext, rLogger, token);

        var row = await dbContext.PostComments
            .Where(c => c.Id == commentId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal(2, row.NumberOfRevisions),
            () => Assert.Equal("root edited", row.LatestContents)
        );

        var afterEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal("root edited", afterEdit.LatestContents),
            () => Assert.Equal(2, afterEdit.RevisionCount)
        );

        var revisions = await _fetchCommentRevisionsAsync(commentId, dbContext, token);
        Assert.Equal(2, revisions.Count);
        Assert.Multiple(
            () => Assert.Equal(2, revisions[0].Number),
            () => Assert.Equal("root edited", revisions[0].Contents),
            () => Assert.Equal(1, revisions[1].Number),
            () => Assert.Equal("root", revisions[1].Contents)
        );
    }

    [Fact]
    public async Task TestUpdateComment_FailsForNonexistent()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, _) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Edit a nonexistent comment");
        var result = await DoSubmitCommentEditAsync(slug, uid,
            new CommentEditRequest(Guid.NewGuid(), "edited"), false,
            new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger, token);
        result.RequireFailure(_logger, "edit-comment", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateComment_ThenUpdateIt_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger, token);

        _logger.LogInformation("Edit with the stale PVer");
        var result = await DoSubmitCommentEditAsync(slug, uid,
            new CommentEditRequest(commentId, "edited"), false, cToken,
            dbContext, _cache, rLogger, token);
        result.RequireFailure(_logger, "edit-comment", Failure.Conflict);

        var row = await dbContext.PostComments
            .Where(c => c.Id == commentId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal(1, row.NumberOfRevisions),
            () => Assert.Equal("root", row.LatestContents)
        );
    }

    #endregion

    #region Comment reply tests

    [Fact]
    public async Task TestCreateComment_ThenReply()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);

        var beforeReply = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        Assert.Empty(beforeReply.Replies);

        _logger.LogInformation("Reply to root comment");
        var replyId = await _addCommentAsync(slug, uid, postId, rootId, "reply", dbContext, rLogger, token);

        var rows = await dbContext.PostComments
            .Where(c => c.PostId == postId)
            .Select(c => new
            {
                c.Id,
                c.InReplyToId,
                c.NumberOfRevisions,
                LatestContents = c.LatestContentRevision!.Contents,
            })
            .ToListAsync(token);
        Assert.Equal(2, rows.Count);
        var rootRow = Assert.Single(rows, c => c.Id == rootId);
        var replyRow = Assert.Single(rows, c => c.Id == replyId);
        Assert.Multiple(
            () => Assert.Null(rootRow.InReplyToId),
            () => Assert.Equal("root", rootRow.LatestContents),
            () => Assert.Equal(1, rootRow.NumberOfRevisions),
            () => Assert.Equal(rootId, replyRow.InReplyToId),
            () => Assert.Equal("reply", replyRow.LatestContents),
            () => Assert.Equal(1, replyRow.NumberOfRevisions)
        );

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal(rootId, root.Id),
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal(rootId, reply.InReplyToId),
            () => Assert.Equal("reply", reply.LatestContents)
        );

        var replyRevisions = await _fetchCommentRevisionsAsync(replyId, dbContext, token);
        Assert.Equal("reply", Assert.Single(replyRevisions).Contents);
    }

    [Fact]
    public async Task TestCreateComment_ThenReply_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger, token);

        _logger.LogInformation("Reply with the stale PVer");
        var result = await DoSubmitCommentCreationAsync(slug, uid,
            new CommentRequest(postId, rootId, uid, "reply"), false, cToken,
            dbContext, _cache, rLogger, token);
        result.RequireFailure(_logger, "create-reply", Failure.Conflict);
        Assert.Equal(1, await dbContext.PostComments.CountAsync(c => c.PostId == postId, token));
    }

    #endregion

    #region Comment reply tests

    [Fact]
    public async Task TestCreateComment_ThenUpdateIt_ThenReply()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);

        _logger.LogInformation("Edit root comment");
        await _editCommentAsync(slug, uid, rootId, "root edited", dbContext, rLogger, token);

        var afterEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal("root edited", afterEdit.LatestContents),
            () => Assert.Empty(afterEdit.Replies)
        );

        _logger.LogInformation("Reply to the edited root comment");
        var replyId = await _addCommentAsync(slug, uid, postId, rootId, "reply", dbContext, rLogger, token);

        var rootRow = await dbContext.PostComments
            .Where(c => c.Id == rootId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(token);
        var replyRow = await dbContext.PostComments
            .Where(c => c.Id == replyId)
            .Select(c => new { c.InReplyToId, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal(2, rootRow.NumberOfRevisions),
            () => Assert.Equal("root edited", rootRow.LatestContents),
            () => Assert.Equal(rootId, replyRow.InReplyToId),
            () => Assert.Equal("reply", replyRow.LatestContents)
        );

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal("root edited", root.LatestContents),
            () => Assert.Equal(2, root.RevisionCount),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal("reply", reply.LatestContents)
        );

        var rootRevisions = await _fetchCommentRevisionsAsync(rootId, dbContext, token);
        Assert.Equal(2, rootRevisions.Count);
        Assert.Multiple(
            () => Assert.Equal("root edited", rootRevisions[0].Contents),
            () => Assert.Equal("root", rootRevisions[1].Contents)
        );
    }

    [Fact]
    public async Task TestCreateComment_ThenReply_ThenUpdateIt()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);

        _logger.LogInformation("Reply to root comment");
        var replyId = await _addCommentAsync(slug, uid, postId, rootId, "reply", dbContext, rLogger, token);

        var beforeEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        Assert.Equal("reply", Assert.Single(beforeEdit.Replies).LatestContents);

        _logger.LogInformation("Edit root comment after the reply");
        await _editCommentAsync(slug, uid, rootId, "root edited", dbContext, rLogger, token);

        var rootRow = await dbContext.PostComments
            .Where(c => c.Id == rootId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(token);
        var replyRow = await dbContext.PostComments
            .Where(c => c.Id == replyId)
            .Select(c => new { c.InReplyToId, c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal(2, rootRow.NumberOfRevisions),
            () => Assert.Equal("root edited", rootRow.LatestContents),
            () => Assert.Equal(rootId, replyRow.InReplyToId),
            () => Assert.Equal(1, replyRow.NumberOfRevisions),
            () => Assert.Equal("reply", replyRow.LatestContents)
        );

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal("root edited", root.LatestContents),
            () => Assert.Equal(2, root.RevisionCount),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal("reply", reply.LatestContents),
            () => Assert.Equal(1, reply.RevisionCount)
        );

        var rootRevisions = await _fetchCommentRevisionsAsync(rootId, dbContext, token);
        var replyRevisions = await _fetchCommentRevisionsAsync(replyId, dbContext, token);
        Assert.Multiple(
            () => Assert.Equal(["root edited", "root"], rootRevisions.Select(r => r.Contents)),
            () => Assert.Equal(["reply"], replyRevisions.Select(r => r.Contents))
        );
    }

    [Fact]
    public async Task TestCreateComment_ThenReply_ThenUpdateReply()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);

        _logger.LogInformation("Reply to root comment");
        var replyId = await _addCommentAsync(slug, uid, postId, rootId, "reply", dbContext, rLogger, token);

        var beforeEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        Assert.Equal("reply", Assert.Single(beforeEdit.Replies).LatestContents);

        _logger.LogInformation("Edit reply");
        await _editCommentAsync(slug, uid, replyId, "reply edited", dbContext, rLogger, token);

        var rootRow = await dbContext.PostComments
            .Where(c => c.Id == rootId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(token);
        var replyRow = await dbContext.PostComments
            .Where(c => c.Id == replyId)
            .Select(c => new { c.InReplyToId, c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal(1, rootRow.NumberOfRevisions),
            () => Assert.Equal("root", rootRow.LatestContents),
            () => Assert.Equal(rootId, replyRow.InReplyToId),
            () => Assert.Equal(2, replyRow.NumberOfRevisions),
            () => Assert.Equal("reply edited", replyRow.LatestContents)
        );

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(1, root.RevisionCount),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal("reply edited", reply.LatestContents),
            () => Assert.Equal(2, reply.RevisionCount)
        );

        var replyRevisions = await _fetchCommentRevisionsAsync(replyId, dbContext, token);
        Assert.Equal(2, replyRevisions.Count);
        Assert.Multiple(
            () => Assert.Equal(["reply edited", "reply"], replyRevisions.Select(r => r.Contents)),
            () => Assert.Equal([2, 1], replyRevisions.Select(r => r.Number))
        );
    }

    #endregion

    #region Comment redaction and deletion tests

    [Fact]
    public async Task TestCreateComment_ThenReplyEditRedactAndDelete_CascadesReplies()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext, token);
        var uid = user.RequireUid();

        var post = new Contents($"Comments {_nextPostId}", "# World");
        var slug = (await DoSubmitBlogEntryCreationAsync(post, uid, dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "create-post");
        var cToken = new RepositoryExtensions.ConcurrencyToken();
        var postId = await dbContext.Posts.Where(p => p.Slug == slug).Select(p => p.Id).SingleAsync(token);

        _logger.LogInformation("Create root comment and reply");
        var rootId = (await DoSubmitCommentCreationAsync(slug, uid,
                new CommentRequest(postId, null, uid, "root"), false, cToken,
                dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "create-root-comment");
        var replyId = (await DoSubmitCommentCreationAsync(slug, uid,
                new CommentRequest(postId, rootId, uid, "reply"), false, cToken,
                dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "create-reply");

        _logger.LogInformation("Fetch post and verify comment tree");
        var contents = (await dbContext.GetContentAsync(slug, cToken, token))
            .RequireSuccess(_logger, "fetch-post");
        var root = Assert.Single(contents.Comments.Roots);
        Assert.Equal(rootId, root.Id);
        Assert.Equal(replyId, Assert.Single(root.Replies).Id);

        _logger.LogInformation("Edit root comment and verify revision history");
        (await DoSubmitCommentEditAsync(slug, uid, new CommentEditRequest(rootId, "edited"), false, cToken,
                dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "edit-comment");
        var revisions = (await DoGetRevisionsForCommentAsync(rootId, cToken, dbContext, _cache, token))
            .RequireSuccess(_logger, "comment-revisions")
            .ToList();
        Assert.Equal(2, revisions.Count);
        Assert.Equal("edited", revisions[0].Contents);
        Assert.Equal("root", revisions[1].Contents);

        _logger.LogInformation("Redact root comment");
        (await DoSubmitRedactCommentAsync(slug, uid, rootId, false, cToken,
                dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "redact-comment");
        var redacted = (await DoGetRevisionsForCommentAsync(rootId, cToken, dbContext, _cache, token))
            .RequireSuccess(_logger, "redacted-revisions");
        Assert.Equal("[redacted]", redacted.First().Contents);

        _logger.LogInformation("Delete root comment; replies and revisions should cascade");
        (await DoDeleteCommentAsync(slug, uid, rootId, false, cToken, dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "delete-comment");
        Assert.Equal(0, await dbContext.PostComments.CountAsync(c => c.PostId == postId, token));
        Assert.Equal(0, await dbContext.PostCommentRevisions
            .CountAsync(r => r.CommentId == rootId || r.CommentId == replyId, token));
        var afterDelete = (await dbContext.GetContentAsync(slug, cToken, token))
            .RequireSuccess(_logger, "fetch-after-delete");
        Assert.Empty(afterDelete.Comments.Roots);
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);

        // prime both caches so deletion has to invalidate them
        var beforeDelete = Assert.Single((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        Assert.Equal(commentId, beforeDelete.Id);
        Assert.Single(await _fetchCommentRevisionsAsync(commentId, dbContext, token));

        _logger.LogInformation("Delete comment");
        (await DoDeleteCommentAsync(slug, uid, commentId, false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger, token))
            .RequireSuccess(_logger, "delete-comment");

        var remainingComments = await dbContext.PostComments.CountAsync(c => c.PostId == postId, token);
        var remainingRevisions = await dbContext.PostCommentRevisions
            .CountAsync(r => r.CommentId == commentId, token);
        Assert.Multiple(
            () => Assert.Equal(0, remainingComments),
            () => Assert.Equal(0, remainingRevisions)
        );
        Assert.Empty((await _fetchPostContentsAsync(slug, dbContext, token)).Comments.Roots);
        (await DoGetRevisionsForCommentAsync(commentId, new RepositoryExtensions.ConcurrencyToken(),
                dbContext, _cache, token))
            .RequireFailure(_logger, "fetch-deleted-comment-revisions", Failure.NotFound);
    }

    [Fact]
    public async Task TestDeleteComment_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, _) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Delete a nonexistent comment");
        var result = await DoDeleteCommentAsync(slug, uid, Guid.NewGuid(), false,
            new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger, token);
        result.RequireFailure(_logger, "delete-comment", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger, token);

        _logger.LogInformation("Delete with the stale PVer");
        var result = await DoDeleteCommentAsync(slug, uid, commentId, false, cToken,
            dbContext, _cache, rLogger, token);
        result.RequireFailure(_logger, "delete-comment", Failure.Conflict);
        Assert.Equal(1, await dbContext.PostComments.CountAsync(c => c.Id == commentId, token));
    }

    #endregion

    #region Comment revision tests

    [Fact]
    public async Task TestGetCommentRevisions_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;

        _logger.LogInformation("Fetch revisions for a nonexistent comment");
        var result = await DoGetRevisionsForCommentAsync(Guid.NewGuid(),
            new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, token);
        result.RequireFailure(_logger, "fetch-comment-revisions", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateComment_ThenGetCommentRevisions_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var token = CancellationToken.None;
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger, token);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger, token);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger, token);

        _logger.LogInformation("Fetch revisions with the stale PVer");
        var result = await DoGetRevisionsForCommentAsync(commentId, cToken, dbContext, _cache, token);
        result.RequireFailure(_logger, "fetch-comment-revisions", Failure.Conflict);
    }

    #endregion

}
