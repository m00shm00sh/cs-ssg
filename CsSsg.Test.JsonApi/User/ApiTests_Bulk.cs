using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Post;

using CsSsg.Test.JsonApi.Http;
using static CsSsg.Test.JsonApi.Http.RequestUtils;
using static CsSsg.Test.User.AdminRoleTestSupport;

namespace CsSsg.Test.JsonApi.User;

public partial class ApiTests
{
    [Fact]
    public async Task TestBulkBlog_ApiKeyCreateFetchDelete()
    {
        var user = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, secret,
            ("post-content-writes", null), ("view-posts", null), ("post-metadata-writes", null));

        var createRequest = new BulkRequest<BulkItem<Contents>>
        {
            Items =
            [
                new BulkItem<Contents>("create-1", Input: new Contents("Bulk Post", "# Body"))
            ]
        };
        var createResponse = await _postBulkAsync("/bulk/blog/create", secret.Token, createRequest);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var createBody = await createResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var created = Assert.Single(createBody!.Results);
        Assert.Equal(StatusCodes.Status201Created, created.Status);
        Assert.Equal("create-1", created.Id);
        Assert.Equal(1, createBody.Summary.Succeeded);
        var slug = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(created.Data))
            .GetProperty("slug").GetString()!;

        var fetchRequest = new BulkRequest<BulkItem<BulkBlogFetchInput?>>
        {
            Items = [new BulkItem<BulkBlogFetchInput?>("fetch-1", new BulkTarget(Slug: slug),
                new BulkBlogFetchInput(IncludeRevisions: false))]
        };
        var fetchResponse = await _postBulkAsync("/bulk/blog/fetch", secret.Token, fetchRequest);
        Assert.Equal(HttpStatusCode.OK, fetchResponse.StatusCode);
        var fetchBody = await fetchResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var fetched = Assert.Single(fetchBody!.Results);
        Assert.Equal(StatusCodes.Status200OK, fetched.Status);
        var content = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(fetched.Data));
        Assert.Equal("Bulk Post", content.GetProperty("title").GetString());
        Assert.Equal("# Body", content.GetProperty("body").GetString());

        var deleteRequest = new BulkRequest<BulkItem<JsonElement?>>
        {
            Items = [new BulkItem<JsonElement?>("delete-1", new BulkTarget(Slug: slug))]
        };
        var deleteResponse = await _postBulkAsync("/bulk/blog/delete", secret.Token, deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        var deleteBody = await deleteResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.Single(deleteBody!.Results).Status);

        var missingResponse = await _postBulkAsync("/bulk/blog/fetch", secret.Token, fetchRequest);
        var missingBody = await missingResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var missing = Assert.Single(missingBody!.Results);
        Assert.Equal(StatusCodes.Status404NotFound, missing.Status);
        Assert.Equal("not_found", missing.Error!.Code);
    }

    [Fact]
    public async Task TestBulkMedia_ApiKeyCreateFetchDelete()
    {
        var user = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, secret,
            ("media-uploads", null), ("view-media-objects", null), ("media-writes", null));

        var manifest = JsonSerializer.Serialize(new BulkRequest<BulkMediaManifestItem>
        {
            Items = [new BulkMediaManifestItem("file-1")]
        }, JSON_OPTIONS);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(manifest, Encoding.UTF8, "application/json"), "manifest");
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        form.Add(file, "file-1", "hello.txt");
        var createRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/bulk/media/create")
        {
            Content = form
        };
        createRequest.Headers.Add("X-Api-Key", secret.Token);
        var createResponse = await _client.SendAsync(createRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var createBody = await createResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var created = Assert.Single(createBody!.Results);
        Assert.Equal(StatusCodes.Status201Created, created.Status);
        var slug = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(created.Data))
            .GetProperty("slug").GetString()!;

        var fetchRequest = new BulkRequest<BulkItem<BulkMediaFetchInput?>>
        {
            Items =
            [
                new BulkItem<BulkMediaFetchInput?>("fetch-1", new BulkTarget(Slug: slug),
                    new BulkMediaFetchInput(IncludeContent: false, IncludeRevisions: true))
            ]
        };
        var fetchResponse = await _postBulkAsync("/bulk/media/fetch", secret.Token, fetchRequest);
        Assert.Equal(HttpStatusCode.OK, fetchResponse.StatusCode);
        var fetchBody = await fetchResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        var fetched = Assert.Single(fetchBody!.Results);
        Assert.Equal(StatusCodes.Status200OK, fetched.Status);

        var deleteRequest = new BulkRequest<BulkItem<JsonElement?>>
        {
            Items = [new BulkItem<JsonElement?>("delete-1", new BulkTarget(Slug: slug))]
        };
        var deleteResponse = await _postBulkAsync("/bulk/media/delete", secret.Token, deleteRequest);
        var deleteBody = await deleteResponse.ReadAsJsonAsync<BulkResponse>(
            TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.Single(deleteBody!.Results).Status);
    }

    [Fact]
    public async Task TestBulkUserRolesList_RequiresApiKeyAndAllowsAdminPermit()
    {
        var admin = await _signupUserAsync();
        admin = await _grantRoleAndReloginAsync(admin, (RoleNamespace.Special, TAG_ADMIN_USERS));
        var request = new BulkRequest<BulkItem<JsonElement?>>
        {
            Items = [new BulkItem<JsonElement?>("roles-1", new BulkTarget(Email: admin.Details.Email))]
        };

        var jwtResponse = await _client.ApiPostJsonWithBearerAsync("/bulk/user/roles/list", admin.Bearer,
            request, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, jwtResponse.StatusCode);

        var keyResponse = await _client.ApiPostJsonWithBearerAsync("/user/api-keys", admin.Bearer,
            new CreateApiKeyRequest("admin-bulk", Permits: [new ApiKeyPermitInput("view-roles")]),
            token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, keyResponse.StatusCode);
        var created = await keyResponse.ReadAsJsonAsync<CreatedApiKey>(
            TestContext.Current.CancellationToken);

        var response = await _postBulkAsync("/bulk/user/roles/list", created!.Token, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadAsJsonAsync<BulkResponse>(TestContext.Current.CancellationToken);
        var result = Assert.Single(body!.Results);
        Assert.Equal(StatusCodes.Status200OK, result.Status);
        Assert.Equal(1, body.Summary.Succeeded);
    }

    [Fact]
    public async Task TestBulkBlog_RequiresApiKeyWithApplicablePermit()
    {
        var user = await _signupUserAsync();
        var createRequest = new BulkRequest<BulkItem<Contents>>
        {
            Items = [new BulkItem<Contents>("jwt-1", Input: new Contents("JWT Bulk", "# Body"))]
        };

        var jwtResponse = await _client.ApiPostJsonWithBearerAsync("/bulk/blog/create", user.Bearer,
            createRequest, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, jwtResponse.StatusCode);

        var wrongPermit = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, wrongPermit, ("view-posts", null));
        var forbidden = await _postBulkAsync("/bulk/blog/create", wrongPermit.Token, createRequest);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task TestBulkBlog_ApiKeyMaxBatchSizeIsEnforced()
    {
        var user = await _signupUserAsync();
        var secret = _newBulkApiKeyToken();
        await _insertBulkApiKeyAsync(user.Details.Email, secret, ("post-content-writes", 1));

        var createRequest = new BulkRequest<BulkItem<Contents>>
        {
            Items =
            [
                new BulkItem<Contents>("one", Input: new Contents("One", "# Body")),
                new BulkItem<Contents>("two", Input: new Contents("Two", "# Body"))
            ]
        };
        var response = await _postBulkAsync("/bulk/blog/create", secret.Token, createRequest);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private static TestApiKey _newBulkApiKeyToken()
    {
        var token = "cssg_bulk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return new TestApiKey(token, SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    private async Task _insertBulkApiKeyAsync(string email, TestApiKey secret,
        params (string Permit, int? MaxBatchSize)[] permits)
    {
        await using var db = _dbFixture.CreateContext();
        var uid = await db.Users.Where(user => user.Email == email)
            .Select(user => user.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        var key = new ApiKey
        {
            UserId = uid,
            Name = "bulk test key",
            KeyPrefix = "cssg_bulk",
            KeyHash = secret.Hash,
            Permits = permits.Select(permit => new ApiKeyPermit
            {
                Permit = permit.Permit,
                PermitMode = ApiKeyPermitMode.Inherit,
                MaxBatchSize = permit.MaxBatchSize
            }).ToList()
        };
        db.ApiKeys.Add(key);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task<HttpResponseMessage> _postBulkAsync<T>(string uri, string token, T body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1" + uri)
        {
            Content = JsonContent.Create(body, options: JSON_OPTIONS)
        };
        request.Headers.Add("X-Api-Key", token);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
