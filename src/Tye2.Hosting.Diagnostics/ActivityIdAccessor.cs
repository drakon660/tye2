// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Tye2.Hosting.Diagnostics;

// Relayed spans must keep their original IDs so parent links across processes survive.
// Activity has no public API for setting its own SpanId. Probe this runtime dependency
// before enabling tracing, so an incompatible runtime only disables the tracing sink.
internal static class ActivityIdAccessor
{
    private static readonly Lazy<bool> Supported = new(CheckSupport);

    internal static bool IsSupported => Supported.Value;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_traceId")]
    private static extern ref string? TraceIdRef(Activity activity);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_spanId")]
    private static extern ref string? SpanIdRef(Activity activity);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_id")]
    private static extern ref string? IdRef(Activity activity);

    internal static void PresetTraceId(Activity activity, ActivityTraceId? traceId)
    {
        if (traceId.HasValue)
        {
            TraceIdRef(activity) = traceId.Value.ToHexString();
        }
    }

    internal static void OverrideSpanId(Activity activity, ActivitySpanId spanId)
    {
        SpanIdRef(activity) = spanId.ToHexString();
        IdRef(activity) = null;
    }

    private static bool CheckSupport()
    {
        var previous = Activity.Current;
        Activity.Current = null;
        try
        {
            var traceId = ActivityTraceId.CreateFromString("0123456789abcdef0123456789abcdef");
            var spanId = ActivitySpanId.CreateFromString("0123456789abcdef");
            using var activity = new Activity("tye2-probe").SetIdFormat(ActivityIdFormat.W3C);
            PresetTraceId(activity, traceId);
            activity.Start();
            // Populate the cached ID as a listener might do during Start().
            _ = activity.Id;
            OverrideSpanId(activity, spanId);
            activity.Stop();
            return activity.TraceId == traceId && activity.SpanId == spanId &&
                activity.ParentSpanId == default &&
                activity.Id == $"00-{traceId}-{spanId}-{((byte)activity.ActivityTraceFlags):x2}";
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            Activity.Current = previous;
        }
    }
}
