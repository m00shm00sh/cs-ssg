using Microsoft.EntityFrameworkCore;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Observability;

public class EfMetricsTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _dbFixture;

    public EfMetricsTests(PostgresFixture dbFixture)
    {
        _dbFixture = dbFixture;
    }

    [Fact]
    public async Task EntityFrameworkCountersAreExported()
    {
        await using var factory = new ObservabilityWebAppFactory(
            "Development",
            new Dictionary<string, string?>
            {
                ["Observability:Prometheus:Enabled"] = "true"
            });
        using var client = factory.CreateClient();

        await using var db = _dbFixture.CreateContext();
        await db.Users.AsNoTracking().AnyAsync(TestContext.Current.CancellationToken);

        var body = await client.GetStringAsync("/metrics", TestContext.Current.CancellationToken);

        Assert.Contains("microsoft_entityframeworkcore_queries", body);
    }
}
