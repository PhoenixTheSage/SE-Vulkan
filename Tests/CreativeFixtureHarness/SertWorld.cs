using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using ClientPlugin.Bootstrap;
using ClientPlugin.Diagnostics;
using ClientPlugin.Rendering;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Engine.Utils;
using Sandbox.Engine.Voxels;
using Sandbox.Game.World.Generator;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Gui;
using Sandbox.Game.Screens;
using Sandbox.Game.World;
using Sandbox.Graphics.GUI;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.EntityComponents.Renders;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.GUI.TextPanel;
using VRage.Library.Utils;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
using Sandbox.Game.SessionComponents;

namespace CreativeFixtureHarness;

/// <summary>
/// SE-RT in a real save (Run-Isolated -SeRt -SeRtWorld &lt;save folder&gt;): loads a private copy, looks from the saved
/// spectator camera, then from inside the light of nearby lamps. The room scene is too small and too still to show
/// scene limits or constant rebuilding. Writes SE-RT's report every second to sert-world.txt.
/// </summary>
public sealed partial class Plugin
{
    bool sertWorld;
    // Opt-in: suspending the launch thread to read its stack froze about one run in three.
    static readonly bool sertProfile = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_PROFILE") == "1";
    static readonly bool sertDebugViews = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_DEBUG_VIEWS") == "1";
    // Views from the saved player position, turning a quarter each time, instead of the spectator and lamp views.
    static readonly bool sertInside = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_INSIDE") == "1";
    MatrixD sertInsideView = MatrixD.Identity;
    int sertView = -1;
    double sertSampled;
#if NETFRAMEWORK
    ThreadWatch sertWatch;
#endif
    MyLightingBlock[] sertLamps = Array.Empty<MyLightingBlock>();

