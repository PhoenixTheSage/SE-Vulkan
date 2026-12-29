using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage;
using VRageMath;

namespace CreativeFixtureHarness;

/// <summary>
/// Run-Isolated -SeRtWorld -SeRtMoving "Reference,RayReconstruction,...": how clean the picture stays while the camera moves.
/// Every denoiser is photographed at the same pose at rest, then while the camera strafes, walks and turns to and fro through that pose, so
/// Measure-SertMoving.py can hold the moving pictures against the resting reference. "Name:0.25:HistoryLength" also sets the sampling scale and the debug view.
/// </summary>
public sealed partial class Plugin
{
    static readonly string[] sertMoving = (Environment.GetEnvironmentVariable("SE_VULKAN_SERT_MOVING") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
    // A person's pace, and a calm look around.
    static readonly (string Name, double Speed, double Reach)[] MovingWays = { ("still", 0, 0), ("strafe", 3, .45), ("walk", 3, .45), ("turn", 45, 9) };
    int movingView = -1, movingName, movingWay; double movingAt, movingNext; bool movingSet, movingShot; Vector3D movingEye, movingAhead, movingUp; long movingSince, movingFrames; double movingFramesAt;

    // Out and back at an even speed, crossing 0 at whole periods.
    static double Swing(double seconds, double speed, double reach) { if (speed == 0) return 0; double t = seconds * speed / reach / 4; t -= Math.Floor(t); return reach * (t < .25 ? t * 4 : t < .75 ? 2 - t * 4 : t * 4 - 4); }
    // SE_VULKAN_SERT_MOVING_VIEWS=0,3 photographs only those.
    static readonly string MovingViews = Environment.GetEnvironmentVariable("SE_VULKAN_SERT_MOVING_VIEWS") is { Length: > 0 } views ? views : "0,1,2,3";
    bool NextMovingView()
    {
        for (++movingView; movingView < 4; ++movingView) if (MovingViews.Contains(movingView.ToString(CultureInfo.InvariantCulture)) && PlaceMoving()) return true;
        return false;
    }
    bool PlaceMoving()
    {
        // The saved view, then across the light of the two nearest lamps far enough apart, then planet ground.
        if (movingView == 3) { if (!PlaceSun(2)) return false; movingEye = sunEye - sunUp * 9; movingAhead = sunAhead; movingUp = sunUp; return true; }
        if (movingView > 0 && !SertLampView((movingView - 1) * 3)) return false;
        movingEye = MySpectator.Static.Position; movingAhead = MySpectator.Static.Orientation.Forward; movingUp = MySpectator.Static.Orientation.Up; return true;
    }
    void MoveCamera(double time)
    {
        var way = MovingWays[movingWay]; double at = Swing(time, way.Speed, way.Reach); var eye = movingEye; var ahead = movingAhead;
        if (way.Name == "strafe") eye += Vector3D.Normalize(Vector3D.Cross(movingAhead, movingUp)) * at; else if (way.Name == "walk") eye += movingAhead * at;
        else if (way.Name == "turn") ahead = Vector3D.TransformNormal(ahead, MatrixD.CreateFromAxisAngle(movingUp, MathHelper.ToRadians(at)));
        Camera(eye, eye + ahead * 10); MySpectator.Static.SetTarget(eye + ahead * 10, movingUp);
    }
    // SE_VULKAN_SCREENSHOT_SIZES=1 ends the run with the game's other screenshot sizes: a save thumbnail, a doubled picture, and a plain one after each.
    static readonly (string Name, float Scale, bool World)[] ScreenshotSizes = Environment.GetEnvironmentVariable("SE_VULKAN_SCREENSHOT_SIZES") == "1"
        ? new[] { ("size-full", 1f, false), ("size-thumbnail", .5f, true), ("size-save.jpg", .5f, true), ("size-between", 1f, false), ("size-double", 2f, false), ("size-after", 1f, false), ("size-largest", 4f, false), ("size-end", 1f, false) } : new (string, float, bool)[0];
    int sizeShot = -1; double sizeNext;
    void StepScreenshotSizes(double seconds)
    {
        MoveCamera(0); if (seconds < sizeNext) return;
        // A renderer without a size reports it as failed; the pictures that exist say which.
        if (++sizeShot >= ScreenshotSizes.Length) { File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u")); completed = true; completedAt = clock.Elapsed.TotalSeconds; return; }
        var shot = ScreenshotSizes[sizeShot]; sizeNext = seconds + (shot.Scale > 1 ? 9 : 3);
        VRageRender.MyRenderProxy.TakeScreenshot(new Vector2(shot.Scale), Path.Combine(reports, Path.HasExtension(shot.Name) ? shot.Name : shot.Name + ".png"), debug: false, ignoreSprites: shot.World, showNotification: false);
    }
    void StepSertMoving(double seconds)
    {
        if (completed) return; LiftFrameCap();
        if (sizeNext > 0) { StepScreenshotSizes(seconds); return; }
        bool Written() => captureNames.All(n => File.Exists(Path.Combine(reports, n + ".png")));
        if (movingView < 0)
        {
            if (!NextMovingView()) throw new InvalidOperationException("No first view.");
            sertConfig.GetType().GetField("target", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(sertConfig, 1000f);
            SertSet("ShadowDebugView", "Lighting"); SertSet("Enabled", true); movingNext = seconds + 20;
        }
        string[] name = sertMoving[movingName].Split(':'); var way = MovingWays[movingWay]; bool reference = SertReference(name[0]);
        if (!movingSet)
        {
            SertDenoiser(name[0]); SertSet("SamplingScale", name.Length > 1 ? float.Parse(name[1], CultureInfo.InvariantCulture) : .5f); SertSet("ShadowDebugView", name.Length > 2 ? name[2] : "Lighting");
            movingSet = true; movingShot = false; movingAt = seconds; movingSince = SertDrawn(); movingFrames = movingSince; movingFramesAt = seconds;
            // At least two and a half seconds under way, ending where the swing crosses the pose.
            double period = way.Speed == 0 ? 1 : way.Reach / way.Speed * 4; double settle = reference ? 14 : way.Speed == 0 ? 5 : 2.5;
            movingAt = Math.Max(seconds, movingNext) + Math.Ceiling(settle / period) * period;
        }
        double time = seconds - movingAt;
        if (!movingShot)
        {
            if (time >= 0 && (SertDrawn() - movingSince < (reference ? 700 : 60) || seconds < movingNext)) { if (seconds > movingNext + 900) throw new TimeoutException("SE-RT drew nothing: " + SertReport()); movingAt = seconds + 1; if (way.Speed != 0) movingAt = seconds + way.Reach / way.Speed * 4; time = seconds - movingAt; }
            MoveCamera(time < 0 ? time : 0); if (time < 0) return;
            string shot = "view" + movingView + "-" + sertMoving[movingName].Replace(':', '_') + "-" + way.Name; Capture(shot); movingShot = true; movingAt = seconds;
            File.AppendAllText(Path.Combine(reports, "sert-moving.txt"), shot + ": " + ((SertDrawn() - movingFrames) / Math.Max(.01, seconds - movingFramesAt)).ToString("F0", CultureInfo.InvariantCulture) + " fps; " + SertReport().Replace("\r", "").Replace("\n", " | ") + "\n"); return;
        }
        // The picture is taken of a frame soon after the request.
        MoveCamera(time); if (time < .4 || !Written()) return;
        movingSet = false; movingNext = seconds;
        if (++movingWay < MovingWays.Length && !reference) return; movingWay = 0;
        if (++movingName < sertMoving.Length) return; movingName = 0;
        if (NextMovingView()) { movingNext = seconds + 12; return; }
        if (ScreenshotSizes.Length > 0) { movingWay = 0; sizeNext = seconds + 2; return; }
        File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u")); completed = true; completedAt = clock.Elapsed.TotalSeconds;
    }
}
