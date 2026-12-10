using CsSsg.Src.Program;

namespace CsSsg.Src.Media;

internal static class RoutingExtensions
{
    extension(WebApplication app)
    {
        public void AddMediaRoutes(Features flags, ILoggerFactory loggerFactory, string apiPrefix)
        {
            var impl = new RoutingImpl(flags, loggerFactory);
            impl.AddMediaRoutes(app, apiPrefix);
        }
    }
}
