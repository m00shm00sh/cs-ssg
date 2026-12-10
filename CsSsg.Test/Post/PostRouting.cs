using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Post;
using CsSsg.Src.Program;

namespace CsSsg.Test.Post;

/// <summary>
/// Post routing implementation shared by unit tests.
/// </summary>
internal sealed class PostRouting(ILoggerFactory loggerFactory, IFusionCache cache)
{
    internal RoutingImpl Shared { get; } =
        new(Features.ParseFeatureFlagsString(""), loggerFactory, cache);
}
