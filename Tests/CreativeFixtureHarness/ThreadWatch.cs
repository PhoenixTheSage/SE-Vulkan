#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace CreativeFixtureHarness;

/// <summary>
/// Stacks of the game's main and render threads from inside the process, for runs on .NET Framework where dotnet-stack
/// cannot attach. Writes thread-hang.txt when the main thread stops beating, and a profile of the render thread on request.
/// </summary>
sealed class ThreadWatch
{
    readonly Thread main, render, build, launch; readonly string folder; Dictionary<string, int> stacks = new Dictionary<string, int>(), leaves = new Dictionary<string, int>();
    readonly object renderer; readonly System.Reflection.FieldInfo launched;
    long beat = Stopwatch.GetTimestamp(); volatile bool stop, sampling; int samples; bool reported;
    public ThreadWatch(Thread main, Thread render, string folder)
    {
        renderer = Renderer(); launched = renderer?.GetType().GetField("launchedStages", any);
        // SE-Vulkan records a frame on its own build thread; the render thread waits for it.
        build = Find("buildThread") ?? render; launch = Find("launchThread") ?? build; this.main = main; this.render = render; this.folder = folder;
        new Thread(Run) { IsBackground = true, Name = "Fixture thread watch", Priority = ThreadPriority.AboveNormal }.Start();
    }
    const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
    static object Renderer() => typeof(VRageRender.MyRenderProxy).GetFields(any).Where(f => f.IsStatic).Select(f => f.GetValue(null)).FirstOrDefault(v => v?.GetType().Name == "MyVulkanRender");
    /// <summary>Frames the renderer has launched, or -1 without two build stages.</summary>
    public long Frames => launched == null ? -1 : Convert.ToInt64(launched.GetValue(renderer));
    static Thread Find(string field)
    {
        object renderer = Renderer();
        object build = renderer?.GetType().GetField(field, any)?.GetValue(renderer);
        return build?.GetType().GetField("thread", any)?.GetValue(build) as Thread;
    }
    public void Beat() => Interlocked.Exchange(ref beat, Stopwatch.GetTimestamp());
    public void Stop() => stop = true;
    /// <summary>Profiles the launch thread under this name; null stops.</summary>
    public void Sample(string name)
    {
        if (name == profile) return;
        lock (this) { profile = name; if (name != null) { stacks = new Dictionary<string, int>(); leaves = new Dictionary<string, int>(); samples = 0; } sampling = name != null; }
    }
    string profile;

#pragma warning disable CS0618
    static StackTrace Capture(Thread thread)
    {
        // Only walk while suspended: formatting may need a lock the suspended thread holds.
        thread.Suspend();
        try { return new StackTrace(thread, false); } finally { thread.Resume(); }
    }
#pragma warning restore CS0618
    static string Name(StackFrame f) { var m = f.GetMethod(); return m == null ? "?" : (m.DeclaringType?.FullName ?? "") + "." + m.Name; }

    void Run()
    {
        while (!stop)
        {
            Thread.Sleep(sampling ? 15 : 500);
            try
            {
                lock (this) if (sampling)
                {
                    var frames = Capture(launch).GetFrames() ?? Array.Empty<StackFrame>(); samples++;
                    var names = frames.Select(Name).ToArray(); if (names.Length == 0) continue;
                    leaves.TryGetValue(names[0], out int n); leaves[names[0]] = n + 1;
                    foreach (string name in names.Distinct()) { stacks.TryGetValue(name, out int k); stacks[name] = k + 1; }
                    if (samples % 100 == 0) Write();
                }
                if (!reported && Stopwatch.GetTimestamp() - Interlocked.Read(ref beat) > 25 * Stopwatch.Frequency)
                {
                    reported = true; var text = new StringBuilder();
                    for (int i = 0; i < 2; ++i)
                    {
                        text.AppendLine("== main (" + main.ThreadState + ")").AppendLine(Capture(main).ToString());
                        text.AppendLine("== render (" + render.ThreadState + ")").AppendLine(Capture(render).ToString()).AppendLine("== build").AppendLine(Capture(build).ToString()); Thread.Sleep(500);
                    }
                    File.WriteAllText(Path.Combine(folder, "thread-hang.txt"), text.ToString());
                }
            }
            catch (Exception e) { File.AppendAllText(Path.Combine(folder, "thread-watch-errors.txt"), e.Message + "\n"); }
        }
    }
    void Write()
    {
        var text = new StringBuilder(launch.Name + ", " + samples + " samples\n\nInclusive\n");
        foreach (var s in stacks.OrderByDescending(x => x.Value).Take(110)) text.AppendLine((100d * s.Value / samples).ToString("F1").PadLeft(6) + "% " + s.Key);
        text.Append("\nExclusive\n"); foreach (var s in leaves.OrderByDescending(x => x.Value).Take(40)) text.AppendLine((100d * s.Value / samples).ToString("F1").PadLeft(6) + "% " + s.Key);
        File.WriteAllText(Path.Combine(folder, "profile-" + profile + ".txt"), text.ToString());
    }
}
#endif
