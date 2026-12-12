namespace CsSsg.Src.Observability;

/// <summary>
/// Returns 404 for scrape requests that are not allowed by the configured policy.
/// </summary>
internal sealed class PrometheusAccessMiddleware(
    RequestDelegate next,
    ObservabilityOptions options,
    PrometheusAccessPolicy policy)
{
    private readonly PathString _path = new(options.Prometheus.Path);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.Equals(_path, StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        if (!policy.IsAllowed(context.Connection.RemoteIpAddress))
        {
            // Do not reveal that the endpoint exists. An empty 404 is indistinguishable from an unknown path.
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentLength = 0;
            return;
        }

        await next(context);
    }
}
