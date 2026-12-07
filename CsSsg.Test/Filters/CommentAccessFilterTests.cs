using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.User;

namespace CsSsg.Test.Filters;

public class CommentAccessFilterTests
{
    private static readonly Guid _authorId = Guid.NewGuid();
    private static readonly Guid _otherId = Guid.NewGuid();

    private readonly ILoggerFactory _loggerFactory;

    public CommentAccessFilterTests(ITestOutputHelper outputHelper)
    {
        _loggerFactory = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper));
    }

    public static IList<object?[]> AccessLevelData()
        =>
        [
            // [ context, is redacted, expected flags ]
            [new CommentsAccessContext(_otherId, PostGrantsEdit: true, IsCommentEditor: false), true,
                CommentAccessLevel.All],
            [new CommentsAccessContext(_authorId, PostGrantsEdit: false, IsCommentEditor: false), false,
                CommentAccessLevel.All],
            [new CommentsAccessContext(_authorId, PostGrantsEdit: false, IsCommentEditor: false), true,
                CommentAccessLevel.Read | CommentAccessLevel.Delete],
            [new CommentsAccessContext(_otherId, PostGrantsEdit: false, IsCommentEditor: true), false,
                CommentAccessLevel.Read | CommentAccessLevel.Edit],
            [new CommentsAccessContext(_otherId, PostGrantsEdit: false, IsCommentEditor: true), true,
                CommentAccessLevel.Read],
            [new CommentsAccessContext(_otherId, PostGrantsEdit: false, IsCommentEditor: false), false,
                CommentAccessLevel.Read],
            [new CommentsAccessContext(_otherId, PostGrantsEdit: false, IsCommentEditor: false), true,
                CommentAccessLevel.Read],
        ];

    [Theory]
    [MemberData(nameof(AccessLevelData))]
    public void TestCommentAccessMatrix(CommentsAccessContext context, bool isRedacted,
        CommentAccessLevel expected)
        => Assert.Equal(expected, context.GetAccessLevel(_authorId, isRedacted));

    [Theory]
    [InlineData(false, null, false, true)] // non-redacted: post read governs
    [InlineData(true, null, false, false)] // redacted, non-editor: denied
    [InlineData(true, null, true, true)] // redacted, comment editor: allowed
    [InlineData(true, true, false, true)] // redacted, post override: allowed
    public void TestCommentHistoryAccess(bool isRedacted, bool? postGrantsEdit, bool isEditor,
        bool expected)
    {
        var context = new CommentsAccessContext(
            isRedacted && postGrantsEdit is null ? _authorId : _otherId,
            PostGrantsEdit: postGrantsEdit ?? false,
            IsCommentEditor: isEditor);
        Assert.Equal(expected, context.CanReadHistory(_authorId, isRedacted));
    }

    [Fact]
    public async Task TestCommentsFilter_DerivesContextFromPostAccessAndTags()
    {
        var user = new Src.User.RepositoryExtensions.UserClaims(_otherId, [
            (RoleNamespace.View, "public"),
            (RoleNamespace.EditComment, "public"),
            (RoleNamespace.EditComment, "private")
        ]).ToIdentity();
        var (http, context) = _makeFilterContext(user);
        http.SetAccessLevel(AccessLevel.Read);
        http.SetTags(["public"]);

        var config = new CommentsAccessPermissionFilterConfigurator("unittest.comments",
            CommentsAccessPermissionsLevelExtensions.GetAccessContextAsync);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));

        var filter = new CommentsAccessPermissionFilter(
            _loggerFactory.CreateLogger<CommentsAccessPermissionFilter>());
        var called = false;
        var result = await filter.InvokeAsync(context, c =>
        {
            called = true;
            var access = c.HttpContext.RequireCommentsAccessContext();
            Assert.Multiple(
                () => Assert.Equal(_otherId, access.UserId),
                () => Assert.False(access.PostGrantsEdit),
                () => Assert.True(access.IsCommentEditor)
            );
            return ValueTask.FromResult<object?>(TypedResults.Ok());
        });

        Assert.Multiple(
            () => Assert.True(called),
            () => Assert.IsType<Ok>(result)
        );
    }

    [Fact]
    public async Task TestCommentsFilter_NullTagsAreTreatedAsEmpty()
    {
        var user = new Src.User.RepositoryExtensions.UserClaims(_otherId, [
            (RoleNamespace.EditComment, "public")
        ]).ToIdentity();
        var (http, _) = _makeFilterContext(user);
        http.SetAccessLevel(AccessLevel.Read);
        http.SetTags(null!);

        var access = await CommentsAccessPermissionsLevelExtensions.GetAccessContextAsync(
            http, user, AccessLevel.Read, TestContext.Current.CancellationToken);

        Assert.False(access.IsCommentEditor);
    }

    [Fact]
    public async Task TestCommentsFilter_MissingPostAccessLevelThrows()
    {
        var user = new Src.User.RepositoryExtensions.UserClaims(_otherId, []).ToIdentity();
        var (_, context) = _makeFilterContext(user);

        var config = new CommentsAccessPermissionFilterConfigurator("unittest.comments",
            CommentsAccessPermissionsLevelExtensions.GetAccessContextAsync);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));

        var filter = new CommentsAccessPermissionFilter(
            _loggerFactory.CreateLogger<CommentsAccessPermissionFilter>());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await filter.InvokeAsync(context, _ => ValueTask.FromResult<object?>(TypedResults.Ok())));
        Assert.Contains("ContentAccessPermissionFilter", exception.Message);
    }

    [Fact]
    public async Task TestCommentsFilter_PostAccessNoneForbids()
    {
        var user = new Src.User.RepositoryExtensions.UserClaims(_otherId, []).ToIdentity();
        var (http, context) = _makeFilterContext(user);
        http.SetAccessLevel(AccessLevel.None);
        http.SetTags([]);

        var config = new CommentsAccessPermissionFilterConfigurator("unittest.comments",
            CommentsAccessPermissionsLevelExtensions.GetAccessContextAsync);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));

        var filter = new CommentsAccessPermissionFilter(
            _loggerFactory.CreateLogger<CommentsAccessPermissionFilter>());
        var called = false;
        var result = await filter.InvokeAsync(context, _ =>
        {
            called = true;
            return ValueTask.FromResult<object?>(TypedResults.Ok());
        });

        Assert.Multiple(
            () => Assert.False(called),
            () => Assert.IsType<ForbidHttpResult>(result)
        );
    }

    [Fact]
    public async Task TestCommentsFilter_UsesConfiguratorCallback()
    {
        var user = new Src.User.RepositoryExtensions.UserClaims(_otherId, []).ToIdentity();
        var (http, context) = _makeFilterContext(user);
        http.SetAccessLevel(AccessLevel.Read);

        var called = false;
        var expected = new CommentsAccessContext(_authorId, PostGrantsEdit: true, IsCommentEditor: true);
        var config = new CommentsAccessPermissionFilterConfigurator("unittest.comments",
            (_, _, _, _) =>
            {
                called = true;
                return ValueTask.FromResult(expected);
            });
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));

        var filter = new CommentsAccessPermissionFilter(
            _loggerFactory.CreateLogger<CommentsAccessPermissionFilter>());
        await filter.InvokeAsync(context, c =>
        {
            Assert.Equal(expected, c.HttpContext.RequireCommentsAccessContext());
            return ValueTask.FromResult<object?>(TypedResults.Ok());
        });

        Assert.True(called);
    }

    private static (DefaultHttpContext Http, TestEndpointFilterInvocationContext Context) _makeFilterContext(
        ClaimsPrincipal user)
    {
        var http = new DefaultHttpContext { User = user };
        http.Request.Method = HttpMethods.Get;
        http.Request.RouteValues["name"] = "unittest-comments";
        return (http, new TestEndpointFilterInvocationContext(http));
    }
}
