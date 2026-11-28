// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Tye2.Core;
using Tye2.Hosting.Model;
using Tye2.Hosting.Watch;
using Tye2.Hosting.Watch.Internal;

namespace Tye2.Hosting
{
    public class ProcessRunner : IApplicationProcessor
    {
        private const string ProcessReplicaStore = "process";
        private const int MissingFrameworkExitCode = -2147450730;
        private const string ProcessIdKey = "pid";
        private const string ProcessStartTimeUtcTicksKey = "startTimeUtcTicks";

        private readonly ILogger _logger;
        private readonly ProcessRunnerOptions _options;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _captureWarnings = new();
        private readonly HttpDiagnosticsStager _httpDiagnosticsStager = new();
        private readonly ReplicaRegistry _replicaRegistry;

        private readonly BuildWatcher _watchBuilderWorker;

        public ProcessRunner(ILogger logger, ReplicaRegistry replicaRegistry, ProcessRunnerOptions options)
        {
            _logger = logger;
            _replicaRegistry = replicaRegistry;
            _options = options;

            _watchBuilderWorker = new BuildWatcher(logger);
        }

        public async Task StartAsync(Application application)
        {
            foreach (var service in application.Services.Values)
                WarnIfCaptureUnsupported(service);
            await PurgeFromPreviousRun();

            await _watchBuilderWorker.StartAsync(application.BuildSolution, application.ContextDirectory);

            await BuildAndRunProjects(application);
        }

        public async Task StopAsync(Application application)
        {
            await _watchBuilderWorker.StopAsync();

            await KillRunningProcesses(application.Services);
        }

        private async Task BuildAndRunProjects(Application application)
        {
            var projectGroups = new Dictionary<string, ProjectGroup>();
            var groupCount = 0;

            foreach (var service in application.Services.Values)
            {
                var serviceDescription = service.Description;

                string path;
                string args;
                var buildProperties = string.Empty;
                string workingDirectory;
                if (serviceDescription.RunInfo is ProjectRunInfo project)
                {
                    path = project.RunCommand;
                    workingDirectory = project.ProjectFile.Directory!.FullName;
                    args = project.Args == null ? project.RunArguments : project.RunArguments + " " + project.Args;
                    buildProperties = project.BuildProperties.Aggregate(string.Empty, (current, property) => current + $";{property.Key}={property.Value}").TrimStart(';');

                    service.Status.ProjectFilePath = project.ProjectFile.FullName;
                }
                else if (serviceDescription.RunInfo is ExecutableRunInfo executable)
                {
                    path = executable.Executable;
                    workingDirectory = executable.WorkingDirectory!;
                    args = executable.Args ?? "";
                }
                else if (serviceDescription.RunInfo is AzureFunctionRunInfo function)
                {
                    path = function.FuncExecutablePath!;
                    workingDirectory = new DirectoryInfo(function.FunctionPath).FullName;
                    // todo make sure to exclude functions app from implied tye running.

                    args = function.Args ?? $"start --build";
                }
                else
                {
                    continue;
                }

                // If this is a dll then use dotnet to run it
                if (Path.GetExtension(path) == ".dll")
                {
                    args = $"\"{path}\" {args}".Trim();
                    path = "dotnet";
                }

                service.Status.ExecutablePath = path;
                service.Status.WorkingDirectory = workingDirectory;
                service.Status.Args = args;

                // TODO instead of always building with projects, try building with sln if available.
                if (service.Status.ProjectFilePath != null &&
                    service.Description.RunInfo is ProjectRunInfo project2 &&
                    project2.Build &&
                    _options.BuildProjects)
                {
                    if (!projectGroups.TryGetValue(buildProperties, out var projectGroup))
                    {
                        projectGroup = new ProjectGroup("ProjectGroup" + groupCount);
                        projectGroups[buildProperties] = projectGroup;
                        groupCount++;
                    }

                    projectGroup.Services.Add(service);
                }
            }

            if (projectGroups.Count > 0)
            {
                using var directory = TempDirectory.Create();

                var projectPath = Path.Combine(directory.DirectoryPath, Path.GetRandomFileName() + ".proj");

                var sb = new StringBuilder();
                sb.AppendLine(@"<Project DefaultTargets=""Build"">");

                foreach (var group in projectGroups)
                {
                    sb.AppendLine(@"    <ItemGroup>");
                    foreach (var p in group.Value.Services)
                    {
                        sb.AppendLine($"        <{group.Value.GroupName} Include=\"{p.Status.ProjectFilePath}\" />");
                    }
                    sb.AppendLine(@"    </ItemGroup>");
                }

                sb.AppendLine($@"    <Target Name=""Build"">");
                foreach (var group in projectGroups)
                {
                    sb.AppendLine($@"        <MsBuild Projects=""@({group.Value.GroupName})"" Properties=""{group.Key}"" BuildInParallel=""true"" />");
                }

                sb.AppendLine("    </Target>");
                sb.AppendLine("</Project>");
                File.WriteAllText(projectPath, sb.ToString());

                _logger.LogInformation("Building projects");

                var buildResult = await ProcessUtil.RunAsync("dotnet", $"build --no-restore \"{projectPath}\" /nologo", throwOnError: false, workingDirectory: application.ContextDirectory);

                if (buildResult.ExitCode != 0)
                {
                    throw new TyeBuildException($"Building projects failed with exit code {buildResult.ExitCode}: \r\n{buildResult.StandardOutput}");
                }
            }

            foreach (var s in application.Services)
            {
                switch (s.Value.ServiceType)
                {
                    case ServiceType.Executable:
                        LaunchService(application, s.Value);
                        break;
                    case ServiceType.Project:
                        LaunchService(application, s.Value);
                        break;
                    case ServiceType.Function:
                        LaunchService(application, s.Value);
                        break;
                };
            }
        }

