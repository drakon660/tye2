using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Tye2.Core;
using Tye2.Hosting;
using Tye2.Hosting.Model;
using Xunit;

namespace Tye2.UnitTests;

public class CaptureWarningTests
{
    [Theory]
    [InlineData(true, "true", "false", true, "Docker services")]
    [InlineData(true, "false", "true", true, "Docker services")]
    [InlineData(true, "true", "true", false, "Zipkin")]
    [InlineData(true, "false", "false", true, null)]
    [InlineData(true, "invalid", "false", true, null)]
    [InlineData(false, "true", "true", true, null)]
    public void UnsupportedCaptureOnlyWarnsOnceWithoutConfiguringEnvironment(bool docker, string request, string response, bool tracing, string? reason)
    {
        var logger = new RecordingLogger();
        using var registry = new ReplicaRegistry(AppContext.BaseDirectory, logger);
        var runner = new ProcessRunner(logger, registry, new ProcessRunnerOptions { HttpBodyTracingEnabled = tracing });
        var description = new ServiceDescription("app", docker ? new DockerRunInfo("unused", null) : new ExecutableRunInfo("unused", ".", null));
        description.Configuration.Add(new("TYE2_TRACE_HTTP_BODIES", request));
        description.Configuration.Add(new("TYE2_TRACE_HTTP_RESPONSE_BODIES", response));
        // Previously PopulateEnvironment would try to resolve this unrelated source
        // and could throw before emitting the capture warning.
        description.Configuration.Add(new("UNRELATED", null) { Source = new EnvironmentVariableSource("missing-service", null) });
        var service = new Service(description, ServiceSource.Configuration);
        runner.WarnIfCaptureUnsupported(service);
        runner.WarnIfCaptureUnsupported(service);
        if (reason is null) Assert.Empty(logger.Messages);
        else Assert.Contains(reason, Assert.Single(logger.Messages));
        Assert.Equal(3, description.Configuration.Count);
        Assert.Null(description.Configuration[2].Value);
    }

    private sealed class RecordingLogger : ILogger
    {
        internal List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
