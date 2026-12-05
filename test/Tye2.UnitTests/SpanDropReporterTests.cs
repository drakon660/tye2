// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Tye2.Hosting.Diagnostics;
using Xunit;

namespace Tye2.UnitTests;

public class SpanDropReporterTests
{
    [Fact]
    public void OpenTelemetryCountersAreReadable()
    {
        // Fails when an OpenTelemetry upgrade renames the internal counters.
        Assert.True(SpanDropReporter.IsSupported);
    }

    [Fact]
    public void SlowCollectorDropsAreWarnedOnceAndTotalled()
    {
        using var collector = new ManualResetEventSlim(false);
        var logger = new RecordingLogger();
        var (provider, source, reporter) = Create(new BlockingExporter(collector), logger, queueSize: 8);

        for (var i = 0; i < 100; i++)
        {
            source.StartActivity("span")!.Stop();
            reporter.CheckForDrops();
            reporter.CheckForDrops();
        }

        Assert.True(reporter.DroppedCount > 0);
        Assert.Contains("is dropping spans", Assert.Single(logger.Warnings));

        collector.Set();
        provider.Dispose();
        reporter.ReportTotal();

        Assert.Equal(2, logger.Warnings.Count);
        Assert.Contains($"dropped {reporter.DroppedCount} of 100 spans", logger.Warnings[1]);
        source.Dispose();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("invalid")]
    [InlineData("0")]
    [InlineData("-15")]
    [InlineData("2147483648")]
    public void BatchOptionsUseTyeDefaultForMissingOrInvalidQueueSize(string? configuredQueueSize)
    {
        Assert.Equal(TracingSink.MaxQueuedSpans, TracingSink.BatchOptions(configuredQueueSize).MaxQueueSize);
    }

    [Fact]
    public void BatchOptionsKeepOpenTelemetryOverrides()
    {
        var saved = (Environment.GetEnvironmentVariable("OTEL_BSP_MAX_EXPORT_BATCH_SIZE"),
            Environment.GetEnvironmentVariable(TracingSink.MaxQueueSizeVariable));
        try
        {
            Environment.SetEnvironmentVariable("OTEL_BSP_MAX_EXPORT_BATCH_SIZE", "7");
            Environment.SetEnvironmentVariable(TracingSink.MaxQueueSizeVariable, "100");
            var options = TracingSink.BatchOptions("100");
            Assert.Equal(7, options.MaxExportBatchSize);
            Assert.Equal(100, options.MaxQueueSize);
            Assert.Equal(1000, options.ScheduledDelayMilliseconds);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_BSP_MAX_EXPORT_BATCH_SIZE", saved.Item1);
            Environment.SetEnvironmentVariable(TracingSink.MaxQueueSizeVariable, saved.Item2);
        }
    }

    [Fact]
    public void NoWarningWhenNothingIsDropped()
    {
        using var collector = new ManualResetEventSlim(true);
        var logger = new RecordingLogger();
        var (provider, source, reporter) = Create(new BlockingExporter(collector), logger, queueSize: 64);

        for (var i = 0; i < 10; i++)
        {
            source.StartActivity("span")!.Stop();
            reporter.CheckForDrops();
        }
        provider.Dispose();
        reporter.ReportTotal();

        Assert.Empty(logger.Warnings);
        source.Dispose();
    }

    [Fact]
    public void ZipkinExportKeepsServiceName()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var received = listener.GetContextAsync();
        var sourceName = $"SpanDropReporterTests.{Guid.NewGuid()}";
        using (var source = new ActivitySource(sourceName))
        using (var provider = TracingSink.BuildProvider(sourceName, "backend", $"http://127.0.0.1:{port}", out _))
        {
            source.StartActivity("span")!.Stop();
            provider.ForceFlush(100);
            Assert.True(received.Wait(TimeSpan.FromSeconds(10)), "No export reached the collector.");
            var context = received.Result;
            using var body = JsonDocument.Parse(context.Request.InputStream);
            context.Response.StatusCode = 202;
            context.Response.Close();
            Assert.Equal("/api/v2/spans", context.Request.Url!.AbsolutePath);
            Assert.Equal("backend", body.RootElement[0].GetProperty("localEndpoint").GetProperty("serviceName").GetString());
        }
    }

    private static int FreePort()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private static (TracerProvider, ActivitySource, SpanDropReporter) Create(BaseExporter<Activity> exporter, ILogger logger, int queueSize)
    {
        var source = new ActivitySource($"SpanDropReporterTests.{Guid.NewGuid()}");
        var processor = new BatchActivityExportProcessor(exporter, maxQueueSize: queueSize,
            scheduledDelayMilliseconds: 10, exporterTimeoutMilliseconds: 30000, maxExportBatchSize: queueSize);
        var provider = Sdk.CreateTracerProviderBuilder().AddSource(source.Name).SetSampler(new AlwaysOnSampler())
            .AddProcessor(processor).Build();
        return (provider, source, new SpanDropReporter(logger, "backend_1", processor));
    }

    // Holds every export until the collector "responds".
    private sealed class BlockingExporter : BaseExporter<Activity>
    {
        private readonly ManualResetEventSlim _collector;
        internal BlockingExporter(ManualResetEventSlim collector) => _collector = collector;

        public override ExportResult Export(in Batch<Activity> batch)
        {
            _collector.Wait(TimeSpan.FromSeconds(10));
            return ExportResult.Success;
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        internal List<string> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
