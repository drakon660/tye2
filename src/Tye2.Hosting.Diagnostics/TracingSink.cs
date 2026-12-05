// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Tye2.Hosting.Diagnostics
{
    public class TracingSink
    {
        private readonly ILogger _logger;
        private readonly DiagnosticsProvider _provider;
        private int _unsupportedWarningLogged;

        public TracingSink(ILogger logger, DiagnosticsProvider provider)
        {
            _logger = logger;
            _provider = provider;
        }

        public IDisposable Attach(EventPipeEventSource source, ReplicaInfo replicaInfo)
        {
            var tracing = CreateTracing(replicaInfo);
            if (tracing is null)
            {
                return new NullDisposable();
            }

            var (provider, activitySource, drops) = tracing.Value;
            var activities = new Dictionary<string, ActivityItem>();

            void HandleEvent(TraceEvent traceEvent)
            {
                try
                {
                    if (traceEvent.EventName == "Event")
                    {
                        if ((string)traceEvent.PayloadByName("SourceName") == "Tye2.HttpPayloads" &&
                            (string)traceEvent.PayloadByName("EventName") is "RequestBody" or "ResponseBody" &&
                            traceEvent.PayloadByName("Arguments") is IDictionary<string, object>[] payloadArguments)
                        {
                            ApplyBody(activities, payloadArguments, (string)traceEvent.PayloadByName("EventName") == "ResponseBody");
                        }
                        return;
                    }
                    if (traceEvent.EventName == "Activity1/Start" && traceEvent.OpcodeName == "Start")
                    {
                        var listenerEventName = (string)traceEvent.PayloadByName("EventName");

                        if (traceEvent.PayloadByName("Arguments") is IDictionary<string, object>[] arguments)
                        {
                            if (TryCreateActivity(arguments, out var item))
                            {
                                string? method = null;
                                string? path = null;
                                string? host = null;
                                string? pathBase = null;
                                string? queryString = null;
                                string? scheme = null;

                                foreach (var arg in arguments)
                                {
                                    var key = (string)arg["Key"];
                                    var value = (string)arg["Value"];

                                    if (key == "Path")
                                    {
                                        path = value;
                                    }
                                    else if (key == "Method")
                                    {
                                        method = value;
                                    }
                                    else if (key == "Host")
                                    {
                                        host = value;
                                    }
                                    else if (key == "PathBase")
                                    {
                                        pathBase = value;
                                    }
                                    else if (key == "Scheme")
                                    {
                                        scheme = value;
                                    }
                                    else if (key == "QueryString")
                                    {
                                        queryString = value;
                                    }
                                }

                                item.Name = path;
                                item.Kind = ActivityKind.Server;
                                item.Attributes[SpanAttributeConstants.HttpUrlKey] = scheme + "://" + host + pathBase + path + queryString;
                                item.Attributes[SpanAttributeConstants.HttpMethodKey] = method;
                                item.Attributes[SpanAttributeConstants.HttpPathKey] = path;

                                activities[item.Id] = item;
                            }
                        }
                    }
                    if (traceEvent.EventName == "Activity1/Stop" && traceEvent.OpcodeName == "Stop" )
                    {
                        var listenerEventName = (string)traceEvent.PayloadByName("EventName");

                        if (traceEvent.PayloadByName("Arguments") is IDictionary<string, object>[] arguments)
                        {
                            var (activityId, duration) = GetActivityStop(arguments);

                            var statusCode = 0;

                            foreach (var arg in arguments)
                            {
                                var key = (string)arg["Key"];
                                var value = (string)arg["Value"];

                                if (key == "StatusCode")
                                {
                                    statusCode = int.Parse(value);
                                }
                            }

                            if (activityId != null && activities.TryGetValue(activityId, out var item))
                            {
                                item.Attributes[SpanAttributeConstants.HttpStatusCodeKey] = statusCode;

                                item.EndTime = item.StartTime + duration;

                                EmitSpan(activitySource, item);
                                drops.CheckForDrops();

                                activities.Remove(activityId);
                            }
                        }
                    }
                    if (traceEvent.EventName == "Activity2/Start" &&traceEvent.OpcodeName == "Start" )
                    {
                        var listenerEventName = (string)traceEvent.PayloadByName("EventName");

                        if (traceEvent.PayloadByName("Arguments") is IDictionary<string, object>[] arguments)
                        {
                            string? uri = null;
                            string? method = null;

                            foreach (var arg in arguments)
                            {
                                var key = (string)arg["Key"];
                                var value = (string)arg["Value"];

                                if (key == "RequestUri")
                                {
                                    uri = value;
                                }
                                else if (key == "Method")
                                {
                                    method = value;
                                }
                            }

                            if (TryCreateActivity(arguments, out var item))
                            {
                                item.Name = uri;
                                item.Kind = ActivityKind.Client;

                                item.Attributes[SpanAttributeConstants.HttpUrlKey] = uri;
                                item.Attributes[SpanAttributeConstants.HttpMethodKey] = method;

                                activities[item.Id] = item;
                            }
                        }
                    }
                    if (traceEvent.EventName == "Activity2/Stop"  &&traceEvent.OpcodeName == "Stop")
                    {
                        var listenerEventName = (string)traceEvent.PayloadByName("EventName");

                        if (traceEvent.PayloadByName("Arguments") is IDictionary<string, object>[] arguments)
                        {
                            var (activityId, duration) = GetActivityStop(arguments);

                            if (activityId != null && activities.TryGetValue(activityId, out var item))
                            {
                                item.EndTime = item.StartTime + duration;

                                EmitSpan(activitySource, item);
                                drops.CheckForDrops();

                                activities.Remove(activityId);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to relay a tracing event for {Replica}", replicaInfo.Replica);
                }
            }

            source.Dynamic.All += HandleEvent;
            return new TracingSubscription(source, HandleEvent, activitySource, provider, drops);
        }

        internal static bool TryCreateActivity(IDictionary<string, object>[] arguments, [MaybeNullWhen(false)] out ActivityItem item)
        {
            string? activityId = null;
            string? operationName = null;
            string? spanId = null;
            string? parentSpanId = null;
            string? traceId = null;
            DateTime startTime = default;
            ActivityIdFormat idFormat = default;

            foreach (var arg in arguments)
            {
                var key = (string)arg["Key"];
                var value = (string)arg["Value"];

                if (key == "ActivityId")
                {
                    activityId = value;
                }
                else if (key == "ActivityOperationName")
                {
                    operationName = value;
                }
                else if (key == "ActivitySpanId")
                {
                    spanId = value;
                }
                else if (key == "ActivityTraceId")
                {
                    traceId = value;
                }
                else if (key == "ActivityParentSpanId")
                {
                    parentSpanId = value;
                }
                else if (key == "ActivityStartTime")
                {
                    startTime = new DateTime(long.Parse(value), DateTimeKind.Utc);
                }
                else if (key == "ActivityIdFormat")
                {
                    idFormat = Enum.Parse<ActivityIdFormat>(value);
                }
            }

            if (string.IsNullOrEmpty(activityId))
            {
                // Not a 3.1 application (we can detect this earlier)
                item = null!;
                return false;
            }

            if (idFormat == ActivityIdFormat.Hierarchical)
            {
                // We need W3C to make it work
                item = null!;
                return false;
            }

            // This is what open telemetry currently does
            // https://github.com/open-telemetry/opentelemetry-dotnet/blob/4ba732af062ddc2759c02aebbc91335aaa3f7173/src/OpenTelemetry.Collector.AspNetCore/Implementation/HttpInListener.cs#L65-L92

            item = new ActivityItem(activityId)
            {
                Name = operationName,
                SpanId = ActivitySpanId.CreateFromString(spanId),
                TraceId = ActivityTraceId.CreateFromString(traceId),
                ParentSpanId = parentSpanId == "0000000000000000" ? default : ActivitySpanId.CreateFromString(parentSpanId),
                StartTime = startTime,
            };

            return true;
        }

        internal static void ApplyRequestBody(IDictionary<string, ActivityItem> activities, IDictionary<string, object>[] arguments)
            => ApplyBody(activities, arguments, false);

        internal static void ApplyBody(IDictionary<string, ActivityItem> activities, IDictionary<string, object>[] arguments, bool response)
        {
            string? activityId = null;
            string? body = null;
            var truncated = false;
            foreach (var argument in arguments)
            {
                switch ((string)argument["Key"])
                {
                    case "ActivityId": activityId = (string)argument["Value"]; break;
                    case "RequestBody" when !response: body = (string)argument["Value"]; break;
                    case "ResponseBody" when response: body = (string)argument["Value"]; break;
                    case "Truncated": bool.TryParse((string)argument["Value"], out truncated); break;
                }
            }

            if (activityId != null && body != null && activities.TryGetValue(activityId, out var item) && item.Kind == ActivityKind.Server)
            {
                // Bound even payloads from a different producer. These are custom tags.
                const int limit = 4096;
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                var chars = new char[limit];
                var count = System.Text.Encoding.UTF8.GetDecoder().GetChars(bytes.AsSpan(0, Math.Min(bytes.Length, limit)), chars, flush: bytes.Length <= limit);
                var key = response ? "http.response.body" : "http.request.body";
                item.Attributes[key] = new string(chars, 0, count);
                item.Attributes[key + ".truncated"] = truncated || bytes.Length > limit;
            }
        }

        internal static (string? ActivityId, TimeSpan Duration) GetActivityStop(IDictionary<string, object>[] arguments)
        {
            var activityId = (string?)null;
            var duration = default(TimeSpan);

            foreach (var arg in arguments)
            {
                var key = (string)arg["Key"];
                var value = (string)arg["Value"];

                if (key == "ActivityId")
                {
                    activityId = value;
                }
                else if (key == "ActivityDuration")
                {
                    duration = new TimeSpan(long.Parse(value));
                }
            }

            return (activityId, duration);
        }

        internal static void EmitSpan(ActivitySource source, ActivityItem item)
        {
            var parent = item.ParentSpanId == default
                ? default
                : new ActivityContext(item.TraceId, item.ParentSpanId, ActivityTraceFlags.Recorded, isRemote: true);
            var previous = Activity.Current;
            Activity.Current = null;
            try
            {
                using var activity = source.CreateActivity(item.Name ?? string.Empty, item.Kind, parent,
                    tags: item.Attributes, idFormat: ActivityIdFormat.W3C);
                if (activity is null)
                {
                    return;
                }

                activity.SetStartTime(item.StartTime);
                ActivityIdAccessor.PresetTraceId(activity, parent == default ? item.TraceId : null);
                activity.Start();
                ActivityIdAccessor.OverrideSpanId(activity, item.SpanId);
                activity.SetStatus(ActivityStatusCode.Ok);
                activity.SetEndTime(item.EndTime);
                activity.Stop();
            }
            finally
            {
                Activity.Current = previous;
            }
        }

        // Spans buffered per replica while the collector is slow. The OpenTelemetry default
        // (2048) overflows on short bursts; drops beyond this are reported by SpanDropReporter.
        internal const int MaxQueuedSpans = 16384;

        private (TracerProvider Provider, ActivitySource Source, SpanDropReporter Drops)? CreateTracing(ReplicaInfo replicaInfo)
        {
            if (!TracingSupport.IsEnabled(_provider, () =>
            {
                if (Interlocked.Exchange(ref _unsupportedWarningLogged, 1) == 0)
                    _logger.LogWarning("Tracing is disabled because this runtime does not support preserving relayed Activity IDs.");
            }))
                return null;

            var sourceName = $"Tye2.Diagnostics.{replicaInfo.Replica}";
            // Retain the deprecated Zipkin exporter for the existing --dtrace zipkin
            // contract. Moving to OTLP requires a separate endpoint/config migration.
            // TracingSupport guarantees a configured endpoint.
            var provider = BuildProvider(sourceName, replicaInfo.Service, _provider.Value!, out var processor);
            return (provider, new ActivitySource(sourceName), new SpanDropReporter(_logger, replicaInfo.Replica, processor));
        }

        // The processor is built here, not by AddZipkinExporter, so its drop counters can be read.
        // Added through the provider, it passes the provider (and its service resource) to the exporter.
        internal static TracerProvider BuildProvider(string sourceName, string serviceName, string zipkinUrl,
            out BatchActivityExportProcessor processor)
        {
            var exporter = new ZipkinExporter(new ZipkinExporterOptions
            {
                Endpoint = new Uri($"{zipkinUrl.TrimEnd('/')}/api/v2/spans"),
            });
            var options = BatchOptions(Environment.GetEnvironmentVariable(MaxQueueSizeVariable));
            processor = new BatchActivityExportProcessor(exporter, options.MaxQueueSize, options.ScheduledDelayMilliseconds,
                options.ExporterTimeoutMilliseconds, options.MaxExportBatchSize);
            return Sdk.CreateTracerProviderBuilder()
                .AddSource(sourceName)
                .SetSampler(new AlwaysOnSampler())
                .ConfigureResource(r => r.Clear().AddService(serviceName))
                .AddProcessor(processor)
                .Build();
        }

        internal const string MaxQueueSizeVariable = "OTEL_BSP_MAX_QUEUE_SIZE";

        // The options constructor reads the OTEL_BSP_* variables, as AddZipkinExporter did.
        // A valid OTEL_BSP_MAX_QUEUE_SIZE overrides Tye's queue size default.
        // The 1s schedule delay is kept from the previous AddZipkinExporter configuration.
        internal static BatchExportActivityProcessorOptions BatchOptions(string? configuredQueueSize)
        {
            var hasValidQueueSize = int.TryParse(configuredQueueSize, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var queueSize) && queueSize > 0;
            return new BatchExportActivityProcessorOptions
            {
                MaxQueueSize = hasValidQueueSize ? queueSize : MaxQueuedSpans,
                ScheduledDelayMilliseconds = 1000,
            };
        }

        internal class ActivityItem
        {
            public ActivityItem(string id)
            {
                Id = id;
            }

            public string Id { get; }
            public string? Name { get; set; }
            public ActivityTraceId TraceId { get; set; }
            public ActivitySpanId SpanId { get; set; }
            public Dictionary<string, object?> Attributes { get; } = new Dictionary<string, object?>();
            public DateTime StartTime { get; set; }
            public DateTime EndTime { get; set; }
            public ActivityKind Kind { get; set; }

            public ActivitySpanId ParentSpanId { get; set; }
        }

        internal static class SpanAttributeConstants
        {
            public static readonly string ComponentKey = "component";

            public static readonly string HttpMethodKey = "http.method";
            public static readonly string HttpStatusCodeKey = "http.status_code";
            public static readonly string HttpUserAgentKey = "http.user_agent";
            public static readonly string HttpPathKey = "http.path";
            public static readonly string HttpHostKey = "http.host";
            public static readonly string HttpUrlKey = "http.url";
            public static readonly string HttpRouteKey = "http.route";
            public static readonly string HttpFlavorKey = "http.flavor";
        }

        private sealed class TracingSubscription : IDisposable
        {
            private readonly EventPipeEventSource _source;
            private readonly Action<TraceEvent> _handler;
            private readonly ActivitySource _activitySource;
            private readonly TracerProvider _provider;
            private readonly SpanDropReporter _drops;
            private int _disposed;

            public TracingSubscription(EventPipeEventSource source, Action<TraceEvent> handler,
                ActivitySource activitySource, TracerProvider provider, SpanDropReporter drops)
            {
                _source = source;
                _handler = handler;
                _activitySource = activitySource;
                _provider = provider;
                _drops = drops;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                _source.Dynamic.All -= _handler;
                _activitySource.Dispose();
                _provider.Dispose(); // Flush pending spans before ending the session.
                _drops.ReportTotal();
            }
        }

        private class NullDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }
}
