using System;
using System.Collections.Generic;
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
    public void ConfigureVoxels(VulkanShaderLibrary library)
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
    }
    public void SetVoxelShaderQuality(MyRenderQualityEnum quality)
    {
        int tier=quality==MyRenderQualityEnum.LOW?0:quality==MyRenderQualityEnum.NORMAL?1:2;
        if(tier==voxelQuality)return;
        foreach(var stage in voxelQualityModules[tier])
            Check(WorldApi.InitPipeline(context,stage.Id,stage.Vertex,(ulong)stage.Vertex.Length,stage.Pixel,(ulong)stage.Pixel.Length),context);
        voxelQuality=tier;
    }
    public void UploadVoxelMesh(ulong id,MyVertexFormatVoxelSingleData[] vertices,uint[] indices)
    {Check(VoxelApi.Mesh(context,id,vertices,(uint)vertices.Length,indices,(uint)indices.Length),context);}
    // One clipmap update's cell geometry: all uploads, then all removals, in one native call.
    public void ApplyVoxelMeshes(List<(ulong Id,MyVertexFormatVoxelSingleData[] Vertices,uint[] Indices)> uploads,List<ulong> removes)
    {
        if(uploads.Count==0&&removes.Count==0)return;
        var packed=new VoxelMeshUpload[uploads.Count];var pins=new GCHandle[uploads.Count*2];int pinned=0;
        try
        {
            for(int i=0;i<uploads.Count;i++)
            {
                var (id,vertices,indices)=uploads[i];
                pins[pinned++]=GCHandle.Alloc(vertices,GCHandleType.Pinned);pins[pinned++]=GCHandle.Alloc(indices,GCHandleType.Pinned);
                packed[i]=new VoxelMeshUpload{Id=id,Vertices=pins[pinned-2].AddrOfPinnedObject(),Indices=pins[pinned-1].AddrOfPinnedObject(),VertexCount=(uint)vertices.Length,IndexCount=(uint)indices.Length};
            }
            var ids=removes.ToArray();
            Check(VoxelApi.Apply(context,packed,(uint)packed.Length,ids,(uint)ids.Length),context);
        }
        finally{for(int i=0;i<pinned;i++)pins[i].Free();}
        foreach(ulong id in removes)DropWorldRecipes(3,id);
    }
    public void UploadVoxelArray(ulong id,int width,int height,int format,bool srgb,int layers,int mips,byte[] bytes)
    {Check(VoxelApi.Array(context,id,(uint)width,(uint)height,TextureFormat(format),srgb?1u:0u,(uint)layers,(uint)mips,bytes,(ulong)bytes.Length),context);}
    public void BuildVoxelArray(ulong id,int size,bool srgb,ulong[] sources){Check(VoxelApi.Build(context,id,(uint)size,srgb?1u:0u,sources,(uint)sources.Length),context);}
    public void SetVoxelMaterial(ulong id,byte[] constants,ulong[] arrays,ulong random=0)
    {if(arrays==null||arrays.Length!=3)throw new ArgumentException("Three voxel texture arrays are required.");Check(VoxelApi.Material(context,id,constants,(uint)constants.Length,arrays,random),context);}
}
internal sealed class VoxelFunctions
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int MeshFn(IntPtr context,ulong id,[In] MyVertexFormatVoxelSingleData[] vertices,uint count,uint[] indices,uint indexCount);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ArrayFn(IntPtr context,ulong id,uint width,uint height,uint format,uint srgb,uint layers,uint mips,byte[] data,ulong bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int MaterialFn(IntPtr context,ulong id,byte[] constants,uint count,ulong[] arrays,ulong random);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int StatsFn(IntPtr context,ref NativeVoxelStats stats);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int BuildFn(IntPtr context,ulong id,uint size,uint srgb,ulong[] sources,uint layers);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ApplyFn(IntPtr context,[In] VoxelMeshUpload[] uploads,uint count,[In] ulong[] removes,uint removeCount);
    internal readonly BuildFn Build;internal readonly ApplyFn Apply;
    internal readonly StatsFn Stats;
    internal readonly MeshFn Mesh;internal readonly ArrayFn Array;internal readonly MaterialFn Material;
    internal VoxelFunctions(Func<string,IntPtr> symbol)
    {
        T Get<T>(string name)where T:Delegate=>(T)Marshal.GetDelegateForFunctionPointer(symbol(name),typeof(T));
        Build=Get<BuildFn>("sevk_build_voxel_array");Stats=Get<StatsFn>("sevk_get_voxel_stats");Mesh=Get<MeshFn>("sevk_upload_voxel_mesh");Array=Get<ArrayFn>("sevk_upload_voxel_array");Material=Get<MaterialFn>("sevk_set_voxel_material");Apply=Get<ApplyFn>("sevk_apply_voxel_meshes");
    }
}

[StructLayout(LayoutKind.Sequential,Pack=8)]
internal struct VoxelMeshUpload {public ulong Id;public IntPtr Vertices,Indices;public uint VertexCount,IndexCount;}
[StructLayout(LayoutKind.Sequential,Pack=8)]
public struct NativeVoxelStats {public uint Size,AbiVersion;public ulong Frames,Draws,Meshes,Arrays,Materials;}
