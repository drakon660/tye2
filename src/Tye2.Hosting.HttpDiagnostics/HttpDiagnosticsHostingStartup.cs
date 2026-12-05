// See the LICENSE file in the project root for more information.
using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: HostingStartup(typeof(Tye2.Hosting.HttpDiagnostics.HttpDiagnosticsHostingStartup))]

namespace Tye2.Hosting.HttpDiagnostics;

public sealed class HttpDiagnosticsHostingStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.AddSingleton(CaptureOptions.FromEnvironment());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, HttpPayloadStartupFilter>());
        });
}

internal sealed class HttpPayloadStartupFilter(CaptureOptions options) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseHttpPayloadTracing(options);
        next(app);
    };
}
