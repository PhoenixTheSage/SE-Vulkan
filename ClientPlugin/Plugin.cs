using System.Reflection;
using ClientPlugin.Settings;
using ClientPlugin.Settings.Layouts;
using ClientPlugin.Bootstrap;
using ClientPlugin.Diagnostics;
using HarmonyLib;
using Sandbox.Graphics.GUI;
using VRage.Plugins;

// Define assembly version when compiled by Pulsar
#if !LOCAL_BUILD
[assembly: AssemblyVersion("1.13.0.0")]
[assembly: AssemblyFileVersion("1.13.0.0")]
#endif
    
namespace ClientPlugin;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin
{
    public const string Name = "Vulkan";
    public static Plugin Instance { get; private set; }
    private SettingsGenerator settingsGenerator;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public void Init(object gameInstance)
    {
        if (BackendRuntime.FellBackToDx11)
            VRage.Utils.MyLog.Default?.WriteLine(
                "[Vulkan] Using DX11 instead of Vulkan. " + BackendRuntime.SelectionSummary
            );

        Instance = this;
        Instance.settingsGenerator = new SettingsGenerator();

        // Unique owner id: a bare "Vulkan" could collide with another plugin's Harmony id.
        var harmony = new Harmony("AE72EBB8-F4A8-4ADB-A400-19CC46FDAB79.Runtime");
        harmony.PatchCategory(Assembly.GetExecutingAssembly(), "Runtime");
        VulkanDiagnostics.Set("Bootstrap", BackendRuntime.HookReady ? SubsystemState.Ready : SubsystemState.Unavailable, BackendRuntime.SelectionSummary);
    }

    public void Dispose()
    {
        AdvancedRenderingPage.Dispose();
        GraphicsPage.Dispose();
        ConfigStorage.Flush();
        Instance = null;
    }

    public void Update()
    {
        PluginStatusPage.TryInstall("Vulkan", Config.Current.ShowStatus, PopulateStatusPage);
        AdvancedRenderingPage.Update();
        GraphicsPage.Update();
        VulkanDiagnostics.Refresh();
        RecoveryPrompt.TryShow();
    }

    static void PopulateStatusPage(object page)
    {
        PluginStatusPage.AddButton(page, "Show Profiler", Config.Current.ShowProfiler, "Open frame timing diagnostics.");
        PluginStatusPage.AddButton(page, "Smooth Frames", Config.Current.ShowSmoothFrames, "Configure Vulkan frame rate and motion interpolation.");
        PluginStatusPage.AddButton(page, "Advanced", Config.Current.ShowAdvanced, "Configure Vulkan rendering and scheduling.");
        PluginStatusPage.AddButton(page, "Write report to log", Config.Current.WriteReport, "Write the status snapshot to the game log.");
    }

    // Rebuilds the open config dialog from Config, after a reset button changed several values.
    internal static void RefreshSettingsDialog()
    {
        var dialog = Instance?.settingsGenerator?.Dialog;
        if (dialog != null && dialog.State == MyGuiScreenState.OPENED) dialog.RecreateControls(false);
    }

    // ReSharper disable once UnusedMember.Global
    public void OpenConfigDialog()
    {
        Instance.settingsGenerator.SetLayout<Simple>();
        MyGuiSandbox.AddScreen(Instance.settingsGenerator.Dialog);
    }

}
