using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ClientPlugin.Rendering.Shaders;

// Voxel draw-index twin (SE_VULKAN_VOXEL_INDEXED): the stock voxel Object block (b2, one dynamic uniform offset per
// draw) becomes a read from the frame's object storage buffer (set 3, binding 128: the t0 register band), so consecutive cells of one material can share one
// indirect draw. The byte offset arrives as the draw's firstInstance (in 16-byte units): with instanceCount 1,
// SV_InstanceID is the InstanceIndex, which includes firstInstance (no -fvk-support-nonzero-base-instance). The pixel
// stage receives the offset as a flat varying. Only addressing changes; the material, depth and lighting math stay
// stock. The offsets below are the cbuffer packing of Template.hlsli's USE_VOXEL_DATA ObjectConstants; registration
// checks them against the stock module's reflected Object block (VoxelIndexedShaderAdapter.Verify).
public static class VoxelIndexedShaderAdapter
{
    public const string Contract="VoxelIndexedObjects-1";
    public const int ObjectBytes=144;
    // Field, byte offset, float/uint count: the reflected stock layout must match (Verify).
    internal static readonly (string Field,int Offset,int Count)[] Fields={
        ("voxelLodSize",0,1),("voxel_offset",4,3),("spherizeCenter",16,3),("spherizeTo",28,1),("spherizeStart",32,1),("voxel_scale",36,3),
        ("matrix_row0",48,4),("matrix_row1",64,4),("matrix_row2",80,4),("color_mul",112,3),("emissive",124,1),("custom_alpha",128,2)};
    private const string Varying="nointerpolation uint sevk_object_at : SEVK_OBJECT;";
    private static string Once(string source,string pattern,Func<Match,string> replacement)
    {
        var regex=new Regex(pattern,RegexOptions.Singleline|RegexOptions.CultureInvariant);
        if(regex.Matches(source).Count!=1)throw new InvalidDataException("Voxel indexed stock anchor changed: "+pattern);
        return regex.Replace(source,m=>replacement(m),1);
    }
    public static string Apply(string source,VulkanShaderRequest request,List<ShaderDependency> dependencies)
    {
        if(!request.VoxelIndexed)return source;
        if(request.GpuOpaque||request.HbaoNegativeBorder||request.VoxelIndexedBaseModule==null||!Regex.IsMatch(request.VoxelIndexedBaseModule,"^[0-9a-f]{64}$")||request.VoxelIndexedBaseDependencies==null)
            throw new InvalidDataException("Voxel indexed derivation needs an authenticated stock module and source dependency set.");
        var expected=request.VoxelIndexedBaseDependencies.ToDictionary(d=>d.Path,d=>d.Sha256,StringComparer.Ordinal);
        if(dependencies.Any(d=>!expected.TryGetValue(d.Path,out string hash)||hash!=d.Sha256))
            throw new InvalidDataException("Voxel indexed stock source differs from its authenticated catalog snapshot.");
        bool Has(string name)=>request.Defines.ContainsKey(name);
        if(!Has("USE_VOXEL_DATA")||Has("USE_SKINNING")||Has("USE_MERGE_INSTANCING")||Has("USE_SIMPLE_INSTANCING")||Has("USE_GENERIC_INSTANCING")||Has("ANOMALY_VELOCITY"))
            throw new InvalidDataException("Unsupported voxel indexed source contract; retain the per-draw path.");
        bool vertex=request.EntryPoint=="__vertex_shader",pixel=request.EntryPoint=="__pixel_shader";
        if(!vertex&&!pixel)throw new InvalidDataException("Voxel indexed adaptation only accepts stock geometry vertex/pixel stages.");
        string Load(string field,int offset,int count){
            string at=offset==0?"at":"at+"+offset;
            return "object_."+field+"=asfloat(sevk_voxel_objects.Load"+(count==1?"":count.ToString())+"("+at+"));";
        }
        string header="\n[[vk::binding(128,3)]] ByteAddressBuffer sevk_voxel_objects;\nstatic ObjectConstants object_;\nvoid sevk_voxel_object(uint at){\n"+
            string.Concat(Fields.Select(f=>Load(f.Field,f.Offset,f.Count)))+
            "object_.key_color=asfloat(sevk_voxel_objects.Load3(at+96));object_.LOD=sevk_voxel_objects.Load(at+108);"+
            "object_.depth_bias=sevk_voxel_objects.Load(at+136);object_.material_flags=sevk_voxel_objects.Load(at+140);\n}\n";
        source=Once(source,@"cbuffer\s+Object\s*:\s*register\s*\(\s*b2\s*\)\s*\{\s*ObjectConstants\s+object_\s*;\s*\}\s*;",_=>header);
        string structure=vertex?"VertexStageOutput":Regex.IsMatch(source,@"struct\s+PixelStageInput\b")?"PixelStageInput":Regex.IsMatch(source,@"struct\s+VertexStageOutput\b")?"VertexStageOutput":null;
        if(structure==null)throw new InvalidDataException("Voxel indexed stage has no stage interface to carry the object offset.");
        source=Once(source,@"struct\s+"+structure+@"\s*\{",m=>m.Value+"\n"+Varying+"\n");
        if(vertex)source=Once(source,@"void\s+__vertex_shader\s*\(([^)]*)\)\s*\{",m=>{
            if(Regex.IsMatch(m.Groups[1].Value,@"\bSV_InstanceID\b"))throw new InvalidDataException("Voxel indexed vertex stage already reads SV_InstanceID.");
            return "void __vertex_shader("+m.Groups[1].Value+",uint sevk_instance:SV_InstanceID){\nuint sevk_at=sevk_instance*16u;sevk_voxel_object(sevk_at);output.sevk_object_at=sevk_at;\n";});
        else source=Once(source,@"void\s+__pixel_shader\s*\(([^)]*)\)\s*\{",m=>m.Value+"\nsevk_voxel_object(input.sevk_object_at);\n");
        return source;
    }
    // The stock module's reflected Object block must have the offsets Apply hard-codes.
    public static void Verify(ShaderMetadata stock)
    {
        var buffer=new ReflectedConstantBuffer(stock,"Object");
        if(buffer.Bytes.Length!=ObjectBytes)throw new InvalidDataException("Voxel Object block is "+buffer.Bytes.Length+" bytes, not "+ObjectBytes+".");
        foreach(var f in Fields){int at=buffer.FloatOffsetOf("object_."+f.Field,f.Count);if(at!=f.Offset)throw new InvalidDataException("Voxel Object field "+f.Field+" moved to "+at+".");}
    }
}
