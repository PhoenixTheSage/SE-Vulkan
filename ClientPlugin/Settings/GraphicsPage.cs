using System;
using System.Threading;
using ClientPlugin.Bootstrap;

namespace ClientPlugin.Settings;

// Rich HUD page Vulkan/Graphics: the render limits (Config.ParticleLimit, PointLightLimit,
// ShadowedSpotLimit) and a reset. Setters only change Config, which schedules a debounced save on a
// timer; nothing here serializes or writes a file (.cursor/rules/rich-hud-config-save.mdc).
internal static class GraphicsPage
{
    const string PagePath = "Vulkan/Graphics";
    static object terminal;
    static Type registry;
    static DateTime nextAttempt;
    static int refresh;

    public static void Update()
    {
        if (terminal == null && DateTime.UtcNow >= nextAttempt) Install();
        if (terminal != null && Interlocked.Exchange(ref refresh, 0) != 0)
            try { AdvancedRenderingPage.Call(terminal, "Refresh"); } catch (Exception e) { BackendRuntime.RecordFailure("Graphics terminal refresh: " + e.GetBaseException().Message); }
    }

    public static void Dispose()
    {
        try { registry?.GetMethod("UnregisterPage")?.Invoke(null, new object[] { PagePath }); } catch { }
        terminal = null;
    }

    static void Install()
    {
        nextAttempt = DateTime.UtcNow.AddSeconds(2);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if ((registry = assembly.GetType("ClientPlugin.RichHud.TerminalConfigRegistry", false)) != null) break;
        if (registry == null) return;
        try
        {
            var page = registry.GetMethod("RequestFolderPage", new[] { typeof(string), typeof(string) })?.Invoke(null, new object[] { "Vulkan", "Graphics" });
            if (page == null) return;
            var config = Config.Current;
            AdvancedRenderingPage.Call(page, "Category", "Limits");
            AdvancedRenderingPage.Call(page, "Columns", 1);
            AdvancedRenderingPage.Call(page, "Label", "Defaults match DX11. Raising a limit costs GPU time and memory.");
            AdvancedRenderingPage.Call(page, "IntSlider", "GPU particle limit", RenderLimits.DefaultParticles, RenderLimits.MaxParticles,
                (Func<int>)(() => config.ParticleLimit), (Action<int>)(value => config.ParticleLimit = value),
                "Most GPU particles alive at once. Default 409,600, as DX11. About 100 bytes of video memory each. Changing it clears the particles alive now.",
                RenderLimits.ParticleStep);
            AdvancedRenderingPage.Call(page, "IntSlider", "Point light limit", RenderLimits.DefaultPointLights, RenderLimits.MaxPointLights,
                (Func<int>)(() => config.PointLightLimit), (Action<int>)(value => config.PointLightLimit = value),
                "Most point lights drawn at Extreme light quality. Default 4096, as DX11; lower qualities keep 256 / 512 / 2048. Each screen tile still lists its nearest 4096.",
                RenderLimits.PointLightStep);
            AdvancedRenderingPage.Call(page, "IntSlider", "Shadowed spotlight limit", RenderLimits.DefaultShadowedSpots, RenderLimits.MaxShadowedSpots,
                (Func<int>)(() => config.ShadowedSpotLimit), (Action<int>)(value => config.ShadowedSpotLimit = value),
                "Most spotlights that cast shadows, nearest first. Default 4, as DX11. Each costs CPU and GPU time every frame and two shadow maps.",
                1);
            AdvancedRenderingPage.Call(page, "Button", "Reset to Defaults",
                (Action)(() => { config.ResetRenderLimits(); Interlocked.Exchange(ref refresh, 1); }),
                "Set the particle, point light and shadowed spotlight limits back to their defaults.");
            terminal = page;
        }
        catch (Exception e)
        {
            try { registry.GetMethod("UnregisterPage")?.Invoke(null, new object[] { PagePath }); } catch { }
            BackendRuntime.RecordFailure("Graphics terminal page: " + e.GetBaseException().Message);
        }
    }
}
