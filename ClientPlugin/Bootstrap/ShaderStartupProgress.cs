using System;
using System.Threading;
using System.Diagnostics;
using System.Reflection;
using ClientPlugin.Rendering.Shaders;

namespace ClientPlugin.Bootstrap;

// Pulsar owns the splash and its lifetime. Keep all calls optional so headless
// starts and launcher versions without these methods can still initialize.
internal sealed class ShaderStartupProgress : IDisposable
{
    private readonly Action previous;
    private readonly string stage;
    private readonly int total;
    private int completed;
    private long lastUpdate;
    private bool attempted;
    private object splash;
    private FieldInfo instance;
    private MethodInfo setText, setBar;

    public ShaderStartupProgress(string stage, int total = 0)
    {
        this.stage = stage;
        this.total = total;
        previous = VulkanShaderCompiler.StartupCacheMiss;
        VulkanShaderCompiler.StartupCacheMiss = Start;
    }

    private void Start()
    {
        if (attempted) return;
        attempted = true;
        try
        {
            var type = PulsarCompatibility.FindType("Pulsar.Shared.Splash.SplashManager");
            instance = type?.GetField("Instance", BindingFlags.Public | BindingFlags.Static);
            setText = type?.GetMethod("SetText", new[] { typeof(string) });
            setBar = type?.GetMethod("SetBarValue", new[] { typeof(float) });
            if (setText == null || setBar == null) return;
            splash = instance?.GetValue(null);
            Send("Preparing Vulkan shaders — " + stage, Fraction);
            lastUpdate = Stopwatch.GetTimestamp();
        }
        catch (Exception) { splash = null; }
    }

    // Shows the stage now instead of on the first compiler cache miss.
    public void Begin() => Start();

    public void Advance()
    {
        int done = Interlocked.Increment(ref completed);
        if (splash != null && (done == total || Stopwatch.GetTimestamp() - lastUpdate >= Stopwatch.Frequency / 5))
        {
            Send(null, Fraction);
            lastUpdate = Stopwatch.GetTimestamp();
        }
    }

    private float? Fraction => total > 0 ? (float?)completed / total : null;

    private void Send(string message, float? fraction)
    {
        if (splash == null) return;
        try
        {
            if (!ReferenceEquals(instance.GetValue(null), splash))
            {
                splash = null;
                return;
            }
            // Pulsar resets the bar when the text changes.
            if (message != null) setText.Invoke(splash, new object[] { message });
            if (fraction.HasValue) setBar.Invoke(splash, new object[] { fraction.Value });
        }
        catch (Exception) { splash = null; }
    }

    public void Dispose()
    {
        VulkanShaderCompiler.StartupCacheMiss = previous;
        Send(total > 0 ? "Initializing Vulkan pipelines…" : "Starting Space Engineers…", null);
    }
}
