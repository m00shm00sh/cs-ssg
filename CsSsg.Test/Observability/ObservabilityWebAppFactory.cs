using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CsSsg.Test.Observability;

internal sealed class ObservabilityWebAppFactory(
    string environment,
    IReadOnlyDictionary<string, string?>? overrides = null,
    IPAddress? remoteIp = null) : WebApplicationFactory<Program>
{
    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.ConfigureHostConfiguration(configuration =>
        {
            var values = new Dictionary<string, string?>
            {
                ["Features"] = string.Empty,
                ["ConnectionStrings:DbUrl"] =
                    "Host=localhost;Database=observability-test;Username=test;Password=test",
                ["RateLimiting:Enabled"] = "false",
                ["Observability:Enabled"] = "true",
                ["Observability:Tracing:SampleRatio"] = "1.0"
            };
            if (overrides is not null)
            {
                foreach (var (key, value) in overrides)
                    values[key] = value;
            }

            configuration.AddInMemoryCollection(values);
        });

        if (remoteIp is not null)
        {
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new RemoteIpStartupFilter(remoteIp)));
        }

        return base.CreateHost(builder);
    }
}

internal sealed class RemoteIpStartupFilter(IPAddress remoteIp) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextMiddleware) =>
        {
            context.Connection.RemoteIpAddress = remoteIp;
            return nextMiddleware(context);
        });
        next(app);
    };
}
