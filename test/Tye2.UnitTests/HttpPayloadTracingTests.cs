// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Tye2.Hosting.HttpDiagnostics;
using Xunit;

namespace Tye2.UnitTests;

[Collection("Payload listeners")]
public class HttpPayloadTracingTests
{
    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task CapturesConsumedRequestBodyForEveryMethod(string method)
    {
        using var subscription = new PayloadSubscription();
        using var activity = new Activity("request").Start();
        var context = CreateContext("{}", "application/json-patch+json");
        context.Request.Method = method;
        await HttpPayloadTracing.CaptureAsync(context, async httpContext =>
        {
            var result = await httpContext.Request.BodyReader.ReadAsync();
            httpContext.Request.BodyReader.AdvanceTo(result.Buffer.End);
        });
        Assert.Equal("{}", Property(Assert.Single(subscription.Payloads), "RequestBody"));
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/problem+json; charset=utf-8")]
    public async Task MiddlewarePreservesBodyAndEmitsPayloadForOriginalActivity(string contentType)
    {
        using var subscription = new PayloadSubscription();
        using var activity = new Activity("request").Start();
        const string body = "{\"customerId\":\"alice\"}";
        var context = CreateContext(body, contentType);
        var original = context.Request.Body;

        await HttpPayloadTracing.CaptureAsync(context, async httpContext =>
        {
            using var reader = new StreamReader(httpContext.Request.Body, leaveOpen: true);
            Assert.Equal(body, await reader.ReadToEndAsync());
        });

        Assert.Same(original, context.Request.Body);
        Assert.True(original.CanRead);
        var payload = Assert.Single(subscription.Payloads);
        Assert.Equal(activity.Id, Property(payload, "ActivityId"));
        Assert.Equal(body, Property(payload, "RequestBody"));
        Assert.Equal(false, Property(payload, "Truncated"));
    }

    [Fact]
    public async Task CaptureLimitPreservesAllBytesForApplicationAndDropsSplitUtf8Suffix()
    {
        // Only the first byte of the three-byte euro symbol fits into the capture.
        var text = new string('a', HttpPayloadTracing.CaptureLimit - 1) + "€" + new string('b', 8000);
        var bytes = Encoding.UTF8.GetBytes(text);
        using var original = new MemoryStream(bytes);
        using var capture = new HttpPayloadTracing.CaptureStream(original);
        using var destination = new MemoryStream();

        await capture.CopyToAsync(destination, TestContext.Current.CancellationToken);

        Assert.Equal(bytes, destination.ToArray());
        Assert.Equal(HttpPayloadTracing.CaptureLimit, capture.CapturedLength);
        Assert.True(capture.Truncated);
        Assert.Equal(new string('a', HttpPayloadTracing.CaptureLimit - 1), capture.GetText());
    }

    [Fact]
    public async Task MiddlewareRestoresStreamAndEmitsConsumedBodyWhenEndpointThrows()
    {
        using var subscription = new PayloadSubscription();
        using var activity = new Activity("request").Start();
        var context = CreateContext("{}", "application/json");
        var original = context.Request.Body;

        await Assert.ThrowsAsync<InvalidOperationException>(() => HttpPayloadTracing.CaptureAsync(context, async httpContext =>
        {
            await httpContext.Request.Body.CopyToAsync(Stream.Null);
            throw new InvalidOperationException("endpoint failure");
        }));

        Assert.Same(original, context.Request.Body);
        Assert.Equal("{}", Property(Assert.Single(subscription.Payloads), "RequestBody"));
    }

    [Theory]
    [InlineData("POST", "application/json; charset=utf-16", "{}")]
    [InlineData("POST", "text/plain", "secret")]
    [InlineData("POST", "application/json", "")]
    public async Task MiddlewareSkipsNonPostNonJsonAndEmptyBodies(string method, string contentType, string body)
    {
        using var subscription = new PayloadSubscription();
        using var activity = new Activity("request").Start();
        var context = CreateContext(body, contentType);
        context.Request.Method = method;
        var original = context.Request.Body;

        await HttpPayloadTracing.CaptureAsync(context, httpContext => httpContext.Request.Body.CopyToAsync(Stream.Null));

        Assert.Empty(subscription.Payloads);
        Assert.Same(original, context.Request.Body);
    }

    [Fact]
    public async Task NoListenerAndCompressedBodiesDoNotWrapOrReadAhead()
    {
        var context = CreateContext("{}", "application/json");
        var original = context.Request.Body;
        await HttpPayloadTracing.CaptureAsync(context, httpContext =>
        {
            Assert.Same(original, httpContext.Request.Body);
            return Task.CompletedTask;
        });
        using var subscription = new PayloadSubscription();
        context.Request.Headers.ContentEncoding = "gzip";
        await HttpPayloadTracing.CaptureAsync(context, httpContext =>
        {
            Assert.Same(original, httpContext.Request.Body);
            return Task.CompletedTask;
        });
        Assert.Equal(0, original.Position);
        Assert.Empty(subscription.Payloads);
    }

    [Fact]
    public async Task CancellationRestoresOriginalStream()
    {
        using var subscription = new PayloadSubscription();
        using var activity = new Activity("request").Start();
        var context = CreateContext("{}", "application/json");
        var original = context.Request.Body;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HttpPayloadTracing.CaptureAsync(context,
            _ => Task.FromCanceled(new System.Threading.CancellationToken(true))));
        Assert.Same(original, context.Request.Body);
    }

    [Fact]
    public async Task ThrowingPayloadListenerDoesNotReplaceEndpointException()
    {
        using var subscription = new PayloadSubscription(throwOnEvent: true);
        using var activity = new Activity("request").Start();
        var context = CreateContext("{}", "application/json");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => HttpPayloadTracing.CaptureAsync(context, async httpContext =>
        {
            await httpContext.Request.Body.CopyToAsync(Stream.Null);
            throw new InvalidOperationException("endpoint failure");
        }));
        Assert.Equal("endpoint failure", exception.Message);
    }

    private static DefaultHttpContext CreateContext(string body, string contentType)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = contentType;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return context;
    }

    private static object? Property(object value, string name) => value.GetType().GetProperty(name)!.GetValue(value);

    private sealed class Observer<T> : IObserver<T>
    {
        private readonly Action<T> _onNext;
        internal Observer(Action<T> onNext) => _onNext = onNext;
        public void OnNext(T value) => _onNext(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private sealed class PayloadSubscription : IDisposable
    {
        private readonly List<IDisposable> _subscriptions = new();
        internal List<object> Payloads { get; } = new();

        internal PayloadSubscription(bool throwOnEvent = false)
        {
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener =>
            {
                if (listener.Name == "Tye2.HttpPayloads")
                {
                    _subscriptions.Add(listener.Subscribe(new Observer<KeyValuePair<string, object?>>(item =>
                    {
                        Payloads.Add(item.Value!);
                        if (throwOnEvent) throw new Exception("listener failure");
                    })));
                }
            })));
        }

        public void Dispose()
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
