using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace CsSsg.Src.Auth;

internal static class BuilderExtensions
{
    // Helpers for selecting authentication schemes per endpoint (or group).
    extension(RouteHandlerBuilder routeBuilder)
    {
        private RouteHandlerBuilder UseAuthenticationScheme(string scheme, string claim)
        {
            routeBuilder.RequireAuthorization(auth =>
            {
                auth.AddAuthenticationSchemes(scheme);
                auth.RequireClaim(claim);
            });
            return routeBuilder;
        }

        public RouteHandlerBuilder UseCookieAuthentication()
            => routeBuilder.UseAuthenticationScheme(
                CookiesConfigurer.Scheme, AuthenticationExtensions.UID_CLAIM_NAME);

        public RouteHandlerBuilder UseJwtBearerAuthentication()
            => routeBuilder.UseAuthenticationScheme(
                JwtBearerDefaults.AuthenticationScheme, JwtRegisteredClaimNames.Sub);

        public RouteHandlerBuilder UseApiKeyAuthentication()
            => routeBuilder.UseAuthenticationScheme(
                ApiKeyAuthenticationDefaults.Scheme, AuthenticationExtensions.UID_CLAIM_NAME);

        public RouteHandlerBuilder UseApiKeyOrJwtAuthentication()
        {
            routeBuilder.RequireAuthorization(auth =>
            {
                auth.AddAuthenticationSchemes(
                    ApiKeyAuthenticationDefaults.Scheme,
                    JwtBearerDefaults.AuthenticationScheme);
                auth.RequireClaim(AuthenticationExtensions.UID_CLAIM_NAME);
            });
            return routeBuilder;
        }
    }
}
