using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRageMath;

namespace CreativeFixtureHarness;

/// <summary>
/// Run-Isolated -Nebula, in the game's Star System world: Final Frontier's nebulae off and on, on either backend. The nearest
/// nebula of each kind from outside, one from inside, one behind a planet's edge, one in front of a planet, and the sky over ground by day and night.
/// Shares the planet shadow lane's loading and camera. nebula.txt describes each view.
/// </summary>
public sealed partial class Plugin
{
    static readonly bool nebulaLane = Environment.GetEnvironmentVariable("SE_VULKAN_NEBULA") == "1";
    sealed class NebulaView { public string Name, Note; public Vector3D Eye, Target, Up; }
    List<NebulaView> nebulaViews; int nebulaView = -1, nebulaShot; bool nebulaShowClouds; double nebulaNext, nebulaSince; bool nebulaSet;
    // SE_VULKAN_NEBULA_BRIGHTNESS=0.3,3 adds a shot at each of those brightness settings.
    static readonly string[] NebulaLevels = (Environment.GetEnvironmentVariable("SE_VULKAN_NEBULA_BRIGHTNESS") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
    static readonly string[] NebulaShots = new[] { "on", "on2", "turn" }.Concat(NebulaLevels.Select(l => "x" + l)).Concat(new[] { "off", "bare" }).ToArray();

    // SE_VULKAN_NEBULA_VIEWS=outside-Emission,inside keeps only those views.
    static readonly string[] NebulaOnly = (Environment.GetEnvironmentVariable("SE_VULKAN_NEBULA_VIEWS") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
    static double nebulaGpuSum; static int nebulaGpuCount; static volatile bool nebulaGpuOn; static bool nebulaGpuHooked; static int nebulaGpuTick; int nebulaRestart;

    // Whole-frame GPU time: the game's own block on DX11, SE-Vulkan's status on Vulkan. Sampled over a shot's last seconds.
    static void NebulaGpuBlock(VRage.Library.Utils.MyTimeSpan time, float value, string member, string file)
    { if (nebulaGpuOn && member == "FullDraw") lock (NebulaShots) { nebulaGpuSum += time.Milliseconds; nebulaGpuCount++; } }
    static void NebulaGpu()
    {
        if (!nebulaGpuHooked)
        {
            nebulaGpuHooked = true;
            var type = Environment.GetEnvironmentVariable("SE_VULKAN_NEBULA_DX11") == "1" ? Loaded("VRage.Render11.Profiler.MyGpuProfiler") : null;
            type?.GetEvent("OnBlockEnd", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetAddMethod(true)
                ?.Invoke(null, new object[] { new Action<VRage.Library.Utils.MyTimeSpan, float, string, string>(NebulaGpuBlock) });
        }
        if (Environment.GetEnvironmentVariable("SE_VULKAN_NEBULA_DX11") == "1" || !nebulaGpuOn || ++nebulaGpuTick % 6 != 0) return;
        var found = System.Text.RegularExpressions.Regex.Match(ClientPlugin.Diagnostics.VulkanDiagnostics.Report(), "completed GPU ms=([0-9.]+)");
        if (found.Success) lock (NebulaShots) { nebulaGpuSum += double.Parse(found.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture); nebulaGpuCount++; }
    }

    List<NebulaView> FindNebulaViews(Type bridge)
    {
        var field = bridge.GetField("field", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        if (field == null) return null;
        var earth = MyEntities.GetEntities().OfType<MyPlanet>().First(p => p.StorageName.StartsWith("EarthLike-", StringComparison.OrdinalIgnoreCase));
        var home = earth.PositionComp.GetPosition(); double radius = earth.AverageRadius;
        var volume = field.GetType().Assembly.GetType("ClientPlugin.Nebula.NebulaVolume", true);
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(volume));
        field.GetType().GetMethod("Query").Invoke(field, new object[] { home, 5e6, list });
        T Get<T>(object v, string name) => (T)volume.GetProperty(name).GetValue(v);
        var views = new List<NebulaView>(); var kinds = new HashSet<string>();
        File.AppendAllText(Path.Combine(reports, "nebula.txt"), "seed " + MySession.Static.Settings.ProceduralSeed + ", " + list.Count + " nebulae within 5,000 km of EarthLike\n");
        foreach (var v in list)
        {
            string kind = volume.GetProperty("Kind").GetValue(v).ToString(); var center = Get<Vector3D>(v, "Center");
            File.AppendAllText(Path.Combine(reports, "nebula.txt"), "  " + kind + " at " + center + ", half size " + Get<Vector3D>(v, "HalfExtents") + "\n");
            if (!kinds.Add(kind)) continue;
            var way = Vector3D.Normalize(new Vector3D(.5, .25, 1));
            views.Add(new NebulaView { Name = "outside-" + kind, Eye = center + way * Get<double>(v, "BoundingRadius") * 1.25, Target = center, Up = Vector3D.Up, Note = "from outside" });
        }
        var near = list[0]; var middle = Get<Vector3D>(near, "Center"); var toward = Vector3D.Normalize(middle - home); var side = Vector3D.CalculatePerpendicularVector(toward);
        views.Add(new NebulaView { Name = "inside", Eye = middle + Get<Vector3D>(near, "Right") * Get<Vector3D>(near, "HalfExtents").X * .3, Target = middle, Up = Vector3D.Up, Note = "from inside the nearest" });
        views.Add(new NebulaView { Name = "planet", Eye = home - toward * radius * 2 + side * radius * 1.2, Target = middle, Up = side, Note = "the nearest behind EarthLike's edge" });
        views.Add(new NebulaView { Name = "before-planet", Eye = home + toward * ((middle - home).Length() + Get<double>(near, "BoundingRadius") * .6), Target = home, Up = side, Note = "the nearest in front of EarthLike" });
        var sun = Vector3D.Normalize(MySector.DirectionToSunNormalized);
        foreach (bool day in new[] { true, false })
        {
            Vector3D up = toward; double best = double.MinValue; var random = new Random(5);
            for (int i = 0; i < 4000; i++)
            {
                var way = new Vector3D(random.NextDouble() - .5, random.NextDouble() - .5, random.NextDouble() - .5);
                if (way.LengthSquared() < .01) continue;
                way.Normalize(); double score = Math.Min(.6, way.Dot(toward)) + Math.Min(.6, way.Dot(sun) * (day ? 1 : -1));
                if (score > best) { best = score; up = way; }
            }
            var above = home + up * (radius + 100); var ground = earth.GetClosestSurfacePointGlobal(ref above);
            views.Add(new NebulaView { Name = day ? "ground-day" : "ground-night", Eye = ground + up * 60, Target = middle, Up = up, Note = "nebula " + (Math.Asin(up.Dot(toward)) * 57.3).ToString("F0") + " degrees up, sun " + (Math.Asin(up.Dot(sun)) * 57.3).ToString("F0") });
        }
        return NebulaOnly.Length == 0 ? views : views.Where(v => NebulaOnly.Contains(v.Name)).ToList();
    }

    void ExerciseNebula(double seconds)
    {
        if (cloudLane) { ExerciseClouds(seconds); return; }
        void Toggle(bool on) => frontier.GetType().GetProperty("NebulaeEnabled").SetValue(frontier, on);
        var bridge = Loaded("ClientPlugin.Integration.NebulaBridge") ?? throw new InvalidOperationException("Final Frontier has no nebulae.");
        string State() => Status("ClientPlugin.Integration.NebulaBridge", "Status");
        if (nebulaView >= 0) { shadowEye = nebulaViews[nebulaView].Eye; shadowTarget = nebulaViews[nebulaView].Target; shadowUp = nebulaViews[nebulaView].Up;
            if (nebulaSet && nebulaShot < NebulaShots.Length && NebulaShots[nebulaShot] == "turn") // 10 degrees a second at most
            {
                var ahead = shadowTarget - shadowEye; var right = Vector3D.Normalize(Vector3D.Cross(ahead, shadowUp));
                shadowTarget += right * ahead.Length() * .17 * Math.Sin(seconds);
            }
            ShadowCamera(); }
        nebulaGpuOn = nebulaSet && seconds > nebulaNext - 3; NebulaGpu();
        if (seconds < nebulaNext || captureNames.Any(n => !File.Exists(Path.Combine(reports, n + ".png")))) return;
        // The picture is on disk by now.
        if (nebulaShowClouds) { nebulaShowClouds = false; Loaded("ClientPlugin.Shaders.StockClouds").GetMethod("Show").Invoke(null, new object[] { "nebula-lane" }); }
        if (nebulaRestart < 2)
        {
            // Each run makes its own world; one seed gives every run the same sky. Off drops what the first seed placed.
            MySession.Static.Settings.ProceduralSeed = 1; Toggle(false); nebulaRestart++;
            // SE_VULKAN_NEBULA_AA=DLSS or FRS, with -SeRtWith naming the plugin, selects that upscaler.
            string aa = Environment.GetEnvironmentVariable("SE_VULKAN_NEBULA_AA");
            if (!string.IsNullOrEmpty(aa))
            {
                var config = AppDomain.CurrentDomain.GetAssemblies().Single(x => x.GetName().Name == "SpaceEngineers" + aa).GetType("ClientPlugin.Config", true).GetField("Current").GetValue(null);
                var choice = config.GetType().GetProperty("AntiAliasing"); choice.SetValue(config, Enum.Parse(choice.PropertyType, aa));
                if (nebulaRestart == 1) File.AppendAllText(Path.Combine(reports, "nebula.txt"), "anti-aliasing " + choice.GetValue(config) + "\n");
            } nebulaNext = seconds + 1; return;
        }
        if (nebulaViews == null)
        {
            Toggle(true); nebulaNext = seconds + 2; nebulaViews = FindNebulaViews(bridge);
            if (nebulaViews == null && seconds > 120) throw new TimeoutException("No nebula field: " + State());
            return;
        }
        if (nebulaView < 0 || nebulaShot == NebulaShots.Length)
        {
            if (++nebulaView == nebulaViews.Count) { File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u")); completed = true; completedAt = clock.Elapsed.TotalSeconds; return; }
            Toggle(true); nebulaShot = 0; nebulaSet = false; nebulaSince = seconds; nebulaNext = seconds + (nebulaView == 0 ? 20 : 8); return;
        }
        string shot = NebulaShots[nebulaShot]; var view = nebulaViews[nebulaView];
        // "bare" leaves out the game's clouds as well, through Anomaly's request for it; only the ground looks up at them.
        if (shot == "bare" && !view.Name.StartsWith("ground", StringComparison.Ordinal)) { nebulaShot++; return; }
        void GameClouds(string method) => Loaded("ClientPlugin.Shaders.StockClouds").GetMethod(method).Invoke(null, new object[] { "nebula-lane" });
        if (!nebulaSet)
        {
            // Shaders compile and shapes bake after arriving; then let the fade and the eye settle.
            if (shot == "on" && (!State().StartsWith("On", StringComparison.Ordinal) || State().Contains("being shaped") || State().Contains("not ready")))
            { if (seconds > nebulaSince + 240) throw new TimeoutException("Nebulae never became ready: " + State()); nebulaNext = seconds + 1; return; }
            Toggle(shot != "off" && shot != "bare"); if (shot == "bare") GameClouds("Hide");
            frontier.GetType().GetProperty("NebulaBrightness").SetValue(frontier, shot[0] == 'x' ? float.Parse(shot.Substring(1), System.Globalization.CultureInfo.InvariantCulture) : 1f);
            lock (NebulaShots) { nebulaGpuSum = 0; nebulaGpuCount = 0; }
            nebulaSet = true; nebulaNext = seconds + (shot == "on2" ? .5 : 6); return;
        }
        File.AppendAllText(Path.Combine(reports, "nebula.txt"), view.Name + "-" + shot + ": " + view.Note + " | GPU frame " + (nebulaGpuSum / Math.Max(1, nebulaGpuCount)).ToString("F2") + " ms (" + nebulaGpuCount + ") | " + State() + "\n");
        Capture(view.Name + "-" + shot); nebulaShot++; nebulaShowClouds = shot == "bare"; nebulaSet = false; nebulaNext = seconds + .5;
    }
}
