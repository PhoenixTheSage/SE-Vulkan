using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using ClientPlugin.Rendering;
using Sandbox;
using Sandbox.Engine.Utils;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Utils;
using VRageMath;

namespace CreativeFixtureHarness;

/// <summary>
/// Run-Isolated -SeRtSweep: SE-RT's coverage and picture while the camera strafes at up to 5 m/s and while it turns, several
/// shots each, from the first view. A frame with a screenshot is built and launched in one go, so shots cannot show what the
/// overlapping stages do: sert-frames.txt also compares, for every frame, the ray scene's camera with the one the frame was drawn with,
/// and counts the
/// pixels whose camera ray found the drawn surface. The last two seconds hand SE-RT the next frame's camera on purpose; the count must drop.
/// </summary>
public sealed partial class Plugin
{
    const int SweepShots = 6;
    static readonly bool sertSweep = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_SWEEP") == "1";
    static readonly string[] SweepNames = { "strafe-coverage", "turn-coverage", "strafe-sert", "turn-sert" };
    int sweepStep = -1; double sweepNext, sweepStart; Vector3D sweepEye, sweepForward, sweepUp;

    void BeginSertSweep(double seconds)
    {
        var view = MySpectator.Static.Orientation; sweepEye = MySpectator.Static.Position; sweepForward = view.Forward; sweepUp = view.Up;
        sweepStep = 0; sweepStart = seconds; sweepNext = seconds + 1; WatchSweepFrames();
    }
    /// <summary>One update of the sweep; true once it is over.</summary>
    bool StepSertSweep(double seconds)
    {
        if (sertSurfaces) return StepSertSurfaces(seconds);
        int motion = sweepStep / SweepShots; if (motion >= SweepNames.Length) {
            if (sweepControl < 0 && !StepSweepBody(seconds)) return false;
            if (sweepControl < 0) sweepControl = seconds;
            if (seconds < sweepControl + 2) { SweepCamera(Math.Sin((seconds - sweepStart) * 5), 0); return false; }
            SweepCamera(0, 0);
            // Stop recording, let the frame in flight end, then report once.
            if (!sweepStopped) { sweepStopped = true; sweepNext = seconds + .5; return false; }
            if (seconds < sweepNext) return false; if (!sweepReported) { sweepReported = true; ReportSweepFrames(); } return captureNames.All(n => File.Exists(Path.Combine(reports, n + ".png"))); }
        double phase = seconds - sweepStart;
        if (motion % 2 == 0) SweepCamera(Math.Sin(phase * 5), 0); else SweepCamera(0, Math.Sin(phase * 3) * .6);
        if (seconds < sweepNext || captureNames.Any(n => !File.Exists(Path.Combine(reports, n + ".png")))) return false;
        int shot = sweepStep % SweepShots;
        if (shot == 0 && motion % 2 == 0 && sweepNext > 0 && motion / 2 != sweepMode) { sweepMode = motion / 2; SertSet("ShadowDebugView", sweepMode == 0 ? "RayCoverage" : "Lighting"); sweepNext = seconds + 1; return false; }
        Capture(SweepNames[motion] + shot); sweepStep++; sweepNext = seconds + .23; return false;
    }
    int sweepMode = -1; volatile bool sweepFault; double sweepControl = -1; volatile bool sweepStopped; bool sweepReported;
    int bodyStep; double bodyNext; volatile bool sweepNoBody;
    /// <summary>
    /// The player's own body: from outside, then without it in the ray scene (what differs is its shadow), then the game's first
    /// person, where the head is hidden from the camera. True once done.
    /// </summary>
    bool StepSweepBody(double seconds)
    {
        var body = MySession.Static.LocalCharacter; if (body == null || bodyStep > 13) return true;
        if (bodyStep == 0) PlaceSweepBody(body);
        if (bodyStep is > 0 and < 11)
        {
            body.PositionComp.SetWorldMatrix(ref bodyAt); if (body.Physics != null) body.Physics.LinearVelocity = Vector3.Zero;
            Camera(bodyEye, bodyLook); MySpectator.Static.SetTarget(bodyLook, sweepUp);
        }
        if (seconds < bodyNext || captureNames.Any(n => !File.Exists(Path.Combine(reports, n + ".png")))) return false;
        bodyNext = seconds + 1;
        switch (bodyStep++)
        {
            case 0: SertSet("ShadowDebugView", "RayCoverage"); bodyNext = seconds + 2; break;
            case 1: Capture("body-coverage"); break;
            case 2: SertSet("ShadowDebugView", "DirectLighting"); bodyNext = seconds + 10; break;
            case 3: Capture("body-direct"); break;
            case 4: SertSet("ShadowDebugView", "Lighting"); bodyNext = seconds + 2; break;
            case 5: Capture("body-sert"); break;
            case 6: sweepNoBody = true; SertSet("ShadowDebugView", "DirectLighting"); bodyNext = seconds + 10; break;
            case 7: Capture("body-absent-direct"); break;
            case 8: sweepNoBody = false; sweepBackend = null; SertSet("Enabled", false); bodyNext = seconds + 2; break;
            case 9: Capture("body-native"); break;
            case 10: if (bodyLamp != null) { bodyLamp.Radius = bodyLampRadius; bodyLamp.Intensity = bodyLampIntensity; } sweepBackend = null; SertSet("Enabled", true); body.PositionComp.SetWorldMatrix(ref bodyHome); SertSet("ShadowDebugView", "RayCoverage"); MySession.Static.SetCameraController(VRage.Game.MyCameraControllerEnum.Entity, body); body.IsInFirstPersonView = true; bodyNext = seconds + 10; break;
            case 11: Capture("first-coverage"); break;
            case 12: SertSet("ShadowDebugView", "Lighting"); bodyNext = seconds + 2; break;
            case 13: Capture("first-sert"); break;
        }
        return false;
    }
    Sandbox.Game.Entities.Blocks.MyLightingBlock bodyLamp; float bodyLampRadius, bodyLampIntensity;
    MatrixD bodyHome, bodyAt; Vector3D bodyEye, bodyLook;
    /// <summary>The body before the nearest spotlight with room, seen from beside the lamp: its shadow falls on what is behind it.</summary>
    void PlaceSweepBody(Sandbox.Game.Entities.Character.MyCharacter body)
    {
        bodyHome = body.WorldMatrix; bodyAt = bodyHome; bodyEye = sweepEye + sweepForward * 3.2 + sweepUp * .3; bodyLook = sweepEye - sweepUp * .6; string chosen = "none";
        double Free(Vector3D from, Vector3D way, double far)
        {
            var hit = Sandbox.Game.Entities.MyEntities.GetIntersectionWithLine(ref Line(from, from + way * far), null, body);
            return hit.HasValue ? Vector3D.Distance(from, hit.Value.IntersectionPointInWorldSpace) : far;
        }
        double best = 0; Sandbox.Game.Entities.Blocks.MyLightingBlock used = null;
        foreach (var lamp in sertLamps.Take(60)) for (int i = 0; i < 16; ++i)
        {
            var way = Vector3D.TransformNormal(sweepForward - sweepUp * Vector3D.Dot(sweepForward, sweepUp), MatrixD.CreateFromAxisAngle(sweepUp, i * Math.PI / 8)); way.Normalize();
            var at = lamp.PositionComp.GetPosition() + way * .5; double free = Free(at, way, 9); if (free < 2.8 || free > 7) continue;
            var side = Vector3D.Cross(way, sweepUp); var stand = at + way * 1.5; var eye = at + side * 1.3 + sweepUp * .3; var look = at + way * free;
            // Room for the shoulders, the camera, and its view of the wall behind the body.
            double room = Math.Min(Math.Min(Free(stand, side, .8), Free(stand, -side, .8)), Math.Min(Free(at, side, 1.5) - .7, Free(eye, Vector3D.Normalize(look - eye), 9) - free + .8));
            if (room <= best) continue;
            best = room; used = lamp; bodyAt = MatrixD.CreateWorld(stand - sweepUp * 1.1, -way, sweepUp); bodyEye = eye; bodyLook = look;
            chosen = lamp.BlockDefinition.Id.SubtypeName + " room " + free.ToString("0.0") + " m, clearance " + room.ToString("0.00") + " m";
        }
        // The private copy of the save: bright enough, and far enough, to throw a clear shadow.
        if (used != null) { bodyLamp = used; bodyLampRadius = used.Radius; bodyLampIntensity = used.Intensity; used.Radius = 10; used.Intensity = 10; }
        File.WriteAllText(Path.Combine(reports, "sert-body.txt"), chosen);
    }
    void SweepCamera(double aside, double turn)
    {
        var eye = sweepEye + Vector3D.Cross(sweepForward, sweepUp) * aside; var forward = Vector3D.TransformNormal(sweepForward, MatrixD.CreateFromAxisAngle(sweepUp, turn));
        Camera(eye, eye + forward * 10); MySpectator.Static.SetTarget(eye + forward * 10, sweepUp);
    }

