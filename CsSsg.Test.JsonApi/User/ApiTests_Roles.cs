using System.Net;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.Post;
using CsSsg.Src.User;
using Request = CsSsg.Src.User.Request;
using Role = (CsSsg.Src.Db.RoleNamespace, string);

using CsSsg.Test.User;
using static CsSsg.Test.User.AdminRoleTestSupport;
using CsSsg.Test.JsonApi.Http;
using CsSsg.Test.StreamSupport;
using static CsSsg.Test.JsonApi.Http.RequestUtils;

namespace CsSsg.Test.JsonApi.User;

public partial class ApiTests
{
    private record struct LoggedInUser(Request Details, string Bearer);

    private async Task<LoggedInUser> _signupUserAsync()
    {
        var details = _nextDetails();
        var login = await _signupAsync(details);
        return new LoggedInUser(details, login.Token);
    }

    private async Task<LoggedInUser> _loginUserAsync(LoggedInUser user)
    {
        var login = await _loginAsync(user.Details);
        return user with { Bearer = login.Token };
    }

    private async Task<LoggedInUser> _grantRoleAndReloginAsync(LoggedInUser user, Role role)
    {
        await GrantRoleAsync(user.Details.Email, role);
        return await _loginUserAsync(user);
    }

    private async Task _setUserRolesAsync(LoggedInUser admin, string email, params RoleAssignment[] roles)
    {
        var response = await _client.ApiPutJsonWithBearerAsync($"/user/{email}/roles", admin.Bearer, roles,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task<string> _createPostAsync(LoggedInUser owner, string title)
    {
        var post = new Contents(title, "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", owner.Bearer, post,
            token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken))!;
    }

    private async Task _setPostTagsAsync(LoggedInUser owner, string slug, params string[] tags)
    {
        var cmd = new IManageCommand.SetTags(
            new IManageCommand.PostTags(IManageCommand.PostVisibility.Tags, tags));
        var response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slug}/tags", owner.Bearer, cmd,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task<string> _createMediaAsync(LoggedInUser owner)
    {
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{Guid.NewGuid():N}.a";
        var response = await _client.ApiPostFileWithBearerAsync("/media", owner.Bearer, name, file,
            TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken))!;
    }

