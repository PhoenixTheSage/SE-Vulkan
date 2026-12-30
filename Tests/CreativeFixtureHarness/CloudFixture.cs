using System;
using System.IO;
using System.Reflection;
using VRageMath;

namespace CreativeFixtureHarness;

/// <summary>
/// Run-Isolated -Nebula with SE_VULKAN_CLOUDS=1: the volume studio and a cloud placed in the world, frozen in time so two runs
/// can be compared. Drives either Volumetric Clouds itself (-SeRtWith VolumetricClouds) or the clouds inside Final Frontier.
/// With SE_VULKAN_CLOUDS_GUARD=1 it only records that Final Frontier leaves its clouds off beside the older plugin. clouds.txt has the status.
/// </summary>
public sealed partial class Plugin
{
    static readonly bool cloudLane = Environment.GetEnvironmentVariable("SE_VULKAN_CLOUDS") == "1";
    static readonly bool cloudGuard = Environment.GetEnvironmentVariable("SE_VULKAN_CLOUDS_GUARD") == "1";
    // SE_VULKAN_CLOUDS_FROM: assembly to drive, Clouds or FinalFrontier.
    static readonly string cloudOwner = Environment.GetEnvironmentVariable("SE_VULKAN_CLOUDS_FROM") ?? "FinalFrontier";
    static readonly string[] CloudShots = { "before", "cumulus", "cumulus2", "white", "funnel", "height", "fixed-exposure", "ground", "ground-funnel", "world", "world-ahead", "after" };
    int cloudShot = -1; bool cloudSet; double cloudNext;

