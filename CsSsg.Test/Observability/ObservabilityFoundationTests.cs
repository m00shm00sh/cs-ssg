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
}
