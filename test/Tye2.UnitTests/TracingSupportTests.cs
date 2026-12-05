using System;
using Tye2.Hosting.Diagnostics;
using Xunit;

namespace Tye2.UnitTests;

public class TracingSupportTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("zipkin", null)]
    [InlineData("zipkin", "")]
    [InlineData("other", "http://localhost")]
    public void DisabledProvidersDoNotProbeRuntimeOrWarn(string? key, string? endpoint)
    {
        var provider = key is null ? null : new DiagnosticsProvider(key, endpoint);
        Assert.False(TracingSupport.IsEnabled(provider,
            () => throw new InvalidOperationException("Unexpected runtime probe"),
            () => throw new InvalidOperationException("Unexpected warning")));
    }

    [Fact]
    public void UnsupportedRuntimeDisablesTracingAndWarns()
    {
        var warnings = 0;
        Assert.False(TracingSupport.IsEnabled(new DiagnosticsProvider("ZIPKIN", "http://localhost:9411"),
            () => false, () => warnings++));
        Assert.Equal(1, warnings);
    }

    [Fact]
    public void SupportedRuntimeAllowsTracingWithoutWarning()
    {
        Assert.True(TracingSupport.IsEnabled(new DiagnosticsProvider("ZIPKIN", "http://localhost:9411"),
            () => true, () => throw new InvalidOperationException("Unexpected warning")));
    }
}
