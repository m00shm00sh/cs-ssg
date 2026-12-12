using System.Diagnostics;

using OpenTelemetry.Trace;

using CsSsg.Src.Observability;

namespace CsSsg.Test.Observability;

public class SamplerTests
{
    [Theory]
    [InlineData(0, SamplingDecision.Drop)]
    [InlineData(1, SamplingDecision.RecordAndSample)]
    public void CreateSamplerHonorsRatio(double ratio, SamplingDecision expected)
    {
        var options = new ObservabilityOptions
        {
            Tracing = new TracingOptions { SampleRatio = ratio }
        };
        var sampler = ObservabilityExtensions.CreateSampler(options);
        var parameters = new SamplingParameters(
            default, ActivityTraceId.CreateRandom(), "test", ActivityKind.Internal, null, null);

        var result = sampler.ShouldSample(parameters);

        Assert.Equal(expected, result.Decision);
    }
}
