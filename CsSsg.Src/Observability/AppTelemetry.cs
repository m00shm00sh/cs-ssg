using System.Diagnostics;

namespace CsSsg.Src.Observability;

/// <summary>
/// Shared trace sources. Metrics live in <see cref="AppMetrics"/> so that test hosts can own their meter.
/// </summary>
internal static class AppTelemetry
{
    internal const string SourceName = "CsSsg";

    internal static readonly ActivitySource ActivitySource = new(SourceName);
}