        private void ConfigureHttpBodyCapture(IDictionary<string, string> environment, Service service) =>
            HttpBodyCaptureInjection.Configure(environment, service.Description.RunInfo, _options.HttpBodyTracingEnabled,
                AppContext.BaseDirectory, message => WarnHttpBodyCapture(service, message), _httpDiagnosticsStager.Stage);

        internal void WarnIfCaptureUnsupported(Service service)
        {
            if (service.Description.RunInfo is not DockerRunInfo ||
                !HttpBodyCaptureInjection.IsCaptureRequested(name =>
                    service.Description.Configuration.LastOrDefault(variable => HttpBodyCaptureInjection.NamesEqual(variable.Name, name) && variable.Value != null)?.Value
                    ?? Environment.GetEnvironmentVariable(name)))
                return;

            WarnHttpBodyCapture(service, _options.HttpBodyTracingEnabled
                ? "is not supported for Docker services; skipped."
                : "requires a configured Zipkin tracing provider; skipped.");
        }

        private void WarnHttpBodyCapture(Service service, string message)
        {
            if (_captureWarnings.TryAdd(service.Description.Name, 0))
                _logger.LogWarning("HTTP body capture for {Service}: {Reason}", service.Description.Name, message);
        }

        private void LaunchService(Application application, Service service)

