using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace CsSsg.Test.RateLimiting;

internal sealed class RateLimitingWebAppFactory : WebApplicationFactory<Program>
{
    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(configuration =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // No feature endpoints are needed for the unknown-path limiter, and disabling them keeps the
                // test host from touching the database or media storage.
                ["Features"] = string.Empty,
                ["ConnectionStrings:DbUrl"] = "Host=localhost;Database=rate-limit-test;Username=test;Password=test",
                ["RateLimiting:Enabled"] = "true",
                ["RateLimiting:Unmatched:PermitLimit"] = "2",
                ["RateLimiting:Unmatched:WindowSeconds"] = "60"
            }));
        return base.CreateHost(builder);
    }
}
