using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using ClientPlugin.Rendering.Interop;
using VRageMath;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0) throw new ArgumentException("Pass the installed Space Engineers Bin64 path.");
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            string path = Path.Combine(args[0], name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        return Run();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run()
    {
        int checks = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
        Check(Marshal.SizeOf<NativeProbe>() == 1312, "managed probe packing");
        Check(Marshal.SizeOf<NativeSprite>() == 88, "managed sprite packing");
        Check(Marshal.SizeOf<NativeLight>() == 64, "managed light packing");
        Check(Marshal.SizeOf<NativeStats>() == 872, "managed stats packing");
        foreach (var pair in new[] { ("NativeCreateInfo", 96), ("NativeFrame", 144), ("NativeMeshDraw", 152) })
            Check(Marshal.SizeOf(typeof(NativeBackend).Assembly.GetType("ClientPlugin.Rendering.Interop." + pair.Item1)) == pair.Item2, pair.Item1 + " packing");
        NativeProbe probe = NativeBackend.Probe();
        Check(probe.LoaderApi >= 0x00404000 && probe.CompatibleDeviceCount > 0, "Vulkan 1.4 preflight across managed C ABI");
        using var backend = new NativeBackend(null);
        backend.Create(64, 64, 0, true, Path.Combine(Path.GetTempPath(), "SE-Vulkan-InteropTests"));
        backend.UploadTexture(1, 1, 1, 0, new byte[] { 255, 0, 0, 255 }, false);
        backend.UploadMesh(1, new float[] { -.6f,-.6f,.5f,0,0,1,0,0, .6f,-.6f,.5f,0,0,1,1,0, 0,.6f,.5f,0,0,1,.5f,1 }, new uint[] { 0,1,2 });
        var sprite = new NativeSprite { Texture = 1, Destination = new float[] { 4,4,16,16 }, Uv = new float[] { 0,0,1,1 }, Color = new float[] { 1,1,1,1 }, Origin = new float[2], Clip = new int[] { 0,0,-1,0 } };
        backend.RenderTexture(2, 32, 32, Color.Green, new[] { sprite });
        backend.SetLights(Array.Empty<NativeLight>()); backend.SetShadowCascades(Array.Empty<float>(), Array.Empty<float>());
        backend.BeginPacketCollection();
        backend.DrawMesh(1, MatrixD.Identity, Color.Blue, 0, 2);
        Check(backend.BeginFrame(MatrixD.Identity, Vector3.Zero, Vector3.Zero, Vector3.One, Color.Black), "headless managed frame begins");
        backend.DrawSprites(new[] { sprite }); backend.RequestReadback(); backend.EndFrame();
        byte[] pixels = backend.Readback(64, 64);
        Check(pixels[(10 * 64 + 10) * 4] > 240 && pixels[(10 * 64 + 10) * 4 + 2] < 10, "marshaled sprite writes red GPU pixels");
        Check(pixels[(32 * 64 + 32) * 4 + 2] > 240 && pixels[(32 * 64 + 32) * 4] < 10, "marshaled indexed mesh writes blue GPU pixels");
        NativeStats stats = backend.GetStats();
        Check(stats.SubmittedFrames > 0 && stats.MeshDraws > 0 && stats.SpriteDraws > 0, "managed diagnostic counters reflect native draws");
        if (stats.ValidationErrors != 0) Console.Error.WriteLine("Native validation: " + stats.Detail);
        Check(stats.ValidationErrors == 0, "native reports no validation errors (availability " + probe.ValidationAvailable + ")");
        var aspectSprite = sprite; aspectSprite.Destination = new float[] { 4,2,8,4 }; aspectSprite.Clip = new int[] { 6,3,4,2 };
        backend.RenderTexture(2,32,32,Color.Green,new[] { aspectSprite }, new Vector2(.5f,.25f));
        var lcd = sprite; lcd.Texture = 2; lcd.Destination = new float[] { 0,0,32,32 };
        backend.BeginFrame(MatrixD.Identity,Vector3.Zero,Vector3.Zero,Vector3.One,Color.Black);
        backend.DrawSprites(new[] { lcd }); backend.EndFrame(); pixels = backend.Readback(64,64);
        Check(pixels[(16*64+16)*4] > 240 && pixels[(16*64+10)*4+1] > 100 && pixels[(22*64+16)*4+1] > 100, "managed LCD aspect marshals logical viewport and scaled clipping");
        backend.RemoveResource(0, 1); backend.RemoveResource(0, 2); backend.RemoveResource(1, 1);
        backend.Resize(0, 0, 0);
        Check(!backend.BeginFrame(MatrixD.Identity, Vector3.Zero, Vector3.Zero, Vector3.One, Color.Black), "minimized presentation suspends");
        backend.Resize(32, 32, 0);
        Check(backend.BeginFrame(MatrixD.Identity, Vector3.Zero, Vector3.Zero, Vector3.One, Color.Black), "presentation restores"); backend.EndFrame();
        // Frame split, milestone 5: an upload from another thread while this thread's frame is open. With
        // SE_VULKAN_FRAME_GATE=1 it waits for the frame to close; without, it meets the open frame and fails, and
        // the failure text is that thread's own (per-thread last error).
        bool gate = Environment.GetEnvironmentVariable("SE_VULKAN_FRAME_GATE") == "1";
        Check(backend.BeginFrame(MatrixD.Identity, Vector3.Zero, Vector3.Zero, Vector3.One, Color.Black), "frame opens for the off-owner call");
        Exception offOwner = null;
        var other = new Thread(() => { try { backend.UploadTexture(3, 1, 1, 0, new byte[] { 0, 255, 0, 255 }, false); } catch (Exception e) { offOwner = e; } });
        other.Start();
        bool returned = other.Join(300);
        if (gate)
        {
            Check(!returned, "frame gate holds an off-owner call while the frame is open");
            backend.EndFrame(); other.Join();
            Check(offOwner == null, "gated off-owner upload completes after the frame closes");
            backend.RemoveResource(0, 3);
        }
        else
        {
            Check(returned && offOwner != null && offOwner.Message.Contains("precede begin_frame"), "ungated off-owner upload fails with its own thread's error");
            backend.EndFrame();
        }
        DamagedTextures(backend, Check);
        if (gate) AbandonedFrame(backend, Check);
        Console.WriteLine(checks + " managed/native checks passed on " + probe.DeviceName);
        return 0;
    }
    // A texture that another program is rewriting: cut short, locked or not readable. It loads as missing; nothing throws.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void DamagedTextures(NativeBackend backend, Action<bool, string> check)
    {
        string folder = Path.Combine(Path.GetTempPath(), "SE-Vulkan-InteropTests", "Dds-" + Environment.ProcessId); Directory.CreateDirectory(folder);
        VRage.FileSystem.MyFileSystem.Init(folder, folder);
        var header = new byte[128];
        foreach (var (at, value) in new[] { (0, 0x20534444u), (4, 124u), (8, 0x1007u), (12, 64u), (16, 64u), (28, 1u), (76, 32u), (80, 0x41u), (88, 32u), (92, 0xFFu), (96, 0xFF00u), (100, 0xFF0000u), (104, 0xFF000000u), (108, 0x1000u) })
            BitConverter.GetBytes(value).CopyTo(header, at);
        var whole = header.Concat(new byte[64 * 64 * 4]).ToArray();
        int failures = 0; int name = 0;
        // Each reader keeps its own result per path, so every case gets a new file.
        string File_(byte[] bytes) { string path = Path.Combine(folder, "t" + name++ + ".dds"); File.WriteAllBytes(path, bytes); return path; }
        using var cache = new ClientPlugin.Rendering.Content.VulkanTextureCache(backend);
        cache.LoadFailed += (_, _) => failures++;
        check(cache.GetTexture(File_(whole), true) != 0 && failures == 0, "whole DDS loads");
        foreach (var (label, bytes) in new[] { ("empty", Array.Empty<byte>()), ("cut header", whole.Take(60).ToArray()), ("cut pixels", whole.Take(5000).ToArray()) })
        {
            failures = 0;
            check(cache.GetTexture(File_(bytes), true) == 0 && cache.GetCloudAlpha(File_(bytes)) == 0 && cache.GetWorldCube(File_(bytes)) == 0
                && cache.GetCubeTextures(File_(bytes)) == null && !cache.GetSize(File_(bytes.Take(12).ToArray()), out _, out _) && failures == 4, label + " DDS loads as missing");
        }
        failures = 0;
        var locks = new List<FileStream>();
        string Locked() { string path = File_(whole); locks.Add(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)); return path; }
        check(cache.GetTexture(Locked(), true) == 0 && cache.GetCloudAlpha(Locked()) == 0 && cache.GetWorldCube(Locked()) == 0 && cache.GetCubeTextures(Locked()) == null
            && !cache.GetSize(Locked(), out _, out _) && failures == 4, "locked DDS loads as missing");
        foreach (var held in locks) held.Dispose();
        // Deleted while another program still has it open.
        failures = 0; string pending = File_(whole);
        using (new FileStream(pending, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            File.Delete(pending);
            check(cache.GetCloudAlpha(pending) == 0 && failures == 1, "DDS being deleted loads as missing");
        }
        string denied = Path.Combine(folder, "folder.dds"); Directory.CreateDirectory(denied);
        failures = 0; check(cache.GetCloudAlpha(denied) == 0 && failures == 1, "DDS without access loads as missing");
        Directory.Delete(folder, true);
    }
    // The launch thread fails with its frame open while another thread waits for that frame. Last: no frame opens after it.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void AbandonedFrame(NativeBackend backend, Action<bool, string> check)
    {
        using var opened = new ManualResetEventSlim(); using var fail = new ManualResetEventSlim();
        bool abandoned = false; Exception waiterError = null;
        var launch = new Thread(() =>
        {
            backend.BeginFrame(MatrixD.Identity, Vector3.Zero, Vector3.Zero, Vector3.One, Color.Black);
            opened.Set(); fail.Wait(); abandoned = backend.AbandonFrame();
        }) { IsBackground = true };
        launch.Start(); opened.Wait();
        var waiter = new Thread(() => { try { backend.UploadTexture(4, 1, 1, 0, new byte[] { 0, 255, 0, 255 }, false); } catch (Exception e) { waiterError = e; } }) { IsBackground = true };
        waiter.Start();
        check(!waiter.Join(300), "a thread waits for the open frame");
        check(!backend.AbandonFrame() && !waiter.Join(100), "only the thread that opened the frame can abandon it");
        fail.Set(); launch.Join();
        check(abandoned && waiter.Join(5000) && waiterError == null, "abandoning the frame releases the waiting thread");
        string refusal = null;
        try { backend.BeginFrame(MatrixD.Identity, Vector3.Zero, Vector3.Zero, Vector3.One, Color.Black); } catch (InvalidOperationException e) { refusal = e.Message; }
        check(refusal != null && refusal.Contains("earlier frame failed"), "no frame opens after an abandoned one");
        backend.RemoveResource(0, 4);
        check(backend.GetStats().ValidationErrors == 0, "abandoned frame leaves validation clean");
        var dispose = new Thread(backend.Dispose) { IsBackground = true }; dispose.Start();
        check(dispose.Join(20000), "dispose completes after an abandoned frame");
    }
}
