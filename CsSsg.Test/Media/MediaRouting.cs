using Microsoft.Extensions.Logging;

using CsSsg.Src.Media;
using CsSsg.Src.Program;

namespace CsSsg.Test.Media;

/// <summary>
/// Media routing implementations for unit tests.
/// </summary>
/// <remarks>
/// The routing implementation is instantiated with feature flags. These tests exercise the
/// database-backed storage path, so the <see cref="Features.DbMediaStorage"/> flag is enabled.
/// A second instance without the flag is used to exercise the no-storage-handler path.
/// </remarks>
internal sealed class MediaRouting(ILoggerFactory loggerFactory)
{
    /// <summary>
    /// Routing implementation with <see cref="Features.DbMediaStorage"/> enabled.
    /// </summary>
    internal RoutingExtensionsImpl Shared { get; } =
        new(Features.ParseFeatureFlagsString(Features.DbMediaStorage), loggerFactory);

    /// <summary>
    /// Routing implementation without <see cref="Features.DbMediaStorage"/> enabled, so the resolver
    /// has no storage handlers available.
    /// </summary>
    internal RoutingExtensionsImpl NoStorage { get; } =
        new(Features.ParseFeatureFlagsString(""), loggerFactory);
}
