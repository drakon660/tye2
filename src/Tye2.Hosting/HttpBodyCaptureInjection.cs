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
    internal const string StartupHooksVariable = "DOTNET_STARTUP_HOOKS";
    // Environment variable names compare the way the OS does: case-insensitively on Windows.
    internal static StringComparer NameComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool NamesEqual(string a, string b) => NameComparer.Equals(a, b);

    // A child environment built with NameComparer, so each variable has exactly one
    // effective value before the capture hook is appended. With an ordinal dictionary,
    // DOTNET_STARTUP_HOOKS and dotnet_startup_hooks could both reach process start on
    // Windows, where the later one wins and can drop the hook.
    internal static Dictionary<string, string> CreateEnvironment() => new(NameComparer);

    // Lookups rely on the dictionary's comparer; see CreateEnvironment.
    private static string? Value(IDictionary<string, string> environment, string key) =>
        environment.TryGetValue(key, out var value) ? value : Environment.GetEnvironmentVariable(key);

    internal static bool IsCaptureRequested(Func<string, string?> value) =>
        (bool.TryParse(value("TYE2_TRACE_HTTP_BODIES"), out var requests) && requests) ||
        (bool.TryParse(value("TYE2_TRACE_HTTP_RESPONSE_BODIES"), out var responses) && responses);

    // Restore the service's own hooks before each launch, so capture is validated again and
    // a failed staging check cannot leave a previous launch's hook path in use.
    internal static void ResetStartupHooks(IDictionary<string, string> environment, string? configuredHooks)
    {
        if (configuredHooks == null)
            environment.Remove(StartupHooksVariable);
        else
            environment[StartupHooksVariable] = configuredHooks;
    }

    internal static void AppendHook(IDictionary<string, string> environment, string path)
    {
        var existing = Value(environment, StartupHooksVariable);
        if (!(existing ?? "").Split(Path.PathSeparator).Contains(path, StringComparer.Ordinal))
            environment[StartupHooksVariable] = string.IsNullOrEmpty(existing) ? path : existing + Path.PathSeparator + path;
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
    //
    // The staged DLL runs inside every child process, so the cache must not be writable by
    // other accounts: it lives in the per-user local application data folder (private to the
    // user on Windows, created with mode 0700 on Unix), never in a shared temp directory.
    // An existing copy is reused only if its content hash matches the source.
    internal static string StageAssembly(string source, string? cacheRoot = null) =>
        StageAssembly(source, cacheRoot, out _);

    internal static string StageAssembly(string source, string? cacheRoot, out byte[] hash)
    {
        var bytes = File.ReadAllBytes(source);
        hash = SHA256.HashData(bytes);
        var root = cacheRoot ?? DefaultCacheRoot();
        CreatePrivateDirectory(root);
        var directory = Path.Combine(root, Convert.ToHexString(hash));
        CreatePrivateDirectory(directory);
        var destination = Path.Combine(directory, AssemblyName + ".dll");
        var replaceExisting = File.Exists(destination);
        if (replaceExisting && HasHash(destination, hash)) return destination;

        // Publish atomically so simultaneous replicas cannot load a partial copy.
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            try { File.Move(temporary, destination, overwrite: replaceExisting); }
            catch (IOException) when (HasHash(destination, hash))
            {
                // Another launcher published a verified copy first.
            }
        }
        finally
        {
            File.Delete(temporary);
        }
        return destination;
    }

    private static string DefaultCacheRoot()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        if (string.IsNullOrEmpty(local))
            throw new IOException("No per-user local application data folder is available.");
        return Path.Combine(local, "tye2", "http-diagnostics");
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var info = Directory.CreateDirectory(path, ownerOnly);
        // CreateDirectory keeps the mode of a directory that already exists, so check it.
        if ((info.UnixFileMode & ~ownerOnly) != 0 || info.LinkTarget != null)
            throw new IOException($"'{path}' must be a private directory (mode 0700).");
    }

    internal static bool HasHash(string path, byte[] expected)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return SHA256.HashData(stream).AsSpan().SequenceEqual(expected);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}
