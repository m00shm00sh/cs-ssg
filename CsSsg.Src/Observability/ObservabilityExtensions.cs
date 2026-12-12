using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace CsSsg.Src.Observability;

internal static class ObservabilityExtensions
{
    extension(WebApplicationBuilder builder)
    {
        /// <summary>
        /// Registers observability options, the application meter, and configured exporters.
        /// </summary>
        internal void AddAppObservability()
        {
            var options = ObservabilityOptions.Load(builder.Configuration, builder.Environment.IsDevelopment());
            builder.Services.AddSingleton(options);
            builder.Services.AddMetrics();
            builder.Services.AddSingleton<AppMetrics>();
            builder.Services.AddSingleton<PrometheusAccessPolicy>();

            if (!options.Enabled)
                return;

            var otel = builder.Services.AddOpenTelemetry()
                .ConfigureResource(resource => resource
                    .AddService(
                        serviceName: options.ServiceName,
                        serviceVersion: options.ServiceVersion)
                    .AddAttributes(new Dictionary<string, object>
                    {
                        ["deployment.environment.name"] =
                            options.Environment ?? builder.Environment.EnvironmentName
                    }));

            otel.WithTracing(tracing => tracing
                .AddSource(AppTelemetry.SourceName)
                .AddAspNetCoreInstrumentation());

            if (options.Prometheus.Enabled)
            {
                otel.WithMetrics(metrics => metrics
                    .AddMeter(AppMetrics.MeterName)
                    .AddPrometheusExporter());
            }
        }
    }

    extension(WebApplication app)
    {
        /// <summary>
        /// Adds request correlation and the configured telemetry endpoints to the pipeline.
        /// </summary>
        internal void UseAppObservability()
        {
            var options = app.Services.GetRequiredService<ObservabilityOptions>();
            if (!options.Enabled)
                return;

            app.UseMiddleware<TraceContextMiddleware>();

            if (options.Prometheus.Enabled)
            {
                app.UseMiddleware<PrometheusAccessMiddleware>();
                app.MapPrometheusScrapingEndpoint(options.Prometheus.Path);
            }
        }
    }
}
