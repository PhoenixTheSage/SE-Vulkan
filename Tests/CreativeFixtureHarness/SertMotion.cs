using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Sandbox.Game.Entities.Blocks;
using VRageMath;
using VRageRender;

namespace CreativeFixtureHarness;

/// <summary>
/// SE-RT motion lane (Run-Isolated -SeRt -SeRtMotion): how quickly the bounce follows a lamp dimming, a lamp
/// brightening and a moving camera. Each change is captured at set delays and once settled, in one process with
/// eye adaptation off, so Measure-SertMotion.py can express every capture as a fraction of its own change.
/// </summary>
public sealed partial class Plugin
{
    static readonly double[] SertDelays = { .07, .25, .5, 1, 1.5, 2, 3, 4.5 };
    bool sertMotion;
    IEnumerator<double> sertMotionSteps;

    void SertLamps(float intensity)
    {
        foreach (var lamp in sertRoom.GetFatBlocks().OfType<MyLightingBlock>()) lamp.Intensity = intensity;
    }

    void SertCapture(string name, double delay)
    {
        string composed = SertReport().Split('\n').FirstOrDefault(line => line.StartsWith("Callbacks", StringComparison.Ordinal)) ?? "";
        File.AppendAllText(Path.Combine(reports, "sert-motion.csv"), name + "," + delay.ToString("0.000", CultureInfo.InvariantCulture) + "," + composed.Trim() + "\n");
        Capture(name);
    }

    /// <summary>Captures at each delay after the change just made, then once settled. Yields the wait before the next step.</summary>
    IEnumerable<double> SertFollow(string name)
    {
        var since = Stopwatch.StartNew();
        for (int i = 0; i < SertDelays.Length; ++i)
        {
            // A screenshot requested while another is still being written is dropped, so wait for the last one.
            while (since.Elapsed.TotalSeconds < SertDelays[i] || !File.Exists(Path.Combine(reports, captureNames.Last() + ".png"))) yield return 0;
            SertCapture("motion-" + name + "-" + i, since.Elapsed.TotalSeconds);
        }
        yield return 4;
        SertCapture("motion-" + name + "-settled", since.Elapsed.TotalSeconds);
        yield return 1;
    }

    IEnumerable<double> SertMotion()
    {
        BuildSertRoom();
        MyPostprocessSettingsWrapper.Settings.EnableEyeAdaptation = false;
        MyPostprocessSettingsWrapper.MarkDirty();
        yield return 15;
        SertSet("Enabled", true); SertSet("ShadowDebugView", "IndirectLighting");
        yield return 20;
        SertCapture("motion-dim-before", 0); yield return 1;
        SertLamps(.5f); foreach (double wait in SertFollow("dim")) yield return wait;
        SertCapture("motion-raise-before", 0); yield return 1;
        SertLamps(5); foreach (double wait in SertFollow("raise")) yield return wait;

        // Strafe .75 m in one second past the pillar, then stop: the first capture shows what the move left behind.
        var target = SertOrigin + new Vector3D(-.2, .6, -.2) * 2.5;
        var from = SertOrigin + new Vector3D(1.6, 1.8, 1.6) * 2.5;
        var side = Vector3D.Normalize(new Vector3D(1, 0, -1)) * .75;
        foreach (string view in new[] { "IndirectLighting", "Lighting" })
        {
            string name = view == "Lighting" ? "strafe-final" : "strafe";
            SertSet("ShadowDebugView", view); Camera(from, target); yield return 6;
            var moving = Stopwatch.StartNew(); bool middle = false;
            while (moving.Elapsed.TotalSeconds < 1)
            {
                Camera(from + side * moving.Elapsed.TotalSeconds, target + side * moving.Elapsed.TotalSeconds);
                if (!middle && moving.Elapsed.TotalSeconds > .6) { middle = true; SertCapture("motion-" + name + "-moving", moving.Elapsed.TotalSeconds); }
                yield return 0;
            }
            Camera(from + side, target + side);
            foreach (double wait in SertFollow(name)) yield return wait;
        }
    }

    void ExerciseSertMotion(double seconds)
    {
        if (seconds < sertNext || completed) return;
        sertMotionSteps ??= SertMotion().GetEnumerator();
        if (sertMotionSteps.MoveNext()) { sertNext = seconds + sertMotionSteps.Current; return; }
        if (captureNames.Any(name => !File.Exists(Path.Combine(reports, name + ".png")))) { sertNext = seconds + 1; return; }
        completed = true; completedAt = clock.Elapsed.TotalSeconds;
        File.WriteAllText(Path.Combine(reports, "fixture-completed.txt"), DateTime.UtcNow.ToString("u"));
        Report("SE-RT motion captures written; run Measure-SertMotion.py on this folder.");
    }
}
