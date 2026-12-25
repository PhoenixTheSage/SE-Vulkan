using System.Reflection;
using System.Runtime.InteropServices;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using ClientPlugin.Rendering.Shaders;
using VRage;
using VRageMath;
using VRageMath.PackedVector;
using VRageRender;

// Voxel texture detail under an upscaler. Every mip of the color array has its own red/green mix, so the pixels tell which
// mip the voxel shader sampled. DLSS Performance halves the render height and doubles the derivatives; the sampler bias
// must bring the mip back to the native one, on the packet and the resident path, with variable-rate shading on or off.
static class MipDetailChecks
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NgxConfigureFn(uint enabled, uint mode, uint preset, [MarshalAs(UnmanagedType.LPUTF8Str)] string? directory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RegisterFn([MarshalAs(UnmanagedType.LPUTF8Str)] string owner, IntPtr callback, IntPtr user, float fraction);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int OwnerFn(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string owner);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EvaluateFn(IntPtr user, IntPtr evaluate);

    private const ulong Color = 120, Material = 121, Mesh = 122, Cell = 9000;
    private const int Size = 256, Layers = 18, Mips = 9;

    public static void Run(NativeBackend backend, byte[] constants, ulong normal, ulong extension, MatrixD projection,
        MyEnvironmentLightData light, Action<bool, string> check)
    {
        var texels = new List<byte>();
        for (int layer = 0; layer < Layers; ++layer)
            for (int mip = 0; mip < Mips; ++mip)
                for (int i = 0, n = (Size >> mip) * (Size >> mip); i < n; ++i)
                {
                    texels.Add((byte)(240 - 28 * mip)); texels.Add((byte)(16 + 28 * mip)); texels.Add(0); texels.Add(0);
                }
        MyVertexFormatVoxelSingleData V(float x, float y) => new()
        {
            Position = new Vector3(x, y, -3), Material = new Byte4 { PackedValue = 0 | 1 << 8 | 2 << 16 },
            PackedNormal = new Byte4 { PackedValue = VRage.Import.VF_Packer.PackNormal(Vector3.Backward) }
        };
        backend.BeginUploads();
        backend.UploadVoxelArray(Color, Size, Size, 0, true, Layers, Mips, texels.ToArray());
        backend.SetVoxelMaterial(Material, constants, new[] { Color, normal, extension });
        backend.UploadVoxelMesh(Mesh, new[] { V(-20, -20), V(20, -20), V(0, 40) }, new uint[] { 0, 1, 2 });
        backend.EndUploads();
        backend.SetShadowCascades(Array.Empty<float>(), Array.Empty<float>());
        NativeBackend.WorldRecipe? recipe = null;
        recipe = backend.EnsureWorldRecipe(ref recipe, 20, Mesh, Material, 0, 0, 0, VoxelObjectConstants.Size(backend.WorldLayouts[20]));
        backend.CommitVoxelCell(Cell, new List<NativeVoxelPart> { new NativeVoxelPart { Recipe = recipe.NativeHandle, Layout = 0 } });

        // Average red share of the middle of the frame, 0-255: falls by about 28 for each coarser mip.
        double Frame(bool resident)
        {
            var size = backend.ResolveRenderResolution(64, 64);
            backend.BeginPacketCollection();
            if (resident)
            {
                ref var record = ref backend.AddVoxelRecord();
                VulkanVoxels.FillRecord(ref record, Cell, MatrixD.Identity, Vector3D.Zero, 0, 0, null, default);
                record.Flags = 512u; record.Cascades = 0xFF; record.Radius = -1;
            }
            else
                backend.AddWorldPacket(20, Mesh, Material, 0, 0, 0,
                    VulkanVoxelMaterials.Object(backend.WorldLayouts[20], MatrixD.Identity, Vector3D.Zero, 0, 0, null, default), null, 1, 512u);
            backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout, MatrixD.Identity, projection, size.X, size.Y, light),
                NativeBackend.MatrixValues(projection), NativeBackend.MatrixValues(MatrixD.Invert(projection)));
            if (!backend.BeginFrame(projection, Vector3.Forward, Vector3.One, Vector3.Zero, VRageMath.Color.Black)) throw new Exception("mip frame did not begin");
            backend.RequestReadback(); backend.EndFrame();
            var pixels = backend.Readback(64, 64);
            double red = 0, green = 0;
            for (int y = 24; y < 40; ++y) for (int x = 24; x < 40; ++x) { red += pixels[(y * 64 + x) * 4]; green += pixels[(y * 64 + x) * 4 + 1]; }
            return 255 * red / Math.Max(1, red + green);
        }
        double Settle(bool resident) { for (int i = 0; i < 4; ++i) Frame(resident); return Frame(resident); }

        var module = NativeLibrary.Load(NativeBackend.LibraryPath);
        var configure = Marshal.GetDelegateForFunctionPointer<NgxConfigureFn>(NativeLibrary.GetExport(module, "sevk_ngx_configure"));
        var register = Marshal.GetDelegateForFunctionPointer<RegisterFn>(NativeLibrary.GetExport(module, "sevk_register_upscaler"));
        var claim = Marshal.GetDelegateForFunctionPointer<OwnerFn>(NativeLibrary.GetExport(module, "sevk_set_upscale_owner"));
        var context = (IntPtr)typeof(NativeBackend).GetField("context", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(backend)!;
        EvaluateFn decline = (_, _) => -1; // the frame falls back to a stretch; only the sampled mip matters here
        bool rates = backend.GetShadingRateStats().Supported != 0;
        try
        {
            foreach (bool resident in new[] { false, true })
            {
                string path = resident ? "resident" : "packet";
                backend.SetShadingRate(false); backend.SetRenderFraction(1);
                double native = Settle(resident);
                backend.SetRenderFraction(.5f); double unbiased = Settle(resident); backend.SetRenderFraction(1);
                Console.WriteLine($"mip detail {path}: native {native:F1}, half resolution without an upscaler {unbiased:F1}");
                check(native - unbiased > 10, path + " voxels: the probe sees one coarser mip at half resolution");
                configure(1, 2, 0, "mip-test-only");
                double upscaled = Settle(resident), coarse = double.NaN;
                if (rates) { backend.SetShadingRate(true, .05f); coarse = Settle(resident); }
                var stats = backend.GetShadingRateStats();
                configure(0, 0, 0, null); backend.SetShadingRate(false); backend.SetRenderFraction(1);
                Console.WriteLine($"mip detail {path}: DLSS Performance {upscaled:F1}, with variable-rate shading {coarse:F1} (2x2 tiles {stats.Tiles2x2})");
                check(Math.Abs(upscaled - native) < 4, path + " voxels keep the native mip at DLSS Performance");
                if (rates) check(Math.Abs(coarse - native) < 4, path + " voxels keep the native mip at DLSS Performance with variable-rate shading on");
                if (register("mip-test", Marshal.GetFunctionPointerForDelegate(decline), IntPtr.Zero, .5f) != 0 || claim(context, "mip-test") != 0) throw new Exception("test upscaler was refused");
                if (rates) backend.SetShadingRate(true, .05f);
                double registered = Settle(resident);
                claim(context, ""); register("mip-test", IntPtr.Zero, IntPtr.Zero, 0); backend.SetRenderFraction(1);
                Console.WriteLine($"mip detail {path}: registered upscaler at half resolution {registered:F1}");
                check(Math.Abs(registered - native) < 4, path + " voxels keep the native mip under a plugin's registered upscaler");
                if (rates)
                {
                    ulong attached = backend.GetShadingRateStats().AttachedFrames; Settle(resident);
                    check(backend.GetShadingRateStats().AttachedFrames > attached, path + " voxels: variable-rate shading resumes at native resolution");
                    backend.SetShadingRate(false);
                }
                double restored = Settle(resident);
                check(Math.Abs(restored - native) < 1, path + " voxels return to the unbiased mip without the upscaler");
            }
        }
        finally
        {
            configure(0, 0, 0, null); claim(context, ""); register("mip-test", IntPtr.Zero, IntPtr.Zero, 0); backend.SetRenderFraction(1); GC.KeepAlive(decline);
            backend.SetShadingRate(Environment.GetEnvironmentVariable("SE_VULKAN_SHADING_RATE") == "1", .05f);
            backend.RemoveVoxelCell(Cell); backend.RemoveResource(3, Mesh); backend.RemoveResource(6, Material); backend.RemoveResource(5, Color); NativeLibrary.Free(module);
        }
    }
}
