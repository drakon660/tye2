using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Tye2.Hosting.HttpDiagnostics;
using Xunit;

namespace Tye2.UnitTests;

[Collection("Payload listeners")]
public class ResponseCaptureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturesStreamAndPipeWritesWithoutChangingBytes(bool pipe)
    {
        using var sink = new Subscription();
        using var activity = new Activity("request").Start();
        var context = new DefaultHttpContext();
        using var output = new MemoryStream();
        context.Response.Body = output;
        var prior = context.Features.Get<IHttpResponseBodyFeature>();
        var bytes = Encoding.UTF8.GetBytes(new string('x', 4095) + "€rest");
        await HttpPayloadTracing.CaptureAsync(context, async c =>
        {
            if (pipe)
            {
                bytes.CopyTo(c.Response.BodyWriter.GetMemory(bytes.Length));
                c.Response.BodyWriter.Advance(bytes.Length);
                await c.Response.BodyWriter.FlushAsync();
            }
            else await c.Response.Body.WriteAsync(bytes);
            c.Response.ContentType = "application/problem+json";
        }, new CaptureOptions(false, true));
        Assert.Same(prior, context.Features.Get<IHttpResponseBodyFeature>());
        Assert.Equal(bytes, output.ToArray());
        var payload = Assert.Single(sink.Items);
        Assert.Equal(new string('x', 4095), Property(payload, "ResponseBody"));
        Assert.Equal(true, Property(payload, "Truncated"));
        Assert.Equal(activity.Id, Property(payload, "ActivityId"));
    }

    [Theory]
    [InlineData("HEAD", 200, "application/json", false, false)]
    [InlineData("GET", 204, "application/json", false, false)]
    [InlineData("GET", 205, "application/json", false, false)]
    [InlineData("GET", 304, "application/json", false, false)]
    [InlineData("GET", 101, "application/json", false, false)]
    [InlineData("GET", 200, "text/event-stream", false, false)]
    [InlineData("GET", 200, "application/json; charset=utf-16", false, false)]
    [InlineData("GET", 200, "application/json", true, false)]
    [InlineData("GET", 200, "application/json", false, true)]
    public async Task OmitsIneligibleResponses(string method, int status, string type, bool compressed, bool streaming)
    {
        using var sink = new Subscription();
        using var activity = new Activity("request").Start();
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();
        await HttpPayloadTracing.CaptureAsync(context, async c =>
        {
            if (streaming) c.Features.Get<IHttpResponseBodyFeature>()!.DisableBuffering();
            c.Response.StatusCode = status;
            c.Response.ContentType = type;
            if (compressed) c.Response.Headers.ContentEncoding = "gzip";
            await c.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{}"));
        }, new CaptureOptions(false, true));
        Assert.Empty(sink.Items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FaultOrAbortRestoresFeatureWithoutPublishing(bool abort)
    {
        using var sink = new Subscription();
        using var activity = new Activity("request").Start();
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var prior = context.Features.Get<IHttpResponseBodyFeature>();
        if (abort) context.RequestAborted = new CancellationToken(true);
        async Task Next(HttpContext c)
        {
            c.Response.ContentType = "application/json";
            await c.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{}"));
            if (!abort) throw new InvalidOperationException("endpoint");
        }
        if (abort) await HttpPayloadTracing.CaptureAsync(context, Next, new(false, true));
        else await Assert.ThrowsAsync<InvalidOperationException>(() => HttpPayloadTracing.CaptureAsync(context, Next, new(false, true)));
        Assert.Same(prior, context.Features.Get<IHttpResponseBodyFeature>());
        Assert.Empty(sink.Items);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4096)]
    [InlineData(4097)]
    public async Task ExactLimitAndEmptyBodies(int length)
    {
        using var sink = new Subscription();
        using var activity = new Activity("request").Start();
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await HttpPayloadTracing.CaptureAsync(context, async c =>
        {
            c.Response.ContentType = "application/json";
            await c.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(new string('a', length)));
        }, new(false, true));
        if (length == 0) Assert.Empty(sink.Items);
        else
        {
            var payload = Assert.Single(sink.Items);
            Assert.Equal(Math.Min(length, 4096), ((string)Property(payload, "ResponseBody")!).Length);
            Assert.Equal(length > 4096, Property(payload, "Truncated"));
        }
    }

    [Fact]
    public async Task MixedWritesAndLifecycleForwardToServer()
    {
        using var stream = new MemoryStream();
        var original = new ServerFeature(stream);
        var feature = new ResponseCaptureFeature(original);
        using var cancellation = new CancellationTokenSource();
        await feature.StartAsync(cancellation.Token);
        feature.Stream.Write(new byte[] { 1, 2 }, 0, 2);
        new byte[] { 3, 4 }.CopyTo(feature.Writer.GetMemory(2));
        feature.Writer.Advance(2);
        await feature.Writer.FlushAsync();
        await feature.Stream.FlushAsync(cancellation.Token);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, stream.ToArray());
        Assert.Equal(4, feature.Buffer.CapturedLength);
        await feature.CompleteAsync();
        Assert.Equal(1, original.Starts);
        Assert.Equal(1, original.Completes);
        Assert.Equal(cancellation.Token, original.Token);
        await feature.SendFileAsync("unchanged-path", 2, 7, cancellation.Token);
        Assert.Equal(("unchanged-path", 2L, (long?)7), original.File);
        Assert.True(feature.Skipped);
        feature.DisableBuffering();
        Assert.True(original.Disabled);
        Assert.True(stream.CanWrite);
    }

    [Fact]
    public async Task CanceledPipeWriteNeitherWritesNorCaptures()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        var feature = new ResponseCaptureFeature(new PipeFeature(pipe.Writer));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await feature.Writer.WriteAsync(Encoding.UTF8.GetBytes("null"), new CancellationToken(true)));
        await feature.Writer.WriteAsync(Encoding.UTF8.GetBytes("{}"));
        await feature.Writer.CompleteAsync();

        var read = await pipe.Reader.ReadAsync();
        Assert.Equal("{}", Encoding.UTF8.GetString(read.Buffer));
        Assert.Equal("{}", feature.Buffer.GetText());
    }

    private sealed class PipeFeature : IHttpResponseBodyFeature
    {
        internal PipeFeature(System.IO.Pipelines.PipeWriter writer) => Writer = writer;
        public Stream Stream => Stream.Null;
        public System.IO.Pipelines.PipeWriter Writer { get; }
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CompleteAsync() => Task.CompletedTask;
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ServerFeature : IHttpResponseBodyFeature
    {
        internal int Starts, Completes;
        internal bool Disabled;
        internal CancellationToken Token;
        internal (string, long, long?) File;
        public Stream Stream { get; }
        public System.IO.Pipelines.PipeWriter Writer { get; }
        internal ServerFeature(Stream stream)
        {
            Stream = stream;
            Writer = System.IO.Pipelines.PipeWriter.Create(stream, new(leaveOpen: true));
        }
        public void DisableBuffering() => Disabled = true;
        public Task StartAsync(CancellationToken cancellationToken = default) { Starts++; Token = cancellationToken; return Task.CompletedTask; }
        public Task CompleteAsync() { Completes++; return Task.CompletedTask; }
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        { File = (path, offset, count); Token = cancellationToken; return Task.CompletedTask; }
    }

    private static object? Property(object payload, string name) => payload.GetType().GetProperty(name)!.GetValue(payload);
    private sealed class Observer<T> : IObserver<T>
    {
        private readonly Action<T> _next;
        internal Observer(Action<T> next) => _next = next;
        public void OnNext(T value) => _next(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
    private sealed class Subscription : IDisposable
    {
        private readonly List<IDisposable> _subscriptions = new();
        internal List<object> Items { get; } = new();
        internal Subscription() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(l =>
        {
            if (l.Name == "Tye2.HttpPayloads") _subscriptions.Add(l.Subscribe(new Observer<KeyValuePair<string, object?>>(v => Items.Add(v.Value!))));
        })));
        public void Dispose() { foreach (var s in _subscriptions) s.Dispose(); }
    }
}
