using System.Reflection;
using System.Runtime.InteropServices;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using ClientPlugin.Rendering.Shaders;
using VRageMath;
using VRageRender;

partial class Program
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int UpscaleCallbackFn(IntPtr user, IntPtr evaluate);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr GetDeviceProcAddrFn(IntPtr device, [MarshalAs(UnmanagedType.LPStr)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate void CmdClearColorImageFn(IntPtr cmd, ulong image, int layout, float[] color, uint count, uint[] range);

    // Anomaly TemporalCut v1 on Vulkan: the guest frame's history_valid drops for one frame on a camera jump over 40 m,
    // a turn past dot 0.82, a vertical FOV change over 0.04 rad or a new render size. Then the pack-owned upscaler
    // contract end to end: Anomaly RegisterUpscaleEvaluator + ClaimUpscale, the renderer's callback writes the output,
    // compose/readback see it, and WasUpscaleNotified follows guest frame service bit 128 per frame.
    static int TemporalCutRegression(Assembly core, NativeBackend backend, MatrixD projection, MyEnvironmentLightData light)
    {
        const BindingFlags stat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const string owner = "fixture.upscaler";
        int checks = 0;
        void Check(bool ok, string text) { if (!ok) throw new Exception(text); checks++; Console.WriteLine("PASS " + text); }
        object Call(string type, string method, params object[] args) =>
            core.GetType("ClientPlugin." + type, true).GetMethods(stat).First(m => m.Name == method && m.GetParameters().Length == args.Length).Invoke(null, args);
        object Property(string type, string name) => core.GetType("ClientPlugin." + type, true).GetProperty(name, stat).GetValue(null);
        var programType = core.GetType("ClientPlugin.Backend.GuestProgram", true);
        var submit = Delegate.CreateDelegate(typeof(Action<>).MakeGenericType(typeof(IReadOnlyList<>).MakeGenericType(programType)),
            core.GetType("ClientPlugin.Backend.GuestBridgeClient", true).GetMethod("Submit", stat));
        var post = new VulkanPostprocess(); post.Hbao.Enabled = false; post.Ssao.Enabled = false; post.Settings.BloomEnabled = false; post.Settings.EnableEyeAdaptation = false;
        uint history = 0, service = 0;
        void Frame(Vector3D camera, MatrixD view, MatrixD proj)
        {
            backend.CameraPosition = camera;
            backend.BeginPacketCollection();
            var size = backend.ResolveRenderResolution(64, 64);
            post.Configure(backend, size.X, size.Y, false, view: view, projection: proj);
            var viewProjection = view * proj;
            backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout, view, proj, size.X, size.Y, light, postprocess: post.Settings),
                NativeBackend.MatrixValues(viewProjection), NativeBackend.MatrixValues(MatrixD.Invert(viewProjection)));
            Check(backend.BeginFrame(viewProjection, Vector3.Forward, Vector3.One, Vector3.Zero, Color.Black), "temporal cut frame begins");
            Call("Backend.GuestFrame", "Capture");
            history = (uint)Call("Backend.GuestFrame", "U32", 20);
            service = (uint)Call("Backend.GuestFrame", "U32", 340);
            Call("Backend.SceneView", "Set", size.X, size.Y, 0d, 0d, 0d, 0f, 0f, -1f);
            Call("Backend.GuestPassList", "SubmitFrame", submit);
            backend.EndFrame();
        }
        var origin = new Vector3D(1000, 2000, 3000);
        var still = MatrixD.Identity;
        MatrixD Turn(double degrees) => MatrixD.CreateRotationY(degrees * Math.PI / 180);
        var wider = projection; wider.M11 *= 1.2; wider.M22 *= 1.2;   // narrower FOV, about 0.2 rad less
        var nudged = projection; nudged.M11 *= 1.01; nudged.M22 *= 1.01; // about 0.01 rad
        try
        {
            backend.SetRenderFraction(1);
            Frame(origin, still, projection); Frame(origin, still, projection);
            Check(history == 1, "steady camera keeps history");
            Frame(origin + new Vector3D(30, 0, 0), still, projection);
            Check(history == 1, "a 30 m step keeps history");
            Frame(origin + new Vector3D(80, 0, 0), still, projection);
            Check(history == 0, "a 50 m jump ends history for that frame");
            Frame(origin + new Vector3D(80, 0, 0), still, projection);
            Check(history == 1, "history resumes the frame after a jump");
            Frame(origin, still, projection); Check(history == 0, "jumping back is also a cut");
            Frame(origin, still, projection);
            Frame(origin, Turn(20), projection); Check(history == 1, "a 20 degree turn keeps history");
            Frame(origin, Turn(70), projection); Check(history == 0, "a 50 degree turn ends history");
            Frame(origin, Turn(70), projection); Check(history == 1, "history resumes after a turn");
            Frame(origin, Turn(70), nudged); Check(history == 1, "a 0.01 rad FOV change keeps history");
            Frame(origin, Turn(70), wider); Check(history == 0, "a 0.2 rad FOV change ends history");
            Frame(origin, Turn(70), wider); Check(history == 1, "history resumes after an FOV change");
            backend.SetRenderFraction(.5f);
            Frame(origin, Turn(70), wider); Check(history == 0, "a new render size ends history");
            Frame(origin, Turn(70), wider); Check(history == 1, "history resumes at the new size");
            backend.SetRenderFraction(1);
            Frame(origin, still, projection); Frame(origin, still, projection);

            // Pack-owned upscaler through Anomaly's facade.
            Check((bool)Property("Shaders.OwnedPassRegistry", "UpscaleEvaluatorsSupported"), "Anomaly reports upscale evaluators on this renderer");
            int calls = 0, failNext = 0;
            uint lastReset = 99, lastFlags = 0, colorW = 0, outW = 0, depthFormat = 0;
            float frameSeconds = -1;
            CmdClearColorImageFn clear = null;
            UpscaleCallbackFn callback = (user, e) =>
            {
                calls++;
                if (Marshal.ReadInt32(e, 0) != 256 || Marshal.ReadInt32(e, 4) != 1) return -2;
                colorW = (uint)Marshal.ReadInt32(e, 76); depthFormat = (uint)Marshal.ReadInt32(e, 104);
                outW = (uint)Marshal.ReadInt32(e, 204);
                frameSeconds = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(e, 232));
                lastReset = (uint)Marshal.ReadInt32(e, 236); lastFlags = (uint)Marshal.ReadInt32(e, 240);
                if (failNext > 0) { failNext--; return -1; }
                if (clear == null)
                {
                    var getDevice = Marshal.GetDelegateForFunctionPointer<GetDeviceProcAddrFn>(new IntPtr(Marshal.ReadInt64(e, 48)));
                    clear = Marshal.GetDelegateForFunctionPointer<CmdClearColorImageFn>(getDevice(new IntPtr(Marshal.ReadInt64(e, 32)), "vkCmdClearColorImage"));
                }
                // Output (offset 184) is in GENERAL (1); write all of it.
                clear(new IntPtr(Marshal.ReadInt64(e, 8)), (ulong)Marshal.ReadInt64(e, 184), 1, new[] { .25f, .5f, .75f, 1f }, 1, new uint[] { 1, 0, 1, 0, 1 });
                return 0;
            };
            var pointer = Marshal.GetFunctionPointerForDelegate(callback);
            Check(!(bool)Call("Shaders.OwnedPassRegistry", "RegisterUpscaleEvaluator", "se-dlss", pointer, IntPtr.Zero, .5f), "the renderer's own DLSS owner id is refused");
            Check((bool)Call("Shaders.OwnedPassRegistry", "RegisterUpscaleEvaluator", owner, pointer, IntPtr.Zero, .5f), "RegisterUpscaleEvaluator accepts a native callback");
            Frame(origin, still, projection);
            Check(calls == 0, "an unclaimed evaluator is not called");
            Check((bool)Call("Shaders.OwnedPassRegistry", "ClaimUpscale", owner), "the evaluator's owner claims the upscale slot");
            Frame(origin, still, projection); Frame(origin, still, projection); Frame(origin, still, projection);
            Check(calls >= 2, "the claimed evaluator runs once per world frame (calls=" + calls + ")");
            Check(colorW == 32 && outW == 64, "its render fraction drives the input size: color " + colorW + " to output " + outW);
            Check(depthFormat == 126u /* VK_FORMAT_D32_SFLOAT */, "depth is described as D32 (format " + depthFormat + ")");
            Check((lastFlags & 2) != 0 && lastReset == 0, "steady frames pass reversed depth and no reset (flags " + lastFlags + ", reset " + lastReset + ")");
            Check(frameSeconds >= 0 && frameSeconds <= 1, "frame time is clamped to [0,1] s (" + frameSeconds + ")");
            Check((service & 128) != 0 && (bool)Property("Shaders.OwnedPassRegistry", "WasUpscaleNotified"), "service bit 128 and WasUpscaleNotified report the written upscale");
            var pixels = new byte[64 * 64 * 8];
            typeof(NativeBackend).GetMethod("GuestReadback", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(backend, new object[] { 0xFFFF000000000006UL, pixels });
            float Half(int i) => (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(pixels, i * 2));
            int centre = (32 * 64 + 32) * 4;
            Check(Math.Abs(Half(centre) - .25f) < .002 && Math.Abs(Half(centre + 1) - .5f) < .002 && Math.Abs(Half(centre + 2) - .75f) < .002,
                "upscaledColor holds the evaluator's output (" + Half(centre) + "," + Half(centre + 1) + "," + Half(centre + 2) + ")");
            Frame(origin + new Vector3D(100, 0, 0), still, projection);
            Frame(origin + new Vector3D(100, 0, 0), still, projection);
            failNext = 1;
            Frame(origin + new Vector3D(100, 0, 0), still, projection);
            Frame(origin + new Vector3D(100, 0, 0), still, projection);
            Check((service & 128) == 0 && !(bool)Property("Shaders.OwnedPassRegistry", "WasUpscaleNotified"), "a failed evaluate clears service bit 128 and WasUpscaleNotified the next frame");
            Frame(origin + new Vector3D(100, 0, 0), still, projection);
            Check((service & 128) != 0 && (bool)Property("Shaders.OwnedPassRegistry", "WasUpscaleNotified"), "a successful evaluate sets them again");
            Call("Shaders.OwnedPassRegistry", "UnregisterUpscaleEvaluator", owner);
            int before = calls;
            Frame(origin, still, projection); Frame(origin, still, projection);
            Check(calls == before && (service & 128) == 0, "an unregistered evaluator is not called and nothing reports an upscale");
            Check(backend.GetStats().ValidationEnabled != 0 && backend.GetStats().ValidationErrors == 0, "temporal cut and upscaler callback raise zero validation errors");
            GC.KeepAlive(callback);
        }
        finally
        {
            Call("Shaders.OwnedPassRegistry", "UnregisterUpscaleEvaluator", owner);
            Call("Shaders.OwnedPassRegistry", "ReleaseUpscale", owner);
            backend.SetRenderFraction(1);
            backend.CameraPosition = Vector3D.Zero;
        }
        return checks;
    }
}
