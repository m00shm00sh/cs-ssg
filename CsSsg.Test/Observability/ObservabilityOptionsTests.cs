using Microsoft.Extensions.Configuration;

using CsSsg.Src.Observability;

namespace CsSsg.Test.Observability;

public class ObservabilityOptionsTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Load_DefaultsPrometheusToDevelopment(bool isDevelopment, bool expected)
    {
        var options = ObservabilityOptions.Load(Configuration(), isDevelopment);

        Assert.Equal(expected, options.Prometheus.Enabled);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void Load_HonorsExplicitPrometheusSetting(string value)
    {
        var options = ObservabilityOptions.Load(
            Configuration(("Observability:Prometheus:Enabled", value)), isDevelopment: false);

        Assert.Equal(bool.Parse(value), options.Prometheus.Enabled);
    }

    [Fact]
    public void Load_RejectsInvalidPrometheusPath()
    {
        var configuration = Configuration(("Observability:Prometheus:Path", "/metrics?x=1"));

        Assert.Throws<InvalidOperationException>(() =>
            ObservabilityOptions.Load(configuration, isDevelopment: true));
    }

    [Fact]
    public void Load_RejectsInvalidAllowedNetwork()
    {
        var configuration = Configuration((
            "Observability:Prometheus:AllowedNetworks:0", "not-a-cidr"));

        Assert.Throws<InvalidOperationException>(() =>
            ObservabilityOptions.Load(configuration, isDevelopment: false));
    }

    [Theory]
    [InlineData("-0.1")]
    [InlineData("1.1")]
    public void Load_RejectsInvalidSampleRatio(string value)
    {
        var configuration = Configuration(("Observability:Tracing:SampleRatio", value));

        Assert.Throws<InvalidOperationException>(() =>
            ObservabilityOptions.Load(configuration, isDevelopment: true));
    }

    [Fact]
    public void Load_RejectsOtlpWithoutEndpoint()
    {
        var configuration = Configuration(("Observability:Otlp:Enabled", "true"));

        Assert.Throws<InvalidOperationException>(() =>
            ObservabilityOptions.Load(configuration, isDevelopment: true));
    }

    [Fact]
    public void Load_RejectsInvalidOtlpProtocol()
    {
        var configuration = Configuration(
            ("Observability:Otlp:Enabled", "true"),
            ("Observability:Otlp:Endpoint", "http://collector:4317"),
            ("Observability:Otlp:Protocol", "carrier-pigeon"));

        Assert.Throws<InvalidOperationException>(() =>
            ObservabilityOptions.Load(configuration, isDevelopment: true));
    }

    [Fact]
    public void Load_AcceptsOtlpConfiguration()
    {
        var configuration = Configuration(
            ("Observability:Otlp:Enabled", "true"),
            ("Observability:Otlp:Endpoint", "https://collector.example:4318"),
            ("Observability:Otlp:Protocol", "http/protobuf"),
            ("Observability:Otlp:Headers:Authorization", "Bearer test"),
            ("Observability:Otlp:TimeoutMilliseconds", "5000"));

        var options = ObservabilityOptions.Load(configuration, isDevelopment: true);

        Assert.True(options.Otlp.Enabled);
        Assert.Equal("https://collector.example:4318", options.Otlp.Endpoint);
        Assert.Equal("http/protobuf", options.Otlp.Protocol);
        Assert.Equal("Bearer test", options.Otlp.Headers["Authorization"]);
        Assert.Equal(5000, options.Otlp.TimeoutMilliseconds);
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();
}
