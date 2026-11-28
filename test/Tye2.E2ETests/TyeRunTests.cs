// See the LICENSE file in the project root for more information.
#nullable disable

using System;
using System.Collections.Generic;
using System.CommandLine.IO;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using ApplicationBuilder = Tye2.Core.ApplicationBuilder;
using AwesomeAssertions;
using Refit;
using Tye2.Core;
using Tye2.E2ETests.Infrastructure;
using Tye2.Hosting;
using Tye2.Hosting.Model;
using Tye2.Hosting.Model.V1;
using Tye2.Test.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using static Tye2.Test.Infrastructure.TestHelpers;

namespace Tye2.E2ETests
{
    public class TyeRunTests
    {
        private readonly ITestOutputHelper _output;
        private readonly TestOutputLogEventSink _sink;
        private readonly JsonSerializerOptions _options;

        public TyeRunTests(ITestOutputHelper output)
        {
            _output = output;
            _sink = new TestOutputLogEventSink(output);

            _options = new JsonSerializerOptions()
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
            };

            _options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        }

        [Theory]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, true, false)]
        [InlineData(false, false, false)]
        [InlineData(true, true, true)]
        public async Task InjectsHttpCaptureWithoutApplicationReferences(bool capture, bool responses, bool prevent)
        {
            var spans = new System.Collections.Concurrent.ConcurrentBag<JsonElement>();
            var collectorBuilder = WebApplication.CreateBuilder();
            collectorBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var collector = collectorBuilder.Build();
            collector.MapPost("/api/v2/spans", async (Microsoft.AspNetCore.Http.HttpRequest request) =>
            {
                using var document = await JsonDocument.ParseAsync(request.Body);
                foreach (var span in document.RootElement.EnumerateArray()) spans.Add(span.Clone());
                return Microsoft.AspNetCore.Http.Results.StatusCode(202);
            });
            await collector.StartAsync();
            using var directory = TempDirectory.Create();
            var sample = GetSampleProjectDirectory("frontend-backend");
            foreach (var name in new[] { "frontend", "backend" })
            {
                var destination = Path.Combine(directory.DirectoryPath, name);
                Directory.CreateDirectory(destination);
                foreach (var file in new DirectoryInfo(Path.Combine(sample.FullName, name)).GetFiles())
                    file.CopyTo(Path.Combine(destination, file.Name));
            }
            var libraries = Path.Combine(GetSolutionRootDirectory("tye2"), "src") + Path.DirectorySeparatorChar;
            File.WriteAllText(Path.Combine(directory.DirectoryPath, "Directory.Build.props"),
                $"<Project><PropertyGroup><TyeLibrariesPath>{libraries}</TyeLibrariesPath></PropertyGroup></Project>");
            var config = Path.Combine(directory.DirectoryPath, "tye.yaml");
            var yaml = new StringBuilder("name: frontend-backend\nservices:\n");
            foreach (var name in new[] { "frontend", "backend" })
                yaml.AppendLine($@"- name: {name}
  project: {name}/{name}.csproj
  env:
  - name: TYE2_TRACE_HTTP_BODIES
    value: '{capture.ToString().ToLowerInvariant()}'
  - name: TYE2_TRACE_HTTP_RESPONSE_BODIES
    value: '{responses.ToString().ToLowerInvariant()}'
  - name: ASPNETCORE_PREVENTHOSTINGSTARTUP
    value: '{prevent.ToString().ToLowerInvariant()}'");
            File.WriteAllText(config, yaml.ToString());
            var application = await ApplicationFactory.CreateAsync(new OutputContext(_sink, Verbosity.Debug), new FileInfo(config));
            using var client = new HttpClient(new RetryHandler(new HttpClientHandler()));
            await RunHostingApplication(application, new HostOptions { DistributedTraceProvider = "zipkin=" + collector.Urls.Single() }, async (app, uri) =>
            {
                var service = new Uri(await GetServiceUrl(client, uri, "frontend"));
                var expected = new Dictionary<string, (string Body, bool HasRequest)>();
                foreach (var method in new[] { "GET", "POST" })
                {
                    await WaitUntilAsync(async () =>
                    {
                        var traceId = Guid.NewGuid().ToString("N");
                        using var message = new HttpRequestMessage(new HttpMethod(method), new Uri(service,
                            method == "GET" ? "/api/products" : "/api/orders"));
                        message.Headers.Add("traceparent", $"00-{traceId}-1111111111111111-01");
                        if (method == "POST") message.Content = new StringContent("{\"customerId\":\"\"}", Encoding.UTF8, "application/json");
                        using var result = await client.SendAsync(message);
                        Assert.Equal(method == "GET" ? HttpStatusCode.OK : HttpStatusCode.BadRequest, result.StatusCode);
                        expected[traceId] = (await result.Content.ReadAsStringAsync(), method == "POST");
                        return spans.Any(span => expected.ContainsKey(span.GetProperty("traceId").GetString()) &&
                            span.GetProperty("kind").GetString() == "SERVER" &&
                            span.GetProperty("tags").GetProperty("http.method").GetString() == method);
                    }, TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(300), "No sample request was exported.");
                }
                // Services must leave the published injector writable on Windows.
                using (var publishTarget = new FileStream(Path.Combine(AppContext.BaseDirectory,
                    "Tye2.Hosting.HttpDiagnostics.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    Assert.True(publishTarget.CanWrite);
                foreach (var span in spans.Where(span => expected.ContainsKey(span.GetProperty("traceId").GetString()) &&
                    span.GetProperty("kind").GetString() == "SERVER"))
                {
                    var value = expected[span.GetProperty("traceId").GetString()];
                    var tags = span.GetProperty("tags");
                    Assert.Equal(capture && !prevent && value.HasRequest, tags.TryGetProperty("http.request.body", out var captured));
                    if (capture && !prevent && value.HasRequest) Assert.Equal("{\"customerId\":\"\"}", captured.GetString());
                    Assert.Equal(responses && !prevent, tags.TryGetProperty("http.response.body", out var returned));
                    if (responses && !prevent) Assert.Equal(value.Body, returned.GetString());
                }
            });
            await collector.StopAsync();
        }

        [Fact]
        public async Task FrontendBackendRunTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                var backendResponse = await client.GetAsync(backendUri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);
            });
        }

        //[Fact(Skip = "Need to figure out how to install func before running")]
        [Fact]
        public async Task FrontendBackendAzureFunctionTest()
        {
            // Install to directory
            using var tmp = TempDirectory.Create();
            //await ProcessUtil.RunAsync("npm", "install azure-functions-core-tools@3`", workingDirectory: tmp.DirectoryPath);
            using var projectDirectory = CopyTestProjectDirectory("azure-functions");

            var content = @$"
# tye application configuration file
name: frontend-backend
services:
- name: backend
  azureFunction: backend/  
  args: start --dotnet-isolated
- name: frontend
  project: frontend/frontend.csproj";

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            await File.WriteAllTextAsync(projectFile.FullName, content);
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                var backendResponse = await client.GetAsync(backendUri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);
            });
        }

        [Fact]
        [Trait("FailsAfterNet8", "true")]
        [Trait("FailsInGithubActions", "true")]
        public async Task DaprAzureFunctionTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("dapr-function-app");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);
            
            await application.ProcessExtensionsAsync(new HostOptions(), outputContext, ExtensionContext.OperationKind.LocalRun);
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                //The backend calls the Function app via Dapr InvokeMethod. So test that that func has a sidecar, and being proxied.
                var backendUri = await GetServiceUrl(client, uri, "dapr-test-project");

                await WaitUntilAsync(
                    async () =>
                    {
                        var backendResponse = await client.GetAsync(backendUri);
                        if (!backendResponse.IsSuccessStatusCode)
                        {
                            return false;
                        }

                        var responseContent = await backendResponse.Content.ReadAsStringAsync();
                        return responseContent.Contains("Welcome to Azure Functions!");
                    },
                    TimeSpan.FromSeconds(20),
                    TimeSpan.FromMilliseconds(500),
                    "Backend did not become ready for Dapr Azure Function test in time.");
            });
        }

        [ConditionalTheory]
        [SkipIfDockerNotRunning]
        [InlineData("single-project", "mcr.microsoft.com/dotnet/aspnet:10.0")]
        public async Task SingleProjectWithDocker_UsesCorrectBaseImage(string projectName, string baseImage)
        {
            using var projectDirectory = CopyTestProjectDirectory(projectName);

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions() { Docker = true, }, async (app, uri) =>
            {
                // Make sure we're running containers
                Assert.True(app.Services.All(s => s.Value.Description.RunInfo is DockerRunInfo));

                // Ensure correct image used
                var dockerRunInfo = app.Services.Single().Value.Description.RunInfo as DockerRunInfo;
                Assert.Equal(baseImage, dockerRunInfo?.Image);

                // Ensure app runs
                var testProjectUri = await GetServiceUrl(client, uri, "test-project");
                var response = await client.GetAsync(testProjectUri);

                Assert.True(response.IsSuccessStatusCode);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        [Trait("FailsInGithubActions", "true")]
        public async Task FrontendBackendRunTestWithDocker()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions() { Docker = true, }, async (app, uri) =>
            {
                // Make sure we're running containers
                Assert.True(app.Services.All(s => s.Value.Description.RunInfo is DockerRunInfo));

                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                var backendResponse = await client.GetAsync(backendUri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);
            });
        }

        [ConditionalTheory]
        [SkipIfDockerNotRunning]
        [InlineData("Debug")]
        [InlineData("Release")]
        [Trait("FailsInGithubActions", "true")]
        public async Task FrontendBackendRunTestWithDockerAndBuildConfigurationAsProperty(string buildConfiguration)
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, $"tye-{buildConfiguration.ToLower()}-configuration.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions() { Docker = true, }, async (app, uri) =>
            {
                // Make sure we're running containers
                Assert.True(app.Services.All(s => s.Value.Description.RunInfo is DockerRunInfo));

                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                var backendResponse = await client.GetAsync(backendUri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);

                Assert.True(app.Services.All(s => s.Value.Description.RunInfo != null && ((DockerRunInfo)s.Value.Description.RunInfo).VolumeMappings.Count > 0));

                var outputFileInfos = app.Services.Select(s => new FileInfo((s.Value?.Description?.RunInfo as DockerRunInfo)?.VolumeMappings[0].Source ?? throw new InvalidOperationException())).ToList();

                Assert.True(outputFileInfos.All(f => f.Directory?.Parent?.Parent?.Name == buildConfiguration));
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task FrontendProjectBackendDocker()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            // Transform the backend into a docker image for testing
            var project = (DotnetProjectServiceBuilder)application.Services.First(s => s.Name == "backend");
            application.Services.Remove(project);

            var outputFileName = project.AssemblyName + ".dll";
            var container = new ContainerServiceBuilder(project.Name, $"mcr.microsoft.com/dotnet/aspnet:{project.TargetFrameworkVersion}", ServiceSource.Configuration)
            {
                IsAspNet = true
            };
            container.Volumes.Add(new VolumeBuilder(project.PublishDir, name: null, target: "/app"));
            container.Args = $"dotnet /app/{outputFileName} {project.Args}";
            container.Bindings.AddRange(project.Bindings.Where(b => b.Protocol != "https"));

            await ProcessUtil.RunAsync("dotnet", $"publish \"{project.ProjectFile.FullName}\"  /nologo", outputDataReceived: _sink.WriteLine, errorDataReceived: _sink.WriteLine);
            application.Services.Add(container);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                var backendResponse = await client.GetAsync(backendUri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        [Trait("FailsInGithubActions", "true")]
        public async Task FrontendDockerBackendProject()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            // Transform the backend into a docker image for testing
            var project = (DotnetProjectServiceBuilder)application.Services.First(s => s.Name == "frontend");
            application.Services.Remove(project);

            var outputFileName = project.AssemblyName + ".dll";
            var container = new ContainerServiceBuilder(project.Name, $"mcr.microsoft.com/dotnet/aspnet:{project.TargetFrameworkVersion}", ServiceSource.Configuration)
            {
                IsAspNet = true
            };
            container.Dependencies.UnionWith(project.Dependencies);
            container.Volumes.Add(new VolumeBuilder(project.PublishDir, name: null, target: "/app"));
            container.Args = $"dotnet /app/{outputFileName} {project.Args}";
            // We're not setting up the dev cert here
            container.Bindings.AddRange(project.Bindings.Where(b => b.Protocol != "https"));

            await ProcessUtil.RunAsync("dotnet", $"publish \"{project.ProjectFile.FullName}\"  /nologo", outputDataReceived: _sink.WriteLine, errorDataReceived: _sink.WriteLine);
            application.Services.Add(container);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                var backendResponse = await client.GetAsync(backendUri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);
            });
        }

        [Fact]
        public async Task FrontendBackendWatchRunTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            var hostOptions = new HostOptions();
            hostOptions.Watch.Add(ProcessRunnerOptions.AllServices);

            await RunHostingApplication(application, hostOptions, async (app, uri) =>
            {
                // make sure both are running
                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                var backendResponse = await client.GetAsync(backendUri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);

                var startupPath = Path.Combine(projectDirectory.DirectoryPath, "frontend", "Startup.cs");
                File.AppendAllText(startupPath, "\n");

                const int retries = 10;
                for (var i = 0; i < retries; i++)
                {

                    var logs = await client.GetStringAsync(new Uri(uri, $"/api/v1/logs/frontend"));

                    // "Application Started" should be logged twice due to the file change
                    if (logs.IndexOf("Application started") != logs.LastIndexOf("Application started"))
                    {
                        return;
                    }

                    await Task.Delay(500);
                }

                throw new Exception("Failed to relaunch project with dotnet watch");
            });
        }

        [Fact]
        public async Task WebAppWatchRunTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("web-app");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            var hostOptions = new HostOptions();
            hostOptions.Watch.Add(ProcessRunnerOptions.AllServices);

            await RunHostingApplication(application, hostOptions, async (app, uri) =>
            {
                // make sure app is running
                var appUri = await GetServiceUrl(client, uri, "web-app");

                var response = await client.GetAsync(appUri);

                Assert.True(response.IsSuccessStatusCode);

                var startupPath = Path.Combine(projectDirectory.DirectoryPath, "Pages", "index.cshtml");
                File.AppendAllText(startupPath, "\n");

                const int retries = 10;
                for (var i = 0; i < retries; i++)
                {

                    var logs = await client.GetStringAsync(new Uri(uri, $"/api/v1/logs/web-app"));

                    // "Application Started" should be logged twice due to the file change
                    if (logs.IndexOf("Application started") != logs.LastIndexOf("Application started"))
                    {
                        return;
                    }

                    await Task.Delay(500);
                }

                throw new Exception("Failed to relaunch project with dotnet watch");
            });
        }

        [Fact]
        public async Task DockerBaseImageAndTagTest()
        {
            using var projectDirectory = CopyTestProjectDirectory(Path.Combine("frontend-backend", "backend"));

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "backend-baseimage.csproj"));

            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            // Transform the backend into a docker image for testing
            var project = (DotnetProjectServiceBuilder)application.Services.First(s => s.Name == "backend-baseimage");

            // check ContainerInfo values
            Assert.True(string.Equals(project.ContainerInfo!.BaseImageName, "mcr.microsoft.com/dotnet/sdk"));
            Assert.True(string.Equals(project.ContainerInfo!.BaseImageTag, "8.0-focal"));

            // check projectInfo values
            var projectRunInfo = new ProjectRunInfo(project);

            Assert.True(string.Equals(projectRunInfo!.ContainerBaseImage, project.ContainerInfo.BaseImageName));
            Assert.True(string.Equals(projectRunInfo!.ContainerBaseTag, project.ContainerInfo.BaseImageTag));
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task DockerNamedVolumeTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("volume-test");
            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));

            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            // Add a volume
            var project = ((ProjectServiceBuilder)application.Services[0]);
            // Remove the existing volume so we can generate a random one for this test to avoid conflicts
            var volumeName = "tye_docker_volumes_test" + Guid.NewGuid().ToString().Substring(0, 10);
            project.Volumes.Clear();
            project.Volumes.Add(new VolumeBuilder(source: null, name: volumeName, "/data"));

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions() { Docker = true, }, async (app, serviceApi) =>
            {
                var serviceUri = await GetServiceUrl(client, serviceApi, "volume-test");

                Assert.NotNull(serviceUri);

                var response = await client.GetAsync(serviceUri);

                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

                await client.PostAsync(serviceUri, new StringContent("Things saved to the volume!"));

                Assert.Equal("Things saved to the volume!", await client.GetStringAsync(serviceUri));
            });

            await RunHostingApplication(application, new HostOptions() { Docker = true, }, async (app, serviceApi) =>
            {
                var serviceUri = await GetServiceUrl(client, serviceApi, "volume-test");

                Assert.NotNull(serviceUri);

                // The volume has data persisted
                Assert.Equal("Things saved to the volume!", await client.GetStringAsync(serviceUri));
            });

            // Delete the volume
            await ContainerEngine.Default.RunAsync($"volume rm {volumeName}");
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        [Trait("FailsInGithubActions", "true")]
        public async Task DockerNetworkAssignmentTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var dockerNetwork = "tye_docker_network_test" + Guid.NewGuid().ToString().Substring(0, 10);
            application.Network = dockerNetwork;

            // Create the existing network
            await ContainerEngine.Default.RunAsync($"network create {dockerNetwork}");

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            try
            {
                await RunHostingApplication(
                    application,
                    new HostOptions() { Docker = true, },
                    async (app, uri) =>
                    {
                        // Make sure we're running containers
                        Assert.True(app.Services.All(s => s.Value.Description.RunInfo is DockerRunInfo));

                        foreach (var serviceBuilder in application.Services)
                        {
                            var serviceUri = await GetServiceUrl(client, uri, serviceBuilder.Name);
                            var serviceResponse = await client.GetAsync(serviceUri);
                            Assert.True(serviceResponse.IsSuccessStatusCode);

                            var serviceResult =
                                await client.GetStringAsync($"{uri}api/v1/services/{serviceBuilder.Name}");
                            var service = JsonSerializer.Deserialize<V1Service>(serviceResult, _options);

                            Assert.NotNull(service);

                            Assert.Equal(dockerNetwork, service!.Replicas!.FirstOrDefault().Value.DockerNetwork);
                        }
                    });
            }
            finally
            {
                // Delete the network
                await ContainerEngine.Default.RunAsync($"network rm {dockerNetwork}");
            }
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        [Trait("FailsInGithubActions", "true")]
        public async Task DockerNetworkAssignmentForNonExistingNetworkTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var dockerNetwork = "tye_docker_network_test" + Guid.NewGuid().ToString().Substring(0, 10);
            application.Network = dockerNetwork;

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(
                application,
                new HostOptions() { Docker = true, },
                async (app, uri) =>
                {
                    // Make sure we're running containers
                    Assert.True(app.Services.All(s => s.Value.Description.RunInfo is DockerRunInfo));

                    foreach (var serviceBuilder in application.Services)
                    {
                        var serviceUri = await GetServiceUrl(client, uri, serviceBuilder.Name);
                        var serviceResponse = await client.GetAsync(serviceUri);
                        Assert.True(serviceResponse.IsSuccessStatusCode);

                        var serviceResult = await client.GetStringAsync($"{uri}api/v1/services/{serviceBuilder.Name}");
                        var service = JsonSerializer.Deserialize<V1Service>(serviceResult, _options);

                        Assert.NotNull(service);

                        Assert.NotEqual(dockerNetwork, service!.Replicas!.FirstOrDefault().Value.DockerNetwork);
                    }
                });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task DockerHostVolumeTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("volume-test");
            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));

            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            // Add a volume
            var project = (ProjectServiceBuilder)application.Services[0];

            using var tempDir = TempDirectory.Create(preferUserDirectoryOnMacOS: true);

            project.Volumes.Clear();
            project.Volumes.Add(new VolumeBuilder(source: tempDir.DirectoryPath, name: null, target: "/data"));

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            await File.WriteAllTextAsync(Path.Combine(tempDir.DirectoryPath, "file.txt"), "This content came from the host");

            var client = new HttpClient(new RetryHandler(handler));
            var options = new HostOptions()
            {
                Docker = true,
            };

            await RunHostingApplication(application, options, async (app, serviceApi) =>
            {
                var serviceUri = await GetServiceUrl(client, serviceApi, "volume-test");

                Assert.NotNull(serviceUri);

                // The volume has data the host mapped data
                Assert.Equal("This content came from the host", await client.GetStringAsync(serviceUri));
            });
        }

        [Fact]
        public async Task IngressRunTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("apps-with-ingress");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));
            var wsClient = new ClientWebSocket();

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var ingressUri = await GetServiceUrl(client, uri, "ingress");
                var appAUri = await GetServiceUrl(client, uri, "appa");
                var appBUri = await GetServiceUrl(client, uri, "appb");

                var appAResponse = await client.GetAsync(appAUri);
                var appBResponse = await client.GetAsync(appBUri);

                Assert.True(appAResponse.IsSuccessStatusCode);
                Assert.True(appBResponse.IsSuccessStatusCode);

                var responseA = await client.GetAsync(ingressUri + "/A");
                var responseB = await client.GetAsync(ingressUri + "/B");

                Assert.StartsWith("Hello from Application A", await responseA.Content.ReadAsStringAsync());
                Assert.StartsWith("Hello from Application B", await responseB.Content.ReadAsStringAsync());

                var requestA = new HttpRequestMessage(HttpMethod.Get, ingressUri);
                requestA.Headers.Host = "a.example.com";
                var requestB = new HttpRequestMessage(HttpMethod.Get, ingressUri);
                requestB.Headers.Host = "b.example.com";

                responseA = await client.SendAsync(requestA);
                responseB = await client.SendAsync(requestB);

                Assert.StartsWith("Hello from Application A", await responseA.Content.ReadAsStringAsync());
                Assert.StartsWith("Hello from Application B", await responseB.Content.ReadAsStringAsync());

                // checking preservePath behavior
                var responsePreservePath = await client.GetAsync(ingressUri + "/C/test");
                Assert.Contains("Hit path /C/test", await responsePreservePath.Content.ReadAsStringAsync());

                string GetWebSocketUri(string uri)
                {
                    if (uri.StartsWith("http"))
                    {
                        return "ws" + uri.Substring(4);
                    }
                    else if (uri.StartsWith("https"))
                    {
                        return "wss" + uri.Substring(5);
                    }

                    throw new NotSupportedException();
                }

                // Check the websocket endpoint
                var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var wsUri = GetWebSocketUri(ingressUri);
                await wsClient.ConnectAsync(new Uri(wsUri + "/A/ws"), cts.Token);
                var data = Encoding.UTF8.GetBytes("Hello World");
                await wsClient.SendAsync(data, WebSocketMessageType.Text, endOfMessage: true, cts.Token);
                var receiveBuffer = new byte[4096];
                var result = await wsClient.ReceiveAsync(receiveBuffer.AsMemory(), cts.Token);
                Assert.True(result.EndOfMessage);
                Assert.Equal(WebSocketMessageType.Text, result.MessageType);
                Assert.Equal(data.Length, result.Count);
                Assert.Equal(data, receiveBuffer.AsMemory(0, result.Count).ToArray());
                await wsClient.CloseAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
            });
        }

        [Fact]
        public async Task IngressQueryAndContentProxyingTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("apps-with-ingress");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var ingressUri = await GetServiceUrl(client, uri, "ingress");

                var request = new HttpRequestMessage(HttpMethod.Post, ingressUri + "/A/data?key1=value1&key2=value2");
                request.Content = new StringContent("some content");

                var response = await client.SendAsync(request);
                var responseContent =
                    JsonSerializer.Deserialize<Dictionary<string, string>>(await response.Content.ReadAsStringAsync());

                Assert.Equal("some content", responseContent!["content"]);
                Assert.Equal("?key1=value1&key2=value2", responseContent["query"]);
            });
        }

        [Fact]
        public async Task IngressStaticFilesTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("apps-with-ingress");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye-ui.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = true
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var ingressUri = await GetServiceUrl(client, uri, "ingress");

                var htmlRequest = new HttpRequestMessage(HttpMethod.Get,
                    ingressUri + "/index.html");
                htmlRequest.Headers.Host = "ui.example.com";

                var htmlResponse = await client.SendAsync(htmlRequest);
                htmlResponse.EnsureSuccessStatusCode();
            });
        }

        [Fact]
        public async Task IngressSpecificIPTest()
        {
            var allIps = GetLiveIPAddresses().ToList();
            var testIp = allIps[new Random().Next(allIps.Count)];
            await TestIngressIP($"'{testIp}'", new[] { testIp }, allIps.Where(ip => ip != testIp).Take(1));
        }


        [Fact]
        public async Task IngressAllIPv6Test()
        {
            var ipV6 = GetLiveIPAddresses(AddressFamily.InterNetworkV6).FirstOrDefault();
            if (ipV6 == null) return;
            await TestIngressIP($"'{IPAddress.IPv6Any}'", ipV6);
        }

        [Fact]
        public async Task IngressAllIPv4Test()
        {
            var ipV4 = GetLiveIPAddresses(AddressFamily.InterNetwork).FirstOrDefault();
            if (ipV4 == null) return;
            var ipV6 = GetLiveIPAddresses(AddressFamily.InterNetworkV6).FirstOrDefault();
            var failIp = ipV6 == null ? Enumerable.Empty<IPAddress>() : new[] { ipV6 };
            await TestIngressIP($"'{IPAddress.Any}'", new[] { ipV4 }, failIp);
        }

        [Fact]
        public async Task IngressAllIPTest()
        {
            var address = GetLiveIPAddresses().FirstOrDefault();
            await TestIngressIP($"'*'", address == null ? Array.Empty<IPAddress>() : new[] { address });
        }


        private static IEnumerable<IPAddress> GetLiveIPAddresses(AddressFamily? family = null)
        {
            return from ni in NetworkInterface.GetAllNetworkInterfaces()
                   where ni.OperationalStatus == OperationalStatus.Up
                   let prop = ni.GetIPProperties()
                   from unicast in prop.UnicastAddresses
                   let addr = unicast.Address
                   where addr != IPAddress.IPv6Loopback && (family == null || addr.AddressFamily == family)
                   select addr;
        }

        private Task TestIngressIP(string ipSetting, params IPAddress[] mustAnswer) => TestIngressIP(ipSetting, mustAnswer, Enumerable.Empty<IPAddress>());
        private async Task TestIngressIP(string ipSetting, IEnumerable<IPAddress> mustAnswer, IEnumerable<IPAddress> mustFail)
        {
#if !DEBUG
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return; //disables running this test on windows as it stucks the test runner on the firewall open prompt
#endif
            if (!mustAnswer.Any() && !mustFail.Any())
                return; // no IP to test against

            using var projectDirectory = CopyTestProjectDirectory("apps-with-ingress");
            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye-ip_test.yaml"));
            File.WriteAllText(projectFile.FullName, File.ReadAllText(projectFile.FullName).Replace("__TEST_IP_STRING__", ipSetting));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = true
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                foreach (var ip in mustAnswer.Concat(mustFail))
                {
                    try
                    {
                        var ingressUri = await GetServiceUrl(client, uri, "ingress");
                        var reqUri = new UriBuilder(ingressUri + "/index.html")
                        {
                            Host = ip.ToString()
                        };

                        var htmlRequest = new HttpRequestMessage(HttpMethod.Get, reqUri.Uri);
                        htmlRequest.Headers.Host = "ui.example.com";

                        var htmlResponse = await client.SendAsync(htmlRequest);
                        htmlResponse.EnsureSuccessStatusCode();
                    }
                    catch (Exception) when (mustFail.Contains(ip))
                    {
                        // this is an expected failure
                    }
                }
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task NginxIngressTest()
        {
            // https://github.com/dotnet/tye/issues/428
            // nginx container fails to start succesfully on non-Windows because it
            // can't resolve the upstream hosts.
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return;
            }

            using var projectDirectory = CopyTestProjectDirectory("nginx-ingress");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var nginxUri = await GetServiceUrl(client, uri, "nginx");
                var appAUri = await GetServiceUrl(client, uri, "appa");
                var appBUri = await GetServiceUrl(client, uri, "appb");

                var nginxResponse = await client.GetAsync(nginxUri);
                var appAResponse = await client.GetAsync(appAUri);
                var appBResponse = await client.GetAsync(appBUri);

                Assert.Equal(HttpStatusCode.NotFound, nginxResponse.StatusCode);
                Assert.True(appAResponse.IsSuccessStatusCode);
                Assert.True(appBResponse.IsSuccessStatusCode);

                var responseA = await client.GetAsync(nginxUri + "/A");
                var responseB = await client.GetAsync(nginxUri + "/B");

                Assert.StartsWith("Hello from Application A", await responseA.Content.ReadAsStringAsync());
                Assert.StartsWith("Hello from Application B", await responseB.Content.ReadAsStringAsync());
            });
        }

        [Fact]
        public async Task NullDebugTargetsDoesNotThrow()
        {
            using var projectDirectory = CopyTestProjectDirectory(Path.Combine("single-project", "test-project"));

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "test-project.csproj"));

            // Debug targets can be null if not specified, so make sure calling host.Start does not throw.
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);
            await using var host = new TyeHost(application.ToHostingApplication(), new HostOptions())
            {
                Sink = _sink,
            };

            await host.StartAsync();
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task MultiRepo_Works()
        {
            using var projectDirectory = CopyTestProjectDirectory(Path.Combine("multirepo"));

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "vote", "tye.yaml"));

            // Debug targets can be null if not specified, so make sure calling host.Start does not throw.
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var votingUri = await GetServiceUrl(client, uri, "vote");
                var workerUri = await GetServiceUrl(client, uri, "worker");

                var votingResponse = await client.GetAsync(votingUri);
                var workerResponse = await client.GetAsync(workerUri);

                Assert.True(votingResponse.IsSuccessStatusCode);
                Assert.Equal(HttpStatusCode.NotFound, workerResponse.StatusCode);

                //results isn't running.
                var resultsResponse = await client.GetAsync($"{uri}api/v1/services/results");
                Assert.Equal(HttpStatusCode.NotFound, resultsResponse.StatusCode);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task MultiRepo_WorksWithCloning()
        {
            using var projectDirectory = TempDirectory.Create(preferUserDirectoryOnMacOS: true);

            var content = @"
name: VotingSample
services:
- name: vote
  repository: https://github.com/drakon660/tests-multi-repo-voting.git
- name: results
  repository: https://github.com/drakon660/tests-multi-repo-voting-results.git";

            var yamlFile = Path.Combine(projectDirectory.DirectoryPath, "tye.yaml");
            var projectFile = new FileInfo(yamlFile);
            await File.WriteAllTextAsync(yamlFile, content);

            // Debug targets can be null if not specified, so make sure calling host.Start does not throw.
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var votingUri = await GetServiceUrl(client, uri, "vote");
                var workerUri = await GetServiceUrl(client, uri, "worker");

                var votingResponse = await client.GetAsync(votingUri);
                var workerResponse = await client.GetAsync(workerUri);

                Assert.True(votingResponse.IsSuccessStatusCode);
                Assert.Equal(HttpStatusCode.NotFound, workerResponse.StatusCode);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task MultiRepo_WorksWithCloningAndDockerfile()
        {
            using var projectDirectory = TempDirectory.Create(preferUserDirectoryOnMacOS: true);

            var content = @"
name: tye-docker-sample
services:
- name: minapp
  repository: https://github.com/OlegKarasik/tye-docker-sample";

            var yamlFile = Path.Combine(projectDirectory.DirectoryPath, "tye.yaml");
            var projectFile = new FileInfo(yamlFile);
            await File.WriteAllTextAsync(yamlFile, content);

            // Debug targets can be null if not specified, so make sure calling host.Start does not throw.
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var appUri = await GetServiceUrl(client, uri, "minapp");

                var appResponse = await client.GetAsync(appUri);

                Assert.True(appResponse.IsSuccessStatusCode);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task DockerFileTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("dockerfile");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                var backendResponse = await client.GetAsync(backendUri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task DockerFileChangeContextTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("dockerfile");

            File.Move(Path.Combine(projectDirectory.DirectoryPath, "backend", "Dockerfile"), Path.Combine(projectDirectory.DirectoryPath, "Dockerfile"));

            var content = @"
name: frontend-backend
services:
- name: backend
  dockerFile: Dockerfile
  dockerFileContext: backend/
  bindings:
    - containerPort: 80
      protocol: http
- name: backend2
  dockerFile: ./Dockerfile
  dockerFileContext: ./backend
  bindings:
    - containerPort: 80
      protocol: http
- name: frontend
  project: frontend/frontend.csproj";

            var yamlFile = Path.Combine(projectDirectory.DirectoryPath, "tye.yaml");
            var projectFile = new FileInfo(yamlFile);
            await File.WriteAllTextAsync(yamlFile, content);

            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");
                var backend2Uri = await GetServiceUrl(client, uri, "backend2");

                var backendResponse = await client.GetAsync(backendUri);
                var backend2Response = await client.GetAsync(backend2Uri);
                var frontendResponse = await client.GetAsync(frontendUri);

                Assert.True(backendResponse.IsSuccessStatusCode);
                Assert.True(backend2Response.IsSuccessStatusCode);
                Assert.True(frontendResponse.IsSuccessStatusCode);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task RunExplicitYamlMultipleTargetFrameworksTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("multi-targetframeworks");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye-with-net10.0.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // make sure it is running
                var backendUri = await GetServiceUrl(client, uri, "multi-targetframeworks");

                var backendResponse = await client.GetAsync(backendUri);
                Assert.True(backendResponse.IsSuccessStatusCode);

                var responseContent = await backendResponse.Content.ReadAsStringAsync();
                Assert.Contains(".NET 10", responseContent);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task RunWithArgsMultipleTargetFrameworksTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("multi-targetframeworks");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye-no-buildproperties.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile, "net10.0");

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // make sure it is running
                var backendUri = await GetServiceUrl(client, uri, "multi-targetframeworks");

                var backendResponse = await client.GetAsync(backendUri);
                Assert.True(backendResponse.IsSuccessStatusCode);

                var responseContent = await backendResponse.Content.ReadAsStringAsync();
                Assert.Contains(".NET 10.0", responseContent);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task RunCliArgDoesNotOverrideYamlMultipleTargetFrameworksTest()
        {
            using var projectDirectory = CopyTestProjectDirectory("multi-targetframeworks");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye-with-net10.0.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile, "net7.0");

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // make sure it is running
                var backendUri = await GetServiceUrl(client, uri, "multi-targetframeworks");

                var backendResponse = await client.GetAsync(backendUri);
                Assert.True(backendResponse.IsSuccessStatusCode);

                var responseContent = await backendResponse.Content.ReadAsStringAsync();
                Assert.Contains(".NET 10", responseContent);
            });
        }

        [ConditionalTheory]
        [SkipIfDockerNotRunning]
        [InlineData("non-standard-dashboard-port", "mcr.microsoft.com/dotnet/aspnet:10.0", 8005)]
        public async Task RunUsesYamlDashboardPort(string projectName, string baseImage, int expectedDashboardPort)
        {
            using var projectDirectory = CopyTestProjectDirectory(projectName);

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            Assert.Equal(expectedDashboardPort, application.DashboardPort);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions() { Docker = true, }, async (app, uri) =>
            {
                // Make sure the dashboard is running on the expected port
                Assert.Equal(expectedDashboardPort, uri.Port);

                // Make sure we're running containers
                Assert.True(app.Services.All(s => s.Value.Description.RunInfo is DockerRunInfo));

                // Ensure correct image used
                var dockerRunInfo = app.Services.Single().Value.Description.RunInfo as DockerRunInfo;
                Assert.Equal(baseImage, dockerRunInfo?.Image);

                // Ensure app runs
                var testProjectUri = await GetServiceUrl(client, uri, "test-project");
                var response = await client.GetAsync(testProjectUri);

                Assert.True(response.IsSuccessStatusCode);
            });
        }

        [ConditionalTheory]
        [SkipIfDockerNotRunning]
        [InlineData("non-standard-dashboard-port", "mcr.microsoft.com/dotnet/aspnet:10.0", 8005)]
        public async Task RunCliPortOverridesYamlDashboardPort(string projectName, string baseImage, int tyeYamlDashboardPort)
        {
            var cliDashboardPort = 8008;

            using var projectDirectory = CopyTestProjectDirectory(projectName);

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            Assert.Equal(tyeYamlDashboardPort, application.DashboardPort);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions() { Docker = true, Port = cliDashboardPort }, async (app, uri) =>
            {
                // Make sure the dashboard is running on the expected port passed from the CLI, not the value from tye.yaml
                Assert.Equal(cliDashboardPort, uri.Port);
                Assert.NotEqual(tyeYamlDashboardPort, uri.Port);

                // Make sure we're running containers
                Assert.True(app.Services.All(s => s.Value.Description.RunInfo is DockerRunInfo));

                // Ensure correct image used
                var dockerRunInfo = app.Services.Single().Value.Description.RunInfo as DockerRunInfo;
                Assert.Equal(baseImage, dockerRunInfo?.Image);

                // Ensure app runs
                var testProjectUri = await GetServiceUrl(client, uri, "test-project");
                var response = await client.GetAsync(testProjectUri);

                Assert.True(response.IsSuccessStatusCode);
            });
        }

        [ConditionalFact]
        [SkipIfDockerNotRunning]
        public async Task RunWithDotnetEnvVarsDoesNotGetOverriddenByDefaultDotnetEnvVars()
        {
            using var projectDirectory = CopyTestProjectDirectory("dotnet-env-vars");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions { Docker = true }, async (app, uri) =>
            {
                var backendUri = await GetServiceUrl(client, uri, "test-project");

                var backendResponse = await client.GetAsync(backendUri);
                Assert.True(backendResponse.IsSuccessStatusCode);

                var response = await backendResponse.Content.ReadAsStringAsync();
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(response);

                Assert.Contains(new KeyValuePair<string, string>("DOTNET_ENVIRONMENT", "dev"), dict);
                Assert.Contains(new KeyValuePair<string, string>("ASPNETCORE_ENVIRONMENT", "dev"), dict);
            });
        }

        [Fact]
        public async Task RunFrontendBackendProjectWithZipkin()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend-zipkin");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye-zipkin.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var zipkin = application.Services.First(x => x.Name == "zipkin");
            var zipkinPort = zipkin.Bindings.First().Port!.Value;
            
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));
            
            var options = new HostOptions() { DistributedTraceProvider = $"zipkin=http://localhost:{zipkinPort}"};
            
            await application.ProcessExtensionsAsync(options, outputContext, ExtensionContext.OperationKind.LocalRun);
            
            await RunHostingApplication(application, options, async (app, uri) =>
            {
                var frontendUri = await GetServiceUrl(client, uri, "frontend");
                var backendUri = await GetServiceUrl(client, uri, "backend");

                await WaitUntilAsync(async () =>
                {
                    try
                    {
                        using var response = await client.GetAsync(frontendUri);
                        return response.IsSuccessStatusCode;
                    }
                    catch (HttpRequestException)
                    {
                        return false;
                    }
                },
                TimeSpan.FromSeconds(20),
                TimeSpan.FromMilliseconds(500),
                "Frontend was not reachable in time.");

                await WaitUntilAsync(async () =>
                {
                    try
                    {
                        using var response = await client.GetAsync(backendUri);
                        return response.IsSuccessStatusCode;
                    }
                    catch (HttpRequestException)
                    {
                        return false;
                    }
                },
                TimeSpan.FromSeconds(20),
                TimeSpan.FromMilliseconds(500),
                "Backend was not reachable in time.");

                var zipkinClient = GetZipkin(zipkinPort);
                await WaitUntilAsync(async () =>
                {
                    try
                    {
                        await zipkinClient.GetServices();
                        return true;
                    }
                    catch (HttpRequestException)
                    {
                        return false;
                    }
                },
                TimeSpan.FromSeconds(20),
                TimeSpan.FromMilliseconds(500),
                "Zipkin API was not reachable in time.");

                await client.GetAsync(frontendUri);
                await client.GetAsync(backendUri);

                var internalTraces = await WaitForResultAsync(
                    async () =>
                    {
                        try
                        {
                            var allTraces = await zipkinClient.GetTraces("frontend");
                            _output.WriteLine($"[Zipkin] Total trace groups returned: {allTraces.Count}");
                            for (var i = 0; i < allTraces.Count; i++)
                            {
                                _output.WriteLine($"[Zipkin] Trace group [{i}] has {allTraces[i].Count} spans:");
                                foreach (var span in allTraces[i])
                                {
                                    _output.WriteLine($"[Zipkin]   Id={span.Id}, ParentId={span.ParentId}, Kind={span.Kind}, Service={span.LocalEndpoint?.ServiceName}");
                                }
                            }
                            var match = allTraces.FirstOrDefault(t =>
                                t.Any(x => x.Kind == "SERVER" && x.LocalEndpoint.ServiceName == "frontend") &&
                                t.Any(x => x.Kind == "CLIENT" && x.LocalEndpoint.ServiceName == "frontend") &&
                                t.Any(x => x.Kind == "SERVER" && x.LocalEndpoint.ServiceName == "backend"));
                            _output.WriteLine(match != null
                                ? $"[Zipkin] Found matching trace with {match.Count} spans"
                                : "[Zipkin] No matching trace found yet, retrying...");
                            return match;
                        }
                        catch (HttpRequestException ex)
                        {
                            _output.WriteLine($"[Zipkin] HttpRequestException: {ex.Message}");
                            return null;
                        }
                    },
                    r => r != null,
                    TimeSpan.FromSeconds(45),
                    TimeSpan.FromMilliseconds(500),
                    "Zipkin did not report a complete frontend→backend trace in time.");

                _output.WriteLine($"[Zipkin] Matched trace has {internalTraces!.Count} spans");
                var serverFrontendTrace =
                    internalTraces.FirstOrDefault(x => x.Kind == "SERVER" && x.LocalEndpoint.ServiceName == "frontend");
                _output.WriteLine($"[Zipkin] serverFrontendTrace: Id={serverFrontendTrace?.Id}, ParentId={serverFrontendTrace?.ParentId}");
                serverFrontendTrace.Should().NotBeNull();
                var clientFrontendTrace =
                    internalTraces.FirstOrDefault(x => x.Kind == "CLIENT" && x.LocalEndpoint.ServiceName == "frontend");
                _output.WriteLine($"[Zipkin] clientFrontendTrace: Id={clientFrontendTrace?.Id}, ParentId={clientFrontendTrace?.ParentId}");
                clientFrontendTrace.Should().NotBeNull();
                var serverBackendTrace =
                    internalTraces.FirstOrDefault(x => x.Kind == "SERVER" && x.LocalEndpoint.ServiceName == "backend");
                _output.WriteLine($"[Zipkin] serverBackendTrace: Id={serverBackendTrace?.Id}, ParentId={serverBackendTrace?.ParentId}");
                serverBackendTrace.Should().NotBeNull();
                _output.WriteLine($"[Zipkin] Checking: serverBackend.ParentId({serverBackendTrace!.ParentId}) == clientFrontend.Id({clientFrontendTrace!.Id})");
                serverBackendTrace.ParentId.Should().Be(clientFrontendTrace.Id);
                _output.WriteLine($"[Zipkin] Checking: clientFrontend.ParentId({clientFrontendTrace.ParentId}) == serverFrontend.Id({serverFrontendTrace!.Id})");
                clientFrontendTrace.ParentId.Should().Be(serverFrontendTrace.Id);
            });
        }

        [Fact]
        public async Task DashboardApi_ServiceIndex_ReturnsEndpoints()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            };

            var client = new HttpClient(new RetryHandler(handler));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1 — service index
                var indexResponse = await client.GetStringAsync($"{uri}api/v1");
                var endpoints = JsonSerializer.Deserialize<string[]>(indexResponse, _options);
                endpoints.Should().NotBeEmpty();
                endpoints.Should().Contain(e => e.Contains("/api/v1/services"));
                endpoints.Should().Contain(e => e.Contains("/api/v1/application"));
                endpoints.Should().Contain(e => e.Contains("/api/v1/metrics"));
            });
        }

        [Fact]
        public async Task DashboardApi_ApplicationIndex_ReturnsAppInfo()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1/application
                var appResponse = await client.GetStringAsync($"{uri}api/v1/application");
                var v1App = JsonSerializer.Deserialize<V1Application>(appResponse, _options);
                v1App.Should().NotBeNull();
                v1App!.Name.Should().Be("frontend-backend");
                v1App.Source.Should().NotBeNullOrEmpty();
            });
        }

        [Fact]
        public async Task DashboardApi_Services_ReturnsAllServices()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1/services
                var servicesResponse = await client.GetStringAsync($"{uri}api/v1/services");
                var services = JsonSerializer.Deserialize<List<V1Service>>(servicesResponse, _options);
                services.Should().NotBeNull();
                services!.Count.Should().Be(2);
                services.Select(s => s.Description!.Name).Should().Contain("backend");
                services.Select(s => s.Description!.Name).Should().Contain("frontend");

                // Each service should have bindings and replicas
                foreach (var svc in services)
                {
                    svc.Description!.Bindings.Should().NotBeEmpty();
                    svc.Replicas.Should().NotBeEmpty();
                    svc.Description.RunInfo.Should().NotBeNull();
                    svc.Description.RunInfo!.Type.Should().Be(V1RunInfoType.Project);
                }
            });
        }

        [Fact]
        public async Task DashboardApi_ServiceByName_ReturnsServiceDetails()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1/services/{name}
                var serviceResponse = await client.GetStringAsync($"{uri}api/v1/services/backend");
                var service = JsonSerializer.Deserialize<V1Service>(serviceResponse, _options);
                service.Should().NotBeNull();
                service!.Description!.Name.Should().Be("backend");
                service.Description.Bindings.Should().NotBeEmpty();
                service.Description.RunInfo!.Type.Should().Be(V1RunInfoType.Project);
                service.Description.RunInfo.Project.Should().Contain("backend.csproj");
                service.Replicas.Should().NotBeEmpty();

                // Replica should have state and ports
                var replica = service.Replicas!.Values.First();
                replica.State.Should().BeOneOf(ReplicaState.Started, ReplicaState.Ready);
                replica.Ports.Should().NotBeEmpty();
            });
        }

        [Fact]
        public async Task DashboardApi_ServiceByName_UnknownReturns404()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            });

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1/services/{unknown}
                var response = await client.GetAsync($"{uri}api/v1/services/nonexistent");
                response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            });
        }

        [Fact]
        public async Task DashboardApi_Logs_ReturnsCachedLogs()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1/logs/{name} — should return JSON array
                var logsResponse = await client.GetStringAsync($"{uri}api/v1/logs/backend");
                logsResponse.Should().NotBeNull();
                // Logs is a JSON array of strings
                logsResponse.TrimStart().Should().StartWith("[");
            });
        }

        [Fact]
        public async Task DashboardApi_Logs_UnknownReturns404()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            });

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var response = await client.GetAsync($"{uri}api/v1/logs/nonexistent");
                response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            });
        }

        [Fact]
        public async Task DashboardApi_Metrics_ReturnsText()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1/metrics — default is text/plain
                var metricsResponse = await client.GetAsync($"{uri}api/v1/metrics");
                metricsResponse.IsSuccessStatusCode.Should().BeTrue();
                metricsResponse.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
            });
        }

        [Fact]
        public async Task DashboardApi_Metrics_ReturnsJsonWhenRequested()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1/metrics with Accept: application/json
                var request = new HttpRequestMessage(HttpMethod.Get, $"{uri}api/v1/metrics");
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                var metricsResponse = await client.SendAsync(request);
                metricsResponse.IsSuccessStatusCode.Should().BeTrue();
                metricsResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

                var body = await metricsResponse.Content.ReadAsStringAsync();
                var metrics = JsonSerializer.Deserialize<List<V1ServiceMetrics>>(body, _options);
                metrics.Should().NotBeNull();
            });
        }

        [Fact]
        public async Task DashboardApi_MetricsByName_ReturnsServiceMetrics()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // GET /api/v1/metrics/{name}
                var metricsResponse = await client.GetAsync($"{uri}api/v1/metrics/backend");
                metricsResponse.IsSuccessStatusCode.Should().BeTrue();
            });
        }

        [Fact]
        public async Task DashboardApi_MetricsByName_UnknownReturns404()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            });

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                var response = await client.GetAsync($"{uri}api/v1/metrics/nonexistent");
                response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            });
        }

        [Fact]
        public async Task MultiServiceBindings_ServicesHaveCorrectConfiguration()
        {
            using var projectDirectory = CopyTestProjectDirectory("frontend-backend");

            // Create a custom tye.yaml with explicit bindings and env vars
            var content = @"
name: frontend-backend
services:
- name: backend
  project: backend/backend.csproj
  bindings:
  - port: 7100
    protocol: http
  env:
  - name: CUSTOM_ENV
    value: backend-value
- name: frontend
  project: frontend/frontend.csproj
  replicas: 2
  bindings:
  - port: 8100
    protocol: http
  env:
  - name: CUSTOM_ENV
    value: frontend-value
";
            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            await File.WriteAllTextAsync(projectFile.FullName, content);
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // Verify service count
                var servicesResponse = await client.GetStringAsync($"{uri}api/v1/services");
                var services = JsonSerializer.Deserialize<List<V1Service>>(servicesResponse, _options);
                services.Should().HaveCount(2);

                // Verify backend service
                var backendResponse = await client.GetStringAsync($"{uri}api/v1/services/backend");
                var backend = JsonSerializer.Deserialize<V1Service>(backendResponse, _options);
                backend!.Description!.Bindings.Should().Contain(b => b.Protocol == "http");
                backend.Description.Replicas.Should().Be(1);

                // Verify frontend has 2 replicas
                var frontendResponse = await client.GetStringAsync($"{uri}api/v1/services/frontend");
                var frontend = JsonSerializer.Deserialize<V1Service>(frontendResponse, _options);
                frontend!.Description!.Replicas.Should().Be(2);
                frontend.Replicas.Should().HaveCount(2);

                // Each frontend replica should have environment vars
                foreach (var replica in frontend.Replicas!.Values)
                {
                    replica.Environment.Should().NotBeNull();
                }
            });
        }

        [Fact]
        public async Task SingleProject_RunsSuccessfully()
        {
            using var projectDirectory = CopyTestProjectDirectory("single-project");

            var projectFile = new FileInfo(Path.Combine(projectDirectory.DirectoryPath, "tye.yaml"));
            var outputContext = new OutputContext(_sink, Verbosity.Debug);
            var application = await ApplicationFactory.CreateAsync(outputContext, projectFile);

            var client = new HttpClient(new RetryHandler(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
                AllowAutoRedirect = false
            }));

            await RunHostingApplication(application, new HostOptions(), async (app, uri) =>
            {
                // Single service should be accessible via dashboard API
                var servicesResponse = await client.GetStringAsync($"{uri}api/v1/services");
                var services = JsonSerializer.Deserialize<List<V1Service>>(servicesResponse, _options);
                services.Should().HaveCount(1);
                services![0].Description!.Name.Should().Be("test-project");

                // Service should be reachable
                var serviceUrl = await GetServiceUrl(client, uri, "test-project");
                var response = await client.GetAsync(serviceUrl);
                response.IsSuccessStatusCode.Should().BeTrue();
            });
        }

        private IZipkinClient GetZipkin(int port) => RestService.For<IZipkinClient>($"http://localhost:{port}/api/v2");

        private async Task<string> GetServiceUrl(HttpClient client, Uri uri, string serviceName)
        {
            var serviceResult = await client.GetStringAsync($"{uri}api/v1/services/{serviceName}");
            var service = JsonSerializer.Deserialize<V1Service>(serviceResult, _options);
            var binding = service!.Description!.Bindings!.Where(b => b.Protocol == "http").Single();
            return $"{binding.Protocol ?? "http"}://localhost:{binding.Port}";
        }

        private async Task RunHostingApplication(ApplicationBuilder application, HostOptions options, Func<Application, Uri, Task> execute)
        {
            await using var host = new TyeHost(application.ToHostingApplication(), options);
            host.Sink = _sink;
            var completed = false;

            try
            {
                await StartHostAndWaitForReplicasToStart(host);

                var uri = new Uri(host.Addresses!.First());

                await execute(host.Application, uri!);
                completed = true;
            }
            finally
            {
                if (!completed && host.DashboardWebApplication != null && host.Addresses != null && host.Addresses.Any())
                {
                    var uri = new Uri(host.Addresses!.First());

                    using var client = new HttpClient();

                    foreach (var s in host.Application.Services.Values)
                    {
                        var logs = await client.GetStringAsync(new Uri(uri, $"/api/v1/logs/{s.Description.Name}"));

                        _output.WriteLine($"Logs for service: {s.Description.Name}");
                        _output.WriteLine(logs);

                        var description = await client.GetStringAsync(new Uri(uri, $"/api/v1/services/{s.Description.Name}"));

                        _output.WriteLine($"Service definition: {s.Description.Name}");
                        _output.WriteLine(description);
                    }
                }

                await DockerAssert.CleanupManagedResourcesAsync(_output, application.Source.DirectoryName);
            }
        }

        private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, TimeSpan interval, string timeoutMessage)
        {
            var start = DateTime.UtcNow;
            while (DateTime.UtcNow - start < timeout)
            {
                if (await condition())
                {
                    return;
                }

                await Task.Delay(interval);
            }

            throw new TimeoutException(timeoutMessage);
        }

        private static async Task<T> WaitForResultAsync<T>(Func<Task<T>> action, Func<T, bool> predicate, TimeSpan timeout, TimeSpan interval, string timeoutMessage)
        {
            var start = DateTime.UtcNow;

            while (DateTime.UtcNow - start < timeout)
            {
                var result = await action();
                if (predicate(result))
                {
                    return result;
                }

                await Task.Delay(interval);
            }

            throw new TimeoutException(timeoutMessage);
        }
    }
}
