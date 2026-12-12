using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CsSsg.Test.RateLimiting;

public class RateLimitMiddlewareTests
{
    [Fact]
    public async Task UnmatchedRequests_AreLimitedPerClient()
    {
        await using var factory = new RateLimitingWebAppFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var first = await client.GetAsync("/does-not-exist", TestContext.Current.CancellationToken);
        var second = await client.GetAsync("/does-not-exist", TestContext.Current.CancellationToken);
        var third = await client.GetAsync("/does-not-exist", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.NotNull(third.Headers.RetryAfter);
    }
}
