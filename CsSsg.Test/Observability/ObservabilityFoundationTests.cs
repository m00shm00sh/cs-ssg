using System.Net;

namespace CsSsg.Test.Observability;

public class ObservabilityFoundationTests
{
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task App_Starts_WithObservabilitySetting(string enabled)
    {
        await using var factory = new ObservabilityWebAppFactory(
            "Development",
            new Dictionary<string, string?> { ["Observability:Enabled"] = enabled });
        using var client = factory.CreateClient();

        var response = await client.GetAsync(
            "/does-not-exist", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task App_StartsWithOtlpConfiguredButNoCollector()
    {
        await using var factory = new ObservabilityWebAppFactory(
            "Development",
            new Dictionary<string, string?>
            {
                ["Observability:Prometheus:Enabled"] = "false",
                ["Observability:Otlp:Enabled"] = "true",
                ["Observability:Otlp:Endpoint"] = "http://127.0.0.1:1",
                ["Observability:Otlp:Protocol"] = "grpc"
            });
        using var client = factory.CreateClient();

        var response = await client.GetAsync(
            "/does-not-exist", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
