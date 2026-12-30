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
/// Run-Isolated -PlanetShadow, in the game's Star System world: Final Frontier's planet shadow off and on, in one process, on
/// either backend. The highest peak well inside the night, sunset, the same planet from orbit, and noon ground, for EarthLike and a
/// moon. With -SeRt the peak is also drawn by SE-RT. planet-shadow.txt describes each view.
/// </summary>
public sealed partial class Plugin
{
    static readonly bool planetShadow = Environment.GetEnvironmentVariable("SE_VULKAN_PLANET_SHADOW") == "1";
    static readonly string[] ShadowPlanets = { "EarthLike", "Moon" }, ShadowViews = { "peak", "dusk", "orbit", "noon" };
    object frontier; int shadowView = -1, shadowShot; bool shadowSet; double shadowNext, shadowNight; Vector3D shadowEye, shadowTarget, shadowUp;

    static Type Loaded(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).FirstOrDefault(t => t != null);
    void ShadowNote(string text) => File.AppendAllText(Path.Combine(reports, "planet-shadow.txt"), text + "\n");
    static string Status(string type, string property) => Loaded(type)?.GetProperty(property, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as string ?? "missing";

    void RestorePlanetShadow()
    {
        if (MySession.Static.Name != WorldName || !IsWithin(MySession.Static.CurrentPath, userData)) throw new InvalidOperationException("The loaded save is not the private copy.");
        var assembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => a.GetName().Name == "FinalFrontier") ?? throw new InvalidOperationException("The profile did not load Final Frontier.");
        frontier = assembly.GetType("ClientPlugin.Config", true).GetField("Current").GetValue(null);
        MySession.Static.Settings.EnableSunRotation = false; // both halves of a pair need the same sun
        sertAssembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => a.GetName().Name == "SERT");
        if (sertAssembly != null) { sertConfig = sertAssembly.GetType("ClientPlugin.Config", true).GetField("Current").GetValue(null); SertSet("Enabled", false); SertSet("ShadowDebugView", "Lighting"); }
        spawned = true; spawnedAt = clock.Elapsed.TotalSeconds; Report("Private copy of the save loaded for planet shadow views.");
    }

    // A new world asks where to spawn, and pauses until then; closing the question resumes it.
    static void CloseSpawnMenu() { foreach (var screen in MyScreenManager.Screens.Where(s => s.GetType().Name == "MyGuiScreenMedicals").ToArray()) screen.CloseScreenNow(); }

    // One view: where to stand and look, up being away from the planet.
    void PlaceShadowView(string name, string view)
    {
        var body = MyEntities.GetEntities().OfType<MyPlanet>().First(p => p.StorageName.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase));
        var center = body.PositionComp.GetPosition(); var sun = Vector3D.Normalize(MySector.DirectionToSunNormalized); double radius = body.AverageRadius;
        var side = Vector3D.CalculatePerpendicularVector(sun); var other = Vector3D.Cross(sun, side);
        Vector3D Way(double around, double past) => (side * Math.Cos(around) + other * Math.Sin(around)) * Math.Cos(past) - sun * Math.Sin(past);
        Vector3D Ground(Vector3D way) { var p = center + way * (radius + 100); return body.GetClosestSurfacePointGlobal(ref p); }
        string note;
        if (view == "orbit")
        {
            var way = Vector3D.Normalize(side - sun * .5); shadowEye = center + way * radius * 2.6; shadowTarget = center; shadowUp = sun; note = "the day/night line from 2.6 radii";
        }
        else if (view == "dusk")
        {
            var way = Way(1, Math.PI / 180); shadowUp = way; shadowEye = center + way * (body.MaximumRadius + 300);
            shadowTarget = shadowEye + Vector3D.Normalize(sun - way * Vector3D.Dot(sun, way)) * 100 - way * 10; note = "one degree past the day/night line, above the peaks, facing the sun";
        }
        else if (view == "noon")
        {
            var way = Vector3D.Normalize(sun + side * .5); var at = Ground(way); shadowUp = way; shadowEye = at + way * 60; shadowTarget = shadowEye + Vector3D.Normalize(Vector3D.Cross(way, other)) * 100 - way * 25; note = "sun high";
        }
        else
        {
            // The highest place 7 to 16 degrees into the night: a true horizon lights it, the shadow must not.
            Vector3D best = default; double top = double.MinValue;
            for (int i = 0; i < 360; i++) for (int k = 0; k < 7; k++)
            {
                var p = Ground(Way(i * Math.PI / 180, (7 + k * 1.5) * Math.PI / 180)); double height = Vector3D.Distance(p, center);
                if (height > top) { top = height; best = p; }
            }
            shadowUp = Vector3D.Normalize(best - center); shadowNight = Math.Asin(-Vector3D.Dot(shadowUp, sun)) * 180 / Math.PI;
            // From the sun's side, so the face that catches light is in view, clear of the ground.
            var toward = Vector3D.Normalize(sun - shadowUp * Vector3D.Dot(sun, shadowUp)); double away = sertAssembly != null ? 60 : Math.Max(600, (top - radius) * .8);
            var eye = best + toward * away; var floor = Ground(Vector3D.Normalize(eye - center)); double clear = Math.Max(Vector3D.Distance(floor, center) + away * .15, top + away * .1);
            shadowEye = center + Vector3D.Normalize(eye - center) * clear; shadowTarget = best;
            double horizon = Math.Acos(Math.Min(1, radius / top)) * 180 / Math.PI;
            note = "peak " + (top - radius).ToString("F0") + " m up, " + shadowNight.ToString("F1") + " degrees into the night; a true horizon lights " + horizon.ToString("F1") + " there";
        }
        ShadowNote(name + " " + view + ": " + note);
    }

    void ShadowCamera() { Camera(shadowEye, shadowTarget); MySpectator.Static.SetTarget(shadowTarget, shadowUp); }

    void ExercisePlanetShadow(double seconds)
    {
        if (nebulaLane) { ExerciseNebula(seconds); return; }
        void Toggle(bool on) => frontier.GetType().GetProperty("PlanetShadowEnabled").SetValue(frontier, on);
        if (shadowView >= 0) ShadowCamera();
        if (seconds < shadowNext || captureNames.Any(n => !File.Exists(Path.Combine(reports, n + ".png")))) return;
        // In order: on first, so Anomaly has planets to describe; SE-RT last, since it needs its scene built.
        string[] shots = sertAssembly != null && shadowView >= 0 && ShadowViews[shadowView % ShadowViews.Length] != "orbit" ? new[] { "on", "off", "sert-off", "sert-on" } : new[] { "on", "off" };
        if (shadowView < 0 || shadowShot == shots.Length)
        {
            if (++shadowView == ShadowPlanets.Length * ShadowViews.Length)
            { File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u")); completed = true; completedAt = clock.Elapsed.TotalSeconds; return; }
            Toggle(true); if (shadowView == 0 && shadowNext == 0) { shadowView = -1; shadowNext = seconds + 5; return; }
            PlaceShadowView(ShadowPlanets[shadowView / ShadowViews.Length], ShadowViews[shadowView % ShadowViews.Length]); ShadowCamera(); shadowShot = 0; shadowSet = false; shadowNext = seconds + (shadowView == 0 ? 25 : 12); return;
        }
        string shot = shots[shadowShot];
        if (!shadowSet)
        {
            Toggle(!shot.EndsWith("off", StringComparison.Ordinal)); if (sertAssembly != null) SertSet("Enabled", shot.StartsWith("sert", StringComparison.Ordinal));
            shadowSet = true; shadowNext = seconds + 5; sertSince = sertAssembly != null ? SertDrawn() : 0; return; // the eye adapts too
        }
        if (shot.StartsWith("sert", StringComparison.Ordinal) && SertDrawn() - sertSince < 60) { if (seconds > shadowNext + 200) throw new TimeoutException("SE-RT drew no picture"); return; }
        ShadowNote("  " + shot + ": sun left at the target " + Loaded("ClientPlugin.Shaders.PlanetSunShadow")?.GetMethod("Evaluate").Invoke(null, new object[] { shadowTarget }) + " | " + Status("ClientPlugin.Integration.PlanetShadowBridge", "Status") + " | packs " + Status("ClientPlugin.Shaders.ShaderPackRegistry", "StatusLine") + " | bindings " + Status("ClientPlugin.Shaders.ShaderBindRegistry", "StatusLine"));
        Capture(ShadowPlanets[shadowView / ShadowViews.Length] + "-" + ShadowViews[shadowView % ShadowViews.Length] + "-" + shot); shadowShot++; shadowSet = false; shadowNext = seconds + .5;
    }
}
