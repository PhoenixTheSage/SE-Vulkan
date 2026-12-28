using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using ClientPlugin.Rendering;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Plugins;
using Sandbox.Engine.Utils;
using VRage.Utils;
using VRage;
using VRageMath;
using VRageRender;

namespace CreativeFixtureHarness;

/// <summary>
/// Run-Isolated -SeRtWorld -SeRtFlight: hitches. The camera flies past the largest station and over planet ground at the game's
/// 100 m/s, with SE-RT off and on, and every frame's time is kept: sert-flight.txt sums each leg up and lists its worst frames
/// with what SE-RT and the ray scene capture took in them; sert-flight-&lt;leg&gt;.csv holds all frames.
/// </summary>
public sealed partial class Plugin
{
    static readonly bool sertFlight = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_FLIGHT") == "1";
    // SE-RT settings for the lit legs, "Name=value,...", so ranges can be compared.
    static readonly string[] flightSettings = (Environment.GetEnvironmentVariable("SE_VULKAN_SERT_FLIGHT_SETTINGS") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
    // Legs to fly: <station|ground>-<off|on>, then any of +nofar (no distant-sun map), +nrd, +builtin (denoisers), +still (stand at the start).
    static readonly string[] FlightLegs = (Environment.GetEnvironmentVariable("SE_VULKAN_SERT_FLIGHT_LEGS") is { Length: > 0 } legs ? legs : "station-off,station-on,ground-off,ground-on").Split(',');
    const double FlightSeconds = 12, FlightSpeed = 100;
    struct FlightFrame { public long At; public double Tenant, Capture; public int Gen0, Gen2; public double Paused; public long Allocated; public double[] Parts; public long[] Bytes; public int Instances; }
    static readonly List<FlightFrame> flightFrames = new List<FlightFrame>(60000);
    static readonly object flightGate = new object();
    static long flightTenant, flightCapture; static volatile bool flightRecording;
    int flightLeg = -1; bool flightMoving, flightHooked, flightParked; static bool flightDx11; Vector3D flightWait; double flightAt, flightNext; Vector3D flightStart, flightWay, flightLook, flightUp;

    // .NET Framework keeps a thread's allocation count to itself.
    static readonly Func<long> flightThreadBytes = (Func<long>)typeof(GC).GetMethod("_GetAllocatedBytesForCurrentThread", BindingFlags.Static | BindingFlags.NonPublic)?.CreateDelegate(typeof(Func<long>));
    [ThreadStatic] static Stack<long> flightBytesAt; static readonly long[] flightPartBytes = new long[64];
    static void FlightPartBegin(ref long __state) { (flightBytesAt ??= new Stack<long>()).Push(flightThreadBytes?.Invoke() ?? 0); __state = Stopwatch.GetTimestamp(); }
    static void FlightBegin(ref long __state) => __state = Stopwatch.GetTimestamp();
    static void FlightTenantEnd(long __state) => System.Threading.Interlocked.Add(ref flightTenant, Stopwatch.GetTimestamp() - __state);
    static int flightInstances;
    static void FlightCaptured(object[] __result) => flightInstances = __result != null && __result.Length > 1 && __result[1] is object[] rows ? rows.Length : 0;
    static void FlightCaptureEnd(long __state) => System.Threading.Interlocked.Add(ref flightCapture, Stopwatch.GetTimestamp() - __state);
    // Newer than the frameworks this project may target.
    static readonly Func<TimeSpan> pauseTotal = (Func<TimeSpan>)typeof(GC).GetMethod("GetTotalPauseDuration", Type.EmptyTypes)?.CreateDelegate(typeof(Func<TimeSpan>));
    static readonly Func<bool, long> allocatedTotal = (Func<bool, long>)typeof(GC).GetMethod("GetTotalAllocatedBytes", new[] { typeof(bool) })?.CreateDelegate(typeof(Func<bool, long>));
    // Where the time goes, in milliseconds per frame, on whatever thread it is spent; nested parts count in their parents too.
    static readonly List<string> flightParts = new List<string>(); static readonly Dictionary<MethodBase, int> flightPart = new Dictionary<MethodBase, int>(); static readonly long[] flightPartTicks = new long[64];
    static void FlightPartEnd(long __state, MethodBase __originalMethod)
    {
        long bytes = (flightThreadBytes?.Invoke() ?? 0) - (flightBytesAt != null && flightBytesAt.Count != 0 ? flightBytesAt.Pop() : 0);
        if (flightPart.TryGetValue(__originalMethod, out int i)) { System.Threading.Interlocked.Add(ref flightPartTicks[i], Stopwatch.GetTimestamp() - __state); System.Threading.Interlocked.Add(ref flightPartBytes[i], bytes); }
    }
    void HookParts(Harmony harmony, string type, params string[] methods)
    {
        var owner = Loaded(type); if (owner == null) { FlightNote("no type " + type); return; }
        foreach (string name in methods)
        {
            var found = owner.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => m.Name == name && !m.ContainsGenericParameters && !m.IsAbstract).ToArray();
            if (found.Length == 0) { FlightNote("no method " + type + "." + name); continue; }
            foreach (var method in found) flightPart[method] = flightParts.Count; flightParts.Add(owner.Name + "." + name);
            foreach (var method in found) harmony.Patch(method, new HarmonyMethod(typeof(Plugin), nameof(FlightPartBegin)), new HarmonyMethod(typeof(Plugin), nameof(FlightPartEnd)));
        }
    }
    static void FlightMark()
    {
        double Take(ref long ticks) => System.Threading.Interlocked.Exchange(ref ticks, 0) * 1000d / Stopwatch.Frequency;
        var frame = new FlightFrame { At = Stopwatch.GetTimestamp(), Tenant = Take(ref flightTenant), Capture = Take(ref flightCapture), Gen0 = GC.CollectionCount(0), Gen2 = GC.CollectionCount(2),
            Paused = pauseTotal?.Invoke().TotalMilliseconds ?? 0, Allocated = allocatedTotal?.Invoke(false) ?? AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize };
        frame.Instances = flightInstances; frame.Bytes = new long[flightParts.Count]; for (int i = 0; i < frame.Bytes.Length; ++i) frame.Bytes[i] = System.Threading.Interlocked.Exchange(ref flightPartBytes[i], 0); frame.Parts = new double[flightParts.Count]; for (int i = 0; i < frame.Parts.Length; ++i) frame.Parts[i] = Take(ref flightPartTicks[i]);
        if (flightDx11) frame.Capture = Math.Max(0, frame.Capture - frame.Tenant);
        if (flightRecording) lock (flightGate) flightFrames.Add(frame);
    }
    void HookFlight()
    {
        flightHooked = true; if (allocatedTotal == null) AppDomain.MonitoringIsEnabled = true; var harmony = new Harmony("se-vulkan.sert-flight"); HarmonyMethod Own(string name) => new HarmonyMethod(typeof(Plugin), name);
        harmony.Patch(AccessTools.Method(sertAssembly.GetType("ClientPlugin.Plugin", true), "Render"), Own(nameof(FlightBegin)), Own(nameof(FlightTenantEnd)));
        HookParts(harmony, "SERT.Core.SceneStore", "Build", "Load"); HookParts(harmony, "SERT.Core.SceneAssembler", "Refresh", "Signature"); HookParts(harmony, "SERT.Core.SourceAtlas", "Bake"); HookParts(harmony, "SERT.Core.Material", "Changes"); HookParts(harmony, "SERT.Core.LampOrder", "Apply"); HookParts(harmony, "SERT.Core.ProxyCatalog", "Refresh"); HookParts(harmony, "SERT.Rendering.MeshPool", "Stage", "Pump");
        HookParts(harmony, "SERT.Core.LightCatalog", "Build", "Refresh", "Moves"); HookParts(harmony, "SERT.Core.MaterialTiles", "Follow", "Settle", "Assign");
        if (Loaded("VRageRender.MyRender11") is Type dx && MyRenderProxy.RenderThread != null && Environment.GetEnvironmentVariable("SE_VULKAN_CREATIVE_BACKEND") == "Dx11")
        {
            // Anomaly's capture calls SE-RT from inside, which FlightMark takes off again.
            flightDx11 = true; harmony.Patch(AccessTools.Method(Loaded("ClientPlugin.Shaders.Dx11RayScene"), "Invoke"), Own(nameof(FlightBegin)), Own(nameof(FlightCaptureEnd)));
            HookParts(harmony, "ClientPlugin.Shaders.Dx11RayScene", "Resolve", "FinishReadbacks", "CaptureEmitters", "Decode", "CaptureLegacy", "PruneBakes");
            HookParts(harmony, "SERT.Rendering.SoftwareDx11", "Render", "Stage", "Adopt", "BuildLights", "FollowCookies", "BuildScreen", "FitScreen", "Poll", "UpdateParameters", "Denoise");
            HookParts(harmony, "SERT.Core.MeshPool", "Pump", "Stage");
            harmony.Patch(AccessTools.Method(dx, "Present"), postfix: Own(nameof(FlightMark)));
            return;
        }
        HookParts(harmony, "SERT.Rendering.SoftwareVulkan", "RenderFrame", "Adopt", "BuildLights", "BuildTlas", "Release"); HookParts(harmony, "SERT.Rendering.SoftwareVulkan+Recorder", "Flush");
        HookParts(harmony, "ClientPlugin.Rendering.Scene.VulkanScene", "BakeInstances", "RayVariants", "CollectFarSun", "BuildScene", "UpdateAndBuild", "BeginNativePassPublication", "CollectGuestSceneDepth", "BuildRayScene", "CollectRayScene", "ScanRayActors"); HookParts(harmony, "ClientPlugin.Rendering.Scene.VulkanVoxels", "CollectRayScene", "Draw");
        HookParts(harmony, "ClientPlugin.Rendering.MyVulkanRender", "ApplyFrame", "ProcessMessages", "StageA", "UpdateVoxels", "WaitStageQueued", "JoinLaunch", "JoinBuild", "LaunchFrame", "SubmitFrame", "Present");
        harmony.Patch(AccessTools.Method(typeof(ClientPlugin.Rendering.Scene.VulkanScene), "BuildRayScene"), Own(nameof(FlightBegin)), Own(nameof(FlightCaptureEnd))); harmony.Patch(AccessTools.Method(typeof(ClientPlugin.Rendering.Scene.VulkanScene), "BuildRayScene"), postfix: Own(nameof(FlightCaptured)));
        harmony.Patch(AccessTools.Method(typeof(MyVulkanRender), "BuildStaged"), postfix: Own(nameof(FlightMark)));
    }
    static readonly FieldInfo flightLimiter = AccessTools.Field(typeof(VRageRender.ExternalApp.MyRenderThread), "m_waiter");
    static readonly FieldInfo flightLimit = AccessTools.Field(typeof(VRage.Library.Utils.WaitForTargetFrameRate), "m_targetFrequency");
    static void LiftFrameCap()
    {
        try { AccessTools.Property(typeof(ClientPlugin.Config), "RenderFrameRate")?.SetValue(ClientPlugin.Config.Current, -1); } catch (Exception) { }
        var waiter = MyRenderProxy.RenderThread == null ? null : flightLimiter?.GetValue(MyRenderProxy.RenderThread); if (waiter != null) flightLimit?.SetValue(waiter, 1000f);
    }
    // .NET Framework says how much of the time collections take only through this counter, as of the last one.
    static volatile float flightCollecting; static bool flightCounting;
    static void WatchCollector()
    {
        if (flightCounting || pauseTotal != null) return; flightCounting = true;
        new System.Threading.Thread(() =>
        {
            try
            {
                using var counter = new PerformanceCounter(".NET CLR Memory", "% Time in GC", Process.GetCurrentProcess().ProcessName, true); double sum = 0; int count = 0;
                while (true) { System.Threading.Thread.Sleep(20); if (!flightRecording) { sum = count = 0; continue; } sum += counter.NextValue(); flightCollecting = (float)(sum / ++count); }
            }
            catch (Exception) { flightCollecting = -1; }
        }) { IsBackground = true }.Start();
    }
    void FlightNote(string text) => File.AppendAllText(Path.Combine(reports, "sert-flight.txt"), text + "\n");

