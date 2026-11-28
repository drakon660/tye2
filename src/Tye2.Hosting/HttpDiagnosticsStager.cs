// See the LICENSE file in the project root for more information.
using System;
using System.Collections.Concurrent;
using System.IO;

namespace Tye2.Hosting;

// Remembers staged injector copies for one tye run. StageAssembly reads and hashes the
// whole DLL; with this cache, a replica launch or restart costs one file-status check.
// The cache is keyed on the source size and write time, so a rebuilt DLL is staged again.
// Concurrent first calls may both stage; StageAssembly is already safe for that race.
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

        // The staged copy lives in the temp directory, which may be cleaned mid-session.
        if (_staged.TryGetValue(source, out var hit) &&
            hit.Length == length && hit.Modified == modified && File.Exists(hit.Path))
        {
            return hit.Path;
        }

        var staged = HttpBodyCaptureInjection.StageAssembly(source, _cacheRoot);
        _staged[source] = new Entry(length, modified, staged);
        return staged;
    }

    private readonly record struct Entry(long Length, DateTime Modified, string Path);
}
