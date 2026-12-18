using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

using CsSsg.Src.Bulk;
using CsSsg.Src.Observability;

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
            builder.Services.AddSingleton<IRateLimitSubjectResolver, DefaultRateLimitSubjectResolver>();
            builder.Services.AddSingleton<IRateLimitLimitOverrides, ApiKeyRateLimitOverrides>();
            builder.Services.AddSingleton<IRateLimitGate>(_ => new InMemoryRateLimitGate());
            builder.Services.AddSingleton(new BulkOperationOptions
            {
                MaxBatchSize = builder.Configuration.GetValue("BulkOperations:MaxBatchSize", 250)
            });
            builder.Services.AddSingleton<BulkAdmissionService>();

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
                    var bucket = http.GetEndpoint()?
                                     .Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName
                                 ?? RateLimitBuckets.Unmatched;
                    logger.LogWarning("rate limit exceeded: path={path}, method={method}, bucket={bucket}",
                        http.Request.Path, http.Request.Method, bucket);
                    var metrics = http.RequestServices.GetRequiredService<AppMetrics>();
                    metrics.RateLimitRejections.Add(1,
                        new KeyValuePair<string, object?>("bucket", bucket));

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
            if (http.GetEndpoint()?.Metadata.GetMetadata<BulkApiMetadata>() is not null)
                return RateLimitPartition.GetNoLimiter<string>("bulk-api");
            if (!rateOptions.Enabled)
                return RateLimitPartition.GetNoLimiter<string>("disabled");

            var bucket = GetBucket(http);
            if (bucket is null)
            {
                // Endpoint-less requests are unknown paths and probes. Endpoints without a bucket (static
                // content, error handling, etc.) are intentionally left unlimited.
                if (http.GetEndpoint() is not null)
                    return RateLimitPartition.GetNoLimiter<string>("no-bucket");

                var subject = GetSubjectResolver(http).Resolve(http, RateLimitBuckets.Unmatched);
                return CreateFixedWindowPartition(
                    $"unmatched:{subject.PartitionKey}",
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

        var subject = GetSubjectResolver(http).Resolve(http, bucket);
        var options = GetLimitOverrides(http).Resolve(http, bucket, subject) ?? rateOptions.For(bucket);
        var isAdmin = subject.Tier is RateLimitTier.AdminUsers or RateLimitTier.AdminContent;
        var permitLimit = isAdmin && options.AdminPermitLimit > 0
            ? options.AdminPermitLimit
            : options.PermitLimit;
        if (permitLimit <= 0)
            return RateLimitPartition.GetNoLimiter<string>($"disabled:{bucket}");

        return CreateFixedWindowPartition(subject.PartitionKey, permitLimit, options.WindowSeconds);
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

    private static IRateLimitSubjectResolver GetSubjectResolver(HttpContext http)
        => http.RequestServices.GetService<IRateLimitSubjectResolver>()
           ?? DefaultRateLimitSubjectResolver.Instance;

    private static IRateLimitLimitOverrides GetLimitOverrides(HttpContext http)
        => http.RequestServices.GetService<IRateLimitLimitOverrides>()
           ?? NoopRateLimitLimitOverrides.Instance;
}
