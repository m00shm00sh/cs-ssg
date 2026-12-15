using System.Net;
using System.Security.Cryptography;
using System.Text;

using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;

namespace CsSsg.Test.JsonApi.User;

public partial class ApiTests
{
    [Fact]
    public async Task TestApiKey_AuthenticatesMediaListingAndTracksLastUse()
    {
        var user = await _signupUserAsync();
        var secret = _newApiKeyToken();
        var keyId = await _insertApiKeyAsync(user.Details.Email, secret, "view-media");

        var response = await _getWithApiKeyAsync("/media", secret.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var db = _dbFixture.CreateContext();
        var lastUsedAt = await db.ApiKeys.AsNoTracking()
            .Where(key => key.Id == keyId)
            .Select(key => key.LastUsedAt)
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(lastUsedAt);
    }

    [Fact]
    public async Task TestApiKey_RejectsInvalidAndRevokedKeys()
    {
        var user = await _signupUserAsync();
        var secret = _newApiKeyToken();
        var keyId = await _insertApiKeyAsync(user.Details.Email, secret, "view-media");

        var invalid = await _getWithApiKeyAsync("/media", "cssg_invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);

        await using (var db = _dbFixture.CreateContext())
        {
            var key = await db.ApiKeys.SingleAsync(k => k.Id == keyId,
                TestContext.Current.CancellationToken);
            key.RevokedAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var revoked = await _getWithApiKeyAsync("/media", secret.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task TestApiKey_IsNotAcceptedByJwtOnlyUserRoutes()
    {
        var user = await _signupUserAsync();
        var secret = _newApiKeyToken();
        await _insertApiKeyAsync(user.Details.Email, secret, "other-user-actions");

        var response = await _getWithApiKeyAsync("/user", secret.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestApiKey_DeniesEndpointWhosePermitIsNotGranted()
    {
        var user = await _signupUserAsync();
        var secret = _newApiKeyToken();
        await _insertApiKeyAsync(user.Details.Email, secret, "view-posts");

        var response = await _getWithApiKeyAsync("/media", secret.Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestApiKey_RejectsInvalidKeyEvenOnAnonymousEndpoint()
    {
        var response = await _getWithApiKeyAsync("/blog", "cssg_invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestApiKey_EmitsAuthMetric()
    {
        var user = await _signupUserAsync();
        var secret = _newApiKeyToken();
        await _insertApiKeyAsync(user.Details.Email, secret, "view-media");

        (await _getWithApiKeyAsync("/media", secret.Token)).EnsureSuccessStatusCode();
        var metrics = await _client.GetStringAsync("/metrics", TestContext.Current.CancellationToken);
        Assert.Contains("auth_action=\"api_key\"", metrics);
    }

    private async Task<Guid> _insertApiKeyAsync(string email, TestApiKey secret, string permit)
    {
        await using var db = _dbFixture.CreateContext();
        var uid = await db.Users.Where(user => user.Email == email)
            .Select(user => user.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        var key = new ApiKey
        {
            UserId = uid,
            Name = "test key",
            KeyPrefix = "cssg_test",
            KeyHash = secret.Hash,
            Permits = [new ApiKeyPermit { Permit = permit, PermitMode = ApiKeyPermitMode.Inherit }]
        };
        db.ApiKeys.Add(key);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return key.Id;
    }

    private Task<HttpResponseMessage> _getWithApiKeyAsync(string uri, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1" + uri);
        request.Headers.Add("X-Api-Key", token);
        return _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static TestApiKey _newApiKeyToken()
    {
        var token = "cssg_test_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return new TestApiKey(token, SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    private sealed record TestApiKey(string Token, byte[] Hash);
}