    static object CloudSettings()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            string name = assembly.GetName().Name;
            var type = name != cloudOwner ? null : assembly.GetType(name == "Clouds" ? "ClientPlugin.Config" : "ClientPlugin.Clouds.CloudConfig", true);
            if (type != null) return type.GetField("Current", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        }
        throw new InvalidOperationException(cloudOwner + " is not loaded.");
    }

    // Every cloud pass as Anomaly's Vulkan list holds it; nothing on DX11.
    static string CloudPrograms()
    {
        var text = new System.Text.StringBuilder(); const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetType("ClientPlugin.Backend.GuestPassList", false)?.GetField("Programs", any)?.GetValue(null) is not System.Collections.IEnumerable list) continue;
            foreach (var program in System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Cast<object>(list)))
            {
                object Get(string name) => program.GetType().GetField(name, any)?.GetValue(program) ?? program.GetType().GetProperty(name, any)?.GetValue(program);
                if (Get("Id") is not string id || !id.StartsWith("volumetric.clouds", StringComparison.Ordinal)) continue;
                text.Append("  pass ").Append(id);
                foreach (var name in new[] { "Enabled", "ConflictDisabled", "Priority", "Pipeline", "Submissions", "StorageImage", "HistoryImage", "HistoryReady", "Status", "Error" }) text.Append(' ').Append(name).Append('=').Append(Get(name));
                text.AppendLine();
            }
        }
        return text.ToString();
    }

    void ExerciseClouds(double seconds)
    {
        // The picture is taken some frames after it is asked for: hold the camera until it is there.
        if (System.Linq.Enumerable.Any(captureNames, n => !File.Exists(Path.Combine(reports, n + ".png")))) { ShadowCamera(); return; }
        var earth = System.Linq.Enumerable.First(System.Linq.Enumerable.OfType<Sandbox.Game.Entities.MyPlanet>(Sandbox.Game.Entities.MyEntities.GetEntities()), p => p.StorageName.StartsWith("EarthLike-", StringComparison.OrdinalIgnoreCase));
        var home = earth.PositionComp.GetPosition(); double radius = earth.AverageRadius;
        var sun = Vector3D.Normalize(Sandbox.Game.World.MySector.DirectionToSunNormalized); var side = Vector3D.Normalize(Vector3D.Cross(sun, Vector3D.Up));
        shadowEye = home + (side + sun * .3) * radius * 1.8; shadowTarget = home; shadowUp = Vector3D.Up;
        if (cloudShot >= 0 && cloudShot < CloudShots.Length && CloudShots[cloudShot].StartsWith("ground", StringComparison.Ordinal))
        {
            var up = Vector3D.Normalize(sun + side * .8); var above = home + up * (radius + 100);
            shadowEye = earth.GetClosestSurfacePointGlobal(ref above) + up * 60; shadowTarget = shadowEye + Vector3D.CalculatePerpendicularVector(up) * 1000; shadowUp = up;
        }
        ShadowCamera();
        if (seconds < cloudNext) return;
        var settings = CloudSettings(); var assembly = settings.GetType().Assembly;
        void Set(string name, object value) { var p = settings.GetType().GetProperty(name); p.SetValue(settings, p.PropertyType.IsEnum ? Enum.ToObject(p.PropertyType, value) : value); }
        void Master(bool on)
        {
            frontier.GetType().GetProperty("NebulaeEnabled").SetValue(frontier, false);
            var all = frontier.GetType().GetProperty("CloudsEnabled");
            if (assembly == frontier.GetType().Assembly) all.SetValue(frontier, on); else Set("Enabled", on);
        }
        if (cloudShot < 0)
        {
            Master(false); Set("StudioWind", 0f); Set("StudioFunnelSpin", 0f); Set("VolumeStudio", false);
            cloudShot = 0; cloudNext = seconds + 10; return;
        }
        if (cloudShot == CloudShots.Length || cloudGuard && cloudShot == 2)
        { File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u")); completed = true; completedAt = clock.Elapsed.TotalSeconds; return; }
        string shot = CloudShots[cloudShot];
        if (!cloudSet)
        {
            var placer = assembly.GetType("ClientPlugin.Clouds.StudioPlacer", true); const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            bool studio = shot is not ("before" or "world" or "world-ahead" or "after");
            Master(shot is not ("before" or "after")); Set("VolumeStudio", studio);
            Set("StudioSkyMode", shot == "white" ? 1 : 0); Set("StudioVolumeMode", shot.EndsWith("funnel", StringComparison.Ordinal) ? 1 : 0); Set("DebugView", shot == "height" ? 6 : 0);
            VRageRender.MyPostprocessSettingsWrapper.Settings.EnableEyeAdaptation = shot != "fixed-exposure"; VRageRender.MyPostprocessSettingsWrapper.MarkDirty();
            if (shot.StartsWith("world", StringComparison.Ordinal))
            {
                placer.GetMethod("RemoveAll").Invoke(null, null);
                var ahead = Vector3D.Normalize(shadowTarget - shadowEye); var right = Vector3D.Normalize(Vector3D.Cross(ahead, shadowUp));
                placer.GetField("ghost", hidden).SetValue(null, shadowEye + ahead * 2600 + (shot == "world" ? right * 1200 : Vector3D.Zero));
                placer.GetField("basis", hidden).SetValue(null, MatrixD.CreateWorld(Vector3D.Zero, ahead, shadowUp));
                placer.GetMethod("Commit", hidden).Invoke(null, null);
            }
            if (shot == "after") placer.GetMethod("RemoveAll").Invoke(null, null);
            cloudSet = true; cloudNext = seconds + (shot == "cumulus" ? 45 : shot == "cumulus2" ? .5 : shot == "ground" ? 20 : 8); return;
        }
        string text = (string)assembly.GetType("ClientPlugin.Clouds.CloudsStatus", true).GetProperty("CurrentText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        var bridge = assembly.GetType("ClientPlugin.Clouds.CloudRuntime", false)?.GetProperty("Status", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        File.AppendAllText(Path.Combine(reports, "clouds.txt"), "=== " + shot + " (" + assembly.GetName().Name + ") " + bridge + "\n" + text + "\n" + CloudPrograms());
        Capture("clouds-" + shot); cloudShot++; cloudSet = false; cloudNext = seconds + .5;
    }
}
