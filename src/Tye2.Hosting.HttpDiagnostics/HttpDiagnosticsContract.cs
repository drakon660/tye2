// See the LICENSE file in the project root for more information.

namespace Tye2.Hosting.HttpDiagnostics;

// Names used by the injected HTTP diagnostics assembly.
// The tye host (Tye2.Hosting, Tye2.Hosting.Diagnostics) relies on the same values as
// literals, so a change here is a wire-contract change: update those places too.
internal static class HttpDiagnosticsContract
{
    internal const string AssemblyName = "Tye2.Hosting.HttpDiagnostics";

    // Maximum number of body bytes captured per request or response.
    internal const int CaptureLimit = 4096;

    internal static class EnvironmentVariables
    {
        internal const string CaptureRequestBodies = "TYE2_TRACE_HTTP_BODIES";
        internal const string CaptureResponseBodies = "TYE2_TRACE_HTTP_RESPONSE_BODIES";
        internal const string StartupHooks = "DOTNET_STARTUP_HOOKS";
        internal const string HostingStartupAssemblies = "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES";
        internal const string HostingStartupExcludeAssemblies = "ASPNETCORE_HOSTINGSTARTUPEXCLUDEASSEMBLIES";
        internal const string PreventHostingStartup = "ASPNETCORE_PREVENTHOSTINGSTARTUP";
    }

    // DiagnosticListener name and event names written by the injected middleware.
    internal static class Events
    {
        internal const string ListenerName = "Tye2.HttpPayloads";
        internal const string RequestBody = "RequestBody";
        internal const string ResponseBody = "ResponseBody";
    }

    // Payload property names. They must match the property names of the payload
    // records in HttpPayloadTracing, because DiagnosticSource reads them by name.
    internal static class PayloadKeys
    {
        internal const string ActivityId = "ActivityId";
        internal const string RequestBody = "RequestBody";
        internal const string ResponseBody = "ResponseBody";
        internal const string Truncated = "Truncated";
    }
}
