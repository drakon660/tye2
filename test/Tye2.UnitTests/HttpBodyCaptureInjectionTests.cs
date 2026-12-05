using System;
using System.Collections.Generic;
using System.IO;
using Tye2.Core;
using Tye2.Hosting;
using Tye2.Hosting.Model;
using Xunit;

namespace Tye2.UnitTests;

public class HttpBodyCaptureInjectionTests
{
    private static ProjectRunInfo Project(string version = "10.0", bool aspnet = true) => new(new DotnetProjectServiceBuilder(
        "app", new FileInfo("app.csproj"), ServiceSource.Configuration)
    {
        TargetFrameworkVersion = version, IsAspNet = aspnet,
        TargetPath = Path.Combine(AppContext.BaseDirectory, "Tye2.UnitTests.dll")
    });

    private static Dictionary<string, string> EnvironmentFor(bool enabled = true) => new()
    {
        ["TYE2_TRACE_HTTP_BODIES"] = enabled.ToString(),
        ["DOTNET_STARTUP_HOOKS"] = "existing-hook",
        ["ASPNETCORE_PREVENTHOSTINGSTARTUP"] = "false",
        ["ASPNETCORE_HOSTINGSTARTUPEXCLUDEASSEMBLIES"] = "",
        ["ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"] = "ExistingStartup"
    };

