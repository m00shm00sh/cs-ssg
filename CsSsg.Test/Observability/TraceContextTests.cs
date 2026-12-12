using System.Net;

namespace CsSsg.Test.Observability;

public class TraceContextIntegrationTests
{
    [Fact]
    public async Task PropagatesIncomingTraceParent()
    {
        await using var factory = ObservabilityFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/does-not-exist");
        request.Headers.TryAddWithoutValidation(
            "traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736",
            response.Headers.GetValues("X-Trace-Id").Single());
        Assert.False(string.IsNullOrWhiteSpace(
            response.Headers.GetValues("X-Request-Id").Single()));
    }

    [Fact]
    public async Task AddsHeadersToHandledServerError()
    {
        await using var factory = new ObservabilityWebAppFactory(
            "Development",
            new Dictionary<string, string?>
            {
                ["Features"] = "htmlapi",
                ["ConnectionStrings:DbUrl"] =
                    "Host=127.0.0.1;Port=1;Database=observability-test;Username=test;Password=test;Timeout=1",
                ["Observability:Prometheus:Enabled"] = "false"
            });
        using var client = factory.CreateClient();

        var response = await client.GetAsync(
            "/blog", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(
            response.Headers.GetValues("X-Trace-Id").Single()));
        Assert.False(string.IsNullOrWhiteSpace(
            response.Headers.GetValues("X-Request-Id").Single()));
    }

    [Fact]
    public async Task DoesNotAddHeadersWhenObservabilityIsDisabled()
    {
        await using var factory = new ObservabilityWebAppFactory(
            "Development",
            new Dictionary<string, string?>
            {
                ["Observability:Enabled"] = "false"
            });
        using var client = factory.CreateClient();

        var response = await client.GetAsync(
            "/does-not-exist", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Trace-Id"));
        Assert.False(response.Headers.Contains("X-Request-Id"));
    }

    private static ObservabilityWebAppFactory ObservabilityFactory()
        => new(
            "Development",
            new Dictionary<string, string?>
            {
                ["Observability:Prometheus:Enabled"] = "false"
            });
}
