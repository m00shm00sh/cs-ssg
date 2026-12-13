using System.Diagnostics.Metrics;

using Microsoft.Extensions.DependencyInjection;

using CsSsg.Src.Observability;

namespace CsSsg.Test.SharedTypes;

internal static class TestMetrics
{
    internal static AppMetrics Create()
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        var provider = services.BuildServiceProvider();
        return new AppMetrics(provider.GetRequiredService<IMeterFactory>());
    }
}
