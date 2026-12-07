using System.Net;
using HtmlAgilityPack;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Post;
using static CsSsg.Src.Post.IManageCommand;

using CsSsg.Test.HtmlApi.Html;
using CsSsg.Test.HtmlApi.Http;
using static CsSsg.Test.HtmlApi.Http.RequestUtils;

namespace CsSsg.Test.HtmlApi.Post;

public partial class ApiTests
{
    #region comment scaffolding

    private static readonly string[] _allCommentActions = ["Edit", "Reply", "History", "Redact", "Delete"];

    private async Task<string> _createCommentablePostAsync(string session)
    {
        var response = await _client.PostProtectedFormAsync(
            "/blog/-new", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["title"] = $"Comments {_nextPostId}",
                ["contents"] = "# World"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location?.OriginalString.SlugName()
               ?? throw new InvalidOperationException("missing post slug in redirect");
    }

    private async Task<Guid> _createRootCommentAsync(string session, string slug, string contents)
    {
        var response = await _client.PostProtectedFormAsync(
            $"/blog/{slug}", $"/blog/{slug}/comments",
            new Dictionary<string, string>
            {
                ["contents"] = contents
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return _commentIdFromRedirect(response);
    }

    private async Task<Guid> _replyToCommentAsync(string session, string slug, Guid parentId, string contents)
    {
        var response = await _client.PostProtectedFormAsync(
            $"/blog/{slug}/comments/{parentId}/reply", $"/blog/{slug}/comments/{parentId}/reply",
            new Dictionary<string, string>
            {
                ["contents"] = contents
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return _commentIdFromRedirect(response);
    }

    private Task<HttpResponseMessage> _editCommentAsync(string session, string slug, Guid commentId,
        string contents, bool skipCsrf = false)
        => _client.PostProtectedFormAsync(
            $"/blog/{slug}/comments/{commentId}/edit", $"/blog/{slug}/comments/{commentId}/edit",
            new Dictionary<string, string>
            {
                ["contents"] = contents
            }, session, skipCsrf, token: TestContext.Current.CancellationToken);

    private Task<HttpResponseMessage> _redactCommentAsync(string session, string slug, Guid commentId,
        bool skipCsrf = false)
        => _client.PostProtectedFormAsync(
            $"/blog/{slug}", $"/blog/{slug}/comments/{commentId}/redact",
            new Dictionary<string, string>(), session, skipCsrf,
            token: TestContext.Current.CancellationToken);

    private Task<HttpResponseMessage> _deleteCommentAsync(string session, string slug, Guid commentId,
        bool confirm = true, bool skipCsrf = false)
        => _client.PostProtectedFormAsync(
            $"/blog/{slug}", $"/blog/{slug}/comments/{commentId}/delete",
            confirm
                ? new Dictionary<string, string> { ["cb_delete"] = "on" }
                : new Dictionary<string, string>(), session, skipCsrf,
            token: TestContext.Current.CancellationToken);

    /// <summary>
    /// Posts a comment form without requiring every submitted field to be rendered on the token page. This is
    /// used for permission-failure cases where the caller is not allowed to see the corresponding control.
    /// </summary>
    private async Task<HttpResponseMessage> _submitCommentFormAsync(string session, string getUri, string postUri,
        IEnumerable<KeyValuePair<string, string>> form, bool skipCsrf = false)
    {
        var page = await _client.GetWithOptionsAsync(getUri, new GetOptions { Cookie = session },
            token: TestContext.Current.CancellationToken);
        page.EnsureSuccessStatusCode();
        var (_, antiforgery) = await page.ParseAntiforgeryForm(
            skipCsrf ? null : "__RequestVerificationToken", TestContext.Current.CancellationToken);

        var pairs = form.ToList();
        if (!skipCsrf)
            pairs.Add(new KeyValuePair<string, string>("__RequestVerificationToken", antiforgery!.RequestToken!));

        var cookie = session;
        if (!skipCsrf && antiforgery?.CookieToken is not null)
            cookie = string.Join("; ", antiforgery.CookieToken, session);

        return await _client.PostFormAsync(postUri, new HeaderDictionary { ["Cookie"] = cookie }, pairs,
            TestContext.Current.CancellationToken);
    }

    private static Guid _commentIdFromRedirect(HttpResponseMessage response)
    {
        var location = response.Headers.Location?.OriginalString;
        Assert.NotNull(location);
        const string marker = "#comment-";
        var idx = location.LastIndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"missing comment anchor in '{location}'");
        return Guid.Parse(location[(idx + marker.Length)..]);
    }

    private static HtmlNode _requireComment(HtmlDocument doc, Guid commentId)
        => doc.DocumentNode.SelectSingleNode($"//li[@id='comment-{commentId}']")
           ?? throw new InvalidOperationException($"comment {commentId} not found");

    private static IReadOnlyCollection<string> _commentActionValues(HtmlDocument doc, Guid commentId)
        => _requireComment(doc, commentId)
               .SelectNodes("./div[@class='comment-actions']//input[@type='submit']")
               ?.Select(n => n.Attributes["value"]?.Value)
               .OfType<string>()
               .ToList()
           ?? [];

    #endregion

    #region comment creation and view tests

    [Fact]
    public async Task TestCreateComment_RequiresAuth()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);

        _logger.LogInformation("Attempt to comment anonymously");
        var response = await _client.PostEmptyAsync($"/blog/{slug}/comments", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenViewCommentTree()
    {
        var (author, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);

        _logger.LogInformation("Create root comment and reply");
        var rootId = await _createRootCommentAsync(session, slug, "root");
        var replyId = await _replyToCommentAsync(session, slug, rootId, "reply");

        var doc = await _getHtmlAsync($"/blog/{slug}", session);

        _logger.LogInformation("Verify the create form and comment tree");
        Assert.NotNull(doc.DocumentNode.SelectSingleNode(
            $"//section[@id='comments']/form[@action='/blog/{slug}/comments']"));
        Assert.NotNull(doc.DocumentNode.SelectSingleNode(
            "//section[@id='comments']/form//textarea[@name='contents']"));

        var root = _requireComment(doc, rootId);
        Assert.NotNull(root.SelectSingleNode($"./div[@class='comment-header']/b[.='{author.Email}']"));
        Assert.NotNull(root.SelectSingleNode("./div[@class='comment-contents' and contains(., 'root')]"));
        Assert.NotNull(root.SelectSingleNode($"./ul[@class='comment-replies']/li[@id='comment-{replyId}']"));
        Assert.NotNull(root.SelectSingleNode(
            $"./ul[@class='comment-replies']/li[@id='comment-{replyId}']/div[@class='comment-contents' and contains(., 'reply')]"));

        _logger.LogInformation("The author may perform every comment action");
        Assert.Equal(_allCommentActions.Order(), _commentActionValues(doc, rootId).Order());
        Assert.Equal(_allCommentActions.Order(), _commentActionValues(doc, replyId).Order());
    }

    [Fact]
    public async Task TestCreateComment_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);

        _logger.LogInformation("Attempt to comment without an antiforgery token");
        var response = await _submitCommentFormAsync(session, $"/blog/{slug}", $"/blog/{slug}/comments",
            new Dictionary<string, string> { ["contents"] = "root" }, skipCsrf: true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateComment_ThenViewPublicly_WithoutAuth_HidesMutationActions()
    {
        var (author, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "root");
        await _setVisibilityAsync(session, slug, PostVisibility.Public);

        _logger.LogInformation("View the public post anonymously");
        var doc = await _getHtmlAsync($"/blog/{slug}");

        Assert.NotNull(_requireComment(doc, commentId)
            .SelectSingleNode($"./div[@class='comment-header']/b[.='{author.Email}']"));
        Assert.NotNull(_requireComment(doc, commentId)
            .SelectSingleNode("./div[@class='comment-contents' and contains(., 'root')]"));

        _logger.LogInformation("Anonymous users may not create or mutate comments");
        Assert.Null(doc.DocumentNode.SelectSingleNode(
            $"//section[@id='comments']/form[@action='/blog/{slug}/comments']"));
        Assert.NotNull(doc.DocumentNode.SelectSingleNode(
            "//section[@id='comments']//a[contains(., 'Sign in to comment')]"));
        Assert.DoesNotContain("Edit", _commentActionValues(doc, commentId));
        Assert.DoesNotContain("Reply", _commentActionValues(doc, commentId));
        Assert.DoesNotContain("Redact", _commentActionValues(doc, commentId));
        Assert.DoesNotContain("Delete", _commentActionValues(doc, commentId));
        Assert.Contains("History", _commentActionValues(doc, commentId));
    }

    [Fact]
    public async Task TestAuthStateChange_ThenConditionalRefresh_RerendersCommentControls()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        await _setVisibilityAsync(session, slug, PostVisibility.Public);

        // Tag updates bump the post row's updated_at but not the latest content revision's, so edit the
        // contents afterwards to make the Last-Modified header a validator that matches the IFMS mtime.
        var edit = await _client.PostProtectedFormAsync(
            $"/blog/{slug}/edit", "name=submitButton".AsFormSubmitSelector(),
            new Dictionary<string, string>
            {
                ["title"] = $"Comments {_nextPostId}",
                ["contents"] = "# World"
            }, session, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, edit.StatusCode);

        var commentId = await _createRootCommentAsync(session, slug, "root");

        void AssertAnonymousControls(HtmlDocument doc)
        {
            Assert.Null(doc.DocumentNode.SelectSingleNode(
                $"//section[@id='comments']/form[@action='/blog/{slug}/comments']"));
            Assert.NotNull(doc.DocumentNode.SelectSingleNode(
                "//section[@id='comments']//a[contains(., 'Sign in to comment')]"));
            var actions = _commentActionValues(doc, commentId);
            Assert.DoesNotContain("Edit", actions);
            Assert.DoesNotContain("Reply", actions);
            Assert.DoesNotContain("Redact", actions);
            Assert.DoesNotContain("Delete", actions);
            Assert.Contains("History", actions);
        }

        _logger.LogInformation("Fetch the public post anonymously");
        var response = await _client.GetWithOptionsAsync($"/blog/{slug}",
            token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var anonymousLastModified = response.Content.Headers.LastModified;
        Assert.NotNull(anonymousLastModified);
        Assert.True(response.Headers.TryGetValues("Cache-Control", out var cacheControl));
        var cacheControlValue = cacheControl.Single();
        Assert.Contains("no-cache", cacheControlValue);
        Assert.True(cacheControlValue.Contains("private") || cacheControlValue.Contains("no-store"),
            $"expected a non-shared cache directive, got '{cacheControlValue}'");
        Assert.True(response.Headers.TryGetValues("Vary", out var vary));
        Assert.Contains("Cookie", vary.Single());
        AssertAnonymousControls(Loaders.LoadHtml(await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken)));

        _logger.LogInformation("Anonymous revalidation must re-render instead of returning 304");
        response = await _client.GetWithOptionsAsync($"/blog/{slug}", new GetOptions
        {
            IfModifiedSince = anonymousLastModified
        }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        _logger.LogInformation("Signing in with the anonymous validator shows the create form and actions");
        response = await _client.GetWithOptionsAsync($"/blog/{slug}", new GetOptions
        {
            Cookie = session,
            IfModifiedSince = anonymousLastModified
        }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var authenticatedLastModified = response.Content.Headers.LastModified;
        Assert.NotNull(authenticatedLastModified);
        var authenticated = Loaders.LoadHtml(await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken));
        Assert.NotNull(authenticated.DocumentNode.SelectSingleNode(
            $"//section[@id='comments']/form[@action='/blog/{slug}/comments']"));
        Assert.NotNull(authenticated.DocumentNode.SelectSingleNode(
            "//section[@id='comments']/form//textarea[@name='contents']"));
        Assert.Equal(_allCommentActions.Order(), _commentActionValues(authenticated, commentId).Order());

        _logger.LogInformation("Signing out with the authenticated validator hides the controls again");
        response = await _client.GetWithOptionsAsync($"/blog/{slug}", new GetOptions
        {
            IfModifiedSince = authenticatedLastModified
        }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertAnonymousControls(Loaders.LoadHtml(await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task TestCreateComment_ForMissingPost_ReturnsNotFound()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);

        _logger.LogInformation("Comment on a nonexistent post");
        var response = await _submitCommentFormAsync(session, $"/blog/{slug}", "/blog/missing-post/comments",
            new Dictionary<string, string> { ["contents"] = "root" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion

    #region comment edit view tests

    [Fact]
    public async Task TestCreateComment_ThenViewEditForm()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "root");

        _logger.LogInformation("Open the inline editor");
        var doc = await _getHtmlAsync($"/blog/{slug}/comments/{commentId}/edit", session);

        var form = _requireComment(doc, commentId)
            .SelectSingleNode($".//form[@action='/blog/{slug}/comments/{commentId}/edit']");
        Assert.NotNull(form);
        var textarea = form.SelectSingleNode(".//textarea[@name='contents']");
        Assert.NotNull(textarea);
        Assert.Equal("root", textarea.InnerText.Trim());
        Assert.NotNull(form.SelectSingleNode(".//input[@type='submit' and @value='Save']"));
    }

    [Fact]
    public async Task TestCreateComment_ThenEditIt()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "root");

        _logger.LogInformation("Edit the comment");
        var response = await _editCommentAsync(session, slug, commentId, "root edited");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(commentId, _commentIdFromRedirect(response));

        var doc = await _getHtmlAsync($"/blog/{slug}", session);
        Assert.NotNull(_requireComment(doc, commentId)
            .SelectSingleNode("./div[@class='comment-contents' and contains(., 'root edited')]"));

        _logger.LogInformation("Verify both revisions are listed newest first");
        var history = await _getHtmlAsync($"/blog/{slug}/comments/{commentId}/revisions", session);
        var entries = history.DocumentNode.SelectNodes("//ul[@class='comment-history']/li[@class='revision-entry']");
        Assert.NotNull(entries);
        Assert.Equal(2, entries.Count);
        Assert.NotNull(entries[0].SelectSingleNode(".//div[@class='revision-number' and contains(., 'Revision 2')]"));
        Assert.NotNull(entries[0].SelectSingleNode(".//div[@class='comment-contents' and contains(., 'root edited')]"));
        Assert.NotNull(entries[1].SelectSingleNode(".//div[@class='revision-number' and contains(., 'Revision 1')]"));
        Assert.NotNull(entries[1].SelectSingleNode(".//div[@class='comment-contents' and contains(., 'root')]"));
    }

    [Fact]
    public async Task TestCreateComment_ThenEditIt_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "root");

        var response = await _editCommentAsync(session, slug, commentId, "root edited", skipCsrf: true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateComment_ThenViewEditForm_RequiresAuth()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "root");

        var response = await _client.GetAsync($"/blog/{slug}/comments/{commentId}/edit",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #endregion

    #region comment reply view tests

    [Fact]
    public async Task TestCreateComment_ThenViewReplyForm_ThenReply()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var rootId = await _createRootCommentAsync(session, slug, "root");

        _logger.LogInformation("Open the on-demand reply form");
        var doc = await _getHtmlAsync($"/blog/{slug}/comments/{rootId}/reply", session);
        var root = _requireComment(doc, rootId);
        var form = root.SelectSingleNode($".//form[@action='/blog/{slug}/comments/{rootId}/reply']");
        Assert.NotNull(form);
        Assert.NotNull(form.SelectSingleNode(".//textarea[@name='contents']"));
        Assert.NotNull(form.SelectSingleNode(".//input[@type='submit' and @value='Reply']"));

        _logger.LogInformation("Submit the reply");
        var replyId = await _replyToCommentAsync(session, slug, rootId, "reply");

        doc = await _getHtmlAsync($"/blog/{slug}", session);
        var reply = _requireComment(doc, replyId);
        Assert.NotNull(reply.SelectSingleNode("./div[@class='comment-contents' and contains(., 'reply')]"));
        Assert.NotNull(_requireComment(doc, rootId)
            .SelectSingleNode($"./ul[@class='comment-replies']/li[@id='comment-{replyId}']"));
    }

    [Fact]
    public async Task TestCreateComment_ThenReply_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var rootId = await _createRootCommentAsync(session, slug, "root");

        var response = await _client.PostProtectedFormAsync(
            $"/blog/{slug}/comments/{rootId}/reply", $"/blog/{slug}/comments/{rootId}/reply",
            new Dictionary<string, string> { ["contents"] = "reply" }, session, skipCsrf: true,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateComment_ThenViewReplyForm_RequiresAuth()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var rootId = await _createRootCommentAsync(session, slug, "root");

        var response = await _client.GetAsync($"/blog/{slug}/comments/{rootId}/reply",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #endregion

    #region comment history tests

    [Fact]
    public async Task TestGetCommentHistory_ForMissingComment_ReturnsNotFound()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);

        var response = await _client.GetWithOptionsAsync($"/blog/{slug}/comments/{Guid.NewGuid()}/revisions",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestRedactedComment_HistoryIsRestrictedToThePostOwner()
    {
        var (_, ownerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerSession);
        await _setVisibilityAsync(ownerSession, slug, PostVisibility.Unlisted);
        var commentId = await _createRootCommentAsync(commenterSession, slug, "secret");

        _logger.LogInformation("Redact the comment as the post owner");
        var response = await _redactCommentAsync(ownerSession, slug, commentId);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        _logger.LogInformation("The post owner may read the redacted history");
        var doc = await _getHtmlAsync($"/blog/{slug}/comments/{commentId}/revisions", ownerSession);
        Assert.Contains("secret", doc.DocumentNode.InnerText);

        _logger.LogInformation("The author and anonymous readers may not");
        response = await _client.GetWithOptionsAsync($"/blog/{slug}/comments/{commentId}/revisions",
            new GetOptions { Cookie = commenterSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        response = await _client.GetAsync($"/blog/{slug}/comments/{commentId}/revisions",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    #region comment redaction and deletion tests

    [Fact]
    public async Task TestCreateComment_ThenRedactIt()
    {
        var (_, ownerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, authorSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerSession);
        await _setVisibilityAsync(ownerSession, slug, PostVisibility.Unlisted);
        var commentId = await _createRootCommentAsync(authorSession, slug, "secret");

        var response = await _redactCommentAsync(authorSession, slug, commentId);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(commentId, _commentIdFromRedirect(response));

        var doc = await _getHtmlAsync($"/blog/{slug}", authorSession);
        Assert.NotNull(_requireComment(doc, commentId)
            .SelectSingleNode("./div[@class='comment-redacted' and contains(., '[redacted]')]"));

        _logger.LogInformation("The redaction lock removes editing but leaves deletion available to the author");
        var actions = _commentActionValues(doc, commentId);
        Assert.DoesNotContain("Edit", actions);
        Assert.DoesNotContain("Redact", actions);
        Assert.DoesNotContain("History", actions);
        Assert.Contains("Delete", actions);
    }

    [Fact]
    public async Task TestCreateComment_ThenRedactIt_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "secret");

        var response = await _redactCommentAsync(session, slug, commentId, skipCsrf: true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt_RequiresConfirmation()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "root");

        var response = await _deleteCommentAsync(session, slug, commentId, confirm: false);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("delete not confirmed",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt_RequiresAntiforgery()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "root");

        var response = await _deleteCommentAsync(session, slug, commentId, skipCsrf: true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteIt_RemovesReplies()
    {
        var (_, ownerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerSession);
        await _setVisibilityAsync(ownerSession, slug, PostVisibility.Unlisted);
        var rootId = await _createRootCommentAsync(commenterSession, slug, "root");
        var replyId = await _replyToCommentAsync(commenterSession, slug, rootId, "reply");

        _logger.LogInformation("The post owner deletes another user's comment");
        var response = await _deleteCommentAsync(ownerSession, slug, rootId);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(rootId, _commentIdFromRedirect(response));

        var doc = await _getHtmlAsync($"/blog/{slug}", ownerSession);
        Assert.Null(doc.DocumentNode.SelectSingleNode($"//li[@id='comment-{rootId}']"));
        Assert.Null(doc.DocumentNode.SelectSingleNode($"//li[@id='comment-{replyId}']"));
        Assert.NotNull(doc.DocumentNode.SelectSingleNode(
            "//section[@id='comments']/div[contains(., 'No comments yet.')]"));
    }

    #endregion

    #region comment permission tests

    [Fact]
    public async Task TestCreatePost_ThenCommentByOtherUser_StrangerSeesReadOnlyActions()
    {
        var (_, ownerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, strangerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerSession);
        await _setVisibilityAsync(ownerSession, slug, PostVisibility.Unlisted);
        var commentId = await _createRootCommentAsync(commenterSession, slug, "root");

        var doc = await _getHtmlAsync($"/blog/{slug}", strangerSession);
        Assert.NotNull(_requireComment(doc, commentId)
            .SelectSingleNode("./div[@class='comment-contents' and contains(., 'root')]"));

        var actions = _commentActionValues(doc, commentId);
        Assert.DoesNotContain("Edit", actions);
        Assert.DoesNotContain("Redact", actions);
        Assert.DoesNotContain("Delete", actions);
        Assert.Contains("Reply", actions);
        Assert.Contains("History", actions);
    }

    [Fact]
    public async Task TestCreateComment_ThenEditByStranger_Fails()
    {
        var (_, ownerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, strangerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerSession);
        await _setVisibilityAsync(ownerSession, slug, PostVisibility.Unlisted);
        var commentId = await _createRootCommentAsync(commenterSession, slug, "root");

        _logger.LogInformation("A stranger cannot open the inline editor");
        var response = await _client.GetWithOptionsAsync($"/blog/{slug}/comments/{commentId}/edit",
            new GetOptions { Cookie = strangerSession }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        _logger.LogInformation("A stranger cannot submit an edit either");
        response = await _submitCommentFormAsync(strangerSession, $"/blog/{slug}",
            $"/blog/{slug}/comments/{commentId}/edit",
            new Dictionary<string, string> { ["contents"] = "hijacked" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var doc = await _getHtmlAsync($"/blog/{slug}", commenterSession);
        Assert.NotNull(_requireComment(doc, commentId)
            .SelectSingleNode("./div[@class='comment-contents' and contains(., 'root')]"));
    }

    [Fact]
    public async Task TestCreateComment_ThenRedactByStranger_Fails()
    {
        var (_, ownerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, strangerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerSession);
        await _setVisibilityAsync(ownerSession, slug, PostVisibility.Unlisted);
        var commentId = await _createRootCommentAsync(commenterSession, slug, "root");

        var response = await _submitCommentFormAsync(strangerSession, $"/blog/{slug}",
            $"/blog/{slug}/comments/{commentId}/redact", new Dictionary<string, string>());
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenDeleteByStranger_Fails()
    {
        var (_, ownerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, strangerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerSession);
        await _setVisibilityAsync(ownerSession, slug, PostVisibility.Unlisted);
        var commentId = await _createRootCommentAsync(commenterSession, slug, "root");

        var response = await _submitCommentFormAsync(strangerSession, $"/blog/{slug}",
            $"/blog/{slug}/comments/{commentId}/delete",
            new Dictionary<string, string> { ["cb_delete"] = "on" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestCreateComment_ThenEditByPostOwner_Succeeds()
    {
        var (_, ownerSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (_, commenterSession) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(ownerSession);
        await _setVisibilityAsync(ownerSession, slug, PostVisibility.Unlisted);
        var commentId = await _createRootCommentAsync(commenterSession, slug, "root");

        var response = await _editCommentAsync(ownerSession, slug, commentId, "moderated");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var doc = await _getHtmlAsync($"/blog/{slug}", commenterSession);
        Assert.NotNull(_requireComment(doc, commentId)
            .SelectSingleNode("./div[@class='comment-contents' and contains(., 'moderated')]"));
    }

    [Fact]
    public async Task TestCreateComment_ThenEditThroughWrongPost_Fails()
    {
        var (_, session) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slug = await _createCommentablePostAsync(session);
        var otherSlug = await _createCommentablePostAsync(session);
        var commentId = await _createRootCommentAsync(session, slug, "root");

        _logger.LogInformation("The inline editor is scoped to the comment's own post");
        var response = await _client.GetWithOptionsAsync($"/blog/{otherSlug}/comments/{commentId}/edit",
            new GetOptions { Cookie = session }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        _logger.LogInformation("Submitting through the wrong post is rejected");
        response = await _submitCommentFormAsync(session, $"/blog/{otherSlug}",
            $"/blog/{otherSlug}/comments/{commentId}/edit",
            new Dictionary<string, string> { ["contents"] = "hijacked" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        _logger.LogInformation("The comment is untouched through its own post");
        var doc = await _getHtmlAsync($"/blog/{slug}", session);
        Assert.NotNull(_requireComment(doc, commentId)
            .SelectSingleNode("./div[@class='comment-contents' and contains(., 'root')]"));
    }

    #endregion
}
