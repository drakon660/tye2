// See the LICENSE file in the project root for more information.

using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Frontend;

internal static class BusinessApi
{
    internal static void MapBusinessApi(this IEndpointRouteBuilder endpoints, ILogger logger)
    {
        endpoints.MapMethods("/api/{**path}", new[] { "GET", "POST" }, async context =>
        {
            using var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("backend");
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method),
                context.Request.Path.ToUriComponent() + context.Request.QueryString.ToUriComponent());
            if (HttpMethods.IsPost(context.Request.Method))
            {
                request.Content = new StreamContent(context.Request.Body);
                if (context.Request.ContentType is { } contentType)
                {
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                }
            }

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Backend unavailable");
                await Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                    title: "Backend unavailable", detail: "The order service could not be reached.").ExecuteAsync(context);
                return;
            }

            using (response)
            {
                context.Response.StatusCode = (int)response.StatusCode;
                context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
                if (response.Headers.Location is { } location)
                {
                    context.Response.Headers.Location = location.ToString();
                }
                logger.LogInformation("Order service {Method} {Path} returned {StatusCode}",
                    context.Request.Method, context.Request.Path, (int)response.StatusCode);
                // Preserve both successful business responses and ProblemDetails error bodies.
                await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
        });
    }
}
