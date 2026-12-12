using System.Net;

namespace CsSsg.Src.Observability;

/// <summary>
/// Decides whether a scrape request may reach the Prometheus endpoint.
/// </summary>
internal sealed class PrometheusAccessPolicy(
    ObservabilityOptions options,
    IWebHostEnvironment environment)
{
    private readonly IPNetwork[] _allowedNetworks = options.Prometheus.AllowedNetworks
        .Select(ParseNetwork)
        .ToArray();

    public bool IsAllowed(IPAddress? remoteIp)
        => IsAllowed(remoteIp, environment.IsDevelopment());

    internal bool IsAllowed(IPAddress? remoteIp, bool isDevelopment)
    {
        if (!options.Enabled || !options.Prometheus.Enabled)
            return false;

        if (isDevelopment)
            return true;

        if (remoteIp is null)
            return false;

        if (remoteIp.IsIPv4MappedToIPv6)
            remoteIp = remoteIp.MapToIPv4();

        return _allowedNetworks.Any(network =>
            network.BaseAddress.AddressFamily == remoteIp.AddressFamily
            && network.Contains(remoteIp));
    }

    private static IPNetwork ParseNetwork(string value)
        => IPNetwork.TryParse(value, out var network)
            ? network
            : throw new InvalidOperationException($"Invalid CIDR in Prometheus allowlist: {value}");
}