        {
            var processInfo = (service.Items.ContainsKey(typeof(ProcessInfo)) ? (ProcessInfo?)service.Items[typeof(ProcessInfo)] : null)
                                      ?? new ProcessInfo(new Task[service.Description.Replicas]);
            var serviceName = service.Description.Name;

            // Set by BuildAndRunService
            var args = service.Status.Args!;
            var path = service.Status.ExecutablePath!;
            var workingDirectory = service.Status.WorkingDirectory!;

            async Task RunApplicationAsync(IEnumerable<(int ExternalPort, int Port, string? Protocol, string? Host)> ports, string copiedArgs)
            {
                // Make sure we yield before trying to start the process, this is important so we don't block startup
                await Task.Yield();

                var hasPorts = ports.Any();

                var environment = HttpBodyCaptureInjection.CreateEnvironment();
                // Default to development environment
                environment["DOTNET_ENVIRONMENT"] = "Development";
                environment["ASPNETCORE_ENVIRONMENT"] = "Development";

                // Set up environment variables to use the version of dotnet we're using to run
                // this is important for tests where we're not using a globally-installed dotnet.
                var dotnetRoot = GetDotnetRoot();
                if (dotnetRoot is object)
                {
                    environment["DOTNET_ROOT"] = dotnetRoot;
                    environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
                    environment["PATH"] = $"{dotnetRoot};{Environment.GetEnvironmentVariable("PATH")}";
                }

                application.PopulateEnvironment(service, (k, v) => environment[k] = v);
                var configuredStartupHooks = environment.GetValueOrDefault(HttpBodyCaptureInjection.StartupHooksVariable);

                if (hasPorts)
                {
                    // These are the ports that the application should use for binding

                    // 1. Configure ASP.NET Core to bind to those same ports
                    var urlPorts = ports.Where(p => p.Protocol == null || p.Protocol == "http" || p.Protocol == "https");
                    environment["ASPNETCORE_URLS"] = string.Join(";", urlPorts.Select(p => $"{p.Protocol ?? "http"}://{p.Host ?? application.ContainerEngine.AspNetUrlsHost}:{p.Port}"));

                    // Set the HTTPS port for the redirect middleware
                    foreach (var p in ports)
                    {
                        if (string.Equals(p.Protocol, "https", StringComparison.OrdinalIgnoreCase))
                        {
                            // We need to set the redirect URL to the exposed port so the redirect works cleanly
                            environment["HTTPS_PORT"] = p.ExternalPort.ToString();
                        }
                    }

                    // 3. For non-ASP.NET Core apps, pass the same information in the PORT env variable as a semicolon separated list.
                    environment["PORT"] = string.Join(";", ports.Select(p => $"{p.Port}"));

                    if (service.ServiceType == ServiceType.Function)
                    {
                        // Need to inject port and UseHttps as an argument to func.exe rather than environment variables.
                        var binding = ports.First();
                        copiedArgs += $" --port {binding.Port}";
                        if (binding.Protocol == "https")
                        {
                            copiedArgs += " --useHttps";
                        }
                    }
                }

                var backOff = TimeSpan.FromSeconds(5);
                var consecutiveFailures = 0;
                var stopRestarting = false;

                while (!processInfo!.StoppedTokenSource.IsCancellationRequested && !stopRestarting)
                {
                    var replica = serviceName + "_" + Guid.NewGuid().ToString().Substring(0, 10).ToLower();
                    var status = new ProcessStatus(service, replica);

                    using var stoppingCts = new CancellationTokenSource();
                    status.StoppingTokenSource = stoppingCts;
                    await using var _ = processInfo.StoppedTokenSource.Token.Register(() => status.StoppingTokenSource.Cancel());

                    if (!_options.ShouldWatchService(serviceName))
                    {
                        service.Replicas[replica] = status;
                        service.ReplicaEvents.OnNext(new ReplicaEvent(ReplicaState.Added, status));
                    }

                    // This isn't your host name
                    environment["APP_INSTANCE"] = replica;

                    status.ExitCode = null;
                    status.Pid = null;
                    status.Environment = environment;

                    if (hasPorts)
                    {
                        status.Ports = ports.Select(p => p.Port);
                        status.Bindings = ports.Select(p => new ReplicaBinding() { Port = p.Port, ExternalPort = p.ExternalPort, Protocol = p.Protocol }).ToList();
                    }

                    try
                    {
                        var processSpec = new ProcessSpec
                        {
                            Executable = path,
                            WorkingDirectory = workingDirectory,
                            EnvironmentVariables = environment,
                            OutputData = data =>
                            {
                                service.Logs.OnNext($"[{replica}]: {data}");
                            },
                            ErrorData = data => service.Logs.OnNext($"[{replica}]: {data}"),
                            OnStart = pid =>
                            {
                                if (hasPorts)
                                {
                                    _logger.LogInformation("{ServiceName} running on process id {PID} bound to {Address}",
                                        replica, pid, string.Join(", ", ports.Select(p => $"{p.Protocol ?? "http"}://{p.Host ?? application.ContainerEngine.AspNetUrlsHost}:{p.Port}")));
                                }
                                else
                                {
                                    _logger.LogInformation("{ServiceName} running on process id {PID}", replica, pid);
                                }

                                // Reset the backoff and startup failure count after a successful start.
                                backOff = TimeSpan.FromSeconds(5);
                                consecutiveFailures = 0;

                                status.Pid = pid;

                                WriteReplicaToStore(pid);

                                if (_options.ShouldWatchService(serviceName))
                                {
                                    // OnStart/OnStop will be called multiple times for watch.
                                    // Watch will constantly be adding and removing from the list, so only add here for watch.
                                    service.Replicas[replica] = status;
                                    service.ReplicaEvents.OnNext(new ReplicaEvent(ReplicaState.Added, status));
                                }

                                service.ReplicaEvents.OnNext(new ReplicaEvent(ReplicaState.Started, status));
                            },
                            OnStop = exitCode =>
                            {
                                status.ExitCode = exitCode;

                                if (status.Pid != null)
                                {
                                    service.ReplicaEvents.OnNext(new ReplicaEvent(ReplicaState.Stopped, status));
                                }

                                if (!_options.ShouldWatchService(serviceName))
                                {
                                    // Only increase backoff when not watching project as watch will wait for file changes before rebuild.
                                    backOff *= 2;
                                }
                                if (!processInfo.StoppedTokenSource.IsCancellationRequested)
                                {
                                    if (exitCode == 0)
                                    {
                                        consecutiveFailures = 0;
                                    }
                                    else
                                    {
                                        consecutiveFailures++;
                                        service.Restarts++;

                                        if (IsFatalStartupExitCode(exitCode))
                                        {
                                            stopRestarting = true;
                                            _logger.LogError("{ServiceName} hit fatal startup exit code {ExitCode}. Stopping restart loop.", replica, exitCode);
                                        }
                                        else if (!_options.ShouldWatchService(serviceName) && consecutiveFailures >= _options.MaxRestarts)
                                        {
                                            stopRestarting = true;
                                            _logger.LogError("{ServiceName} reached max restart attempts ({MaxRestarts}) after non-zero exits. Stopping restart loop.", replica, _options.MaxRestarts);
                                        }
                                    }
                                }

                                service.Replicas.TryRemove(replica, out var _);
                                service.ReplicaEvents.OnNext(new ReplicaEvent(ReplicaState.Removed, status));

                                if (status.ExitCode != null)
                                {
                                    _logger.LogInformation("{ServiceName} process exited with exit code {ExitCode}", replica, status.ExitCode);
                                }
                            },
                            Build = async () =>
                            {
                                if (service.Description.RunInfo is ProjectRunInfo)
                                {
                                    var exitCode = await _watchBuilderWorker!.BuildProjectFileAsync(service.Status.ProjectFilePath!);
                                    _logger.LogInformation($"Built {service.Status.ProjectFilePath} with exit code {exitCode}");
                                    return exitCode;
                                }

                                return 0;
                            }
                        };

                        void PrepareLaunch()
                        {
                            HttpBodyCaptureInjection.ResetStartupHooks(environment, configuredStartupHooks);
                            ConfigureHttpBodyCapture(environment, service);

                            if (_options.ShouldDebugService(serviceName))
                            {
                                HttpBodyCaptureInjection.AppendHook(environment, Path.Combine(AppContext.BaseDirectory, "Tye2.Hosting.Runtime.dll"));
                            }

                            var launchArgs = copiedArgs;
                            foreach (var env in environment)
                            {
                                launchArgs = launchArgs.Replace($"%{env.Key}%", env.Value);
                            }
                            processSpec.Arguments = launchArgs;
                            _logger.LogInformation("Launching service {ServiceName}: {ExePath} {args}", replica, path, launchArgs);
                            service.Logs.OnNext($"[{replica}]:{path} {launchArgs}");
                        }

                        if (_options.ShouldWatchService(serviceName) && (service.Description.RunInfo is ProjectRunInfo runInfo))
                        {
                            var projectFile = runInfo.ProjectFile.FullName;
                            var fileSetFactory = new MsBuildFileSetFactory(_logger,
                                projectFile,
                                waitOnError: true,
                                trace: false);
                            environment["DOTNET_WATCH"] = "1";

                            await new DotNetWatcher(_logger)
                                .WatchAsync(processSpec, fileSetFactory, replica, status.StoppingTokenSource.Token, PrepareLaunch);
                        }
                        else if (_options.ShouldWatchService(serviceName) && (service.Description.RunInfo is AzureFunctionRunInfo azureFunctionRunInfo) && !string.IsNullOrEmpty(azureFunctionRunInfo.ProjectFile))
                        {
                            var projectFile = azureFunctionRunInfo.ProjectFile;
                            var fileSetFactory = new MsBuildFileSetFactory(_logger,
                                projectFile,
                                waitOnError: true,
                                trace: false);
                            environment["DOTNET_WATCH"] = "1";

                            await new DotNetWatcher(_logger)
                                .WatchAsync(processSpec, fileSetFactory, replica, status.StoppingTokenSource.Token, PrepareLaunch);
                        }
                        else
                        {
                            PrepareLaunch();
                            await ProcessUtil.RunAsync(processSpec, status.StoppingTokenSource.Token, throwOnError: false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(0, ex, "Failed to launch process for service {ServiceName}", replica);

                        if (!_options.ShouldWatchService(serviceName))
                        {
                            // Only increase backoff when not watching project as watch will wait for file changes before rebuild.
                            backOff *= 2;
                        }

                        service.Restarts++;
                        consecutiveFailures++;
                        service.Replicas.TryRemove(replica, out var _);

                        if (!_options.ShouldWatchService(serviceName) && consecutiveFailures >= _options.MaxRestarts)
                        {
                            stopRestarting = true;
                            _logger.LogError("{ServiceName} reached max restart attempts ({MaxRestarts}) after launch failures. Stopping restart loop.", replica, _options.MaxRestarts);
                            continue;
                        }

                        try
                        {
                            await Task.Delay(backOff, processInfo.StoppedTokenSource.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            // Swallow cancellation exceptions and continue
                        }
                    }
                }
            }

            void Start()
            {
                if (service.Description!.Bindings.Count > 0)
                {
                    // Each replica is assigned a list of internal ports, one mapped to each external
                    // port
                    for (int i = 0; i < service.Description.Replicas; i++)
                    {
                        var ports = new List<(int, int, string?, string?)>();
                        foreach (var binding in service.Description.Bindings)
                        {
                            if (binding.Port == null)
                            {
                                continue;
                            }

                            ports.Add((binding.Port.Value, binding.ReplicaPorts[i], binding.Protocol, binding.Host));
                        }

                        processInfo!.Tasks[i] = RunApplicationAsync(ports, args);
                    }
                }
                else
                {
                    for (int i = 0; i < service.Description.Replicas; i++)
                    {
                        processInfo!.Tasks[i] = RunApplicationAsync(Enumerable.Empty<(int, int, string?, string?)>(), args);
                    }
                }
            }

            processInfo.Start = Start;
            service.Items[typeof(ProcessInfo)] = processInfo;
            if (!_options.ManualStartServices && !(_options.ServicesNotToStart?.Contains(serviceName, StringComparer.OrdinalIgnoreCase) ?? false))
            {
                processInfo.Start();
            }
            else
            {
                for (int i = 0; i < processInfo.Tasks.Length; i++)
                {
                    processInfo.Tasks[i] = Task.CompletedTask;
                }
            }
        }

        private static bool IsFatalStartupExitCode(int exitCode)
        {
            // dotnet host fatal startup error (for example missing runtime/framework)
            return exitCode == MissingFrameworkExitCode;
        }
        public static async Task RestartService(Service service)
        {
            if (service.Items.TryGetValue(typeof(ProcessInfo), out var stateObj) && stateObj is ProcessInfo state)
            {
                await KillProcessAsync(service);
                service.Restarts++;
                state.Start?.Invoke();
                await Task.WhenAll(state.Tasks);
            }
        }

        public static async Task KillProcessAsync(Service service)
        {
            if (service.Items.TryGetValue(typeof(ProcessInfo), out var stateObj) && stateObj is ProcessInfo state)
            {
                // Cancel the token before stopping the process
                state.StoppedTokenSource?.Cancel();

                await Task.WhenAll(state.Tasks);
                state.ResetStoppedTokenSource();
            }
        }

        private Task KillRunningProcesses(IDictionary<string, Service> services)
        {

            var index = 0;
            var tasks = new Task[services.Count];
            foreach (var s in services.Values)
            {
                var state = s;
                tasks[index++] = KillProcessAsync(state);
            }

            return Task.WhenAll(tasks);
        }

        private async Task PurgeFromPreviousRun()
        {
            var processReplicas = await _replicaRegistry.GetEvents(ProcessReplicaStore);
            foreach (var replica in processReplicas)
            {
                if (!replica.TryGetValue(ProcessIdKey, out var pidValue) ||
                    !int.TryParse(pidValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                {
                    continue;
                }

                if (!replica.TryGetValue(ProcessStartTimeUtcTicksKey, out var startTimeValue) ||
                    !long.TryParse(startTimeValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recordedStartTimeUtcTicks))
                {
                    _logger.LogWarning("Skipping cleanup for process {pid} from previous run because no recorded start time was found.", pid);
                    continue;
                }

                if (!ProcessUtil.TryGetProcessStartTimeUtcTicks(pid, out var currentStartTimeUtcTicks))
                {
                    continue;
                }

                if (currentStartTimeUtcTicks != recordedStartTimeUtcTicks)
                {
                    _logger.LogWarning("Skipping cleanup for process {pid} from previous run because the recorded start time no longer matches.", pid);
                    continue;
                }

                ProcessUtil.KillProcess(pid);
                _logger.LogInformation("removed process {pid} from previous run", pid);
            }

            _replicaRegistry.DeleteStore(ProcessReplicaStore);
        }

        private void WriteReplicaToStore(int pid)
        {
            if (!ProcessUtil.TryGetProcessStartTimeUtcTicks(pid, out var startTimeUtcTicks))
            {
                _logger.LogWarning("Could not record process {pid} for previous-run cleanup because its start time could not be read.", pid);
                return;
            }

            _replicaRegistry.WriteReplicaEvent(ProcessReplicaStore, new Dictionary<string, string>()
            {
                [ProcessIdKey] = pid.ToString(CultureInfo.InvariantCulture),
                [ProcessStartTimeUtcTicksKey] = startTimeUtcTicks.ToString(CultureInfo.InvariantCulture)
            });
        }

        private static string? GetDotnetRoot()
        {
            var entryPointFilePath = GetEntryPointFilePath();

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                Path.GetFileNameWithoutExtension(entryPointFilePath) == "dotnet")
            {
                return Path.GetDirectoryName(entryPointFilePath);
            }
            else if (Path.GetFileName(entryPointFilePath) == "dotnet")
            {
                return Path.GetDirectoryName(entryPointFilePath);
            }

            return null;
        }

        private static string GetEntryPointFilePath()
        {
            using var process = Process.GetCurrentProcess();
            return process.MainModule!.FileName!;
        }

        private class ProcessInfo
        {

            public ProcessInfo(Task[] tasks)
            {
                Tasks = tasks;
            }

            public Task[] Tasks { get; }

            public CancellationTokenSource StoppedTokenSource { get; private set; } = new CancellationTokenSource();
            public Action? Start { get; internal set; }
            internal void ResetStoppedTokenSource()
            {
                StoppedTokenSource.Dispose();
                StoppedTokenSource = new CancellationTokenSource();
            }
        }

        private class ProjectGroup
        {
            public ProjectGroup(string groupName)
            {
                GroupName = groupName;
            }
            public List<Service> Services { get; } = new List<Service>();
            public string GroupName { get; }
        }
    }
}
