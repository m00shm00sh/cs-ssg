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

            builder.Services.AddSingleton<EfDiagnosticObserver>();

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
                .SetSampler(CreateSampler(options))
                .AddSource(AppTelemetry.SourceName)
                .AddAspNetCoreInstrumentation(instrumentation => instrumentation.Filter = context =>
                    !context.Request.Path.StartsWithSegments(new PathString(options.Prometheus.Path))
                    && !context.Request.Path.StartsWithSegments(new PathString("/s"))));

            otel.WithMetrics(metrics =>
            {
                metrics
                    .AddAspNetCoreInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddMeter(AppMetrics.MeterName)
                    .AddMeter(AppMetrics.EntityFrameworkMeterName);

                if (options.Prometheus.Enabled)
                    metrics.AddPrometheusExporter();
            });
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

            _ = app.Services.GetRequiredService<EfDiagnosticObserver>();
            app.UseMiddleware<TraceContextMiddleware>();

            if (options.Prometheus.Enabled)
            {
                app.UseMiddleware<PrometheusAccessMiddleware>();
                app.MapPrometheusScrapingEndpoint(options.Prometheus.Path);
            }
        }
    }

    internal static Sampler CreateSampler(ObservabilityOptions options)
        => new ParentBasedSampler(new TraceIdRatioBasedSampler(options.Tracing.SampleRatio));
}
