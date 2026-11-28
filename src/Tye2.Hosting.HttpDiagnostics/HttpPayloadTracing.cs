// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using static Tye2.Hosting.HttpDiagnostics.HttpDiagnosticsContract;

namespace Tye2.Hosting.HttpDiagnostics;

internal static class HttpPayloadTracing
{
    private static readonly DiagnosticListener Listener = new(Events.ListenerName);
    internal const int CaptureLimit = HttpDiagnosticsContract.CaptureLimit;

    internal static void UseHttpPayloadTracing(this IApplicationBuilder app, CaptureOptions options) => app.Use(next => context => CaptureAsync(context, next, options));

    internal static Task CaptureAsync(HttpContext context, RequestDelegate next) => CaptureAsync(context, next, new CaptureOptions(true, false));

    internal static async Task CaptureAsync(HttpContext context, RequestDelegate next, CaptureOptions options)
    {
        var original = context.Request.Body;
        
        using var capture = options.Requests && Listener.IsEnabled(Events.RequestBody) && IsCapturable(context.Request.ContentType, context.Request.Headers)
            ? new CaptureStream(original) : null;
        
        var prior = context.Features.Get<IHttpResponseBodyFeature>();
        
        var response = options.Responses && Listener.IsEnabled(Events.ResponseBody) && prior != null ? new ResponseCaptureFeature(prior) : null;
        
        var activityId = Activity.Current?.Id;
        if (capture != null) context.Request.Body = capture;
        // The type argument is required: Set(response) would register the feature
        // under ResponseCaptureFeature, and the app would keep writing to the original.
        if (response != null) context.Features.Set<IHttpResponseBodyFeature>(response);
        var completed = false;
        try
        {
            await next(context);
            completed = true;
        }
        finally
        {
            if (capture != null) context.Request.Body = original;
            if (response != null) context.Features.Set(prior);
            if (activityId != null && capture?.CapturedLength > 0)
            {
                try
                {
                    Listener.Write(Events.RequestBody, new RequestBodyPayload(activityId, capture.GetText(), capture.Truncated));
                }
                catch (Exception)
                {
                    // Diagnostics must not replace an application response or exception.
                }
            }
            if (activityId != null && response != null && completed && ShouldEmitResponseBody(context, response))
            {
                try
                {
                    Listener.Write(Events.ResponseBody, new ResponseBodyPayload(activityId, response.Buffer.GetText(), response.Buffer.Truncated));
                }
                catch (Exception)
                {
                    // Diagnostics must not replace an application response.
                }
            }
        }
    }

    // Emit only a complete, readable body for a response that is allowed to carry one.
    private static bool ShouldEmitResponseBody(HttpContext context, ResponseCaptureFeature response) =>
        !context.RequestAborted.IsCancellationRequested &&
        HasCapturedBytes(response) &&
        CanHaveBody(context.Request.Method, context.Response.StatusCode) &&
        IsCapturable(context.Response.ContentType, context.Response.Headers);

    // Skipped means the app streamed the body (DisableBuffering) or sent a file.
    private static bool HasCapturedBytes(ResponseCaptureFeature response) =>
        !response.Skipped && response.Buffer.CapturedLength > 0;

    // RFC 9110: HEAD, 1xx, 204, 205, 304 and a successful CONNECT carry no content.
    private static bool CanHaveBody(string method, int statusCode) =>
        !HttpMethods.IsHead(method) &&
        statusCode >= StatusCodes.Status200OK &&
        statusCode is not (StatusCodes.Status204NoContent or StatusCodes.Status205ResetContent or StatusCodes.Status304NotModified) &&
        !(HttpMethods.IsConnect(method) && statusCode < StatusCodes.Status300MultipleChoices);

    // Public getters allow DiagnosticSource's EventPipe adapter to extract the payload.
    // Property names must match HttpDiagnosticsContract.PayloadKeys.
    private sealed record RequestBodyPayload(string ActivityId, string RequestBody, bool Truncated);
    private sealed record ResponseBodyPayload(string ActivityId, string ResponseBody, bool Truncated);

    // Capture only bodies that can be stored as readable text in a span tag.
    private static bool IsCapturable(string? contentType, IHeaderDictionary headers) =>
        IsUnencoded(headers) &&
        MediaTypeHeaderValue.TryParse(contentType, out var media) &&
        IsJson(media) &&
        IsUtf8(media);

    // Compressed bytes (gzip, br, ...) are not readable text.
    private static bool IsUnencoded(IHeaderDictionary headers) =>
        !headers.ContainsKey(HeaderNames.ContentEncoding);

    // application/json, or a structured +json type such as application/problem+json.
    private static bool IsJson(MediaTypeHeaderValue media) =>
        media.MatchesMediaType(System.Net.Mime.MediaTypeNames.Application.Json) ||
        (media.Type.Equals("application", StringComparison.OrdinalIgnoreCase) &&
         media.Suffix.Equals("json", StringComparison.OrdinalIgnoreCase));

    // JSON defaults to UTF-8 when no charset is given. Other charsets would decode wrongly.
    private static bool IsUtf8(MediaTypeHeaderValue media) =>
        !media.Charset.HasValue ||
        string.Equals(media.Charset.Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase);

    // Observe only bytes consumed by the application. Never buffer the entire body,
    // read ahead, close the underlying stream, or change model binding/proxy behavior.
    internal sealed class CaptureStream : Stream
    {
        private readonly Stream inner;
        private readonly BodyCaptureBuffer _buffer = new();
        internal int CapturedLength => _buffer.CapturedLength;
        internal bool Truncated => _buffer.Truncated;
        internal CaptureStream(Stream inner) => this.inner = inner;
        private void Capture(ReadOnlySpan<byte> bytes) => _buffer.Capture(bytes);
        internal string GetText() => _buffer.GetText();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            Capture(buffer.Slice(0, read));
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            Capture(buffer.Span.Slice(0, read));
            return read;
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
