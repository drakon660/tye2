// See the LICENSE file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Tye2.Hosting.Model;

namespace Tye2.Hosting;

internal static class HttpBodyCaptureInjection
{
    internal const string AssemblyName = "Tye2.Hosting.HttpDiagnostics";
    private static string? Value(IDictionary<string, string> environment, string key) =>
        environment.TryGetValue(key, out var value) ? value : Environment.GetEnvironmentVariable(key);

    internal static bool IsCaptureRequested(Func<string, string?> value) =>
        (bool.TryParse(value("TYE2_TRACE_HTTP_BODIES"), out var requests) && requests) ||
        (bool.TryParse(value("TYE2_TRACE_HTTP_RESPONSE_BODIES"), out var responses) && responses);

    internal static void AppendHook(IDictionary<string, string> environment, string path)
    {
        const string key = "DOTNET_STARTUP_HOOKS";
        var existing = Value(environment, key);
        if (!(existing ?? "").Split(Path.PathSeparator).Contains(path, StringComparer.Ordinal))
            environment[key] = string.IsNullOrEmpty(existing) ? path : existing + Path.PathSeparator + path;
    }

    internal static void Configure(IDictionary<string, string> environment, RunInfo? runInfo, bool tracingEnabled,
        string baseDirectory, Action<string> warn, Func<string, string>? stage = null)
    {
        if (!IsCaptureRequested(name => Value(environment, name))) return;
        if (!tracingEnabled) { warn("requires a configured Zipkin tracing provider; skipped."); return; }
        if (runInfo is not ProjectRunInfo project || !project.IsAspNet ||
            !Version.TryParse(project.TargetFrameworkVersion?.TrimStart('v'), out var version) || version.Major < 10 ||
            !File.Exists(Path.ChangeExtension(project.TargetAssemblyPath, ".runtimeconfig.json")))
        {
            warn("requires a local managed ASP.NET Core project targeting .NET 10 or later; skipped.");
            return;
        }
        var prevent = Value(environment, "ASPNETCORE_PREVENTHOSTINGSTARTUP");
        if (prevent == "1" || string.Equals(prevent, "true", StringComparison.OrdinalIgnoreCase) ||
            (Value(environment, "ASPNETCORE_HOSTINGSTARTUPEXCLUDEASSEMBLIES") ?? "").Split(';').Contains(AssemblyName, StringComparer.OrdinalIgnoreCase))
        {
            warn("hosting startup is disabled or excluded; skipped.");
            return;
        }
        var path = Path.GetFullPath(Path.Combine(baseDirectory, AssemblyName + ".dll"));
        if (!File.Exists(path)) { warn("injector DLL is missing; skipped."); return; }
        try
        {
            path = stage != null ? stage(path) : StageAssembly(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn("could not stage the injector DLL; skipped. " + ex.Message);
            return;
        }
        AppendHook(environment, path);
    }

    // Child runtimes hold DLLs open on Windows. Never let them load from the
    // installation/publish directory: each content version gets an immutable copy.
    internal static string StageAssembly(string source, string? cacheRoot = null)
    {
        var bytes = File.ReadAllBytes(source);
        var directory = Path.Combine(cacheRoot ?? Path.Combine(Path.GetTempPath(), "tye2", "http-diagnostics"),
            Convert.ToHexString(SHA256.HashData(bytes)));
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, AssemblyName + ".dll");
        if (File.Exists(destination)) return destination;

        // Publish atomically so simultaneous replicas cannot load a partial copy.
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            try { File.Move(temporary, destination); }
            catch (IOException) when (File.Exists(destination)) { /* Another launcher won the race. */ }
        }
        finally
        {
            File.Delete(temporary);
        }
        return destination;
    }
}
