using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Media;
using CsSsg.Src.Program;

namespace CsSsg.Test.Media;

/// <summary>
/// Media routing implementations for unit tests.
/// </summary>
/// <remarks>
/// The routing implementation is instantiated with an explicit resolver. These tests exercise the
/// database-backed storage path, so the <see cref="Features.DbMediaStorage"/> handler is registered.
/// A second instance without any storage handler is used to exercise the no-handler path.
/// </remarks>
internal sealed class MediaRouting
{
    /// <summary>
    /// Routing implementation with the database storage handler registered.
    /// </summary>
    internal RoutingImpl Shared { get; }

    /// <summary>
    /// Routing implementation without any storage handler registered, so the resolver has no handlers
    /// available.
    /// </summary>
    internal RoutingImpl NoStorage { get; }

    internal MediaRouting(ILoggerFactory loggerFactory, IFusionCache cache)
    {
        Shared = Build(Features.ParseFeatureFlagsString(Features.DbMediaStorage), [new DbStorageHandler()],
            loggerFactory, cache);
        NoStorage = Build(Features.ParseFeatureFlagsString(""), [], loggerFactory, cache);
    }

    private static RoutingImpl Build(Features flags, IStorageHandler[] handlers,
        ILoggerFactory loggerFactory, IFusionCache cache)
        => new(flags, loggerFactory, new Resolver(handlers, loggerFactory.CreateLogger<Resolver>()), cache);
}
