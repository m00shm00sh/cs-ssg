using System.Net;

using Microsoft.Extensions.Logging;

using CsSsg.Src.Post;
using static CsSsg.Src.Post.IManageCommand;

using CsSsg.Test.JsonApi.Http;
using static CsSsg.Test.JsonApi.Http.RequestUtils;

namespace CsSsg.Test.JsonApi.Post;

public partial class ApiTests
{
    #region comment scaffolding

    private async Task<string> _createCommentablePostAsync(string bearer)
    {
        var post = new Contents($"Comments {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", bearer, post,
            token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken)
               ?? throw new InvalidOperationException("missing post slug");
    }

    private async Task<Guid> _createRootCommentAsync(string bearer, string slug, string contents)
    {
        var response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slug}/comments", bearer,
            new CommentContents(contents), token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.ReadAsJsonAsync<Guid>(TestContext.Current.CancellationToken);
    }

    private async Task<Guid> _replyToCommentAsync(string bearer, string slug, Guid parentId, string contents)
    {
        var response = await _client.ApiPostJsonWithBearerAsync(
            $"/blog/{slug}/comments/{parentId}/reply", bearer, new CommentContents(contents),
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.ReadAsJsonAsync<Guid>(TestContext.Current.CancellationToken);
    }

    private Task<HttpResponseMessage> _editCommentAsync(string bearer, string slug, Guid commentId,
        string contents)
        => _client.ApiPutJsonWithBearerAsync($"/blog/{slug}/comments/{commentId}", bearer,
            new CommentContents(contents), token: TestContext.Current.CancellationToken);

    private Task<HttpResponseMessage> _redactCommentAsync(string bearer, string slug, Guid commentId)
        => _client.ApiPostEmptyWithBearerAsync($"/blog/{slug}/comments/{commentId}/redact", bearer,
            TestContext.Current.CancellationToken);

    private Task<HttpResponseMessage> _deleteCommentAsync(string bearer, string slug, Guid commentId)
        => _client.ApiDeleteWithBearerAsync($"/blog/{slug}/comments/{commentId}", bearer,
            TestContext.Current.CancellationToken);

    private async Task<List<CommentRevision>> _getCommentHistoryAsync(string? bearer, string slug,
        Guid commentId)
    {
        var response = await _client.ApiGetWithOptionsAsync($"/blog/{slug}/comments/{commentId}/revisions",
            new GetOptions { Bearer = bearer }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsJsonAsync<List<CommentRevision>>(TestContext.Current.CancellationToken)
               ?? [];
    }

    #endregion

    #region comment creation tests

    [Fact]
    public async Task TestCreateComment()
    {
        var (author, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);

        _logger.LogInformation("Create a root comment");
        var commentId = await _createRootCommentAsync(token, slug, "root");
        Assert.NotEqual(Guid.Empty, commentId);

        var contents = await _getPostContentsAsync(token, slug);
        var root = Assert.Single(contents.Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal(commentId, root.Id),
            () => Assert.Null(root.InReplyToId),
            () => Assert.Equal(author.Email, root.AuthorHandle),
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(1, root.RevisionCount),
            () => Assert.Empty(root.Replies)
        );
    }

    [Fact]
    public async Task TestCreateComment_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);

        var response = await _client.ApiPostJsonAsync($"/blog/{slug}/comments",
            new CommentContents("root"), token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ForMissingPost_ReturnsNotFound()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        var response = await _client.ApiPostJsonWithBearerAsync("/blog/missing-post/comments", token,
            new CommentContents("root"), token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenReply()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var rootId = await _createRootCommentAsync(token, slug, "root");

        _logger.LogInformation("Reply to the root comment");
        var replyId = await _replyToCommentAsync(token, slug, rootId, "reply");
        Assert.NotEqual(rootId, replyId);

        var contents = await _getPostContentsAsync(token, slug);
        var root = Assert.Single(contents.Comments.Roots);
        var reply = Assert.Single(root.Replies);
        Assert.Multiple(
            () => Assert.Equal(rootId, root.Id),
            () => Assert.Equal("root", root.LatestContents),
            () => Assert.Equal(replyId, reply.Id),
            () => Assert.Equal(rootId, reply.InReplyToId),
            () => Assert.Equal("reply", reply.LatestContents),
            () => Assert.Equal(1, reply.RevisionCount),
            () => Assert.Empty(reply.Replies)
        );
    }

    #endregion

    #region comment update tests

    [Fact]
    public async Task TestCreateComment_ThenEditIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var commentId = await _createRootCommentAsync(token, slug, "root");

        var response = await _editCommentAsync(token, slug, commentId, "root edited");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var root = Assert.Single((await _getPostContentsAsync(token, slug)).Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal("root edited", root.LatestContents),
            () => Assert.Equal(2, root.RevisionCount)
        );

        var history = await _getCommentHistoryAsync(token, slug, commentId);
        Assert.Equal(["root edited", "root"], history.Select(r => r.Contents));
        Assert.Equal([2, 1], history.Select(r => r.Number));
    }

    [Fact]
    public async Task TestCreateComment_ThenEditIt_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var commentId = await _createRootCommentAsync(token, slug, "root");

        var response = await _client.ApiPutJsonAsync($"/blog/{slug}/comments/{commentId}",
            new CommentContents("hijacked"), token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenEditMissing_Fails()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);

        var response = await _editCommentAsync(token, slug, Guid.NewGuid(), "edited");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenEditThroughWrongPost_Fails()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var otherSlug = await _createCommentablePostAsync(token);
        var commentId = await _createRootCommentAsync(token, slug, "root");

        _logger.LogInformation("Every comment operation is scoped to its own post");
        var response = await _editCommentAsync(token, otherSlug, commentId, "hijacked");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        response = await _client.ApiGetWithOptionsAsync(
            $"/blog/{otherSlug}/comments/{commentId}/revisions",
            new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        response = await _redactCommentAsync(token, otherSlug, commentId);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        response = await _deleteCommentAsync(token, otherSlug, commentId);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        _logger.LogInformation("The comment is untouched through its own post");
        var root = Assert.Single((await _getPostContentsAsync(token, slug)).Comments.Roots);
        Assert.Equal("root", root.LatestContents);
        Assert.Equal(1, root.RevisionCount);
    }

    [Fact]
    public async Task TestCreateComment_Reply_FailsWhenParentBelongsToAnotherPost()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var otherSlug = await _createCommentablePostAsync(token);
        var rootId = await _createRootCommentAsync(token, slug, "root");

        var response = await _client.ApiPostJsonWithBearerAsync(
            $"/blog/{otherSlug}/comments/{rootId}/reply", token, new CommentContents("cross-post reply"),
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion

    #region comment redaction and deletion tests

    [Fact]
    public async Task TestCreateComment_ThenRedactIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var commentId = await _createRootCommentAsync(token, slug, "secret");

        var response = await _redactCommentAsync(token, slug, commentId);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var root = Assert.Single((await _getPostContentsAsync(token, slug)).Comments.Roots);
        Assert.Equal("[redacted]", root.LatestContents);

        _logger.LogInformation("The post owner may still read the redacted history");
        var history = await _getCommentHistoryAsync(token, slug, commentId);
        Assert.Equal(["[redacted]", "secret"], history.Select(r => r.Contents));
    }

    [Fact]
    public async Task TestCreateComment_ThenRedactIt_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var commentId = await _createRootCommentAsync(token, slug, "secret");

        var response = await _client.ApiPostJsonAsync($"/blog/{slug}/comments/{commentId}/redact",
            new CommentContents("unused"), token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var commentId = await _createRootCommentAsync(token, slug, "root");

        var response = await _deleteCommentAsync(token, slug, commentId);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Empty((await _getPostContentsAsync(token, slug)).Comments.Roots);

        response = await _client.ApiGetWithOptionsAsync($"/blog/{slug}/comments/{commentId}/revisions",
            new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);
        var commentId = await _createRootCommentAsync(token, slug, "root");

        var response = await _client.ApiDeleteAsync($"/blog/{slug}/comments/{commentId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteMissing_Fails()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(token);

        var response = await _deleteCommentAsync(token, slug, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion

    #region comment permission tests

    [Fact]
    public async Task TestCreatePost_ThenCommentByOtherUser_Permissions()
    {
        var (_, ownerToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, strangerToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerToken);
        await _setVisibilityAsync(ownerToken, slug, PostVisibility.Unlisted);
        var rootId = await _createRootCommentAsync(commenterToken, slug, "root");

        _logger.LogInformation("A stranger may read but not edit, redact, or delete another user's comment");
        var response = await _client.ApiGetWithOptionsAsync($"/blog/{slug}",
            new GetOptions { Bearer = strangerToken }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(await response.ReadAsJsonAsync<PostContents>(TestContext.Current.CancellationToken));

        response = await _editCommentAsync(strangerToken, slug, rootId, "hijacked");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        response = await _redactCommentAsync(strangerToken, slug, rootId);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        response = await _deleteCommentAsync(strangerToken, slug, rootId);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        _logger.LogInformation("A reader may still reply to the comment");
        var replyId = await _replyToCommentAsync(strangerToken, slug, rootId, "stranger reply");

        _logger.LogInformation("The post owner may moderate the comment and delete another user's reply");
        response = await _editCommentAsync(ownerToken, slug, rootId, "moderated");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        response = await _redactCommentAsync(ownerToken, slug, rootId);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        response = await _deleteCommentAsync(ownerToken, slug, replyId);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var root = Assert.Single((await _getPostContentsAsync(commenterToken, slug)).Comments.Roots);
        Assert.Multiple(
            () => Assert.Equal("[redacted]", root.LatestContents),
            () => Assert.Empty(root.Replies)
        );
    }

    [Fact]
    public async Task TestCreateComment_OnPrivatePostByAnotherUser_Fails()
    {
        var (_, ownerToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, strangerToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerToken);

        var response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slug}/comments", strangerToken,
            new CommentContents("root"), token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestRedactedComment_HistoryIsRestrictedToThePostOwner()
    {
        var (_, ownerToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerToken);
        await _setVisibilityAsync(ownerToken, slug, PostVisibility.Unlisted);
        var commentId = await _createRootCommentAsync(commenterToken, slug, "secret");

        var response = await _redactCommentAsync(ownerToken, slug, commentId);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("The post owner may read the redacted history");
        var history = await _getCommentHistoryAsync(ownerToken, slug, commentId);
        Assert.Equal(["[redacted]", "secret"], history.Select(r => r.Contents));

        _logger.LogInformation("The author and anonymous readers may not");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slug}/comments/{commentId}/revisions",
            new GetOptions { Bearer = commenterToken }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slug}/comments/{commentId}/revisions",
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestRedactedComment_HistoryIsReadableByCommentEditors()
    {
        var (_, ownerToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, editorToken) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerToken);
        await _setVisibilityAsync(ownerToken, slug, PostVisibility.Public);
        var commentId = await _createRootCommentAsync(commenterToken, slug, "secret");

        var response = await _redactCommentAsync(ownerToken, slug, commentId);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Any user with the default public edit-comment role may read redacted history");
        var history = await _getCommentHistoryAsync(editorToken, slug, commentId);
        Assert.Equal(["[redacted]", "secret"], history.Select(r => r.Contents));
    }

    #endregion
}
