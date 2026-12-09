using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace ClientPlugin.Bootstrap;

internal static class WindowsCounterWarmup
{
    public static void Start()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        // VRage initializes these counters synchronously after Pulsar's Cecil
        // pass. Warm the framework's process-local category cache during that
        // pass without loading game types or changing counter configuration.
        _ = Task.Run(Warm);
    }

    private static void Warm()
    {
        try
        {
            var category = Type.GetType("System.Diagnostics.PerformanceCounterCategory, System.Diagnostics.PerformanceCounter", throwOnError: false);
            var exists = category?.GetMethod("CounterExists", new[] { typeof(string), typeof(string) });
            if (exists == null) return;
            exists.Invoke(null, new object[] { "% Processor Time", "Processor" });
            exists.Invoke(null, new object[] { "Available MBytes", "Memory" });
        }
        catch (Exception)
        {
            // The game's normal counter initialization owns error handling.
        }
    }
}
