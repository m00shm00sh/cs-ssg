using System.Diagnostics.CodeAnalysis;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Program;
using CsSsg.Src.Observability;

namespace CsSsg.Src.Post;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static partial class RoutingExtensions
{
    extension(WebApplication app)
    {
        public void AddBlogRoutes(Features featureFlags, ILoggerFactory loggerFactory, IFusionCache cache,
            AppMetrics metrics, string apiPrefix)
        {
            var impl = new RoutingImpl(featureFlags, loggerFactory, cache, metrics);
            impl.AddBlogRoutes(app, apiPrefix);
        }
    }

    internal static string LinkForName(string? name)
        => $"{RoutingConstants.BLOG_PREFIX}/{name}";
}