    [Theory]
    [InlineData("10.0")]
    [InlineData("11.0")]
    [InlineData("v11.0")]
    [InlineData("12.0")]
    public void InjectionPreservesExistingSettingsAndIsIdempotent(string version)
    {
        var environment = EnvironmentFor();
        var warnings = new List<string>();
        for (var i = 0; i < 2; i++)
            HttpBodyCaptureInjection.Configure(environment, Project(version), true, AppContext.BaseDirectory, warnings.Add);
        Assert.Empty(warnings);
        var source = Path.Combine(AppContext.BaseDirectory, "Tye2.Hosting.HttpDiagnostics.dll");
        var staged = HttpBodyCaptureInjection.StageAssembly(source);
        Assert.NotEqual(source, staged);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(staged));
        Assert.Equal("existing-hook" + Path.PathSeparator + staged, environment["DOTNET_STARTUP_HOOKS"]);
        Assert.Equal("ExistingStartup", environment["ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"]);
    }

    [Theory]
    [InlineData(false, true, "10.0", true, false)]
    [InlineData(true, false, "10.0", true, true)]
    [InlineData(true, true, "8.0", true, true)]
    [InlineData(true, true, "9.0", true, true)]
    [InlineData(true, true, "", true, true)]
    [InlineData(true, true, "invalid", true, true)]
    [InlineData(true, true, "10.0", false, true)]
    public void DisabledOrUnsupportedServicesAreNotInjected(bool enabled, bool tracing, string version, bool aspnet, bool warn)
    {
        var environment = EnvironmentFor(enabled);
        var warnings = new List<string>();
        HttpBodyCaptureInjection.Configure(environment, Project(version, aspnet), tracing, AppContext.BaseDirectory, warnings.Add);
        Assert.Equal("existing-hook", environment["DOTNET_STARTUP_HOOKS"]);
        Assert.Equal(warn ? 1 : 0, warnings.Count);
    }

    [Theory]
    [InlineData("ASPNETCORE_PREVENTHOSTINGSTARTUP", "true")]
    [InlineData("ASPNETCORE_PREVENTHOSTINGSTARTUP", "1")]
    [InlineData("ASPNETCORE_HOSTINGSTARTUPEXCLUDEASSEMBLIES", "Other;Tye2.Hosting.HttpDiagnostics")]
    public void StartupRestrictionsAreRespected(string key, string value)
    {
        var environment = EnvironmentFor();
        environment[key] = value;
        var warnings = new List<string>();
        HttpBodyCaptureInjection.Configure(environment, Project(), true, AppContext.BaseDirectory, warnings.Add);
        Assert.Single(warnings);
        Assert.Equal("existing-hook", environment["DOTNET_STARTUP_HOOKS"]);
    }

    [Fact]
    public void MissingInjectorAndExecutableServicesAreSkipped()
    {
        var environment = EnvironmentFor();
        var warnings = new List<string>();
        HttpBodyCaptureInjection.Configure(environment, Project(), true, Path.Combine(AppContext.BaseDirectory, "missing"), warnings.Add);
        HttpBodyCaptureInjection.Configure(environment, new ExecutableRunInfo("app", ".", null), true, AppContext.BaseDirectory, warnings.Add);
        Assert.Equal(2, warnings.Count);
        Assert.Equal("existing-hook", environment["DOTNET_STARTUP_HOOKS"]);
    }

    [Fact]
    public void ConcurrentStagingAndPublishWhileStagedImageIsLocked()
    {
        var root = Path.Combine(Path.GetTempPath(), "tye2-stage-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "published.dll");
            var cache = Path.Combine(root, "cache");
            File.WriteAllText(source, "first version");
            var paths = new System.Collections.Concurrent.ConcurrentBag<string>();
            System.Threading.Tasks.Parallel.For(0, 20, _ => paths.Add(HttpBodyCaptureInjection.StageAssembly(source, cache)));
            var staged = Assert.Single(System.Linq.Enumerable.Distinct(paths));
            Assert.Equal("first version", File.ReadAllText(staged));
            using (var loadedImage = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // Simulate a child holding the staged DLL while publish replaces its source.
                File.WriteAllText(source, "second version");
                var next = HttpBodyCaptureInjection.StageAssembly(source, cache);
                Assert.NotEqual(staged, next);
                Assert.Equal("second version", File.ReadAllText(next));
                Assert.Equal("first version", File.ReadAllText(staged));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void StagerReusesCopyWithoutReadingSource()
    {
        WithStagingRoot((source, cache) =>
        {
            var stager = new HttpDiagnosticsStager(cache);
            var staged = stager.Stage(source);
            // An exclusive lock makes any read of the source fail, so only the cache can answer.
            using (new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Equal(staged, stager.Stage(source));
        });
    }

    [Fact]
    public void StagerRestagesWhenSourceChanges()
    {
        WithStagingRoot((source, cache) =>
        {
            var stager = new HttpDiagnosticsStager(cache);
            var first = stager.Stage(source);
            File.WriteAllText(source, "second version, longer");
            var next = stager.Stage(source);
            Assert.NotEqual(first, next);
            Assert.Equal("second version, longer", File.ReadAllText(next));
        });
    }

    [Theory]
    [InlineData("service-hook")]
    [InlineData(null)]
    public void FailedRestageDoesNotReusePreviousLaunchHook(string? configured)
    {
        var environment = HttpBodyCaptureInjection.CreateEnvironment();
        environment["TYE2_TRACE_HTTP_BODIES"] = "true";
        if (configured != null) environment["DOTNET_STARTUP_HOOKS"] = configured;
        var warnings = new List<string>();

        // First launch stages successfully.
        HttpBodyCaptureInjection.ResetStartupHooks(environment, configured);
        HttpBodyCaptureInjection.Configure(environment, Project(), true, AppContext.BaseDirectory, warnings.Add,
            _ => "first-launch-hook");
        Assert.EndsWith("first-launch-hook", environment["DOTNET_STARTUP_HOOKS"]);

        // Restart: staging fails, so capture is skipped and only the service's own hooks remain.
        HttpBodyCaptureInjection.ResetStartupHooks(environment, configured);
        HttpBodyCaptureInjection.Configure(environment, Project(), true, AppContext.BaseDirectory, warnings.Add,
            _ => throw new IOException("staged copy does not match"));

        Assert.Single(warnings);
        if (configured == null) Assert.False(environment.ContainsKey("DOTNET_STARTUP_HOOKS"));
        else Assert.Equal(configured, environment["DOTNET_STARTUP_HOOKS"]);
    }

    [Fact]
    public void RepeatedLaunchesDoNotDuplicateHooks()
    {
        var environment = HttpBodyCaptureInjection.CreateEnvironment();
        environment["TYE2_TRACE_HTTP_BODIES"] = "true";
        environment["DOTNET_STARTUP_HOOKS"] = "service-hook";
        for (var launch = 0; launch < 3; launch++)
        {
            HttpBodyCaptureInjection.ResetStartupHooks(environment, "service-hook");
            HttpBodyCaptureInjection.Configure(environment, Project(), true, AppContext.BaseDirectory, _ => { },
                _ => $"hook-{launch}");
            Assert.Equal("service-hook" + Path.PathSeparator + $"hook-{launch}", environment["DOTNET_STARTUP_HOOKS"]);
        }
    }

    [Fact]
    public void StagerRepairsCorruptCopyWithUnchangedSource()
    {
        WithStagingRoot((source, cache) =>
        {
            var stager = new HttpDiagnosticsStager(cache);
            var staged = stager.Stage(source);
            File.WriteAllText(staged, "wrong version");

            Assert.Equal(staged, stager.Stage(source));
            Assert.Equal("first version", File.ReadAllText(staged));
        });
    }

    [Fact]
    public void LowercaseStartupHooksAreExtendedOnWindows()
    {
        var environment = HttpBodyCaptureInjection.CreateEnvironment();
        environment["tye2_trace_http_bodies"] = "true";
        environment["dotnet_startup_hooks"] = "existing-hook";
        HttpBodyCaptureInjection.Configure(environment, Project(), true, AppContext.BaseDirectory, _ => { },
            _ => "capture-hook");
        if (OperatingSystem.IsWindows())
        {
            // One variable, keeping the service's spelling and its existing hook.
            Assert.Equal("existing-hook" + Path.PathSeparator + "capture-hook", environment["dotnet_startup_hooks"]);
            Assert.Equal("dotnet_startup_hooks", Assert.Single(environment.Keys,
                name => HttpBodyCaptureInjection.NamesEqual(name, "DOTNET_STARTUP_HOOKS")));
        }
        else
        {
            // Names are case-sensitive here, so lowercase variables do not enable capture.
            Assert.Equal("existing-hook", environment["dotnet_startup_hooks"]);
            Assert.False(environment.ContainsKey("DOTNET_STARTUP_HOOKS"));
        }
    }

    [Fact]
    public void MixedCaseOverrideKeepsCaptureHookOnEffectiveValue()
    {
        // An env_file sets the uppercase name, a service override the lowercase one.
        var environment = HttpBodyCaptureInjection.CreateEnvironment();
        environment["TYE2_TRACE_HTTP_BODIES"] = "true";
        environment["DOTNET_STARTUP_HOOKS"] = "from-env-file";
        environment["dotnet_startup_hooks"] = "from-override";
        HttpBodyCaptureInjection.Configure(environment, Project(), true, AppContext.BaseDirectory, _ => { },
            _ => "capture-hook");

        // What the child process sees: on Windows, names collapse case-insensitively
        // and the last entry wins, as ProcessStartInfo.Environment does.
        var child = new Dictionary<string, string>(HttpBodyCaptureInjection.NameComparer);
        foreach (var (key, value) in environment) child[key] = value;

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("from-override" + Path.PathSeparator + "capture-hook", Assert.Single(child,
                pair => HttpBodyCaptureInjection.NamesEqual(pair.Key, "DOTNET_STARTUP_HOOKS")).Value);
        }
        else
        {
            Assert.Equal("from-env-file" + Path.PathSeparator + "capture-hook", child["DOTNET_STARTUP_HOOKS"]);
            Assert.Equal("from-override", child["dotnet_startup_hooks"]);
        }
    }

    [Fact]
    public void TamperedStagedCopyIsReplacedBeforeReuse()
    {
        WithStagingRoot((source, cache) =>
        {
            var staged = HttpBodyCaptureInjection.StageAssembly(source, cache);
            File.WriteAllText(staged, "replaced by someone else");
            Assert.Equal(staged, HttpBodyCaptureInjection.StageAssembly(source, cache));
            Assert.Equal("first version", File.ReadAllText(staged));
        });
    }

    [Fact]
    public void DefaultCacheIsPerUserAndNotInTempDirectory()
    {
        var staged = HttpBodyCaptureInjection.StageAssembly(Path.Combine(AppContext.BaseDirectory, "Tye2.Hosting.HttpDiagnostics.dll"));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.StartsWith(Path.Combine(local, "tye2", "http-diagnostics"), staged);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                new DirectoryInfo(Path.GetDirectoryName(staged)!).UnixFileMode);
    }

    [Fact]
    public void StagerRestagesWhenStagedCopyIsDeleted()
    {
        WithStagingRoot((source, cache) =>
        {
            var stager = new HttpDiagnosticsStager(cache);
            var staged = stager.Stage(source);
            File.Delete(staged);
            Assert.Equal(staged, stager.Stage(source));
            Assert.Equal("first version", File.ReadAllText(staged));
        });
    }

    [Fact]
    public void ConfigureUsesProvidedStager()
    {
        var environment = EnvironmentFor();
        var warnings = new List<string>();
        var staged = new List<string>();
        HttpBodyCaptureInjection.Configure(environment, Project(), true, AppContext.BaseDirectory, warnings.Add,
            source => { staged.Add(source); return "staged-hook"; });
        Assert.Empty(warnings);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "Tye2.Hosting.HttpDiagnostics.dll"), Assert.Single(staged));
        Assert.Equal("existing-hook" + Path.PathSeparator + "staged-hook", environment["DOTNET_STARTUP_HOOKS"]);
    }

    private static void WithStagingRoot(Action<string, string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "tye2-stage-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "published.dll");
            File.WriteAllText(source, "first version");
            test(source, Path.Combine(root, "cache"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("zipkin", false)]
    [InlineData("zipkin=http://localhost:9411", true)]
    [InlineData("other=http://localhost", false)]
    public void RequiresConfiguredZipkin(string? provider, bool expected) =>
        Assert.Equal(expected, ProcessRunnerOptions.FromHostOptions(new HostOptions { DistributedTraceProvider = provider }).HttpBodyTracingEnabled);
}
