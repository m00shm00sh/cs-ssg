using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Program;

namespace CsSsg.Src.Media;

internal static class RoutingExtensions
{
    extension(WebApplication app)
    {
        public void AddMediaRoutes(Features flags, ILoggerFactory loggerFactory, IFusionCache cache, string apiPrefix)
        {
            var impl = new RoutingImpl(flags, loggerFactory, cache);
            impl.AddMediaRoutes(app, apiPrefix);
        }
    }
}