    bool PlaceFlight(bool station)
    {
        if (!PlaceSun(station ? 0 : 2)) return false;
        flightParked = station; flightWait = sunEye;
        if (station)
        {
            // Along the station's side at 45 m, from out of range to out of range.
            flightUp = sunUp; flightWay = Vector3D.Normalize(Vector3D.Cross(sunAhead, sunUp)); flightLook = Vector3D.Normalize(flightWay + sunAhead * .7);
            flightStart = sunEye - flightWay * FlightSpeed * FlightSeconds * .5;
        }
        else { flightUp = sunUp; flightWay = Vector3D.Normalize(sunAhead - sunUp * Vector3D.Dot(sunAhead, sunUp)); flightLook = sunAhead; flightStart = sunEye + sunUp * 60; }
        return true;
    }
    bool flightNoted, flightShot;
    // What DX11 holds near the camera, by component type, against what the capture took.
    void NoteDx11Scene()
    {
        var eye = MySector.MainCamera.Position; var pools = (System.Collections.IDictionary)AccessTools.Field(Loaded("VRage.Render11.Scene.MyComponentFactory"), "m_pools").GetValue(null);
        FlightNote("camera " + eye + "; capture: " + AccessTools.Property(Loaded("ClientPlugin.Shaders.Dx11RayScene"), "Status")?.GetValue(null));
        foreach (Type type in pools.Keys.Cast<Type>().ToArray())
        {
            int all = 0, near = 0, seen = 0;
            foreach (object component in ((System.Collections.IEnumerable)AccessTools.Property(pools[type].GetType(), "Active").GetValue(pools[type])).Cast<object>().ToArray())
            {
                all++; var actor = AccessTools.Property(component.GetType(), "Owner")?.GetValue(component); if (actor == null) continue;
                var box = (BoundingBoxD)AccessTools.Property(actor.GetType(), "WorldAabb").GetValue(actor); if (box.DistanceSquared(eye) > 256 * 256) continue;
                near++; if ((bool)AccessTools.Property(actor.GetType(), "IsVisible").GetValue(actor)) seen++;
            }
            FlightNote("  " + type.Name + ": " + all + ", within 256 m " + near + ", visible " + seen);
        }
    }
    void StepSertFlight(double seconds)
    {
        if (completed) return; LiftFrameCap();
        if (!flightHooked) { HookFlight(); WatchCollector(); }
        if (flightLeg >= 0) { var eye = flightParked ? flightWait : flightStart + flightWay * (flightMoving && !FlightLegs[flightLeg].Contains("+still") ? (seconds - flightAt) * FlightSpeed : 0); Camera(eye, eye + flightLook * 10); MySpectator.Static.SetTarget(eye + flightLook * 10, flightUp); }
        if (seconds < flightNext) return;
        if (flightMoving)
        {
            FlightNote("collector " + flightCollecting.ToString("F1", CultureInfo.InvariantCulture) + "% of the time"); flightRecording = false; flightMoving = false; List<FlightFrame> frames; lock (flightGate) { frames = flightFrames.ToList(); flightFrames.Clear(); }
            SumUpFlight(FlightLegs[flightLeg], frames); if (FlightLegs[flightLeg].Contains("-on")) FlightNote(SertReport() + "\n");
            flightLeg++;
        }
        else if (flightLeg < 0) flightLeg = 0;
        else
        {
            if (SertOn && SertDrawn() - sertSince < 60) { // A first DX11 session compiles the tracing shaders for minutes.
                if (flightDx11 && !flightNoted) { flightNoted = true; NoteDx11Scene(); }
                if (seconds > flightNext + 1200) throw new TimeoutException("SE-RT drew nothing: " + SertReport()); return; }
            // SE-RT has drawn beside the station; its flight starts from far away, where there may be nothing to trace.
            if (!flightShot) { flightShot = true; if (flightDx11 && SertOn && flightParked) NoteDx11Scene(); Capture("flight-" + FlightLegs[flightLeg]); flightNext = seconds + 2; return; }
            if (flightParked) { flightParked = false; flightNext = seconds + 4; sertSince = int.MinValue / 2; return; }
            // A new flight: everything loaded by standing at its start has settled.
            GC.Collect(); flightRecording = true; flightMoving = true; flightAt = seconds; flightNext = seconds + FlightSeconds; return;
        }
        if (flightLeg == FlightLegs.Length) { File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u")); completed = true; completedAt = clock.Elapsed.TotalSeconds; return; }
        if (!PlaceFlight(FlightLegs[flightLeg].StartsWith("station", StringComparison.Ordinal))) throw new InvalidOperationException("The save has no " + FlightLegs[flightLeg]);
        SertSet("Enabled", SertOn); string leg = FlightLegs[flightLeg]; SertSet("Denoiser", leg.Contains("+nrd") ? "Nrd" : leg.Contains("+builtin") ? "BuiltIn" : "RayReconstruction");
        if (!flightDx11) ClientPlugin.Rendering.Scene.VulkanScene.FarSunEnabled = !leg.Contains("+nofar");
        foreach (string setting in flightSettings) { var pair = setting.Split('='); var type = sertConfig.GetType().GetProperty(pair[0])?.PropertyType; if (type == null) FlightNote("no setting " + pair[0]); else SertSet(pair[0], type.IsEnum ? pair[1] : Convert.ChangeType(pair[1], type, CultureInfo.InvariantCulture)); }
        flightShot = false; sertSince = SertDrawn(); flightNext = seconds + 9;
    }
    bool SertOn => FlightLegs[flightLeg].Contains("-on");

    void SumUpFlight(string leg, List<FlightFrame> frames)
    {
        string N(double v) => v.ToString("F2", CultureInfo.InvariantCulture);
        var times = new List<(double Ms, int Frame)>(); for (int i = 1; i < frames.Count; ++i) times.Add(((frames[i].At - frames[i - 1].At) * 1000d / Stopwatch.Frequency, i));
        if (times.Count < 10) { FlightNote(leg + ": " + times.Count + " frames only"); return; }
        var sorted = times.Select(t => t.Ms).OrderBy(t => t).ToArray(); double At(double q) => sorted[(int)((sorted.Length - 1) * q)]; double median = At(.5);
        // A hitch is a frame a player sees: over twice the usual time and at least 8 ms more.
        var hitches = times.Where(t => t.Ms > median * 2 && t.Ms > median + 8).ToArray();
        FlightNote(leg + ": " + times.Count + " frames, median " + N(median) + " ms, 99% " + N(At(.99)) + ", 99.9% " + N(At(.999)) + ", worst " + N(sorted[sorted.Length - 1]) + "; hitches " + hitches.Length + ", their time " + N(hitches.Sum(t => t.Ms)) + " ms" +
            "; SE-RT mean " + N(frames.Average(f => f.Tenant)) + " worst " + N(frames.Max(f => f.Tenant)) + "; capture mean " + N(frames.Average(f => f.Capture)) + " worst " + N(frames.Max(f => f.Capture)) + "; full collections " + (frames[frames.Count - 1].Gen2 - frames[0].Gen2) + "; collector paused " + N(frames[frames.Count - 1].Paused - frames[0].Paused) + " ms; allocated " + N((frames[frames.Count - 1].Allocated - frames[0].Allocated) / 1048576d) + " MiB");
        // What slow frames spend more on than ordinary ones.
        var slow = times.Where(t => t.Ms > median * 2 && t.Ms > 8).Select(t => frames[t.Frame]).ToArray(); var usual = times.Where(t => t.Ms <= median).Select(t => frames[t.Frame]).ToArray();
        if (slow.Length != 0) FlightNote("  " + slow.Length + " slow frames, mean ms by part (ordinary frames): " + string.Join(", ", Enumerable.Range(0, flightParts.Count)
            .Select(i => (Name: flightParts[i], Slow: slow.Average(f => f.Parts[i]), Usual: usual.Average(f => f.Parts[i]))).Where(p => p.Slow > .1).OrderByDescending(p => p.Slow - p.Usual).Select(p => p.Name + " " + N(p.Slow) + " (" + N(p.Usual) + ")")));
        FlightNote("  garbage, KiB a frame by part (on its own thread): " + string.Join(", ", Enumerable.Range(0, flightParts.Count).Select(i => (Name: flightParts[i], Size: frames.Average(f => f.Bytes[i]) / 1024))
            .Where(p => p.Size > 2).OrderByDescending(p => p.Size).Select(p => p.Name + " " + N(p.Size))));
        foreach (var t in times.OrderByDescending(t => t.Ms).Take(12))
        { var f = frames[t.Frame]; var before = frames[t.Frame - 1]; FlightNote("  " + N((f.At - frames[0].At) / (double)Stopwatch.Frequency) + " s: " + N(t.Ms) + " ms; SE-RT " + N(f.Tenant) + ", capture " + N(f.Capture) + (f.Gen0 != before.Gen0 ? ", collector " + N(f.Paused - before.Paused) : "") + ", allocated " + N((f.Allocated - before.Allocated) / 1048576d) + " MiB"); }
        File.WriteAllLines(Path.Combine(reports, "sert-flight-" + leg + ".csv"), new[] { "seconds,ms,sert,capture,gen0,gen2,paused,allocated,instances," + string.Join(",", flightParts) }.Concat(times.Select(t => { var f = frames[t.Frame]; return N((f.At - frames[0].At) / (double)Stopwatch.Frequency) + "," + N(t.Ms) + "," + N(f.Tenant) + "," + N(f.Capture) + "," + f.Gen0 + "," + f.Gen2 + "," + N(f.Paused) + "," + f.Allocated + "," + f.Instances + "," + string.Join(",", f.Parts.Select(N)); })));
    }
}
