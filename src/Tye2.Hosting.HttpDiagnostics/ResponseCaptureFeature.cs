using System;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;

namespace Tye2.Hosting.HttpDiagnostics;

// Decorate both server abstractions without replacing the server's pipe or forcing flushes.
internal sealed class ResponseCaptureFeature : IHttpResponseBodyFeature
{
    private readonly IHttpResponseBodyFeature _inner;
    internal BodyCaptureBuffer Buffer { get; } = new();
    internal bool Skipped { get; private set; }
    public Stream Stream { get; }
    private PipeWriter? _writer;
    public PipeWriter Writer => _writer ??= new WritePipe(_inner.Writer, Capture);

    internal ResponseCaptureFeature(IHttpResponseBodyFeature inner)
    {
        _inner = inner;
        Stream = new WriteStream(inner.Stream, Capture);
    }

    private delegate void CaptureBytes(ReadOnlySpan<byte> bytes);
    private void Capture(ReadOnlySpan<byte> bytes)
    {
        if (Skipped) return;
        try { Buffer.Capture(bytes); }
        catch (Exception) { Skipped = true; }
    }
    public void DisableBuffering() { Skipped = true; _inner.DisableBuffering(); }
    public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);
    public Task CompleteAsync() => _inner.CompleteAsync();
    public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        Skipped = true;
        return _inner.SendFileAsync(path, offset, count, cancellationToken);
    }

    private sealed class WritePipe(PipeWriter inner, CaptureBytes capture) : PipeWriter
    {
        private Memory<byte> _memory;
        public override Memory<byte> GetMemory(int sizeHint = 0) => _memory = inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        public override void Advance(int bytes)
        {
            if (bytes >= 0 && bytes <= _memory.Length) capture(_memory.Span.Slice(0, bytes));
            inner.Advance(bytes);
            _memory = default;
        }
        // The base WriteAsync copies into the buffer and advances before it checks
        // cancellation, so a canceled write would still leave its bytes in the response.
        // Delegate to the server's writer, which checks first, and capture only on success.
        public override async ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            var result = await inner.WriteAsync(source, cancellationToken);
            capture(source.Span);
            return result;
        }
        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => inner.FlushAsync(cancellationToken);
        public override bool CanGetUnflushedBytes => inner.CanGetUnflushedBytes;
        public override long UnflushedBytes => inner.UnflushedBytes;
    }

    private sealed class WriteStream(Stream inner, CaptureBytes capture) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); capture(buffer.AsSpan(offset, count)); }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            capture(buffer);
        }
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { await inner.WriteAsync(buffer, offset, count, cancellationToken); capture(buffer.AsSpan(offset, count)); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { await inner.WriteAsync(buffer, cancellationToken); capture(buffer.Span); }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
