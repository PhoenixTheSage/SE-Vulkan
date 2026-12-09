using System;
using ClientPlugin.Rendering;
using Sandbox;
using Sandbox.Graphics.GUI;
using VRageMath;

namespace ClientPlugin.Settings;

internal sealed class SmoothFramesScreen : MyGuiScreenBase
{
    public SmoothFramesScreen() : base(new Vector2(.5f), MyGuiConstants.SCREEN_BACKGROUND_COLOR,
        new Vector2(.59f, .39f), false, null, MySandboxGame.Config.UIBkOpacity, MySandboxGame.Config.UIOpacity)
    {
        EnabledBackgroundFade = true;
        m_closeOnEsc = true;
        CloseButtonEnabled = true;
    }

    internal static void Show() => MyGuiSandbox.AddScreen(new SmoothFramesScreen());
    public override string GetFriendlyName() => "VulkanSmoothFrames";
    public override void LoadContent() { base.LoadContent(); RecreateControls(true); }

    public override void RecreateControls(bool constructor)
    {
        base.RecreateControls(constructor);
        AddCaption("Vulkan Smooth Frames");
        int maximum = MyVulkanRender.Active?.MaximumRefreshHz ?? 60;
        var cap = new MyGuiControlCombobox(position: new Vector2(.13f, -.043f), size: new Vector2(.27f, .04f),
            toolTip: "Limits rendered frames. VSync and GPU throughput may limit presentation separately.");
        cap.AddItem(VulkanFrameRate.Monitor, "Monitor maximum (" + maximum + " Hz)");
        foreach (int rate in VulkanFrameRate.Steps)
            if (rate < maximum) cap.AddItem(rate, rate + " FPS");
        cap.AddItem(maximum, maximum + " FPS");
        cap.AddItem(VulkanFrameRate.Uncapped, "Uncapped");
        int preference = Config.Current.RenderFrameRate;
        int selected = VulkanFrameRate.Resolve(preference, maximum);
        if (selected != maximum && selected != VulkanFrameRate.Uncapped && Array.IndexOf(VulkanFrameRate.Steps, selected) < 0)
            cap.AddItem(selected, selected + " FPS");
        cap.SelectItemByKey(preference == VulkanFrameRate.Monitor ? preference : selected);
        cap.ItemSelected += () => Config.Current.RenderFrameRate = (int)cap.GetSelectedKey();
        Controls.Add(new MyGuiControlLabel(position: new Vector2(-.24f, -.043f), text: "Frame rate cap"));
        Controls.Add(cap);

        var motion = new MyGuiControlCheckbox(new Vector2(.23f, .025f),
            toolTip: "Interpolate the camera and rigid object poses between physics ticks. Adds up to one simulation tick of visual latency.")
        { IsChecked = Config.Current.InterpolateMotion };
        motion.IsCheckedChanged += box => Config.Current.InterpolateMotion = box.IsChecked;
        Controls.Add(new MyGuiControlLabel(position: new Vector2(-.24f, .025f), text: "Interpolate motion"));
        Controls.Add(motion);
        Controls.Add(new MyGuiControlLabel(position: new Vector2(-.24f, .09f),
            text: MyVulkanRender.Active == null ? "Monitor detection is available when Vulkan is active." : "Settings apply live while using Vulkan.", textScale: .75f));
    }
}