    void RestoreSertWorld()
    {
        if (MySession.Static.Name != WorldName || !IsWithin(MySession.Static.CurrentPath, userData)) throw new InvalidOperationException("The loaded save is not the private copy.");
        sertAssembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => a.GetName().Name == "SERT") ?? throw new InvalidOperationException("The SE-RT profile did not load SERT.");
        sertConfig = sertAssembly.GetType("ClientPlugin.Config", true).GetField("Current").GetValue(null);
        SertSet("Enabled", false); SertSet("HardwareAcceleration", true); SertSet("RayTracedShadows", true); SertSet("ShadowDebugView", "Lighting");
        var position = MySpectator.Static.Position; var target = position + MySpectator.Static.Orientation.Forward * 10;
        // Where the player stood when saving, usually indoors; the spectator may be anywhere.
        var player = sertInside ? MySession.Static.LocalCharacter : null;
        if (player != null) { var head = player.WorldMatrix; sertInsideView = head; position = head.Translation + head.Up * 1.6; target = position + head.Forward * 10; }
        Camera(position, target); if (player != null) MySpectator.Static.SetTarget(target, sertInsideView.Up);
        sertLamps = MyEntities.GetEntities().OfType<MyCubeGrid>().SelectMany(g => g.GetFatBlocks().OfType<MyLightingBlock>())
            .Where(l => l.IsWorking).OrderBy(l => Vector3D.DistanceSquared(l.PositionComp.GetPosition(), position)).ToArray();
        File.WriteAllLines(Path.Combine(reports, "sert-lamps.txt"), sertLamps.Take(40).Select(l => l.CubeGrid.DisplayName + "; " + l.BlockDefinition.Id.SubtypeName + "; " +
            Vector3D.Distance(l.PositionComp.GetPosition(), position).ToString("F1") + " m; range " + l.Radius + " reflector " + l.ReflectorRadius + "; intensity " + l.Intensity));
        spawned = true; spawnedAt = clock.Elapsed.TotalSeconds;
#if NETFRAMEWORK
        sertWatch = new ThreadWatch(System.Threading.Thread.CurrentThread, MyRenderProxy.RenderThread.SystemThread, reports);
#endif
        Report("Private copy of the save loaded; " + sertLamps.Length + " working lamps.");
    }

    // Stands clear of a lamp and looks across its light, so blocks near it should cast visible shadows.
    bool SertLampView(int index)
    {
        if (sertInside)
        {
            var eye = sertInsideView.Translation + sertInsideView.Up * 1.6; int turn = index / 3 + 1; if (turn > 3) return false;
            var forward = turn == 1 ? sertInsideView.Right : turn == 2 ? sertInsideView.Backward : sertInsideView.Left;
            Camera(eye, eye + forward * 10); MySpectator.Static.SetTarget(eye + forward * 10, sertInsideView.Up); return true;
        }
        if (index >= sertLamps.Length) return false;
        var lamp = sertLamps[index]; var at = lamp.PositionComp.GetPosition(); var best = at; double clear = 0; Vector3D look = default;
        for (int i = 0; i < 26; ++i)
        {
            var d = Vector3D.Normalize(new Vector3D(i * 7 % 3 - 1, i / 3 % 3 - 1, i / 9 - 1) + new Vector3D(.01, .02, .03));
            var hit = MyEntities.GetIntersectionWithLine(ref Line(at + d * .6, at + d * 9), null, null);
            double free = hit.HasValue ? Vector3D.Distance(at, hit.Value.IntersectionPointInWorldSpace) : 9;
            if (free > clear) { clear = free; best = at + d * Math.Max(.7, free * .8); look = at - d * 2; }
        }
        Camera(best, look); return true;
    }
    long SertDrawn()
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var plugin = sertAssembly.GetType("ClientPlugin.Plugin", true).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        return Convert.ToInt64(plugin.GetType().GetField("composed", any).GetValue(plugin));
    }
    long SertFrames()
    {
#if NETFRAMEWORK
        return sertWatch.Frames;
#else
        return -1;
#endif
    }
    LineD sertLine;
    ref LineD Line(Vector3D from, Vector3D to) { sertLine = new LineD(from, to); return ref sertLine; }

    void ExerciseSertWorld(double seconds)
    {
#if NETFRAMEWORK
        // The first view's frames, without SE-RT and once it draws.
        sertWatch.Beat(); sertWatch.Sample(!sertProfile || sertCosts || sertView >= 0 ? null : sertStage == 1 ? "native" : sertStage == 3 && seconds > sertNext - 8 ? "sert" : null); if (completed) sertWatch.Stop();
#endif
        if (seconds >= sertSampled) { sertSampled = seconds + 1; File.AppendAllText(Path.Combine(reports, "sert-world.txt"), "=== " + seconds.ToString("F1") + " stage " + sertStage + (sertSweep ? " body " + bodyStep + (sweepNoBody ? " absent" : "") : "") + " frames " + SertFrames() + "\n" + SertReport() + "\n" + SertCapture() + "\n\n"); }
        if (sertFlight) { StepSertFlight(seconds); return; }
        if (sertSun) { StepSertSun(seconds); return; }
        if (sertCosts) { MeasureSertPasses(seconds); return; }
        if (sertMoving.Length != 0) { StepSertMoving(seconds); return; }
        if (sertDenoisers) { CompareSertDenoisers(seconds); return; }
        if (sweepStep >= 0)
        {
            if (!StepSertSweep(seconds)) return;
            if (!completed) File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u"));
            if (!completed) completedAt = clock.Elapsed.TotalSeconds; completed = true; return;
        }
        if (seconds < sertNext) return;
        // A capture is written some frames after it is asked for: changing the view before then photographs the next one.
        if (seconds < sertNext + 30 && captureNames.Any(name => !File.Exists(Path.Combine(reports, name + ".png")))) return;
        string view = sertView < 0 ? "saved" : "lamp" + sertView;
        // Building a station's scene takes from seconds to half a minute: count frames SE-RT drew, never seconds.
        long drawn = SertDrawn();
        if (sertStage >= 1 && sertStage <= 7 && drawn - sertSince < (sertStage == 1 ? 150 : 40)) { if (seconds > sertNext + 120) throw new InvalidOperationException("SE-RT drew no frames: " + SertReport()); return; }
        sertSince = drawn;
        switch (sertStage)
        {
            case 0: SertSet("Enabled", true); sertNext = seconds + 3; break;
            case 1: Capture(view + "-sert"); sertNext = seconds + 1; if (!sertDebugViews) sertStage = 7; break;
            case 2: SertSet("ShadowDebugView", "RayCoverage"); sertNext = seconds + 1; break;
            case 3: Capture(view + "-coverage"); sertNext = seconds + 1; break;
            case 4 when sertSweep: BeginSertSweep(seconds); return;
            case 4: ProbeSertRays(view); SertSet("ShadowDebugView", "SelectedLightVisibility"); sertNext = seconds + 1; break;
            case 5: Capture(view + "-visibility"); sertNext = seconds + 1; break;
            case 6: SertSet("ShadowDebugView", "DirectLighting"); sertNext = seconds + 2; break;
            case 7: Capture(view + "-direct"); sertNext = seconds + 1; break;
            // The plain picture last, so its exposure has settled too.
            case 8: SertSet("ShadowDebugView", "Lighting"); SertSet("Enabled", false); sertNext = seconds + 3; break;
            case 9: Capture(view + "-native"); sertNext = seconds + 1; break;
            case 10:
                if (++sertView < 3 && SertLampView(sertView * 3)) { sertStage = 0; sertNext = seconds + .5; return; }
                sertNext = seconds + 1; break;
            case 11:
                if (captureNames.Any(name => !File.Exists(Path.Combine(reports, name + ".png")))) { sertNext = seconds + 2; return; }
                completed = true; completedAt = clock.Elapsed.TotalSeconds;
                File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u"));
                break;
        }
        sertStage++;
    }

    // Each denoiser on the same views in one process (Run-Isolated -SeRtDenoisers): settled, under a steady strafe, and the
    // direct and bounce light alone, with the GPU time of the whole tenant list.
    bool sertDenoisers;
    // Denoiser names, or "Reference": a long average without a filter (SoftwareVulkan.Reference), what the others are judged by.
    static readonly string[] SertDenoiserNames = (Environment.GetEnvironmentVariable("SE_VULKAN_SERT_DENOISERS") is string chosen && chosen.Length > 0 ? chosen : "BuiltIn,Nrd,RayReconstruction").Split(',');
    // What Anomaly's DX11 ray scene holds, and what it could not take in.
    static string SertCapture()
    {
        var scene = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("ClientPlugin.Shaders.Dx11RayScene", false)).FirstOrDefault(t => t != null); if (scene == null) return "";
        object Get(string name) => scene.GetField(name, BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
        int Count(string name) => Get(name) is { } set ? (int)set.GetType().GetProperty("Count").GetValue(set) : -1;
        return "DX11 ray capture: " + scene.GetProperty("Status")?.GetValue(null) + "; " + Convert.ToInt64(Get("bytes") ?? 0L) / 1048576 + " MiB, meshes " + Count("Meshes") + ", refused or unreadable " + Count("Unreadable") + ", coming " + Count("Tickets") + ", full " + Get("full");
    }
    static bool SertReference(string name) => name == "Reference";
    void SertDenoiser(string name)
    {
        sertAssembly.GetType("SERT.Rendering.SoftwareVulkan", true).GetField("Reference", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, SertReference(name));
        SertSet("Denoiser", SertReference(name) ? "BuiltIn" : name);
    }
    int sertDenoiser; Vector3D sertEye, sertTarget;
    void CompareSertDenoisers(double seconds)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var plugin = sertAssembly.GetType("ClientPlugin.Plugin", true).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        var backend = plugin.GetType().GetFields(any).Select(f => f.GetValue(f.IsStatic ? null : plugin)).FirstOrDefault(v => v != null && v.GetType().Name == "SoftwareVulkan");
        long count = Convert.ToInt64(backend?.GetType().GetField("measurements", any).GetValue(backend) ?? 0L);
        // Half a metre a second to the right.
        if (sertStage == 4 || sertStage == 5) { var right = Vector3D.Normalize(Vector3D.Cross(sertTarget - sertEye, MySpectator.Static.Orientation.Up)); var step = right * (.5 * (seconds - sertSwitched)); Camera(sertEye + step, sertTarget + step); }
        if (sertStage == 3 && (ulong)count != sertSeen) { sertSeen = (ulong)count; sertTimes.Add((double)backend.GetType().GetField("gpuMilliseconds", any).GetValue(backend)); }
        if (seconds < sertNext && !(sertStage == 1 && count > 0)) return;
        // A capture is taken a few frames after it is asked for, and a view needs history: wait in frames too, for slow runs.
        if (sertStage > 1 && sertStage < 10 && count - sertSince < 40 && seconds < sertNext + 20) return;
        sertSince = count;
        string name = (sertView < 0 ? "saved" : "lamp" + sertView) + "-" + SertDenoiserNames[sertDenoiser];
        switch (sertStage)
        {
            case 0:
                sertConfig.GetType().GetField("target", any).SetValue(sertConfig, 1000f); SertDenoiser(SertDenoiserNames[0]); SertSet("Enabled", true); sertNext = seconds + 60; break;
            case 1: SertDenoiser(SertDenoiserNames[sertDenoiser]); SertSet("ShadowDebugView", "Lighting"); sertEye = MySpectator.Static.Position; sertTarget = sertEye + MySpectator.Static.Orientation.Forward * 10; sertTimes.Clear(); sertNext = seconds + (SertReference(SertDenoiserNames[sertDenoiser]) ? 14 : 3); break;
            case 2: Capture(name + "-still"); sertNext = seconds + 1.5; break;
            case 3:
                sertTimes.Sort(); File.AppendAllText(Path.Combine(reports, "sert-costs.txt"), "=== " + name + " GPU ms " + string.Join(" ", new[] { .5, .1, .9 }.Select(q => (sertTimes.Count == 0 ? double.NaN : sertTimes[(int)((sertTimes.Count - 1) * q)]).ToString("F2", CultureInfo.InvariantCulture))) + " (median, 10%, 90% of " + sertTimes.Count + ")\n" + SertReport() + "\n");
                Capture(name); sertNext = seconds + 1; if (SertReference(SertDenoiserNames[sertDenoiser])) sertStage = 8; break;
            case 4: Capture(name + "-moving"); sertNext = seconds + .3; break;
            case 5: Camera(sertEye, sertTarget); SertSet("ShadowDebugView", "DirectLighting"); sertNext = seconds + 2; break;
            case 6: Capture(name + "-direct"); sertNext = seconds + .5; break;
            case 7: SertSet("ShadowDebugView", "IndirectLighting"); sertNext = seconds + 2; break;
            case 8: Capture(name + "-bounce"); sertNext = seconds + .5; break;
            case 9:
                sertSwitched = seconds; sertNext = seconds;
                if (++sertDenoiser < SertDenoiserNames.Length) { sertStage = 1; return; }
                sertDenoiser = 0; if (++sertView < 2 && SertLampView(sertView * 3)) { sertStage = 1; sertNext = seconds + 1; return; }
                sertNext = seconds + 1; break;
            case 10:
                if (captureNames.Any(n => !File.Exists(Path.Combine(reports, n + ".png")))) { sertNext = seconds + 1; return; }
                completed = true; completedAt = clock.Elapsed.TotalSeconds; File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u")); break;
        }
        sertSwitched = seconds; sertStage++;
    }
    double sertSwitched; long sertSince;

    // GPU time per SE-RT pass (Run-Isolated -SeRtCosts): stops the frame after each pass in turn at a fixed trace size, and
    // takes differences. Two rounds in opposite order, so drift shows as disagreement.
    bool sertCosts;
    static readonly string[] SertStops = { null, "Guides", "Tlas", "Identify", "LightWeights", "Candidates", "Reuse", "Trace", "Temporal", "Atrous", "Classify", "Refine", "Composite" };
    readonly List<double> sertTimes = new List<double>(), sertMedians = new List<double>();
    int sertStop = -1;
    ulong sertSeen;
    void MeasureSertPasses(double seconds)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var plugin = sertAssembly.GetType("ClientPlugin.Plugin", true).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        var backend = plugin.GetType().GetFields(any).Select(f => f.GetValue(f.IsStatic ? null : plugin)).FirstOrDefault(v => v != null && v.GetType().Name == "SoftwareVulkan");
        void Stop(string pass) => backend.GetType().GetField("stopAfter", any).SetValue(null, pass);
        if (sertStage == 0)
        {
            // The budget would shrink the trace while it is being measured.
            sertConfig.GetType().GetField("target", any).SetValue(sertConfig, 1000f); SertSet("Enabled", true); sertNext = seconds + 60; sertStage = 1; return;
        }
        // Settled: composing for three seconds, so tiles are baked and history is full.
        if (sertStage == 1 && (seconds >= sertNext || Convert.ToInt64(backend?.GetType().GetField("measurements", any).GetValue(backend) ?? 0L) > 0)) { sertStage = 2; sertNext = seconds + 3; return; }
        if (seconds < sertNext)
        {
            ulong count = Convert.ToUInt64(backend?.GetType().GetField("measurements", any).GetValue(backend) ?? 0);
            if (sertStop >= 0 && seconds > sertNext - .7 && count != sertSeen) { sertSeen = count; sertTimes.Add((double)backend.GetType().GetField("gpuMilliseconds", any).GetValue(backend)); }
            return;
        }
        if (sertStop >= 0) { sertTimes.Sort(); sertMedians.Add(sertTimes.Count == 0 ? double.NaN : sertTimes[sertTimes.Count / 2]); }
        sertTimes.Clear(); int stops = SertStops.Length;
        if (++sertStop < stops * 2) { Stop(SertStops[sertStop < stops ? sertStop : stops * 2 - 1 - sertStop]); sertNext = seconds + 1; return; }
        Stop(null);
        var text = new StringBuilder("=== " + (sertView < 0 ? "saved" : "lamp" + sertView) + "\n" + SertReport() + "\n"); double before1 = 0, before2 = 0;
        for (int i = 1; i <= stops; ++i)
        {
            double a = sertMedians[i % stops], b = sertMedians[stops * 2 - 1 - i % stops];
            text.AppendFormat(CultureInfo.InvariantCulture, "{0,-14} {1,7:F2} {2,7:F2}   until here {3,7:F2} {4,7:F2}\n", SertStops[i % stops] ?? "Copies", a - before1, b - before2, a, b); before1 = a; before2 = b;
        }
        File.AppendAllText(Path.Combine(reports, "sert-costs.txt"), text + "\n");
        sertMedians.Clear(); sertStop = -1;
        completed = true; completedAt = clock.Elapsed.TotalSeconds; File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u"));
    }
}
