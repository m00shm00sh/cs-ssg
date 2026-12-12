using System.Diagnostics;

namespace CsSsg.Src.Observability;

/// <summary>
/// Adds W3C trace/request identifiers to logs and response headers.
/// </summary>
internal sealed class TraceContextMiddleware(
    RequestDelegate next,
    ObservabilityOptions options,
    ILogger<TraceContextMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var activity = Activity.Current;
        var traceId = activity?.TraceId.ToHexString();
        var spanId = activity?.SpanId.ToHexString();
        var requestId = context.TraceIdentifier;

        if (traceId is not null)
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers[options.Tracing.TraceIdHeaderName] = traceId;
                return Task.CompletedTask;
            });
        }

        if (options.Tracing.ExposeRequestIdHeader)
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers[options.Tracing.RequestIdHeaderName] = requestId;
                return Task.CompletedTask;
            });
        }

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["trace_id"] = traceId,
            ["span_id"] = spanId,
            ["request_id"] = requestId
        });

        await next(context);
    }
}
