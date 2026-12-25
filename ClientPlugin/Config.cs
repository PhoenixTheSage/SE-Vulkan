using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Xml.Serialization;
using ClientPlugin.Bootstrap;
using ClientPlugin.Diagnostics;
using ClientPlugin.Settings;
using ClientPlugin.Settings.Elements;

namespace ClientPlugin;

public sealed class Config : INotifyPropertyChanged
{
    private BackendConfiguration values = new BackendConfiguration();
    public static readonly Config Default = new Config();
    public static readonly Config Current = ConfigStorage.Load();
    [XmlIgnore] public string Title => "Vulkan renderer";
    // Renderer choice belongs to the transactional Display screen, not this live config dialog.
    public RendererBackend RequestedBackend
    {
        get => values.RequestedBackend;
        set { if (values.RequestedBackend == value) return; values.RequestedBackend = value; Changed(); }
    }
    [Checkbox("Enable validation", description: "Enables available Vulkan validation layers at the next game restart.")]
    public bool EnableValidation
    {
        get => values.EnableValidation;
        set { if (values.EnableValidation == value) return; values.EnableValidation = value; Changed(); }
    }
    public bool RecoveryRequired { get => values.RecoveryRequired; set => values.RecoveryRequired = value; }
    public long RetryGeneration { get => values.RetryGeneration; set => values.RetryGeneration = value; }
    public string LastFailure { get => values.LastFailure; set => values.LastFailure = value; }
    internal AdvancedRenderingSettings AdvancedRendering => values.AdvancedRendering ??= new AdvancedRenderingSettings();
    internal void SetAdvanced(string id, bool enabled)
    {
        if (AdvancedRendering.Get(id) == enabled) return;
        AdvancedRendering.Set(id, enabled);
        Changed(nameof(AdvancedRendering));
    }
    internal int RenderFrameRate
    {
        get => values.RenderFrameRate;
        set { if (values.RenderFrameRate == value) return; values.RenderFrameRate = value; Changed(); }
    }
    internal bool InterpolateMotion
    {
        get => values.InterpolateMotion;
        set { if (values.InterpolateMotion == value) return; values.InterpolateMotion = value; Changed(); }
    }
    // Render limits: DX11's values by default, raised here or on the Vulkan/Graphics Rich HUD page.
    // Applied to the running renderer at the next frame (RenderLimitsApplier).
    [Slider(RenderLimits.DefaultParticles, RenderLimits.MaxParticles, RenderLimits.ParticleStep, SliderAttribute.SliderType.Integer, "GPU particle limit",
        "Most GPU particles alive at once. DX11 and the default: 409,600. Each particle costs about 100 bytes of video memory. Changing it clears the particles alive now.")]
    public int ParticleLimit
    {
        get => RenderLimits.Particles(values.ParticleLimit);
        set { value = RenderLimits.Particles(value); if (values.ParticleLimit == value) return; values.ParticleLimit = value; Changed(); }
    }
    [Slider(RenderLimits.DefaultPointLights, RenderLimits.MaxPointLights, RenderLimits.PointLightStep, SliderAttribute.SliderType.Integer, "Point light limit",
        "Most point lights drawn at Extreme light quality; lower qualities keep DX11's 256 / 512 / 2048. DX11 and the default: 4096. Each screen tile still lists its nearest 4096.")]
    public int PointLightLimit
    {
        get => RenderLimits.PointLights(values.PointLightLimit);
        set { value = RenderLimits.PointLights(value); if (values.PointLightLimit == value) return; values.PointLightLimit = value; Changed(); }
    }
    [Slider(RenderLimits.DefaultShadowedSpots, RenderLimits.MaxShadowedSpots, 1, SliderAttribute.SliderType.Integer, "Shadowed spotlight limit",
        "Most spotlights that cast shadows, nearest first. Default: 4, as DX11. Each costs CPU and GPU time every frame and two shadow maps.")]
    public int ShadowedSpotLimit
    {
        get => RenderLimits.ShadowedSpots(values.ShadowedSpotLimit);
        set { value = RenderLimits.ShadowedSpots(value); if (values.ShadowedSpotLimit == value) return; values.ShadowedSpotLimit = value; Changed(); }
    }
    [Button("Reset render limits", "Set the particle, point light and shadowed spotlight limits back to their defaults.")]
    public void ResetRenderLimitsAndRefresh() { ResetRenderLimits(); Plugin.RefreshSettingsDialog(); }
    internal void ResetRenderLimits()
    {
        ParticleLimit = RenderLimits.DefaultParticles; PointLightLimit = RenderLimits.DefaultPointLights; ShadowedSpotLimit = RenderLimits.DefaultShadowedSpots;
    }
    [Button("Smooth Frames", "Set the Vulkan frame cap and interpolate motion between simulation ticks.")]
    public void ShowSmoothFrames() => SmoothFramesScreen.Show();
    [Button("Advanced", "Configure Vulkan rendering and scheduling. Changes apply at the next game restart.")]
    public void ShowAdvanced() => AdvancedRenderingPage.Show();
    [Button("Show Status", "Show bootstrap, Vulkan layers and visual-system coverage.")]
    public void ShowStatus() => StatusScreen.Show();
    [Button("Show Profiler", "Show frame time. Record keeps a 10 second gameplay average; turn it off to drop that history. Live samples the current frame, including while this menu is open.")]
    public void ShowProfiler() => ProfilerScreen.Show();
    [Button("Write report to log", "Write the same status snapshot into the game log.")]
    public void WriteReport() => VulkanDiagnostics.WriteReportToLog();
    [Button("Retry Vulkan next launch", "Clear DX11 recovery now instead of waiting for the main-menu prompt or a driver/plugin update; Vulkan is used after restarting.")]
    public void RetryVulkan()
    {
        if (RequestedBackend != RendererBackend.Vulkan || !BackendRuntime.RecoveryRequired || BackendRuntime.ActiveBackend == RendererBackend.Vulkan) return;
        ConfigStorage.Flush(); BackendRuntime.RetryVulkan(); ReplaceValues(BackendRuntime.Configuration);
    }
    internal BackendConfiguration Snapshot() => values.Copy();
    internal void ReplaceValues(BackendConfiguration configuration) => values = configuration.Copy();
    public event PropertyChangedEventHandler PropertyChanged;
    private void Changed([CallerMemberName] string propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        ConfigStorage.ScheduleSave(this);
    }
}
