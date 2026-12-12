using System.Net;

namespace CsSsg.Test.Observability;

public class MetricsEndpointTests
{
    [Fact]
    public async Task DevelopmentScrapeReturnsMetrics()
    {
        await using var factory = Factory("Development", remoteIp: null, enabled: true);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Content.Headers.ContentType);
        Assert.Equal("text/plain", response.Content.Headers.ContentType.MediaType);
    }

    [Fact]
    public async Task DevelopmentScrapeExposesHttpAndRuntimeMetrics()
    {
        await using var factory = Factory("Development", remoteIp: null, enabled: true);
        using var client = factory.CreateClient();
        await client.GetAsync("/does-not-exist", TestContext.Current.CancellationToken);

        var body = await client.GetStringAsync("/metrics", TestContext.Current.CancellationToken);

        Assert.Contains("http_server_request_duration_seconds", body);
        Assert.Contains("dotnet_process_memory_working_set_bytes", body);
    }

    [Fact]
    public async Task ProductionIsDisabledByDefault()
    {
        await using var factory = Factory("Production", IPAddress.Parse("203.0.113.10"), enabled: null);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        await AssertDeniedAsync(response);
    }

    [Fact]
    public async Task ProductionWithEmptyAllowlistFailsClosed()
    {
        await using var factory = Factory("Production", IPAddress.Parse("203.0.113.10"), enabled: true);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        await AssertDeniedAsync(response);
    }

    [Fact]
    public async Task ProductionAllowlistedClientCanScrape()
    {
        await using var factory = Factory(
            "Production", IPAddress.Parse("203.0.113.10"), enabled: true, "203.0.113.0/24");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ProductionAllowlistedIpv6ClientCanScrape()
    {
        await using var factory = Factory(
            "Production", IPAddress.Parse("2001:db8::1"), enabled: true, "2001:db8::/32");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ProductionNonAllowlistedClientIsDenied()
    {
        await using var factory = Factory(
            "Production", IPAddress.Parse("203.0.113.10"), enabled: true, "198.51.100.0/24");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        await AssertDeniedAsync(response);
    }

    [Fact]
    public async Task ProductionDoesNotTrustForwardedHeader()
    {
        await using var factory = Factory(
            "Production", IPAddress.Parse("203.0.113.10"), enabled: true, "198.51.100.0/24");
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/metrics");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.10");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        await AssertDeniedAsync(response);
    }

    [Fact]
    public async Task ExplicitlyDisabledEndpointIsDenied()
    {
        await using var factory = Factory("Development", remoteIp: null, enabled: false);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        await AssertDeniedAsync(response);
    }

    private static ObservabilityWebAppFactory Factory(
        string environment, IPAddress? remoteIp, bool? enabled, params string[] networks)
    {
        var overrides = new Dictionary<string, string?>();
        if (enabled is not null)
            overrides["Observability:Prometheus:Enabled"] = enabled.Value.ToString();

        for (var i = 0; i < networks.Length; i++)
            overrides[$"Observability:Prometheus:AllowedNetworks:{i}"] = networks[i];

        return new ObservabilityWebAppFactory(environment, overrides, remoteIp);
    }

    private static async Task AssertDeniedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.False(response.Headers.NonValidated.Contains("WWW-Authenticate"));
        Assert.False(response.Headers.NonValidated.Contains("Allow"));
    }
}
