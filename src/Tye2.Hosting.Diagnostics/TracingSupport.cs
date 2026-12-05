// See the LICENSE file in the project root for more information.

using System;

namespace Tye2.Hosting.Diagnostics;

// Capture injection and span export must agree on whether tracing can run.
public static class TracingSupport
{
    public static bool IsEnabled(DiagnosticsProvider? provider, Action? unsupportedRuntime = null) =>
        IsEnabled(provider, () => ActivityIdAccessor.IsSupported, unsupportedRuntime);

    internal static bool IsEnabled(DiagnosticsProvider? provider, Func<bool> supportsActivityIds, Action? unsupportedRuntime = null)
    {
        if (provider is null || !string.Equals(provider.Key, "zipkin", StringComparison.OrdinalIgnoreCase) || !provider.HasValue)
            return false;

        if (supportsActivityIds()) return true;
        unsupportedRuntime?.Invoke();
        return false;
    }
}
