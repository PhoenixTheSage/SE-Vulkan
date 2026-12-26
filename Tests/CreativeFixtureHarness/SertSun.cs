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
/// Run-Isolated -SeRtSun: SE-RT's sun outdoors in a real save. The largest station from outside, then planet ground under a low
/// sun, each as SE-RT draws it, as native draws it, and as the sun and map views show it; then a fast flight over the ground
/// that counts the frames on which the distant-sun map was missing (sert-sun.txt).
/// </summary>
public sealed partial class Plugin
{
    static readonly bool sertSun = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_SUN") == "1";
    static readonly string[] StationShots = { "Lighting", "Lighting-2", "Lighting-3", "Lighting-4", "native", "Lighting-5", "Lighting-6" }, GroundShots = { "Lighting", "native" };
    string[] SunShots => sunView == 0 ? StationShots : GroundShots;
    int sunView = -1, sunShot; bool sunSet, sunFlying, sunReady; double sunNext, sunStart; Vector3D sunEye, sunAhead, sunUp;
    int sunFrames, sunMissing, sunDrops; bool sunHad = true; string sunMaps = "";
    string SunStatus()
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var plugin = sertAssembly.GetType("ClientPlugin.Plugin", true).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        var backend = plugin.GetType().GetFields(any).Select(f => f.GetValue(f.IsStatic ? null : plugin)).FirstOrDefault(v => v != null && v.GetType().Name == "SoftwareVulkan");
        return backend?.GetType().GetField("farSunStatus", any)?.GetValue(backend) as string ?? "no renderer";
    }
    void SunNote(string text) => File.AppendAllText(Path.Combine(reports, "sert-sun.txt"), text + "\n");
    void SunCamera() { Camera(sunEye, sunEye + sunAhead * 10); MySpectator.Static.SetTarget(sunEye + sunAhead * 10, sunUp); }
    bool PlaceSun(int view)
    {
        var sun = (Vector3D)MySector.DirectionToSunNormalized;
        if (view == 0)
        {
            var grid = MyEntities.GetEntities().OfType<MyCubeGrid>().OrderByDescending(g => g.BlocksCount).FirstOrDefault(); if (grid == null) return false;
            var box = grid.PositionComp.WorldAABB; var side = Vector3D.CalculatePerpendicularVector(sun); double radius = box.HalfExtents.Length();
            // Near enough for the 128 m range, a third towards the sun so lit and shadowed sides both show.
            var way = Vector3D.Normalize(side + sun * .5); var hit = MyEntities.GetIntersectionWithLine(ref Line(box.Center + way * radius * 1.2, box.Center), null, null);
            var at = hit.HasValue ? hit.Value.IntersectionPointInWorldSpace : box.Center; sunEye = at + way * 45; sunAhead = -way; sunUp = Vector3D.Normalize(Vector3D.Cross(way, Vector3D.Cross(sun, way)));
            SunNote("station " + grid.DisplayName + ", " + grid.BlocksCount + " blocks, radius " + radius.ToString("F0", CultureInfo.InvariantCulture)); return true;
        }
        var planet = MyEntities.GetEntities().OfType<MyPlanet>().OrderBy(p => Vector3D.DistanceSquared(p.PositionComp.GetPosition(), MySession.Static.LocalCharacter?.PositionComp.GetPosition() ?? Vector3D.Zero)).FirstOrDefault(); if (planet == null) return false;
        var center = planet.PositionComp.GetPosition(); var east = Vector3D.CalculatePerpendicularVector(sun);
        // The sun 12 degrees above the horizon, then 35.
        double height = MathHelper.ToRadians(view == 1 ? 12 : 35); sunUp = Vector3D.Normalize(east * Math.Cos(height) + sun * Math.Sin(height));
        var ground = center + sunUp * planet.AverageRadius; ground = planet.GetClosestSurfacePointGlobal(ref ground);
        sunEye = ground + sunUp * 12; sunAhead = Vector3D.Normalize(Vector3D.Cross(sunUp, sun) + Vector3D.Normalize(sun - sunUp * Vector3D.Dot(sun, sunUp)) * .6 - sunUp * .22);
        SunNote("ground of " + planet.StorageName + ", sun " + (view == 1 ? 12 : 35) + " degrees up"); return true;
    }
    void StepSertSun(double seconds)
    {
        if (sunFlying)
        {
            // 100 m/s, the game's limit, a little above the ground.
            double flown = seconds - sunStart; var way = Vector3D.Normalize(sunAhead - sunUp * Vector3D.Dot(sunAhead, sunUp)); var eye = sunEye + sunUp * 60 + way * (flown * 100);
            Camera(eye, eye + sunAhead * 10); MySpectator.Static.SetTarget(eye + sunAhead * 10, sunUp);
            string status = SunStatus(); bool has = status.StartsWith("rays", StringComparison.Ordinal);
            if (flown > 1) { sunFrames++; if (!has) sunMissing++; if (sunHad && !has) sunDrops++; } sunHad = has; if (has) sunMaps = status;
            if (flown < 12) return;
            SunNote("flight at 100 m/s: " + sunFrames + " updates, " + sunMissing + " without the map, " + sunDrops + " drops; last " + sunMaps);
            File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u")); completed = true; completedAt = clock.Elapsed.TotalSeconds; sunFlying = false; return;
        }
        if (completed) return;
        if (sunView >= 0) SunCamera();
        if (seconds < sunNext || captureNames.Any(n => !File.Exists(Path.Combine(reports, n + ".png")))) return;
        if (sunView < 0 || sunShot == SunShots.Length)
        {
            if (++sunView > 2) { if (!sunReady) { sunReady = true; SertSet("Enabled", true); SertSet("ShadowDebugView", "Lighting"); sertSince = SertDrawn(); sunView--; sunNext = seconds + 2; return; }
                if (SertDrawn() - sertSince < 40) { sunView--; return; }
                sunFlying = true; sunStart = seconds; return; }
            sunShot = 0; sunSet = false; if (!PlaceSun(sunView)) return; SertSet("Enabled", true); SertSet("ShadowDebugView", "Lighting"); SunCamera(); sunNext = seconds + 14; sertSince = SertDrawn(); return;
        }
        string shot = SunShots[sunShot];
        if (!sunSet) { // hybrid: the sun as before the distant map, in the same process, since lamps in a save flash.
            bool native = shot.StartsWith("native", StringComparison.Ordinal); ClientPlugin.Rendering.Scene.VulkanScene.FarSunEnabled = !shot.StartsWith("hybrid", StringComparison.Ordinal);
            if (!native) SertSet("ShadowDebugView", shot.Replace("hybrid:", "").Split('-')[0]); SertSet("Enabled", !native); sunSet = true; sunNext = seconds + 2; sertSince = SertDrawn(); return; }
        // A station's ray scene takes a while to build: count frames SE-RT drew, never seconds.
        if (!shot.StartsWith("native", StringComparison.Ordinal) && SertDrawn() - sertSince < 40) { if (seconds > sunNext + 300) throw new TimeoutException("SE-RT drew no " + shot + " picture"); return; }
        if (sunShot == 0) { var light = ClientPlugin.Rendering.GuestBridge.CaptureFrameInputs()?[1] as float[]; SunNote("  " + SunStatus() + "; ambient diffuse factor " + (light?[7].ToString("F4", CultureInfo.InvariantCulture) ?? "none")); }
        Capture("sun" + sunView + "-" + shot.Replace(':', '-')); sunShot++; sunSet = false; sunNext = seconds + .5;
    }
}