    // Written by the launch stage, read once the sweep is over.
    readonly float[] sweepOffsets = new float[100000]; int sweepFrames, sweepUnlit, sweepEmpty; long sweepComposed = -1; Vector3D sweepLast; float sweepFastest;
    static Plugin sweepOwner;
    // Postfix of MyVulkanRender.Handoff: the next frame's state has replaced this one's while the launch thread may still draw it (the
    // overlap under test), and no build runs yet. Waits for that launch, then reads what it drew.
    static void SweepHandedOff(MyVulkanRender __instance)
    {
        var owner = sweepOwner; if (owner == null || owner.sweepStopped) return;
        try
        {
            HarmonyLib.AccessTools.Method(typeof(MyVulkanRender), "JoinLaunch").Invoke(__instance, null);
            if (owner.sweepFrames == owner.sweepRead) return; owner.sweepRead = owner.sweepFrames;
            ((ClientPlugin.Rendering.Interop.NativeBackend)HarmonyLib.AccessTools.Field(typeof(MyVulkanRender), "backend").GetValue(__instance)).EndUploads();
            owner.ReadSweepPixels(owner.sweepFault);
        }
        catch (Exception e) { owner.sweepError ??= e.GetBaseException().Message; }
    }
    int sweepRead;
    string sweepError;
    void WatchSweepFrames()
    {
        sweepOwner = this; new HarmonyLib.Harmony("se-vulkan.sert-sweep").Patch(HarmonyLib.AccessTools.Method(typeof(MyVulkanRender), "Handoff"), postfix: new HarmonyLib.HarmonyMethod(typeof(Plugin), nameof(SweepHandedOff)));
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var bridge = typeof(GuestBridge); var sceneField = bridge.GetField("scene", hidden);
        var capture = sceneField.GetValue(null).GetType().GetMethod("CaptureRayScene", hidden);
        bridge.GetField("RayCaptureOverride", hidden).SetValue(null, (Func<object[]>)(() =>
        {
            if (sweepStopped) return (object[])capture.Invoke(sceneField.GetValue(null), null);
            sweepFault = sweepControl >= 0;
            long composed = SertDrawn(); if (composed == sweepComposed) sweepUnlit++; sweepComposed = composed;
            var frame = (object[])capture.Invoke(sceneField.GetValue(null), null); var drawn = (double[])GuestBridge.CaptureFrameInputs()[0]; var camera = new Vector3D(drawn[0], drawn[1], drawn[2]);
            if (frame == null) { sweepEmpty++; return null; }
            if (!sweepFault && !sweepNoBody) CountMeshSwaps(frame);
            var center = (double[])frame[5]; if (sweepFrames < sweepOffsets.Length) sweepOffsets[sweepFrames++] = (float)Vector3D.Distance(camera, new Vector3D(center[0], center[1], center[2]));
            if (sweepLast.LengthSquared() > 0) sweepFastest = Math.Max(sweepFastest, (float)Vector3D.Distance(sweepLast, camera)); var step = camera - sweepLast; bool moved = sweepLast.LengthSquared() > 0; sweepLast = camera;
            if (sweepNoBody && MySession.Static.LocalCharacter?.Render is { } drawnBody)
                foreach (var row in (object[][])frame[1]) if ((uint)row[0] == drawnBody.GetRenderObjectID()) { row[1] = -1; row[3] = Array.Empty<object>(); }
            if (sweepFault && moved)
                foreach (var row in (object[][])frame[1]) { var m = (float[])row[2]; var box = (float[])row[4]; for (int a = 0; a < 3; a++) { float d = (float)step.GetDim(a); m[12 + a] -= d; box[a] -= d; box[a + 3] -= d; } }
            return frame;
        }));
    }
    // Per actor, the triangle counts of its last two ray meshes. The sweep barely moves, so a mesh that keeps changing
    // follows the view instead of the distance (and makes SE-RT rebuild its scene).
    readonly System.Collections.Generic.Dictionary<uint, (int Now, int Before)> sweepMeshes = new(); int sweepSwaps, sweepSettled, sweepReturns; readonly System.Collections.Generic.HashSet<uint> sweepSwapped = new();
    void CountMeshSwaps(object[] frame)
    {
        var meshes = (object[][])frame[0];
        foreach (var row in (object[][])frame[1])
        {
            int index = (int)row[1]; if (index < 0 || (bool)meshes[index][4]) continue; // voxel cells share one actor
            uint id = (uint)row[0]; int triangles = ((int[])meshes[index][2]).Length / 3;
            if (!sweepMeshes.TryGetValue(id, out var seen)) { sweepMeshes[id] = (triangles, -1); continue; }
            if (seen.Now == triangles) continue;
            if (sweepStep / SweepShots < SweepNames.Length && sweepLast.LengthSquared() > 0 && sweepFrames > 60) sweepSettled++; sweepSwaps++; sweepSwapped.Add(id); if (triangles == seen.Before) sweepReturns++;
            sweepMeshes[id] = (triangles, seen.Now);
        }
    }
    readonly System.Collections.Generic.List<float> sweepMatched = new(), sweepFaulted = new(); object sweepBackend; byte[] sweepIdentity, sweepPosition;
    int sweepBusy;
    // SE-RT's own images of the frame it drew last. Only while no other thread uses the renderer: a read from elsewhere holds the native
    // lock the frame in flight needs to finish, and both hang.
    void ReadSweepPixels(bool faulted)
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var plugin = sertAssembly.GetType("ClientPlugin.Plugin", true).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        sweepBackend ??= plugin.GetType().GetFields(hidden).Select(f => f.GetValue(f.IsStatic ? null : plugin)).FirstOrDefault(v => v != null && v.GetType().Name == "SoftwareVulkan"); if (sweepBackend == null) return;
        object Get(string name) => sweepBackend.GetType().GetField(name, hidden).GetValue(sweepBackend);
        ulong Id(object image) => (ulong)(image.GetType().GetField("Id", hidden)?.GetValue(image) ?? image.GetType().GetProperty("Id", hidden).GetValue(image));
        if (!(bool)Get("history")) return;
        int pixels = (int)Get("width") * (int)Get("height"); sweepIdentity ??= new byte[pixels * 8]; sweepPosition ??= new byte[pixels * 16]; if (sweepIdentity.Length != pixels * 8) return;
        var read = (Action<ulong, int, long, byte[]>)GuestBridge.TenantSession()["Readback"]; var watch = System.Diagnostics.Stopwatch.StartNew();
        for (bool done = false; !done;)
            try { read(Id(Get("previousIdentity")), 0, 0, sweepIdentity); read(Id(Get("previousPosition")), 0, 0, sweepPosition); done = true; }
            catch (Exception e) when (e.Message.Contains("outside frame recording")) { if (watch.Elapsed.TotalMilliseconds > 6) { sweepBusy++; return; } System.Threading.Thread.Yield(); }
        if (surfaceWanted) { try { ProbeSertSurfaces(Get, Id, read, sweepIdentity, sweepPosition); } finally { surfaceWanted = false; } }
        int drawn = 0, found = 0; for (int i = 0; i < sweepIdentity.Length / 8; i++) if (BitConverter.ToSingle(sweepPosition, i * 16 + 12) > 0) { drawn++; if (BitConverter.ToUInt32(sweepIdentity, i * 8) != 0) found++; }
        if (drawn != 0) (faulted ? sweepFaulted : sweepMatched).Add(100f * found / drawn);
    }
    static string Spread(System.Collections.Generic.List<float> values)
    {
        if (values.Count == 0) return "none"; var sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length + " frames, lowest " + sorted[0].ToString("F0") + "%, median " + sorted[sorted.Length / 2].ToString("F0") + "%, under 50%: " + sorted.Count(v => v < 50);
    }
    void ReportSweepFrames()
    {
        var offsets = sweepOffsets.Take(sweepFrames).ToArray(); if (offsets.Length == 0) return;
        File.WriteAllText(Path.Combine(reports, "sert-frames.txt"), "frames " + offsets.Length + "; without SE-RT light " + sweepUnlit + "; without a ray scene " + sweepEmpty +
            "\nray scene camera off by more than 1 mm: " + offsets.Count(o => o > .001f) + "; more than 5 cm (light lost): " + offsets.Count(o => o > .05f) + "; worst " + offsets.Max().ToString("F3") + " m\ncamera step per frame, largest " + sweepFastest.ToString("F3") + " m\npixels that found their surface: " + Spread(sweepMatched) + "\nwith the wrong camera on purpose: " + Spread(sweepFaulted) + "\nray meshes swapped: " + sweepSwaps + " times (" + sweepSettled + " while strafing or turning in place) on " + sweepSwapped.Count + " of " + sweepMeshes.Count + " actors, " + sweepReturns + " of them back to the mesh before" + "\nframes without a gap to read in: " + sweepBusy + "; error: " + (sweepError ?? "none") + "\n");
    }
}
