using System.Diagnostics;
using ClientPlugin.Bootstrap;
using VRageRender;

namespace ClientPlugin.Rendering;

// The render limits one frame uses (Config.ParticleLimit, PointLightLimit, ShadowedSpotLimit).
// Apply latches them with the frame's light selection; Build sends them to native just before
// that frame's lights (VulkanScene.CommitLights), so the native checks and the managed budgets
// always agree, also with the split Apply/Build threads.
public readonly struct RenderLimitValues
{
    public readonly int Particles, PointLights, ShadowedSpots;
    public RenderLimitValues(int particles, int pointLights, int shadowedSpots)
    { Particles = RenderLimits.Particles(particles); PointLights = RenderLimits.PointLights(pointLights); ShadowedSpots = RenderLimits.ShadowedSpots(shadowedSpots); }
    public static readonly RenderLimitValues Default = new(RenderLimits.DefaultParticles, RenderLimits.DefaultPointLights, RenderLimits.DefaultShadowedSpots);
    public bool Equals(RenderLimitValues other) => Particles == other.Particles && PointLights == other.PointLights && ShadowedSpots == other.ShadowedSpots;
    // Points drawn at a light quality: DX11's per-quality limit, raised at Extreme to the user limit.
    public int PointLightBudget(MyRenderQualityEnum quality) => quality == MyRenderQualityEnum.EXTREME ? PointLights : (int)Shaders.WorldConstants.PointLightCapacity(quality);
}

// Polled once a frame on the Apply thread. A slider sets Config on every mouse move; a new value is
// used only after it has held for QuietMs, so dragging the particle slider does not reallocate the
// particle buffers on each step.
public static class RenderLimitsState
{
    const long QuietMs = 400;
    static RenderLimitValues current = RenderLimitValues.Default, pending = RenderLimitValues.Default;
    static readonly Stopwatch Held = Stopwatch.StartNew();
    static bool first = true;
    // Harness/diagnostic: SE_VULKAN_SHADOWED_SPOTS replaces Config.ShadowedSpotLimit (clamped like it), so A/B lanes need no config edit.
    static readonly int ShadowedSpotsOverride = int.TryParse(System.Environment.GetEnvironmentVariable("SE_VULKAN_SHADOWED_SPOTS"), out var spots) ? spots : 0;
    public static RenderLimitValues Current => current;
    public static RenderLimitValues Poll()
    {
        var config = Config.Current;
        var next = new RenderLimitValues(config.ParticleLimit, config.PointLightLimit, ShadowedSpotsOverride > 0 ? ShadowedSpotsOverride : config.ShadowedSpotLimit);
        if (first) { first = false; current = pending = next; return current; }
        if (!next.Equals(pending)) { pending = next; Held.Restart(); }
        else if (!pending.Equals(current) && Held.ElapsedMilliseconds >= QuietMs) current = pending;
        return current;
    }
}
