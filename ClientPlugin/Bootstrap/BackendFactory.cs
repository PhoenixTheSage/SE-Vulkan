using System;
using System.Runtime.CompilerServices;
using ClientPlugin.Platform;
using ClientPlugin.Rendering;
using VRage.FileSystem;
using VRageRender;

namespace ClientPlugin.Bootstrap;

public static class BackendFactory
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IMyRender Create(MyRenderSettings? settings)
    {
        string reason = "DX11 selected.";
        IMyRender candidate = null;
        try
        {
            BackendRuntime.InitializeConfiguration(MyFileSystem.UserDataPath);
            if (BackendRuntime.RequestedBackend == RendererBackend.Vulkan)
                AdvancedRenderingOptions.ApplyStartup(BackendRuntime.Configuration.AdvancedRendering);
            EarlyBootstrapHooks.Install();
            if (BackendRuntime.RequestedBackend == RendererBackend.Vulkan)
            {
                BackendRuntime.ApplyEnvironmentFingerprint(RecoveryFingerprint.Compute());
                // With -lazyPreload, Pulsar may load its cached patched SpaceEngineers.exe without calling Patch. Only
                // our patch calls this factory, and Patch writes it only after the IL fingerprint check, so being
                // called is the proof. An unpatched cache never gets here and keeps DX11. A patch that did run and
                // was rejected keeps its verdict.
                if (!BackendRuntime.HookReady && BackendRuntime.LazyPreload && BackendRuntime.HookFingerprint == BackendRuntime.NotInspected)
                    BackendRuntime.SetHook(true, "Reused by Pulsar -lazyPreload", "");
                if (!BackendRuntime.HookReady) reason = "Early renderer hook is unavailable.";
                else if (BackendRuntime.RecoveryRequired) reason = BackendRuntime.Configuration.LastFailure;
                else if (PulsarCompatibility.Check(out reason) && VulkanWindowHost.CheckPlatform(out reason) &&
                    TryCreateVulkan(settings.GetValueOrDefault(), out candidate, out reason))
                {
                    BackendRuntime.BeginVulkanAttempt();
                    BackendRuntime.SetActive(RendererBackend.Vulkan, "Vulkan selected; startup validation pending.");
                    return candidate;
                }
            }
        }
        catch (Exception error)
        {
            reason = "Vulkan pre-activation failed: " + error.Message;
            BackendRuntime.RecordFailure(reason);
            try { candidate?.DisposeDevice(); } catch (Exception disposeError) { BackendRuntime.RecordFailure("Pre-activation cleanup failed: " + disposeError.Message); }
        }
        ShaderCatalogWarmup.Discard();
        // Keep vanilla DX11 creation outside the Vulkan exception handler; its own failure must propagate once.
        return Dx11(settings, reason);
    }
    // Keep renderer type initialization behind the startup-settings boundary.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryCreateVulkan(MyRenderSettings settings, out IMyRender candidate, out string reason) =>
        MyVulkanRender.TryCreate(settings, out candidate, out reason);
    private static IMyRender Dx11(MyRenderSettings? settings, string reason)
    {
        BackendRuntime.SetActive(RendererBackend.Dx11, reason);
        return new MyDX11Render(settings);
    }
}
