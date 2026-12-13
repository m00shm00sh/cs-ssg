using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.Program;

using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.Post;

/// <summary>
/// Post routing implementation shared by unit tests.
/// </summary>
internal sealed class PostRouting(
    ILoggerFactory loggerFactory, IFusionCache cache, AppMetrics? metrics = null)
{
    internal RoutingImpl Shared { get; } =
        new(Features.ParseFeatureFlagsString(""), loggerFactory, cache, metrics ?? TestMetrics.Create());
}
