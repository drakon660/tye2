using System;
using static Tye2.Hosting.HttpDiagnostics.HttpDiagnosticsContract;

namespace Tye2.Hosting.HttpDiagnostics;

internal sealed record CaptureOptions(bool Requests, bool Responses)
{
    internal static CaptureOptions FromEnvironment() => new(
        bool.TryParse(Environment.GetEnvironmentVariable(EnvironmentVariables.CaptureRequestBodies), out var requests) && requests,
        bool.TryParse(Environment.GetEnvironmentVariable(EnvironmentVariables.CaptureResponseBodies), out var responses) && responses);
}
