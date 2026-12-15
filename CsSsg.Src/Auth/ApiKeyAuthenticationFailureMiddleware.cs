using CsSsg.Src.Auth;

namespace CsSsg.Src.Auth;

/// <summary>
/// Converts an API-key authentication failure into 401 after the rate limiter has had a chance to apply the
/// per-IP bucket. Without this ordering, invalid-token floods would bypass rate limiting entirely.
/// </summary>
internal sealed class ApiKeyAuthenticationFailureMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.ApiKeyAuthenticationFailed)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = ApiKeyAuthenticationDefaults.Scheme;
            return;
        }

        await next(context);
    }
}

internal static class ApiKeyAuthenticationFailureMiddlewareExtensions
{
    extension(IApplicationBuilder app)
    {
        internal void UseApiKeyAuthenticationFailureMiddleware()
            => app.UseMiddleware<ApiKeyAuthenticationFailureMiddleware>();
    }
}
