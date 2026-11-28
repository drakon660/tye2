// See the LICENSE file in the project root for more information.
using System;
using System.Linq;
using Tye2.Hosting.HttpDiagnostics;

// The runtime requires this exact type name in the global namespace.
internal static class StartupHook
{
    public static void Initialize()
    {
        try
        {
            const string name = HttpDiagnosticsContract.AssemblyName;
            const string key = HttpDiagnosticsContract.EnvironmentVariables.HostingStartupAssemblies;
            var existing = Environment.GetEnvironmentVariable(key);
            if (!(existing ?? "").Split(';').Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                Environment.SetEnvironmentVariable(key, string.IsNullOrEmpty(existing) ? name : existing + ";" + name);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Tye2 HTTP body capture could not initialize: " + ex.Message);
        }
    }
}
