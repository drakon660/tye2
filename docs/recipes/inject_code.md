# Injecting code into a service

Sometimes you want extra code to run inside a service without changing the service's project: a request logger, a header, a diagnostic listener, a hosted service. Tye2 can start each local .NET service with that code loaded. The service needs no project or package reference to it.

This uses two .NET features:

- **Startup hooks** (`DOTNET_STARTUP_HOOKS`). The runtime loads the listed assemblies and calls `StartupHook.Initialize()` before the app's `Main`. Works for any .NET app.
- **Hosting startup assemblies** (`ASPNETCORE_HOSTINGSTARTUPASSEMBLIES`). ASP.NET Core runs each listed assembly's `IHostingStartup` while it creates the web host, so the assembly can register services and middleware.

Tye2 itself uses the same pattern for HTTP body capture (`src/Tye2.Hosting.HttpDiagnostics`): one assembly is both a startup hook and a hosting startup.

## How it works

1. In `tye.yaml`, set `DOTNET_STARTUP_HOOKS` on the service to the full path of your DLL.
2. The runtime loads your DLL and calls `StartupHook.Initialize()`.
3. `Initialize()` adds the assembly's name to `ASPNETCORE_HOSTINGSTARTUPASSEMBLIES`.
4. ASP.NET Core loads the hosting startup by that name. It finds the assembly the runtime already loaded in step 2, then calls your `IHostingStartup.Configure`.

For a service that is not ASP.NET Core (a worker or a console app), only steps 1 and 2 apply: put your code in `Initialize()`.

## 1. Create the injector library

```shell
dotnet new classlib -n MyInjector -f net10.0
```

`MyInjector.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
</Project>
```

Target the same .NET version as the services, or an older one. A `net10.0` hook cannot load into a `net8.0` service.

## 2. Add the startup hook

`StartupHook.cs`. The runtime requires a class named exactly `StartupHook`, outside any namespace, with a `public static void Initialize()` method:

```csharp
using System;
using System.Linq;

internal static class StartupHook
{
    public static void Initialize()
    {
        // Must match the assembly name of this project.
        const string name = "MyInjector";
        const string key = "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES";

        var existing = Environment.GetEnvironmentVariable(key);
        if (!(existing ?? "").Split(';').Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable(key, string.IsNullOrEmpty(existing) ? name : existing + ";" + name);
        }
    }
}
```

Keep the existing value: Tye2 and other tools may have set hosting startups of their own.

## 3. Add the hosting startup

`MyHostingStartup.cs`. This example adds middleware that puts an `X-Injected-By` header on every response:

```csharp
using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: HostingStartup(typeof(MyInjector.MyHostingStartup))]

namespace MyInjector;

public sealed class MyHostingStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        services.AddSingleton<IStartupFilter, InjectedHeaderStartupFilter>());
}

internal sealed class InjectedHeaderStartupFilter : IStartupFilter
{
    // Runs before the app's own middleware, so it sees every request.
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            context.Response.Headers["X-Injected-By"] = "MyInjector";
            await nextMiddleware();
        });
        next(app);
    };
}
```

Build it:

```shell
dotnet build MyInjector -c Release
```

## 4. Point the service at it in `tye.yaml`

```yaml
name: shop
services:
- name: backend
  project: backend/backend.csproj
  env:
  - name: DOTNET_STARTUP_HOOKS
    value: C:\src\MyInjector\bin\Release\net10.0\MyInjector.dll
```

- Use a **full path**. Tye2 passes the value to the service as written and does not resolve relative paths.
- To load several hooks, separate the paths with `;` on Windows and `:` on Linux and macOS.
- Add the variable only to the services that should get the code.
- Tye2 keeps your value and adds its own hooks after it when needed: HTTP body capture, and `--debug` for the services you debug.

## 5. Run and check

```shell
tye2 run
```

```shell
curl -i http://localhost:<backend-port>/
```

The response has the header `X-Injected-By: MyInjector`.

## What to inject

- **Middleware**, through an `IStartupFilter` as above. Middleware added this way runs before the app's own middleware.
- **Hosted services**: `services.AddHostedService<MyBackgroundWork>()`.
- **Listeners** for `DiagnosticListener` or `ActivitySource` events, started in `Initialize()`. This works in services that are not ASP.NET Core too.
- **Configuration**: `builder.ConfigureAppConfiguration(...)` in the hosting startup.

Hosting startups run while the host builder is created, before `Program.cs` registers its own services. When both register the same service type, the app's registration is added last, so it wins wherever a single instance is resolved. Use injection to add behavior, not to replace the app's own services.

## Limits and troubleshooting

- **Only local .NET services.** It works for `project:` services and .NET `executable:` services. It does not work for `image:` (container) services, because the DLL path does not exist inside the container.
- **Dependencies.** The runtime loads the hook into the app's load context and does not look in the hook's folder for its dependencies. Depend only on the shared framework (`Microsoft.AspNetCore.App`, `Microsoft.NETCore.App`) or on packages the service already uses. Otherwise the service fails at startup with `Could not load file or assembly`.
- **Rebuilding on Windows.** A running service keeps the hook DLL locked, so `dotnet build` of the injector fails while Tye2 is running. Stop Tye2 first, or copy the DLL to another folder and point `DOTNET_STARTUP_HOOKS` there.
- **Hosting startup disabled.** If the service sets `ASPNETCORE_PREVENTHOSTINGSTARTUP=true`, or lists your assembly in `ASPNETCORE_HOSTINGSTARTUPEXCLUDEASSEMBLIES`, the hosting startup part does not run. `Initialize()` still runs.
- **Trimmed or Native AOT apps** do not support startup hooks.
- **Nothing happens.** Check the service log in the Tye2 dashboard for a startup error. Check that the path is absolute and the file exists, and that the assembly name in `StartupHook` matches the project's assembly name.
