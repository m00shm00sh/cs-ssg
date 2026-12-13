using System.Diagnostics.Metrics;

namespace CsSsg.Src.Observability;

/// <summary>
/// Owns the application meter. Instruments are added by the feature areas that emit them.
/// </summary>
internal sealed class AppMetrics
{
    internal const string MeterName = "CsSsg";
    internal const string EntityFrameworkMeterName = "Microsoft.EntityFrameworkCore";

    public AppMetrics(IMeterFactory meterFactory)
    {
        Meter = meterFactory.Create(MeterName);
    }

    internal Meter Meter { get; }
}
