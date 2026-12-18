using Microsoft.AspNetCore.RateLimiting;

using CsSsg.Src.Auth;
using CsSsg.Src.Bulk;

namespace CsSsg.Src.Auth;

/// <summary>
/// Enforces the opt-in permit allowlist before the rate limiter. A key may call only endpoints whose
/// rate-limit bucket is present in its permit set; JWT/cookie requests are unaffected.
/// </summary>
internal sealed class ApiKeyPermitMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.IsApiKeyAuthentication)
        {
            await next(context);
            return;
        }

        var permit = context.GetEndpoint()?.Metadata.GetMetadata<BulkApiMetadata>()?.ItemBucket
                     ?? context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        if (permit is null
            || context.TryGetApiKeyContext() is not { } apiKey
            || !apiKey.TryGetPermit(permit, out _))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await next(context);
    }
}

internal static class ApiKeyPermitMiddlewareExtensions
{
    extension(IApplicationBuilder app)
    {
        internal void UseApiKeyPermitMiddleware()
            => app.UseMiddleware<ApiKeyPermitMiddleware>();
    }
}
