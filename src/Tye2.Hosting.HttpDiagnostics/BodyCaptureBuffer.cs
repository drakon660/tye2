// See the LICENSE file in the project root for more information.
using System;
using System.Text;
namespace Tye2.Hosting.HttpDiagnostics;

internal sealed class BodyCaptureBuffer
{
    private readonly byte[] _buffer = new byte[HttpPayloadTracing.CaptureLimit];
    internal int CapturedLength { get; private set; }
    internal bool Truncated { get; private set; }

    internal void Capture(ReadOnlySpan<byte> bytes)
    {
        var count = Math.Min(bytes.Length, HttpPayloadTracing.CaptureLimit - CapturedLength);
        bytes.Slice(0, count).CopyTo(_buffer.AsSpan(CapturedLength));
        CapturedLength += count;
        Truncated |= count < bytes.Length;
    }

    internal string GetText()
    {
        // A truncated UTF-8 character must not become an invalid trailing fragment.
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[HttpPayloadTracing.CaptureLimit];
        var count = decoder.GetChars(_buffer.AsSpan(0, CapturedLength), chars, flush: !Truncated);
        return new string(chars, 0, count);
    }
}
