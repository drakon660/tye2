using System;
using System.Collections.Generic;
using Tye2.Core;
using Tye2.Hosting;
using Tye2.Hosting.Diagnostics;
using Tye2.Hosting.Model;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnsupportedRuntimeDisablesCaptureBeforeInjection(bool responses)
    {
        var warnings = 0;
        var enabled = TracingSupport.IsEnabled(new DiagnosticsProvider("ZIPKIN", "http://localhost:9411"),
            () => false, () => warnings++);
        Assert.False(enabled);
        Assert.Equal(1, warnings);
        var environment = new Dictionary<string, string>
        {
            [responses ? "TYE2_TRACE_HTTP_RESPONSE_BODIES" : "TYE2_TRACE_HTTP_BODIES"] = "true",
            ["DOTNET_STARTUP_HOOKS"] = "existing-hook"
        };
        var project = new ProjectRunInfo(new DotnetProjectServiceBuilder("app", new System.IO.FileInfo("app.csproj"), ServiceSource.Configuration)
        {
            IsAspNet = true, TargetFrameworkVersion = "10.0",
            TargetPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Tye2.UnitTests.dll")
        });
        HttpBodyCaptureInjection.Configure(environment, project, enabled,
            AppContext.BaseDirectory, _ => { });
        Assert.Equal("existing-hook", environment["DOTNET_STARTUP_HOOKS"]);
    }

    [Fact]
    public void SupportedRuntimeAllowsTracingWithoutWarning()
    {
        Assert.True(TracingSupport.IsEnabled(new DiagnosticsProvider("ZIPKIN", "http://localhost:9411"),
            () => true, () => throw new InvalidOperationException("Unexpected warning")));
    }

    [Fact]
    public void HostOptionsUseTheSameRuntimeEligibilityAsTheSink()
    {
        var provider = new DiagnosticsProvider("zipkin", "http://localhost:9411");
        Assert.Equal(TracingSupport.IsEnabled(provider), ProcessRunnerOptions.FromHostOptions(
            new HostOptions { DistributedTraceProvider = "zipkin=http://localhost:9411" }).HttpBodyTracingEnabled);
    }
}
