// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Backend;

internal static class TelemetryEndpoints
{
    internal static void MapTelemetryEndpoints(this IEndpointRouteBuilder endpoints, ILogger logger)
    {
        endpoints.MapGet("/telemetry/work", async context =>
        {
            // Keep manual experiments bounded and reproducible.
            var delayMs = 25;
            var statusCode = 200;
            if ((context.Request.Query.ContainsKey("delayMs") &&
                    (!int.TryParse(context.Request.Query["delayMs"], out delayMs) || delayMs < 0 || delayMs > 2000)) ||
                (context.Request.Query.ContainsKey("statusCode") &&
                    (!int.TryParse(context.Request.Query["statusCode"], out statusCode) || (statusCode != 200 && statusCode != 503))))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = "delayMs must be 0–2000; statusCode must be 200 or 503." }, context.RequestAborted);
                return;
            }

            var elapsed = Stopwatch.StartNew();
            logger.LogInformation("Backend work started; delay {DelayMs} ms", delayMs);
            await Task.Delay(delayMs, context.RequestAborted);

            if (statusCode == StatusCodes.Status503ServiceUnavailable)
            {
                logger.LogWarning("Simulated backend failure; status {StatusCode}", statusCode);
            }
            else
            {
                logger.LogInformation("Backend work completed in {ElapsedMs} ms", elapsed.ElapsedMilliseconds);
            }

            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsJsonAsync(new
            {
                service = "backend",
                delayMs,
                statusCode,
                elapsedMilliseconds = elapsed.ElapsedMilliseconds,
            }, context.RequestAborted);
        });
    }
}
