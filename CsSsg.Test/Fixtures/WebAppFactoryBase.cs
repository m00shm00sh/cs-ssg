using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Program;

namespace CsSsg.Test.Fixtures;

/// <summary>
/// Common host setup for the HTML and JSON API integration-test factories.
/// </summary>
internal abstract class WebAppFactoryBase(
    ITestOutputHelper outputHelper,
    PostgresFixture dbFixture,
    PasswordHashingFixture hashingFixture) : WebApplicationFactory<Program>
{
    protected abstract string FeatureFlags { get; }

    protected virtual void ConfigureHost(IConfigurationBuilder configuration)
    {
    }

    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureLogging(logging => logging.AddXUnit(outputHelper));
        builder.ConfigureHostConfiguration(configuration =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DbUrl"] = dbFixture.ConnectionString,
                ["Features"] = FeatureFlags,
                // Existing integration tests exercise many requests through one test host; dedicated rate-limit
                // tests enable the middleware explicitly.
                ["RateLimiting:Enabled"] = "false"
            });
            ConfigureHost(configuration);
        });
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPasswordHasher>();
            services.AddSingleton<IPasswordHasher>(hashingFixture.Hasher);
            ConfigureServices(services);
        });
        return base.CreateHost(builder);
    }
}
