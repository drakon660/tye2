// See the LICENSE file in the project root for more information.
using System;
using System.Collections.Concurrent;
using System.IO;

namespace Tye2.Hosting;

// Remembers the source hash for one tye run. Rebuilds invalidate the entry by changing
// the source size or write time. Every launch verifies the staged file against that hash.
internal sealed class HttpDiagnosticsStager
{
    private readonly ConcurrentDictionary<string, Entry> _staged = new(StringComparer.Ordinal);
    private readonly string? _cacheRoot;

    internal HttpDiagnosticsStager(string? cacheRoot = null) => _cacheRoot = cacheRoot;

    internal string Stage(string source)
    {
        var info = new FileInfo(source);
        var length = info.Length;
        var modified = info.LastWriteTimeUtc;

        if (_staged.TryGetValue(source, out var hit) &&
            hit.Length == length && hit.Modified == modified && HttpBodyCaptureInjection.HasHash(hit.Path, hit.Hash))
        {
            return hit.Path;
        }

        var staged = HttpBodyCaptureInjection.StageAssembly(source, _cacheRoot, out var hash);
        _staged[source] = new Entry(length, modified, staged, hash);
        return staged;
    }

    private readonly record struct Entry(long Length, DateTime Modified, string Path, byte[] Hash);
}
