using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using ClientPlugin.Rendering.Shaders;
using VRage;
using VRageRender;

namespace ClientPlugin.Rendering.Interop;
public sealed partial class NativeBackend
{
    private VoxelFunctions voxelApi;
    private VoxelFunctions VoxelApi=>voxelApi??(voxelApi=new VoxelFunctions(GetSymbol));
    public ShaderMetadata VoxelMaterialLayout { get; private set; }
    private readonly (uint Id,byte[] Vertex,byte[] Pixel)[][] voxelQualityModules=new (uint,byte[],byte[])[3][];
    private int voxelQuality=2;
    public NativeVoxelStats GetVoxelStats(){var result=new NativeVoxelStats{Size=48,AbiVersion=AbiVersion};Check(VoxelApi.Stats(context,ref result),context);return result;}
    // Voxel draw-index twins (SE_VULKAN_VOXEL_INDEXED=1, native and managed read the same variable): the G-buffer voxel
    // pipelines (20, 21) get a twin that reads its Object block from the frame's object storage buffer, so native can
    // merge consecutive cells of one material into one indirect draw. Compiled from the installed stock source on first
    // use of each quality tier and cached; any failure leaves the per-draw path.
    // Bindless twins are the default (VoxelResidentMaterials-3): native draws the main-view voxel cells from resident
    // per-part commands, crossing material groups. SE_VULKAN_VOXEL_BINDLESS=0 keeps the per-draw path (with
    // SE_VULKAN_VOXEL_INDEXED=1, the indexed prototype); SE_VULKAN_VOXEL_INDEXED=0 turns every voxel twin off. A native
    // library or device without the bindless path rejects the twins and keeps the per-draw path.
    public static readonly bool VoxelResidentRequested=Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_INDEXED")!="0"&&Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_BINDLESS")!="0";
    public static readonly bool VoxelIndexedRequested=VoxelResidentRequested||Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_INDEXED")=="1";
    // Resident cascades (default with the bindless twins; SE_VULKAN_VOXEL_SHADOW_RESIDENT=0 off, native reads the same
    // variable): the shadow voxel pipelines (52, 53) get the plain draw-index twin (VoxelIndexedObjects-1, firstInstance =
    // object offset / 16), so native draws each cascade's resident cells in one indirect call per page. A failed shadow
    // twin leaves the G-buffer twins and the per-draw cascades.
    public static readonly bool VoxelShadowResidentRequested=VoxelResidentRequested&&Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_SHADOW_RESIDENT")!="0";
    public string VoxelIndexedStatus { get; private set; }="off";
    public string VoxelShadowStatus { get; private set; }="off";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int VoxelIndexedFn(IntPtr context,uint id,byte[] vertex,ulong vertexBytes,byte[] pixel,ulong pixelBytes);
    VoxelIndexedFn voxelIndexed;VulkanShaderLibrary voxelIndexedLibrary;string voxelIndexedContent;
    readonly Dictionary<int,(uint Id,byte[] Vertex,byte[] Pixel)[]> voxelIndexedModules=new Dictionary<int,(uint,byte[],byte[])[]>();
    void InitVoxelIndexed(int tier)
    {
        if(voxelIndexed==null)return;
        if(!voxelIndexedModules.TryGetValue(tier,out var modules))
        {
            var all=tier==2?VoxelShaderVariants.Materials:VoxelShaderVariants.Quality[tier];
            var specs=all.Where(spec=>spec.Id==20||spec.Id==21).ToArray();
            bool resident=VoxelResidentRequested;
            try
            {
                using var compiler=VulkanShaderCompiler.CreateBundled(ShaderCache(resident?"voxel-resident":"voxel-indexed"));
                using var batch=compiler.CreateBatch(voxelIndexedContent);
                modules=Array.ConvertAll(specs,spec=>{
                    VoxelIndexedShaderAdapter.Verify(voxelIndexedLibrary.Load(spec.Vertex).Layout);
                    if(resident)VoxelIndexedShaderAdapter.VerifyMaterials(voxelIndexedLibrary.Load(spec.Pixel).Layout);
                    var vs=batch.Compile(voxelIndexedLibrary.VoxelIndexedRequest(spec.Vertex,resident));var ps=batch.Compile(voxelIndexedLibrary.VoxelIndexedRequest(spec.Pixel,resident));
                    return (spec.Id,SpirvRuntimeModule.FromArtifact(VulkanShaderArtifact.FromCompilation(vs,"voxel-indexed-vs")),SpirvRuntimeModule.FromArtifact(VulkanShaderArtifact.FromCompilation(ps,"voxel-indexed-ps")));});
            }
            catch(Exception error) when(error is System.IO.InvalidDataException||error is InvalidOperationException||error is System.IO.IOException)
            {modules=Array.Empty<(uint,byte[],byte[])>();VoxelIndexedStatus="tier "+tier+" unavailable: "+error.Message;}
            if(modules.Length>0&&VoxelShadowResidentRequested)
            {
                try
                {
                    using var compiler=VulkanShaderCompiler.CreateBundled(ShaderCache("voxel-shadow-indexed"));
                    using var batch=compiler.CreateBatch(voxelIndexedContent);
                    var shadows=Array.ConvertAll(all.Where(spec=>spec.Id==52||spec.Id==53).ToArray(),spec=>{
                        VoxelIndexedShaderAdapter.Verify(voxelIndexedLibrary.Load(spec.Vertex).Layout);
                        var vs=batch.Compile(voxelIndexedLibrary.VoxelIndexedRequest(spec.Vertex));var ps=batch.Compile(voxelIndexedLibrary.VoxelIndexedRequest(spec.Pixel));
                        return (spec.Id,SpirvRuntimeModule.FromArtifact(VulkanShaderArtifact.FromCompilation(vs,"voxel-shadow-indexed-vs")),SpirvRuntimeModule.FromArtifact(VulkanShaderArtifact.FromCompilation(ps,"voxel-shadow-indexed-ps")));});
                    modules=modules.Concat(shadows).ToArray();
                }
                catch(Exception error) when(error is System.IO.InvalidDataException||error is InvalidOperationException||error is System.IO.IOException)
                {VoxelShadowStatus="tier "+tier+" unavailable: "+error.Message;}
            }
            voxelIndexedModules[tier]=modules;
        }
        foreach(var m in modules)
        {
            int result=voxelIndexed(context,m.Id,m.Vertex,(ulong)m.Vertex.Length,m.Pixel,(ulong)m.Pixel.Length);
            bool shadow=m.Id==52||m.Id==53;
            if(result<0){string reason="pipeline "+m.Id+" rejected: "+(Marshal.PtrToStringAnsi(api?.LastError(context)??IntPtr.Zero)??"unknown");if(shadow)VoxelShadowStatus=reason;else VoxelIndexedStatus=reason;continue;}
            if(shadow)VoxelShadowStatus="tier "+tier+" active";else VoxelIndexedStatus="tier "+tier+(VoxelResidentRequested?" resident":"")+" active";
        }
    }
    public void ConfigureVoxels(VulkanShaderLibrary library,string shaderContent=null)
    {
        var high=VoxelShaderVariants.Materials;
        voxelQualityModules[2]=new (uint,byte[],byte[])[high.Length];
        for(int i=0;i<high.Length;++i)
        {
            var spec=high[i];
            var vs=library.Load(spec.Vertex);var ps=library.Load(spec.Pixel);
            byte[] vertex=SpirvRuntimeModule.FromArtifact(vs),pixel=SpirvRuntimeModule.FromArtifact(ps);
            Check(WorldApi.InitPipeline(context,spec.Id,vertex,(ulong)vertex.Length,pixel,(ulong)pixel.Length),context);
            WorldLayouts[spec.Id]=vs.Layout;if(spec.Id==20)VoxelMaterialLayout=ps.Layout;
            voxelQualityModules[2][i]=(spec.Id,vertex,pixel);
        }
        for(int i=0;i<2;++i)
            voxelQualityModules[i]=Array.ConvertAll(VoxelShaderVariants.Quality[i],spec=>(spec.Id,
                SpirvRuntimeModule.FromArtifact(library.Load(spec.Vertex)),SpirvRuntimeModule.FromArtifact(library.Load(spec.Pixel))));
        voxelQuality=2;
        _=VoxelApi;
        if(VoxelIndexedRequested&&shaderContent!=null)
        {
            // Optional export: an older native library keeps the per-draw path.
            try{voxelIndexed=(VoxelIndexedFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_set_world_voxel_indexed"),typeof(VoxelIndexedFn));}
            catch(EntryPointNotFoundException){voxelIndexed=null;VoxelIndexedStatus="native export missing";}
            voxelIndexedLibrary=library;voxelIndexedContent=shaderContent;InitVoxelIndexed(2);
        }
    }
    public void SetVoxelShaderQuality(MyRenderQualityEnum quality)
    {
        int tier=quality==MyRenderQualityEnum.LOW?0:quality==MyRenderQualityEnum.NORMAL?1:2;
        if(tier==voxelQuality)return;
        foreach(var stage in voxelQualityModules[tier])
            Check(WorldApi.InitPipeline(context,stage.Id,stage.Vertex,(ulong)stage.Vertex.Length,stage.Pixel,(ulong)stage.Pixel.Length),context);
        voxelQuality=tier;
        // InitPipeline replaced the voxel pipelines and their twins.
        InitVoxelIndexed(tier);
    }
    public void UploadVoxelMesh(ulong id,MyVertexFormatVoxelSingleData[] vertices,uint[] indices)
    {Check(VoxelApi.Mesh(context,id,vertices,(uint)vertices.Length,indices,(uint)indices.Length),context);}
    public unsafe void UploadVoxelMesh(ulong id,ClientPlugin.Rendering.Scene.VoxelGeometry geometry)
    {if(geometry==null||geometry.Disposed)throw new ObjectDisposedException(nameof(geometry));Check(VoxelApi.MeshPointer(context,id,(IntPtr)geometry.Vertices,(uint)geometry.VertexCount,(IntPtr)geometry.Indices,(uint)geometry.IndexCount),context);}
    // Native-heap geometry needs no pinning; the packing buffers are reused across flushes.
    VoxelMeshUpload[] voxelPacked=new VoxelMeshUpload[64];ulong[] voxelRemoves=new ulong[64];
    public void ApplyVoxelMeshes(List<(ulong Id,ClientPlugin.Rendering.Scene.VoxelGeometry Geometry)> uploads,List<ulong> removes)
    {
        if(uploads.Count==0&&removes.Count==0)return;
        PackVoxelMeshes(uploads,removes);
        Check(VoxelApi.Apply(context,voxelPacked,(uint)uploads.Count,voxelRemoves,(uint)removes.Count),context);
        foreach(ulong id in removes)DropWorldRecipes(3,id);
    }
    unsafe void PackVoxelMeshes(List<(ulong Id,ClientPlugin.Rendering.Scene.VoxelGeometry Geometry)> uploads,List<ulong> removes)
    {
        if(voxelPacked.Length<uploads.Count)voxelPacked=new VoxelMeshUpload[Math.Max(uploads.Count,voxelPacked.Length*2)];
        if(voxelRemoves.Length<removes.Count)voxelRemoves=new ulong[Math.Max(removes.Count,voxelRemoves.Length*2)];
        for(int i=0;i<uploads.Count;i++)
        {
            var (id,g)=uploads[i];if(g==null||g.Disposed)throw new ObjectDisposedException("voxel geometry");
            voxelPacked[i]=new VoxelMeshUpload{Id=id,Vertices=(IntPtr)g.Vertices,Indices=(IntPtr)g.Indices,VertexCount=(uint)g.VertexCount,IndexCount=(uint)g.IndexCount};
        }
        removes.CopyTo(voxelRemoves);
    }
    // Deferred batches (sevk_apply_voxel_meshes_deferred): queued behind an in-flight recording instead of waiting for
    // it. Native copies the lists, not the vertex and index memory, which the caller keeps until VoxelMeshesApplied
    // reports the batch's sequence. SE_VULKAN_VOXEL_DEFERRED_MESHES=0 keeps the plain call.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ApplyDeferredFn(IntPtr context,[In] VoxelMeshUpload[] uploads,uint count,[In] ulong[] removes,uint removeCount,ulong sequence);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int MeshesAppliedFn(IntPtr context,uint wait,out ulong sequence);
    ApplyDeferredFn applyDeferred;MeshesAppliedFn meshesApplied;int deferredMeshProbe;
    public static bool VoxelDeferredMeshesEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_DEFERRED_MESHES")!="0";
    public bool VoxelDeferredMeshesAvailable
    {
        get
        {
            if(!VoxelDeferredMeshesEnabled)return false;
            if(deferredMeshProbe==0){try{applyDeferred=(ApplyDeferredFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_apply_voxel_meshes_deferred"),typeof(ApplyDeferredFn));
                    meshesApplied=(MeshesAppliedFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_voxel_meshes_applied"),typeof(MeshesAppliedFn));deferredMeshProbe=1;}
                catch(EntryPointNotFoundException){deferredMeshProbe=-1;}}
            return deferredMeshProbe>0;
        }
    }
    public void ApplyVoxelMeshesDeferred(List<(ulong Id,ClientPlugin.Rendering.Scene.VoxelGeometry Geometry)> uploads,List<ulong> removes,ulong sequence)
    {
        if(uploads.Count==0&&removes.Count==0)return;
        PackVoxelMeshes(uploads,removes);
        Check(applyDeferred(context,voxelPacked,(uint)uploads.Count,voxelRemoves,(uint)removes.Count,sequence),context);
        foreach(ulong id in removes)DropWorldRecipes(3,id);
    }
    // wait: let the in-flight recording end and every queued call apply first.
    public ulong VoxelMeshesApplied(bool wait){Check(meshesApplied(context,wait?1u:0u,out ulong sequence),context);return sequence;}
    // One clipmap update's cell geometry: all uploads, then all removals, in one native call.
    public void UploadVoxelArray(ulong id,int width,int height,int format,bool srgb,int layers,int mips,byte[] bytes)
    {Check(VoxelApi.Array(context,id,(uint)width,(uint)height,TextureFormat(format),srgb?1u:0u,(uint)layers,(uint)mips,bytes,(ulong)bytes.Length),context);}
    public void BuildVoxelArray(ulong id,int size,bool srgb,ulong[] sources){Check(VoxelApi.Build(context,id,(uint)size,srgb?1u:0u,sources,(uint)sources.Length),context);}
    public void SetVoxelMaterial(ulong id,byte[] constants,ulong[] arrays,ulong random=0)
    {if(arrays==null||arrays.Length!=3)throw new ArgumentException("Three voxel texture arrays are required.");Check(VoxelApi.Material(context,id,constants,(uint)constants.Length,arrays,random),context);}
}
internal sealed class VoxelFunctions
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int MeshFn(IntPtr context,ulong id,[In] MyVertexFormatVoxelSingleData[] vertices,uint count,uint[] indices,uint indexCount);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int MeshPointerFn(IntPtr context,ulong id,IntPtr vertices,uint count,IntPtr indices,uint indexCount);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ArrayFn(IntPtr context,ulong id,uint width,uint height,uint format,uint srgb,uint layers,uint mips,byte[] data,ulong bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int MaterialFn(IntPtr context,ulong id,byte[] constants,uint count,ulong[] arrays,ulong random);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int StatsFn(IntPtr context,ref NativeVoxelStats stats);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int BuildFn(IntPtr context,ulong id,uint size,uint srgb,ulong[] sources,uint layers);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ApplyFn(IntPtr context,[In] VoxelMeshUpload[] uploads,uint count,[In] ulong[] removes,uint removeCount);
    internal readonly BuildFn Build;internal readonly ApplyFn Apply;
    internal readonly StatsFn Stats;
    internal readonly MeshFn Mesh;internal readonly MeshPointerFn MeshPointer;internal readonly ArrayFn Array;internal readonly MaterialFn Material;
    internal VoxelFunctions(Func<string,IntPtr> symbol)
    {
        T Get<T>(string name)where T:Delegate=>(T)Marshal.GetDelegateForFunctionPointer(symbol(name),typeof(T));
        Build=Get<BuildFn>("sevk_build_voxel_array");Stats=Get<StatsFn>("sevk_get_voxel_stats");Mesh=Get<MeshFn>("sevk_upload_voxel_mesh");MeshPointer=Get<MeshPointerFn>("sevk_upload_voxel_mesh");Array=Get<ArrayFn>("sevk_upload_voxel_array");Material=Get<MaterialFn>("sevk_set_voxel_material");Apply=Get<ApplyFn>("sevk_apply_voxel_meshes");
    }
}

[StructLayout(LayoutKind.Sequential,Pack=8)]
internal struct VoxelMeshUpload {public ulong Id;public IntPtr Vertices,Indices;public uint VertexCount,IndexCount;}
[StructLayout(LayoutKind.Sequential,Pack=8)]
public struct NativeVoxelStats {public uint Size,AbiVersion;public ulong Frames,Draws,Meshes,Arrays,Materials;}
