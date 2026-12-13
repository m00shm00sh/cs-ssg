using System.Net;

namespace CsSsg.Src.Observability;

/// <summary>
/// Configuration for the application's observability stack.
/// </summary>
internal sealed class ObservabilityOptions
{
    internal const string SectionName = "Observability";

    /// <summary>
    /// Whether telemetry registration and request correlation are enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Logical service name reported to OpenTelemetry.
    /// </summary>
    public string ServiceName { get; set; } = "CsSsg";

    /// <summary>
    /// Optional service version; defaults to the application assembly version.
    /// </summary>
    public string? ServiceVersion { get; set; }

    /// <summary>
    /// Optional deployment environment; defaults to the ASP.NET Core environment name.
    /// </summary>
    public string? Environment { get; set; }

    public TracingOptions Tracing { get; set; } = new();

    public PrometheusOptions Prometheus { get; set; } = new();

    public OtlpOptions Otlp { get; set; } = new();

    internal static ObservabilityOptions Load(IConfiguration configuration, bool isDevelopment)
    {
        var options = new ObservabilityOptions();
        configuration.GetSection(SectionName).Bind(options);

        // Only the Development environment gets a scrape endpoint by default. Production must opt in and
        // configure an allowlist; an opted-in endpoint with no allowlist still fails closed at request time.
        if (configuration[$"{SectionName}:Prometheus:Enabled"] is null)
            options.Prometheus.Enabled = isDevelopment;

        options.ServiceVersion ??= typeof(ObservabilityOptions).Assembly.GetName().Version?.ToString();
        options.Validate();
        return options;
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ServiceName))
            throw new InvalidOperationException($"{SectionName}:ServiceName must not be empty.");

        if (Tracing.SampleRatio is < 0 or > 1)
            throw new InvalidOperationException(
                $"{SectionName}:Tracing:SampleRatio must be between 0 and 1.");

        if (string.IsNullOrWhiteSpace(Tracing.TraceIdHeaderName))
            throw new InvalidOperationException(
                $"{SectionName}:Tracing:TraceIdHeaderName must not be empty.");

        if (Tracing.ExposeRequestIdHeader && string.IsNullOrWhiteSpace(Tracing.RequestIdHeaderName))
            throw new InvalidOperationException(
                $"{SectionName}:Tracing:RequestIdHeaderName must not be empty when request IDs are exposed.");

        if (!Prometheus.Path.StartsWith('/')
            || Prometheus.Path.Contains('?', StringComparison.Ordinal)
            || Prometheus.Path.Contains('#', StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"{SectionName}:Prometheus:Path must be an absolute path such as /metrics.");

        foreach (var network in Prometheus.AllowedNetworks)
        {
            if (!IPNetwork.TryParse(network, out _))
                throw new InvalidOperationException(
                    $"{SectionName}:Prometheus:AllowedNetworks contains an invalid CIDR: {network}");
        }

        if (Otlp.Enabled)
        {
            if (string.IsNullOrWhiteSpace(Otlp.Endpoint)
                || !Uri.TryCreate(Otlp.Endpoint, UriKind.Absolute, out _))
                throw new InvalidOperationException(
                    $"{SectionName}:Otlp:Endpoint must be an absolute URI when OTLP is enabled.");

            if (Otlp.Protocol is not ("grpc" or "http" or "http/protobuf"))
                throw new InvalidOperationException(
                    $"{SectionName}:Otlp:Protocol must be grpc, http, or http/protobuf.");

            if (Otlp.TimeoutMilliseconds <= 0)
                throw new InvalidOperationException(
                    $"{SectionName}:Otlp:TimeoutMilliseconds must be positive.");

            foreach (var header in Otlp.Headers)
            {
                if (string.IsNullOrWhiteSpace(header.Key) || header.Value is null)
                    throw new InvalidOperationException(
                        $"{SectionName}:Otlp:Headers must contain non-empty names and values.");
            }
        }
    }
}

internal sealed class TracingOptions
{
    /// <summary>
    /// Fraction of root traces to sample. Parent-based sampling is applied by the tracer.
    /// </summary>
    public double SampleRatio { get; set; } = 1.0;

    public string TraceIdHeaderName { get; set; } = "X-Trace-Id";

    public bool ExposeRequestIdHeader { get; set; } = true;

    public string RequestIdHeaderName { get; set; } = "X-Request-Id";
}

internal sealed class PrometheusOptions
{
    /// <summary>
    /// Whether the Prometheus scrape endpoint is mapped. Defaults to true in Development and false otherwise.
    /// </summary>
    public bool Enabled { get; set; }

    public string Path { get; set; } = "/metrics";

    /// <summary>
    /// CIDR ranges that may scrape metrics outside Development. Empty means no client is allowed.
    /// </summary>
    public List<string> AllowedNetworks { get; set; } = [];
}

internal sealed class OtlpOptions
{
    /// <summary>
    /// Whether OTLP trace/metric export is enabled. Disabled by default; tests and local startup never require a
    /// collector.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// OTLP endpoint. Use https:// for TLS and http:// for plaintext.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// OTLP transport protocol: grpc, http, or http/protobuf.
    /// </summary>
    public string Protocol { get; set; } = "grpc";

    /// <summary>
    /// Additional OTLP request headers, for example authentication or tenant headers.
    /// </summary>
    public Dictionary<string, string> Headers { get; set; } = [];

    public int TimeoutMilliseconds { get; set; } = 10_000;
}
