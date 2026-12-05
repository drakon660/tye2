// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Frontend;

internal static class TelemetryEndpoints
{
    private static readonly string[] Scenarios = { "success", "slow", "parallel", "retry", "error" };

    internal static void MapTelemetryEndpoints(this IEndpointRouteBuilder endpoints, ILogger logger)
    {
        endpoints.MapGet("/telemetry", context => context.Response.WriteAsJsonAsync(new
        {
            scenarios = Scenarios,
            usage = "GET /telemetry/{scenario}; inspect the result and service logs.",
        }, context.RequestAborted));

        endpoints.MapGet("/telemetry/{scenario}", async context =>
        {
            var scenario = context.Request.RouteValues["scenario"]?.ToString() ?? string.Empty;
            if (Array.IndexOf(Scenarios, scenario) < 0)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = "Unknown scenario", scenarios = Scenarios }, context.RequestAborted);
                return;
            }

            logger.LogInformation("Starting {Scenario}", scenario);
            var elapsed = Stopwatch.StartNew();
            using var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("backend");
            var cancellationToken = context.RequestAborted;
            BackendCall[] calls;

            switch (scenario)
            {
                case "parallel":
                    calls = await Task.WhenAll(
                        CallBackend(client, logger, 1, 100, 200, cancellationToken),
                        CallBackend(client, logger, 2, 200, 200, cancellationToken),
                        CallBackend(client, logger, 3, 300, 200, cancellationToken));
                    break;
                case "retry":
                    // Deliberately fail the first call, then retry once.
                    var first = await CallBackend(client, logger, 1, 50, 503, cancellationToken);
                    await Task.Delay(100, cancellationToken);
                    var second = await CallBackend(client, logger, 2, 50, 200, cancellationToken);
                    calls = new[] { first, second };
                    break;
                default:
                    calls = new[] { await CallBackend(client, logger, 1,
                        scenario == "slow" ? 750 : 25, scenario == "error" ? 503 : 200, cancellationToken) };
                    break;
            }

            var statusCode = scenario == "error" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK;
            logger.LogInformation("Completed {Scenario}; status {StatusCode}, {CallCount} calls in {ElapsedMs} ms",
                scenario, statusCode, calls.Length, elapsed.ElapsedMilliseconds);
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsJsonAsync(new
            {
                scenario,
                elapsedMilliseconds = elapsed.ElapsedMilliseconds,
                calls,
            }, cancellationToken);
        });
    }

    private static async Task<BackendCall> CallBackend(HttpClient client, ILogger logger,
        int attempt, int delayMs, int statusCode, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        using var response = await client.GetAsync($"/telemetry/work?delayMs={delayMs}&statusCode={statusCode}", cancellationToken);
        // Read error bodies too: an expected HTTP 503 is part of the scenario, not a transport failure.
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        logger.LogInformation("Backend call {Attempt} returned {StatusCode} in {ElapsedMs} ms",
            attempt, (int)response.StatusCode, elapsed.ElapsedMilliseconds);
        return new BackendCall(attempt, (int)response.StatusCode, elapsed.ElapsedMilliseconds, body);
    }

    private sealed record BackendCall(int Attempt, int StatusCode, long ElapsedMilliseconds, JsonElement Body);
}
