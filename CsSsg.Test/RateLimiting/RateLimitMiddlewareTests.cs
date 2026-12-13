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

    [Fact]
    public async Task Rejections_EmitMetricWithBucketOnly()
    {
        await using var factory = new RateLimitingWebAppFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        await client.GetAsync("/does-not-exist", TestContext.Current.CancellationToken);
        await client.GetAsync("/does-not-exist", TestContext.Current.CancellationToken);
        var rejected = await client.GetAsync("/does-not-exist", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);

        var body = await client.GetStringAsync("/metrics", TestContext.Current.CancellationToken);

        var rejectionLines = body.Split('\n')
            .Where(line => line.Contains("csssg_rate_limit_rejections_total", StringComparison.Ordinal)
                           && !line.StartsWith('#'))
            .ToList();
        Assert.NotEmpty(rejectionLines);
        Assert.All(rejectionLines, line =>
        {
            Assert.Contains("bucket=\"unmatched\"", line);
            Assert.DoesNotContain("method=", line);
            Assert.DoesNotContain("path=", line);
        });
    }
}
