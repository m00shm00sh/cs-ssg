using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;

namespace CsSsg.Test.User;

/// <summary>
/// User routing implementation shared by unit tests.
/// </summary>
internal sealed class UserRouting(PasswordHasherRegistry passwordSvc, IFusionCache cache,
    ILoggerFactory loggerFactory)
{
    internal CsSsg.Src.User.RoutingImpl Shared { get; } = new(passwordSvc, cache, loggerFactory);
}
