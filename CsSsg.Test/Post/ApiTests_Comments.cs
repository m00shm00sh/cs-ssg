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
using static CsSsg.Src.Post.FilterConfigurationExtensions;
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
        AppDbContext dbContext, ILogger<Routing> rLogger)
    {
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var post = new Contents($"Comments {_nextPostId}", "# World");
        var slug = (await DoSubmitBlogEntryCreationAsync(post, uid, dbContext, _cache, rLogger,
            TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-post");
        var postId = await dbContext.Posts
            .Where(p => p.Slug == slug)
            .Select(p => p.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        return (uid, slug, postId);
    }

    private async Task<Guid> _addCommentAsync(string slug, Guid uid, Guid postId, Guid? inReplyToId,
        string contents, AppDbContext dbContext, ILogger<Routing> rLogger)
        => (await DoSubmitCommentCreationAsync(slug, uid,
                new CommentRequest(postId, inReplyToId, uid, contents), false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "add-comment");

    private async Task _editCommentAsync(string slug, Guid uid, Guid commentId, string contents,
        AppDbContext dbContext, ILogger<Routing> rLogger)
    {
        (await DoSubmitCommentEditAsync(slug, uid, new CommentEditRequest(commentId, contents), false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "edit-comment");
    }

    private static readonly CommentsAccessContext _postOverrideCommentsAccess =
        new(UserId: null, PostGrantsEdit: true, IsCommentEditor: false);

    private async Task<PostContents> _fetchPostContentsAsync(string slug, AppDbContext dbContext)
        => (await FetchMarkdownAsync(slug, new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache,
                TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "fetch-post");

    private async Task<IReadOnlyList<CommentRevision>> _fetchCommentRevisionsAsync(string slug, Guid commentId,
        AppDbContext dbContext, CommentsAccessContext? accessContext = null)
        => (await DoGetRevisionsForCommentAsync(slug, commentId, accessContext ?? _postOverrideCommentsAccess,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache,
                TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "fetch-comment-revisions")
            .ToList();

    #endregion

    #region Comment creation tests

    [Fact]
    public async Task TestCreateComment()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);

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
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(postId, row.PostId),
            () => Assert.Null(row.InReplyToId),
            () => Assert.Equal(uid, row.AuthorId),
            () => Assert.Equal(1, row.NumberOfRevisions),
            () => Assert.Equal("root", row.LatestContents)
        );

        var contents = await _fetchPostContentsAsync(slug, dbContext);
        var root = Assert.Single(contents.Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal(commentId, root.Id),
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(1, root.RevisionCount),
            () => Assert.Empty(root.Replies)
        );

        var revisions = await _fetchCommentRevisionsAsync(slug, commentId, dbContext);
        var revision = Assert.Single(revisions);
        Assert.Multiple(
            () => Assert.Equal(1, revision.Number),
            () => Assert.Equal("root", revision.Contents)
        );
    }

    [Fact]
    public async Task TestCreateComment_BySlug_ThenReply()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, _) = await _createCommentablePostAsync(dbContext, rLogger);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Create a root comment through the slug-scoped helper");
        var rootId = (await DoSubmitCommentCreationAsync(slug, uid, inReplyToId: null, "root", false, cToken,
                dbContext, _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-root-comment");

        _logger.LogInformation("Reply through the slug-scoped helper");
        var replyId = (await DoSubmitCommentCreationAsync(slug, uid, rootId, "reply", false, cToken,
                dbContext, _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-reply");

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal(rootId, root.Id),
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(replyId, Assert.Single(root.Replies).Id),
            () => Assert.Equal("reply", root.Replies.Single().LatestContents)
        );
    }

    [Fact]
    public async Task TestCreateComment_FailsForMissingPost()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Add comment to a nonexistent post");
        var result = await DoSubmitCommentCreationAsync(IMPOSSIBLE_SLUG, uid,
            new CommentRequest(Guid.NewGuid(), null, uid, "root"), false,
            new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "create-comment", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateComment_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Add comment with the stale PVer");
        var result = await DoSubmitCommentCreationAsync(slug, uid,
            new CommentRequest(postId, null, uid, "root"), false, cToken,
            dbContext, _cache, rLogger, TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "create-comment", Failure.Conflict);
        Assert.Equal(0, await dbContext.PostComments.CountAsync(c => c.PostId == postId,
            TestContext.Current.CancellationToken));
    }

    #endregion

    #region Comment update tests

    [Fact]
    public async Task TestCreateComment_ThenUpdateIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);

        var beforeEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Equal("root", beforeEdit.LatestContents);

        _logger.LogInformation("Edit comment");
        await _editCommentAsync(slug, uid, commentId, "root edited", dbContext, rLogger);

        var row = await dbContext.PostComments
            .Where(c => c.Id == commentId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, row.NumberOfRevisions),
            () => Assert.Equal("root edited", row.LatestContents)
        );

        var afterEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal("root edited", afterEdit.LatestContents),
            () => Assert.Equal(2, afterEdit.RevisionCount)
        );

        var revisions = await _fetchCommentRevisionsAsync(slug, commentId, dbContext);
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
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, _) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Edit a nonexistent comment");
        var result = await DoSubmitCommentEditAsync(slug, uid,
            new CommentEditRequest(Guid.NewGuid(), "edited"), false,
            new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "edit-comment", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateComment_ThenUpdateIt_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Edit with the stale PVer");
        var result = await DoSubmitCommentEditAsync(slug, uid,
            new CommentEditRequest(commentId, "edited"), false, cToken,
            dbContext, _cache, rLogger, TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "edit-comment", Failure.Conflict);

        var row = await dbContext.PostComments
            .Where(c => c.Id == commentId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(TestContext.Current.CancellationToken);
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
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);

        var beforeReply = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Empty(beforeReply.Replies);

        _logger.LogInformation("Reply to root comment");
        var replyId = await _addCommentAsync(slug, uid, postId, rootId, "reply", dbContext, rLogger);

        var rows = await dbContext.PostComments
            .Where(c => c.PostId == postId)
            .Select(c => new
            {
                c.Id,
                c.InReplyToId,
                c.NumberOfRevisions,
                LatestContents = c.LatestContentRevision!.Contents,
            })
            .ToListAsync(TestContext.Current.CancellationToken);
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

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal(rootId, root.Id),
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal(rootId, reply.InReplyToId),
            () => Assert.Equal("reply", reply.LatestContents)
        );

        var replyRevisions = await _fetchCommentRevisionsAsync(slug, replyId, dbContext);
        Assert.Equal("reply", Assert.Single(replyRevisions).Contents);
    }

    [Fact]
    public async Task TestCreateComment_ThenReply_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Reply with the stale PVer");
        var result = await DoSubmitCommentCreationAsync(slug, uid,
            new CommentRequest(postId, rootId, uid, "reply"), false, cToken,
            dbContext, _cache, rLogger, TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "create-reply", Failure.Conflict);
        Assert.Equal(1, await dbContext.PostComments.CountAsync(c => c.PostId == postId,
            TestContext.Current.CancellationToken));
    }

    #endregion

    #region Comment reply tests

    [Fact]
    public async Task TestCreateComment_ThenUpdateIt_ThenReply()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);

        _logger.LogInformation("Edit root comment");
        await _editCommentAsync(slug, uid, rootId, "root edited", dbContext, rLogger);

        var afterEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal("root edited", afterEdit.LatestContents),
            () => Assert.Empty(afterEdit.Replies)
        );

        _logger.LogInformation("Reply to the edited root comment");
        var replyId = await _addCommentAsync(slug, uid, postId, rootId, "reply", dbContext, rLogger);

        var rootRow = await dbContext.PostComments
            .Where(c => c.Id == rootId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(TestContext.Current.CancellationToken);
        var replyRow = await dbContext.PostComments
            .Where(c => c.Id == replyId)
            .Select(c => new { c.InReplyToId, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, rootRow.NumberOfRevisions),
            () => Assert.Equal("root edited", rootRow.LatestContents),
            () => Assert.Equal(rootId, replyRow.InReplyToId),
            () => Assert.Equal("reply", replyRow.LatestContents)
        );

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal("root edited", root.LatestContents),
            () => Assert.Equal(2, root.RevisionCount),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal("reply", reply.LatestContents)
        );

        var rootRevisions = await _fetchCommentRevisionsAsync(slug, rootId, dbContext);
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
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);

        _logger.LogInformation("Reply to root comment");
        var replyId = await _addCommentAsync(slug, uid, postId, rootId, "reply", dbContext, rLogger);

        var beforeEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Equal("reply", Assert.Single(beforeEdit.Replies).LatestContents);

        _logger.LogInformation("Edit root comment after the reply");
        await _editCommentAsync(slug, uid, rootId, "root edited", dbContext, rLogger);

        var rootRow = await dbContext.PostComments
            .Where(c => c.Id == rootId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(TestContext.Current.CancellationToken);
        var replyRow = await dbContext.PostComments
            .Where(c => c.Id == replyId)
            .Select(c => new { c.InReplyToId, c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, rootRow.NumberOfRevisions),
            () => Assert.Equal("root edited", rootRow.LatestContents),
            () => Assert.Equal(rootId, replyRow.InReplyToId),
            () => Assert.Equal(1, replyRow.NumberOfRevisions),
            () => Assert.Equal("reply", replyRow.LatestContents)
        );

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal("root edited", root.LatestContents),
            () => Assert.Equal(2, root.RevisionCount),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal("reply", reply.LatestContents),
            () => Assert.Equal(1, reply.RevisionCount)
        );

        var rootRevisions = await _fetchCommentRevisionsAsync(slug, rootId, dbContext);
        var replyRevisions = await _fetchCommentRevisionsAsync(slug, replyId, dbContext);
        Assert.Multiple(
            () => Assert.Equal(["root edited", "root"], rootRevisions.Select(r => r.Contents)),
            () => Assert.Equal(["reply"], replyRevisions.Select(r => r.Contents))
        );
    }

    [Fact]
    public async Task TestCreateComment_ThenReply_ThenUpdateReply()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add root comment");
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);

        _logger.LogInformation("Reply to root comment");
        var replyId = await _addCommentAsync(slug, uid, postId, rootId, "reply", dbContext, rLogger);

        var beforeEdit = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Equal("reply", Assert.Single(beforeEdit.Replies).LatestContents);

        _logger.LogInformation("Edit reply");
        await _editCommentAsync(slug, uid, replyId, "reply edited", dbContext, rLogger);

        var rootRow = await dbContext.PostComments
            .Where(c => c.Id == rootId)
            .Select(c => new { c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(TestContext.Current.CancellationToken);
        var replyRow = await dbContext.PostComments
            .Where(c => c.Id == replyId)
            .Select(c => new { c.InReplyToId, c.NumberOfRevisions, LatestContents = c.LatestContentRevision!.Contents })
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(1, rootRow.NumberOfRevisions),
            () => Assert.Equal("root", rootRow.LatestContents),
            () => Assert.Equal(rootId, replyRow.InReplyToId),
            () => Assert.Equal(2, replyRow.NumberOfRevisions),
            () => Assert.Equal("reply edited", replyRow.LatestContents)
        );

        var root = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(1, root.RevisionCount),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal("reply edited", reply.LatestContents),
            () => Assert.Equal(2, reply.RevisionCount)
        );

        var replyRevisions = await _fetchCommentRevisionsAsync(slug, replyId, dbContext);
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
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        var post = new Contents($"Comments {_nextPostId}", "# World");
        var slug = (await DoSubmitBlogEntryCreationAsync(post, uid, dbContext, _cache, rLogger,
            TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-post");
        var cToken = new RepositoryExtensions.ConcurrencyToken();
        var postId = await dbContext.Posts.Where(p => p.Slug == slug).Select(p => p.Id).SingleAsync(
            TestContext.Current.CancellationToken);

        _logger.LogInformation("Create root comment and reply");
        var rootId = (await DoSubmitCommentCreationAsync(slug, uid,
                new CommentRequest(postId, null, uid, "root"), false, cToken,
                dbContext, _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-root-comment");
        var replyId = (await DoSubmitCommentCreationAsync(slug, uid,
                new CommentRequest(postId, rootId, uid, "reply"), false, cToken,
                dbContext, _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-reply");

        _logger.LogInformation("Fetch post and verify comment tree");
        var contents = (await dbContext.GetContentAsync(slug, cToken, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "fetch-post");
        var root = Assert.Single(contents.Comments.Roots);
        Assert.Equal(rootId, root.Id);
        Assert.Equal(replyId, Assert.Single(root.Replies).Id);

        _logger.LogInformation("Edit root comment and verify revision history");
        (await DoSubmitCommentEditAsync(slug, uid, new CommentEditRequest(rootId, "edited"), false, cToken,
                dbContext, _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "edit-comment");
        var revisions = (await DoGetRevisionsForCommentAsync(slug, rootId, _postOverrideCommentsAccess, cToken, dbContext,
                _cache, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "comment-revisions")
            .ToList();
        Assert.Equal(2, revisions.Count);
        Assert.Equal("edited", revisions[0].Contents);
        Assert.Equal("root", revisions[1].Contents);

        _logger.LogInformation("Redact root comment");
        (await DoSubmitRedactCommentAsync(slug, uid, rootId, false, cToken,
                dbContext, _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "redact-comment");
        var redacted = (await DoGetRevisionsForCommentAsync(slug, rootId, _postOverrideCommentsAccess, cToken,
                dbContext, _cache, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "redacted-revisions");
        Assert.Equal("[redacted]", redacted.First().Contents);

        _logger.LogInformation("Delete root comment; replies and revisions should cascade");
        (await DoDeleteCommentAsync(slug, uid, rootId, false, cToken, dbContext, _cache, rLogger,
            TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "delete-comment");
        Assert.Equal(0, await dbContext.PostComments.CountAsync(c => c.PostId == postId,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, await dbContext.PostCommentRevisions
            .CountAsync(r => r.CommentId == rootId || r.CommentId == replyId, TestContext.Current.CancellationToken));
        var afterDelete = (await dbContext.GetContentAsync(slug, cToken, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "fetch-after-delete");
        Assert.Empty(afterDelete.Comments.Roots);
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);

        // prime both caches so deletion has to invalidate them
        var beforeDelete = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Equal(commentId, beforeDelete.Id);
        Assert.Single(await _fetchCommentRevisionsAsync(slug, commentId, dbContext));

        _logger.LogInformation("Delete comment");
        (await DoDeleteCommentAsync(slug, uid, commentId, false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                    TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "delete-comment");

        var remainingComments = await dbContext.PostComments.CountAsync(c => c.PostId == postId,
            TestContext.Current.CancellationToken);
        var remainingRevisions = await dbContext.PostCommentRevisions
            .CountAsync(r => r.CommentId == commentId, TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(0, remainingComments),
            () => Assert.Equal(0, remainingRevisions)
        );
        Assert.Empty((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        (await DoGetRevisionsForCommentAsync(slug, commentId, _postOverrideCommentsAccess,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, TestContext.Current.CancellationToken))
            .RequireFailure(_logger, "fetch-deleted-comment-revisions", Failure.NotFound);
    }

    [Fact]
    public async Task TestDeleteComment_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, _) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Delete a nonexistent comment");
        var result = await DoDeleteCommentAsync(slug, uid, Guid.NewGuid(), false,
            new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "delete-comment", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Delete with the stale PVer");
        var result = await DoDeleteCommentAsync(slug, uid, commentId, false, cToken,
            dbContext, _cache, rLogger, TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "delete-comment", Failure.Conflict);
        Assert.Equal(1, await dbContext.PostComments.CountAsync(c => c.Id == commentId,
            TestContext.Current.CancellationToken));
    }

    #endregion

    #region Comment access tests

    [Fact]
    public async Task TestRedactedComment_HistoryIsRestrictedToEditors()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Create and redact a comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "secret", dbContext, rLogger);
        await _editCommentAsync(slug, uid, commentId, "secret edited", dbContext, rLogger);
        (await DoSubmitRedactCommentAsync(slug, uid, commentId, false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                    TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "redact-comment");

        _logger.LogInformation("Verify the redaction flag is persisted and materialized");
        var isRedacted = await dbContext.PostComments
            .Where(c => c.Id == commentId)
            .Select(c => c.IsRedacted)
            .SingleAsync(TestContext.Current.CancellationToken);
        var fetched = Assert.Single((await _fetchPostContentsAsync(slug, dbContext)).Comments.Roots);
        Assert.Multiple(
            () => Assert.True(isRedacted),
            () => Assert.True(fetched.IsRedacted),
            () => Assert.Equal(RepositoryExtensions.REDACTED_COMMENT_CONTENTS, fetched.LatestContents)
        );

        var cToken = new RepositoryExtensions.ConcurrencyToken();
        var otherId = Guid.NewGuid();
        var postOverride = new CommentsAccessContext(otherId, PostGrantsEdit: true, IsCommentEditor: false);
        var editor = new CommentsAccessContext(otherId, PostGrantsEdit: false, IsCommentEditor: true);
        var stranger = new CommentsAccessContext(otherId, PostGrantsEdit: false, IsCommentEditor: false);
        var author = new CommentsAccessContext(uid, PostGrantsEdit: false, IsCommentEditor: false);

        _logger.LogInformation("Prime the shared history cache as a post override");
        var primed = (await DoGetRevisionsForCommentAsync(slug, commentId, postOverride, cToken,
                dbContext, _cache, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "prime-redacted-history")
            .ToList();
        Assert.Equal(3, primed.Count);

        _logger.LogInformation("A comment editor may read the cached redacted history");
        var editorHistory = (await DoGetRevisionsForCommentAsync(slug, commentId, editor, cToken,
                dbContext, _cache, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "editor-redacted-history")
            .ToList();
        Assert.Equal(3, editorHistory.Count);

        _logger.LogInformation("The author and a stranger may not read redacted history");
        (await DoGetRevisionsForCommentAsync(slug, commentId, author, cToken, dbContext, _cache,
            TestContext.Current.CancellationToken))
            .RequireFailure(_logger, "author-redacted-history", Failure.NotPermitted);
        (await DoGetRevisionsForCommentAsync(slug, commentId, stranger, cToken, dbContext, _cache,
            TestContext.Current.CancellationToken))
            .RequireFailure(_logger, "stranger-redacted-history", Failure.NotPermitted);
    }

    [Fact]
    public async Task TestCheckCommentAccess_MatchesPerCommentPermissions()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        var postOverride = new CommentsAccessContext(Guid.NewGuid(), PostGrantsEdit: true, IsCommentEditor: false);
        var author = new CommentsAccessContext(uid, PostGrantsEdit: false, IsCommentEditor: false);
        var editor = new CommentsAccessContext(Guid.NewGuid(), PostGrantsEdit: false, IsCommentEditor: true);
        var stranger = new CommentsAccessContext(Guid.NewGuid(), PostGrantsEdit: false, IsCommentEditor: false);

        async Task<Option<Failure>> CheckAsync(CommentsAccessContext access, CommentAccessLevel required)
            => await CheckCommentAccessAsync(slug, commentId, required, access, cToken, dbContext,
                TestContext.Current.CancellationToken);

        _logger.LogInformation("A post write/full-control holder may do anything");
        foreach (var level in new[]
                 {
                     CommentAccessLevel.Read, CommentAccessLevel.Edit, CommentAccessLevel.Delete,
                     CommentAccessLevel.Redact
                 })
            Assert.True((await CheckAsync(postOverride, level)).IsNone);

        _logger.LogInformation("The author may edit, redact, and delete their own comment");
        foreach (var level in new[]
                 {
                     CommentAccessLevel.Read, CommentAccessLevel.Edit, CommentAccessLevel.Delete,
                     CommentAccessLevel.Redact
                 })
            Assert.True((await CheckAsync(author, level)).IsNone);

        _logger.LogInformation("A stranger may only read the comment");
        Assert.True((await CheckAsync(stranger, CommentAccessLevel.Read)).IsNone);
        Assert.True((await CheckAsync(stranger, CommentAccessLevel.Edit)).IsSome);
        Assert.True((await CheckAsync(stranger, CommentAccessLevel.Delete)).IsSome);
        Assert.True((await CheckAsync(stranger, CommentAccessLevel.Redact)).IsSome);

        _logger.LogInformation("A comment editor may edit but not delete or redact someone else's comment");
        Assert.True((await CheckAsync(editor, CommentAccessLevel.Edit)).IsNone);
        Assert.True((await CheckAsync(editor, CommentAccessLevel.Delete)).IsSome);
        Assert.True((await CheckAsync(editor, CommentAccessLevel.Redact)).IsSome);

        _logger.LogInformation("Redaction locks edits but leaves the author able to delete");
        (await DoSubmitRedactCommentAsync(slug, uid, commentId, false, cToken, dbContext, _cache, rLogger,
            TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "redact-comment");
        Assert.True((await CheckAsync(author, CommentAccessLevel.Edit)).IsSome);
        Assert.True((await CheckAsync(author, CommentAccessLevel.Redact)).IsSome);
        Assert.True((await CheckAsync(author, CommentAccessLevel.Delete)).IsNone);
        Assert.True((await CheckAsync(editor, CommentAccessLevel.Edit)).IsSome);
        Assert.True((await CheckAsync(postOverride, CommentAccessLevel.Edit)).IsNone);
    }

    [Fact]
    public async Task TestCommentOperations_AreScopedToTheirPost()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);
        var (_, otherSlug, _) = await _createCommentablePostAsync(dbContext, rLogger);
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Edit through the wrong post slug is rejected");
        (await DoSubmitCommentEditAsync(otherSlug, uid, new CommentEditRequest(commentId, "hijacked"), false,
                cToken, dbContext, _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireFailure(_logger, "edit-comment-wrong-post", Failure.NotFound);

        _logger.LogInformation("Revision history through the wrong post slug is rejected");
        (await DoGetRevisionsForCommentAsync(otherSlug, commentId, _postOverrideCommentsAccess, cToken, dbContext,
                _cache, TestContext.Current.CancellationToken))
            .RequireFailure(_logger, "revisions-wrong-post", Failure.NotFound);

        _logger.LogInformation("Access checks through the wrong post slug are rejected");
        var accessFailure = await CheckCommentAccessAsync(otherSlug, commentId, CommentAccessLevel.Read,
            _postOverrideCommentsAccess, cToken, dbContext, TestContext.Current.CancellationToken);
        Assert.Equal(Failure.NotFound, accessFailure.Match(f => f, () => (Failure?)null));

        _logger.LogInformation("Delete through the wrong post slug is rejected");
        (await DoDeleteCommentAsync(otherSlug, uid, commentId, false, cToken, dbContext, _cache, rLogger,
            TestContext.Current.CancellationToken))
            .RequireFailure(_logger, "delete-comment-wrong-post", Failure.NotFound);

        _logger.LogInformation("The comment is untouched and still reachable through its own post");
        var revisions = await _fetchCommentRevisionsAsync(slug, commentId, dbContext);
        Assert.Equal("root", Assert.Single(revisions).Contents);
    }

    [Fact]
    public async Task TestCreateComment_Reply_FailsWhenParentBelongsToAnotherPost()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);
        var (_, otherSlug, otherPostId) = await _createCommentablePostAsync(dbContext, rLogger);
        var rootId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);

        _logger.LogInformation("Reply to a comment owned by a different post is rejected");
        var result = await DoSubmitCommentCreationAsync(otherSlug, uid,
            new CommentRequest(otherPostId, rootId, uid, "cross-post reply"), false,
            new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "cross-post-reply", Failure.NotFound);
    }

    [Fact]
    public async Task TestCommentMutations_InvalidateIfModifiedSinceCache()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        var ifms = new IfModifiedSinceFilter(
            _loggerFactory.CreateLogger<IfModifiedSinceFilter>(), _cache, dbContext);
        var ifmsKey = $"ifms-post/{slug}";

        async Task PrimeAsync()
        {
            var mtime = await ifms.GetModifyTimeAsync(IfModifiedSinceConfig, slug,
                TestContext.Current.CancellationToken);
            Assert.True(mtime.IsSome);
            var cached = await _cache.TryGetAsync<DateTimeOffset?>(ifmsKey,
                token: TestContext.Current.CancellationToken);
            Assert.True(cached.HasValue);
        }

        async Task AssertInvalidatedAsync()
        {
            var cached = await _cache.TryGetAsync<DateTimeOffset?>(ifmsKey,
                token: TestContext.Current.CancellationToken);
            Assert.False(cached.HasValue);
        }

        _logger.LogInformation("Comment create invalidates IFMS");
        await PrimeAsync();
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);
        await AssertInvalidatedAsync();

        _logger.LogInformation("Comment edit invalidates IFMS");
        await PrimeAsync();
        await _editCommentAsync(slug, uid, commentId, "root edited", dbContext, rLogger);
        await AssertInvalidatedAsync();

        _logger.LogInformation("Comment redact invalidates IFMS");
        await PrimeAsync();
        (await DoSubmitRedactCommentAsync(slug, uid, commentId, false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                    TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "redact-comment");
        await AssertInvalidatedAsync();

        _logger.LogInformation("Comment delete invalidates IFMS");
        await PrimeAsync();
        (await DoDeleteCommentAsync(slug, uid, commentId, false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                    TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "delete-comment");
        await AssertInvalidatedAsync();
    }

    [Fact]
    public async Task TestPostChanges_InvalidateIfModifiedSinceCache()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        var post = new Contents($"Comments {_nextPostId}", "# World");
        var slug = (await DoSubmitBlogEntryCreationAsync(post, uid, dbContext, _cache, rLogger,
            TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "create-post");

        var ifms = new IfModifiedSinceFilter(
            _loggerFactory.CreateLogger<IfModifiedSinceFilter>(), _cache, dbContext);
        var ifmsKey = $"ifms-post/{slug}";

        async Task PrimeAsync()
        {
            var mtime = await ifms.GetModifyTimeAsync(IfModifiedSinceConfig, slug,
                TestContext.Current.CancellationToken);
            Assert.True(mtime.IsSome);
            var cached = await _cache.TryGetAsync<DateTimeOffset?>(ifmsKey,
                token: TestContext.Current.CancellationToken);
            Assert.True(cached.HasValue);
        }

        async Task AssertInvalidatedAsync()
        {
            var cached = await _cache.TryGetAsync<DateTimeOffset?>(ifmsKey,
                token: TestContext.Current.CancellationToken);
            Assert.False(cached.HasValue);
        }

        _logger.LogInformation("Ordinary content edit invalidates IFMS");
        await PrimeAsync();
        (await DoSubmitBlogEntryEditForNameAsync(slug, uid, new Contents("edited", "edited body"), false,
                new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache, rLogger,
                    TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "edit-post");
        await AssertInvalidatedAsync();

        _logger.LogInformation("Permission change invalidates IFMS");
        var cToken = new RepositoryExtensions.ConcurrencyToken();
        await PrimeAsync();
        (await DoSubmitChangeTagsForNameAsync(slug, uid,
                new SetTags(new PostTags(PostVisibility.Public)), cToken, dbContext, _cache, rLogger,
                    TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "change-tags");
        await AssertInvalidatedAsync();

        _logger.LogInformation("Author change invalidates IFMS");
        var (newAuthorEmail, _) = await _nextUserAsync(dbContext);
        var authorToken = new RepositoryExtensions.ConcurrencyToken(2);
        await PrimeAsync();
        (await DoSubmitSetAuthorForNameAsync(slug, uid, true, new SetAuthor(newAuthorEmail), authorToken,
                dbContext, _cache, rLogger, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "change-author");
        await AssertInvalidatedAsync();
    }

    #endregion

    #region Comment revision tests

    [Fact]
    public async Task TestGetCommentRevisions_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, slug, _) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Fetch revisions for a nonexistent comment");
        var result = await DoGetRevisionsForCommentAsync(slug, Guid.NewGuid(),
            _postOverrideCommentsAccess, new RepositoryExtensions.ConcurrencyToken(), dbContext, _cache,
                TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "fetch-comment-revisions", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateComment_ThenGetCommentRevisions_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (uid, slug, postId) = await _createCommentablePostAsync(dbContext, rLogger);

        _logger.LogInformation("Add comment");
        var commentId = await _addCommentAsync(slug, uid, postId, null, "root", dbContext, rLogger);
        var cToken = new RepositoryExtensions.ConcurrencyToken();

        _logger.LogInformation("Change post permissions to increment PVer");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Fetch revisions with the stale PVer");
        var result = await DoGetRevisionsForCommentAsync(slug, commentId, _postOverrideCommentsAccess, cToken,
            dbContext, _cache, TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "fetch-comment-revisions", Failure.Conflict);
    }

    #endregion

}
