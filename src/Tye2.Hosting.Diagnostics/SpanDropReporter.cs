// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;

namespace Tye2.Hosting.Diagnostics;

// The batch processor drops spans silently once its queue is full, for example while the
// collector is slow or unreachable. Surface that: warn on the first drop, and log the total
// when tracing for the replica stops.
//
// OpenTelemetry keeps its counters internal (BatchExportProcessor<T>.DroppedCount and
// ReceivedCount). They are read through reflection; TracingSinkTests fails if a package
// upgrade renames them. If they are missing at runtime, reporting is off and tracing still works.
internal sealed class SpanDropReporter
{
    private static readonly PropertyInfo? DroppedCountProperty = Counter("DroppedCount");
    private static readonly PropertyInfo? ReceivedCountProperty = Counter("ReceivedCount");

    private readonly ILogger _logger;
    private readonly string _replica;
    private readonly BatchExportProcessor<Activity> _processor;
    private bool _warned;

    internal SpanDropReporter(ILogger logger, string replica, BatchExportProcessor<Activity> processor)
    {
        _logger = logger;
        _replica = replica;
        _processor = processor;
    }

    internal static bool IsSupported => DroppedCountProperty != null && ReceivedCountProperty != null;

    internal long DroppedCount => Read(DroppedCountProperty);

    // Called from the single EventPipe dispatch thread after each emitted span.
    internal void CheckForDrops()
    {
        if (_warned || DroppedCount == 0)
        {
            return;
        }

        _warned = true;
        _logger.LogWarning(
            "Tracing for {Replica} is dropping spans because the Zipkin collector is too slow or unreachable. " +
            "The total is logged when tracing for this replica stops.", _replica);
    }

    // Call after the provider has been disposed, so the queue has been flushed.
    internal void ReportTotal()
    {
        var dropped = DroppedCount;
        if (dropped > 0)
        {
            _logger.LogWarning("Tracing for {Replica} dropped {Dropped} of {Received} spans; those traces are incomplete.",
                _replica, dropped, Read(ReceivedCountProperty));
        }
    }

    private long Read(PropertyInfo? property) => property?.GetValue(_processor) is long value ? value : 0;

    private static PropertyInfo? Counter(string name)
    {
        var property = typeof(BatchExportProcessor<Activity>).GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return property?.PropertyType == typeof(long) ? property : null;
    }
}