    private async Task _setMediaTagsAsync(LoggedInUser owner, string slug, params string[] tags)
    {
        var cmd = new IManageCommand.SetTags(
            new IManageCommand.PostTags(IManageCommand.PostVisibility.Tags, tags));
        var response = await _client.ApiPostJsonWithBearerAsync($"/media/{slug}/tags", owner.Bearer, cmd,
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task TestAdminContent_CanListAnotherUsersPrivatePosts()
    {
        var target = await _signupUserAsync();
        var admin = await _signupUserAsync();
        var slugName = await _createPostAsync(target, $"Hello {Guid.NewGuid():N}");

        admin = await _grantRoleAndReloginAsync(admin,
            (RoleNamespace.Special, TAG_ADMIN_CONTENT));

        var response = await _client.ApiGetWithOptionsAsync(
            "/blog?user=" + WebUtility.UrlEncode(target.Details.Email),
            new GetOptions { Bearer = admin.Bearer }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var listing = await response.ReadAsJsonAsync<List<Entry>>(TestContext.Current.CancellationToken);
        var entry = Assert.Single(listing!, e => e.Slug == slugName);
        Assert.Equal(CsSsg.Src.Filters.AccessLevel.FullControl, entry.AccessLevel);
    }

    [Fact]
    public async Task TestAdminUsers_RoleTagGrantsAndRevokesPostAccess()
    {
        var owner = await _signupUserAsync();
        var reader = await _signupUserAsync();
        var admin = await _signupUserAsync();
        var slugName = await _createPostAsync(owner, $"Hello {Guid.NewGuid():N}");
        await _setPostTagsAsync(owner, slugName, "T");

        var response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}",
            new GetOptions { Bearer = reader.Bearer }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        admin = await _grantRoleAndReloginAsync(admin, (RoleNamespace.Special, TAG_ADMIN_USERS));
        await _setUserRolesAsync(admin, reader.Details.Email, new RoleAssignment("view", "t"));

        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}",
            new GetOptions { Bearer = reader.Bearer }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        reader = await _loginUserAsync(reader);
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}",
            new GetOptions { Bearer = reader.Bearer }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        await _setUserRolesAsync(admin, reader.Details.Email);
        reader = await _loginUserAsync(reader);
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}",
            new GetOptions { Bearer = reader.Bearer }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestRoleChange_InvalidatesTargetTokenForContentEndpoint()
    {
        var target = await _signupUserAsync();
        var admin = await _signupUserAsync();
        var slugName = await _createPostAsync(target, $"Hello {Guid.NewGuid():N}");

        var response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}",
            new GetOptions { Bearer = target.Bearer }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        admin = await _grantRoleAndReloginAsync(admin, (RoleNamespace.Special, TAG_ADMIN_USERS));
        await _setUserRolesAsync(admin, target.Details.Email, new RoleAssignment("view", "public"));

        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}",
            new GetOptions { Bearer = target.Bearer }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        target = await _loginUserAsync(target);
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}",
            new GetOptions { Bearer = target.Bearer }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task TestAdminUsers_RoleTagGrantsAndRevokesMediaAccess()
    {
        var owner = await _signupUserAsync();
        var reader = await _signupUserAsync();
        var admin = await _signupUserAsync();
        var slugName = await _createMediaAsync(owner);
        await _setMediaTagsAsync(owner, slugName, "T");

        var response = await _client.ApiGetWithOptionsAsync($"/media/{slugName}",
            new GetOptions { Bearer = reader.Bearer }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        admin = await _grantRoleAndReloginAsync(admin, (RoleNamespace.Special, TAG_ADMIN_USERS));
        await _setUserRolesAsync(admin, reader.Details.Email, new RoleAssignment("view", "t"));

        response = await _client.ApiGetWithOptionsAsync($"/media/{slugName}",
            new GetOptions { Bearer = reader.Bearer }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        reader = await _loginUserAsync(reader);
        response = await _client.ApiGetWithOptionsAsync($"/media/{slugName}",
            new GetOptions { Bearer = reader.Bearer }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        await _setUserRolesAsync(admin, reader.Details.Email);
        reader = await _loginUserAsync(reader);
        response = await _client.ApiGetWithOptionsAsync($"/media/{slugName}",
            new GetOptions { Bearer = reader.Bearer }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestUserRoles_AllowsAnyAuthenticatedUser()
    {
        var viewer = _nextDetails();
        var target = _nextDetails();
        var viewerLogin = await _signupAsync(viewer);
        _ = await _signupAsync(target);

        var response = await _client.ApiGetWithOptionsAsync($"/user/{target.Email}/roles",
            new GetOptions { Bearer = viewerLogin.Token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var roles = await response.ReadAsJsonAsync<List<RoleAssignment>>(TestContext.Current.CancellationToken);
        Assert.NotNull(roles);
        Assert.Contains(new RoleAssignment("view", "public"), roles);
    }

    [Fact]
    public async Task TestUserRoleHistory_AllowsSelfAndAdminButForbidsOtherUsers()
    {
        var admin = _nextDetails();
        var target = _nextDetails();
        var other = _nextDetails();
        _ = await _signupAsync(admin);
        _ = await _signupAsync(target);
        var otherLogin = await _signupAsync(other);
        await GrantRoleAsync(admin.Email, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var adminLogin = await _loginAsync(admin);

        var response = await _client.ApiPutJsonWithBearerAsync($"/user/{target.Email}/roles",
            adminLogin.Token, new[] { new RoleAssignment("view", "history") },
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        // the role change invalidated the target's previous token
        var targetLogin = await _loginAsync(target);

        response = await _client.ApiGetWithOptionsAsync($"/user/{target.Email}/roles/history",
            new GetOptions { Bearer = targetLogin.Token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var history = await response.ReadAsJsonAsync<List<TagRevision>>(TestContext.Current.CancellationToken);
        Assert.NotNull(history);
        Assert.Contains(history, revision => revision.Added.Contains("view:history"));

        response = await _client.ApiGetWithOptionsAsync($"/user/{target.Email}/roles/history",
            new GetOptions { Bearer = otherLogin.Token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        response = await _client.ApiGetWithOptionsAsync($"/user/{target.Email}/roles/history",
            new GetOptions { Bearer = adminLogin.Token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
