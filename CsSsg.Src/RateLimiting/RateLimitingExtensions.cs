using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

using CsSsg.Src.Auth;
using CsSsg.Src.User;

namespace CsSsg.Src.RateLimiting;

internal static class RateLimitingExtensions
{
    private const string RateLimiterLoggerCategory = "CsSsg.RateLimiting";

    extension(WebApplicationBuilder builder)
    {
        /// <summary>
        /// Registers the application's fixed-window rate limiting policies. Each endpoint selects a bucket with
        /// <c>RequireRateLimiting</c>; the global limiter enforces each bucket's overall cap.
        /// </summary>
        internal void AddAppRateLimiting()
        {
            var rateOptions = RateLimitOptions.Load(builder.Configuration);
            builder.Services.AddSingleton(rateOptions);
            builder.Services.AddSingleton<ILoginAttemptLimiter, FusionCacheLoginAttemptLimiter>();

            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.GlobalLimiter = CreateGlobalLimiter(rateOptions);

                foreach (var bucket in RateLimitBuckets.All)
                    options.AddPolicy<string>(bucket, http => CreateBucketPartition(rateOptions, bucket, http));

                options.OnRejected = async (context, token) =>
                {
                    var http = context.HttpContext;
                    http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                        http.Response.Headers.RetryAfter =
                            ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

                    var logger = http.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(RateLimiterLoggerCategory);
                    logger.LogWarning("rate limit exceeded: path={path}, method={method}, bucket={bucket}",
                        http.Request.Path, http.Request.Method,
                        http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);

                    if (http.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                    {
                        http.Response.ContentType = "application/problem+json";
                        await http.Response.WriteAsJsonAsync(new { error = "rate_limit_exceeded" }, token);
                    }
                    else
                    {
                        http.Response.ContentType = "text/plain; charset=utf-8";
                        await http.Response.WriteAsync("Too many requests. Please try again later.", token);
                    }
                };
            });
        }
    }

    private static PartitionedRateLimiter<HttpContext> CreateGlobalLimiter(RateLimitOptions rateOptions)
        => PartitionedRateLimiter.Create<HttpContext, string>(http =>
        {
            if (!rateOptions.Enabled)
                return RateLimitPartition.GetNoLimiter<string>("disabled");

            var bucket = GetBucket(http);
            if (bucket is null)
            {
                // Endpoint-less requests are unknown paths and probes. Endpoints without a bucket (static
                // content, error handling, etc.) are intentionally left unlimited.
                if (http.GetEndpoint() is not null)
                    return RateLimitPartition.GetNoLimiter<string>("no-bucket");

                return CreateFixedWindowPartition(
                    $"unmatched:{GetClientKey(http, isAdmin: false)}",
                    rateOptions.Unmatched.PermitLimit,
                    rateOptions.Unmatched.WindowSeconds);
            }

            var options = rateOptions.For(bucket);
            return options.GlobalPermitLimit <= 0
                ? RateLimitPartition.GetNoLimiter<string>($"global-disabled:{bucket}")
                : CreateFixedWindowPartition($"global:{bucket}", options.GlobalPermitLimit,
                    options.WindowSeconds);
        });

    internal static RateLimitPartition<string> CreateBucketPartition(
        RateLimitOptions rateOptions, string bucket, HttpContext http)
    {
        if (!rateOptions.Enabled)
            return RateLimitPartition.GetNoLimiter<string>($"disabled:{bucket}");

        var options = rateOptions.For(bucket);
        var isAdmin = IsAdmin(http.User, RateLimitBuckets.AdminRoleFor(bucket));
        var permitLimit = isAdmin && options.AdminPermitLimit > 0
            ? options.AdminPermitLimit
            : options.PermitLimit;
        if (permitLimit <= 0)
            return RateLimitPartition.GetNoLimiter<string>($"disabled:{bucket}");

        return CreateFixedWindowPartition(GetClientKey(http, isAdmin), permitLimit, options.WindowSeconds);
    }

    private static RateLimitPartition<string> CreateFixedWindowPartition(string partitionKey, int permitLimit,
        int windowSeconds)
        => RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            AutoReplenishment = true,
            PermitLimit = permitLimit,
            QueueLimit = 0,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            Window = TimeSpan.FromSeconds(windowSeconds)
        });

    private static string? GetBucket(HttpContext http)
        => http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;

    private static string GetClientKey(HttpContext http, bool isAdmin)
        => http.User.TryGetUid() is { } uid
            ? $"user:{uid:N}:{(isAdmin ? "admin" : "standard")}"
            : $"ip:{http.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

    private static bool IsAdmin(ClaimsPrincipal user, RateLimitBuckets.AdminRole role) => role switch
    {
        RateLimitBuckets.AdminRole.None => false,
        RateLimitBuckets.AdminRole.AdminUsers => user.HasAdminUsersPermission(),
        RateLimitBuckets.AdminRole.AdminContent => user.HasAdminContentPermission(),
        _ => false
    };
}
