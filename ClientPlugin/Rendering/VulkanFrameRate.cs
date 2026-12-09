using System;
using System.Reflection;
using ClientPlugin.Diagnostics;
using VRage.Library.Utils;
using VRageRender;
using VRageRender.ExternalApp;

namespace ClientPlugin.Rendering;

internal sealed class VulkanFrameRate
{
    internal const int Monitor = 0, Uncapped = -1;
    internal static readonly int[] Steps = { 60, 120, 144, 175, 240, 360, 480 };
    private static readonly FieldInfo WaiterField = typeof(MyRenderThread).GetField("m_waiter", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo FrequencyField = typeof(WaitForTargetFrameRate).GetField("m_targetFrequency", BindingFlags.Instance | BindingFlags.NonPublic);
    private WaitForTargetFrameRate waiter;
    private bool unavailable, externalCap;
    private float originalFrequency;
    private bool originalMaxSpeed;
    private int applied = int.MinValue;

    internal static int Resolve(int preference, int maxHz) =>
        preference == Uncapped ? Uncapped : preference <= 0 ? maxHz : Math.Min(preference, maxHz);

    // Run on the game's render thread, which owns this waiter. The simulation
    // waiter is a separate instance and retains its original timing.
    internal void Apply(int preference, int maxHz)
    {
        if (unavailable) return;
        try
        {
            if (waiter == null)
            {
                if (WaiterField == null || FrequencyField?.FieldType != typeof(float))
                    throw new MissingFieldException("Game render frame waiter contract changed.");
                var thread = MyRenderProxy.RenderThread;
                if (thread == null || (waiter = WaiterField.GetValue(thread) as WaitForTargetFrameRate) == null) return;
                originalFrequency = (float)FrequencyField.GetValue(waiter);
                originalMaxSpeed = waiter.EnableMaxSpeed;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if (assembly.GetType("SmoothFrames.RenderFrameRateCap", false) != null) { externalCap = true; break; }
            }
            int target = Resolve(preference, maxHz);
            float frequency = target == Uncapped ? originalFrequency : target;
            bool uncapped = target == Uncapped;
            if (target == applied && (!externalCap ||
                (float)FrequencyField.GetValue(waiter) == frequency && waiter.EnableMaxSpeed == uncapped)) return;
            FrequencyField.SetValue(waiter, frequency);
            waiter.EnableMaxSpeed = uncapped;
            if (target == applied) return;
            applied = target;
            VulkanDiagnostics.Set("Render frame cap", SubsystemState.Ready,
                target == Uncapped ? "Uncapped by the render waiter." : "Render waiter target: " + target + " FPS.");
        }
        catch (Exception error)
        {
            unavailable = true;
            VulkanDiagnostics.Set("Render frame cap", SubsystemState.Unavailable, error.Message);
        }
    }

    internal void Restore()
    {
        if (applied == int.MinValue) return;
        FrequencyField.SetValue(waiter, originalFrequency);
        waiter.EnableMaxSpeed = originalMaxSpeed;
    }
}
