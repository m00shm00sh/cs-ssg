using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using CsSsg.Src.Auth;
using Microsoft.AspNetCore.Http.HttpResults;

using CsSsg.Src.Program;

namespace CsSsg.Src.User;
using static RoutingConstants;

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal partial class RoutingImpl(
    Features flags, EnvironmentFeature envGate, PasswordHasherRegistry passwordSvc)
{
    internal void AddUserRoutes(WebApplication app, string apiPrefix)
    {
        flags.Gate(Features.HtmlApi, () => AddUserHtmlRoutes(app));
        flags.Gate(Features.JsonApi, () => AddUserJsonRoutes(app, apiPrefix));

        // UnauthorizedHttpResult has no OpenAPI metadata provider, so annotate 401 explicitly
        envGate.Gate(EnvironmentFeature.Dev, () =>
            app.MapGet(CHECK_AUTH_ENDPOINT, CheckAuthentication)
                .Produces(StatusCodes.Status401Unauthorized));
    }

    /// Extract authentication extracted by middleware, if such exists.
    private static Results<UnauthorizedHttpResult, Ok> CheckAuthentication(ClaimsPrincipal? auth)
    {
        var uid = auth.TryGetUid();
        if (uid is null || uid == Guid.Empty)
            return TypedResults.Unauthorized();
        return TypedResults.Ok();
    }
}
