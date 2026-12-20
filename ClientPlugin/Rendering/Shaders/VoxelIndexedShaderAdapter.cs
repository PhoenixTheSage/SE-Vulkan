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
        // ANOMALY_VELOCITY (a pack's velocity voxel owner) is accepted for the bindless twin only (ApplyVelocity).
        if(!Has("USE_VOXEL_DATA")||Has("USE_SKINNING")||Has("USE_MERGE_INSTANCING")||Has("USE_SIMPLE_INSTANCING")||Has("USE_GENERIC_INSTANCING")||(Has("ANOMALY_VELOCITY")&&!request.VoxelResident))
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
        bool resident=request.VoxelResident;
        if(resident)source=ApplyBindless(source,pixel);
        bool velocity=Has("ANOMALY_VELOCITY")&&vertex;
        if(velocity)source=ApplyVelocity(source);
        string structure=vertex?"VertexStageOutput":Regex.IsMatch(source,@"struct\s+PixelStageInput\b")?"PixelStageInput":Regex.IsMatch(source,@"struct\s+VertexStageOutput\b")?"VertexStageOutput":null;
        if(structure==null)throw new InvalidDataException("Voxel indexed stage has no stage interface to carry the object offset.");
        source=Once(source,@"struct\s+"+structure+@"\s*\{",m=>m.Value+"\n"+Varying+"\n"+(resident?GroupVarying+"\n":""));
        if(vertex){
            // Anomaly's patched stage already takes SV_InstanceID for its instanced branch. Per-draw voxel draws see 0
            // there (one instance, firstInstance 0), so its other reads become 0 and the parameter carries the packing.
            var signature=Regex.Match(source,@"void\s+__vertex_shader\s*\(([^)]*)\)");
            var existing=signature.Success?Regex.Match(signature.Groups[1].Value,@"\buint\s+(\w+)\s*:\s*SV_InstanceID\b"):Match.Empty;
            if(existing.Success){string name=existing.Groups[1].Value;
                source=source.Substring(0,signature.Index)+signature.Value.Replace(existing.Value,"uint sevk_instance:SV_InstanceID")+Regex.Replace(source.Substring(signature.Index+signature.Length),@"\b"+name+@"\b","0u");}
            source=Once(source,@"void\s+__vertex_shader\s*\(([^)]*)\)\s*\{",m=>{
                bool reused=Regex.IsMatch(m.Groups[1].Value,@"\buint\s+sevk_instance\s*:\s*SV_InstanceID\b");
                if(!reused&&Regex.IsMatch(m.Groups[1].Value,@"\bSV_InstanceID\b"))throw new InvalidDataException("Voxel indexed vertex stage reads SV_InstanceID in an unsupported form.");
                return (velocity?VelocityRows:"")+"void __vertex_shader("+m.Groups[1].Value+(reused?"":",uint sevk_instance:SV_InstanceID")+"){\n"+
                    (resident?"uint sevk_at=(sevk_instance&0xFFFFFFu)*16u;output.sevk_group=sevk_instance>>24;":"uint sevk_at=sevk_instance*16u;")+
                    "sevk_voxel_object(sevk_at);"+(velocity?"sevk_voxel_velocity_rows(sevk_at);":"")+"output.sevk_object_at=sevk_at;\n";});
        }
        else source=Once(source,@"void\s+__pixel_shader\s*\(([^)]*)\)\s*\{",m=>m.Value+"\nsevk_voxel_object(input.sevk_object_at);"+(resident?"sevk_group=input.sevk_group;":"")+"\n");
        return source;
    }
    // Resident twin (SE_VULKAN_VOXEL_BINDLESS, contract VoxelResidentMaterials-3): firstInstance carries the object
    // offset / 16 in its low 24 bits and the part's bindless material group in its high 8 bits, so one indirect draw
    // may cross material groups. The group's three texture arrays come from set 3 binding 129 (group * 3 + role; the
    // stock Low arrays are the same arrays, as the per-draw set binds them) and its 30,720-byte VoxelMaterialsConstants
    // block from set 3 binding 6, a 128-entry uniform-buffer array whose entry k is the 30,720 bytes at k * 30,720 (the stock
    // cbuffer layout VulkanVoxelMaterials writes); VerifyMaterials checks the stock block size.
    public const string ResidentContract="VoxelResidentMaterials-3";
    public const int MaterialGroups=128,MaterialBlockBytes=30720,MaterialBytes=240;
    public static string ContractFor(VulkanShaderRequest request)=>request.VoxelResident?(request.Defines!=null&&request.Defines.ContainsKey("ANOMALY_VELOCITY")?VelocityContract:ResidentContract):Contract;
    // Velocity twin (contract VoxelResidentVelocity-1) of a pack's voxel G-buffer owner with Anomaly's velocity contract.
    // The per-draw path gives each draw currToPrev = Prev * Invert(Curr) in b0 space2 (AnomalyPrevRow0-2,
    // AnomalyHasPrevWorld). One indirect draw covers many parts, so native binds one frame entry (AnomalyHasPrevWorld
    // = the frame's motion history) and the vertex stage derives each part's rows from its current Object block and
    // last frame's block at the same offset (set 3 binding 131: the previous slot's object buffer; matching draw
    // signatures keep offsets stable, the same rule as gbuffer_velocity_draw). Voxels are static, so this is DX11's
    // camera-only voxel motion.
    public const string VelocityContract="VoxelResidentVelocity-1";
    private const string VelocityRows="void sevk_voxel_velocity_rows(uint at){\nAnomalyHasPrevWorld=0;AnomalyPrevRow0=float4(1,0,0,0);AnomalyPrevRow1=float4(0,1,0,0);AnomalyPrevRow2=float4(0,0,1,0);\n"+
        "[branch] if(sevk_cb_AnomalyHasPrevWorld!=0){\n"+
        "float3x3 m=float3x3(object_.matrix_row0.xyz,object_.matrix_row1.xyz,object_.matrix_row2.xyz);float3 t=float3(object_.matrix_row0.w,object_.matrix_row1.w,object_.matrix_row2.w);float det=dot(m[0],cross(m[1],m[2]));\n"+
        "[branch] if(abs(det)>1e-12){float3x3 inv=transpose(float3x3(cross(m[1],m[2]),cross(m[2],m[0]),cross(m[0],m[1])))/det;\n"+
        "float4 p0=asfloat(sevk_voxel_previous.Load4(at+48)),p1=asfloat(sevk_voxel_previous.Load4(at+64)),p2=asfloat(sevk_voxel_previous.Load4(at+80));\n"+
        "float3x3 r=mul(float3x3(p0.xyz,p1.xyz,p2.xyz),inv);float3 rt=float3(p0.w,p1.w,p2.w)-mul(r,t);AnomalyPrevRow0=float4(r[0],rt.x);AnomalyPrevRow1=float4(r[1],rt.y);AnomalyPrevRow2=float4(r[2],rt.z);AnomalyHasPrevWorld=1;}}\n}\n";
    private static string ApplyVelocity(string source)
    {
        if(Fields.First(f=>f.Field=="matrix_row0").Offset!=48||Fields.First(f=>f.Field=="matrix_row1").Offset!=64||Fields.First(f=>f.Field=="matrix_row2").Offset!=80)throw new InvalidDataException("Voxel velocity twin row offsets changed.");
        source=Once(source,@"cbuffer\s+AnomalyVelocity\s*:[^{]*\{[^}]*\}\s*;",m=>Regex.Replace(m.Value,@"\b(AnomalyPrevRow[0-2]|AnomalyHasPrevWorld)\b","sevk_cb_$1")+
            "\n[[vk::binding(131,3)]] ByteAddressBuffer sevk_voxel_previous;\nstatic float4 AnomalyPrevRow0,AnomalyPrevRow1,AnomalyPrevRow2;static uint AnomalyHasPrevWorld;\n");
        if(Regex.IsMatch(source,@"\bAnomalyPrev(World|Bones)\s*\["))throw new InvalidDataException("Voxel velocity twin found per-instance history reads.");
        return source;
    }
    private const string GroupVarying="nointerpolation uint sevk_group : SEVK_GROUP;";
    private static string ApplyBindless(string source,bool pixel)
    {
        var textures=new Regex(@"Texture2DArray\s*<\s*float4\s*>\s*(ColorMetal|NormalGloss|Ext)(Low)?\s*:\s*register\s*\(\s*t1[0-5]\s*\)\s*;",RegexOptions.CultureInvariant);
        if(textures.Matches(source).Count!=6)throw new InvalidDataException("Voxel resident twin expects the six stock triplanar array declarations.");
        bool first=true;
        source=textures.Replace(source,_=>{if(!first)return "";first=false;
            return "[[vk::binding(129,3)]] Texture2DArray<float4> sevk_voxel_arrays["+(MaterialGroups*3)+"];\nstatic uint sevk_group;\n";});
        // Uses of the globals (not struct members such as TextureSet.ColorMetal, nor their declarations).
        foreach(var (name,role) in new[]{("ColorMetal",0),("NormalGloss",1),("Ext",2)})
            source=Regex.Replace(source,@"(?<!>\s*)(?<![.\w])"+name+@"(Low)?(?!\w)",_=>"sevk_voxel_arrays[sevk_group*3u+"+role+"u]",RegexOptions.CultureInvariant);
        var constants=new Regex(@"cbuffer\s+VoxelMaterialsConstants\s*:\s*register\s*\(\s*b6\s*\)\s*\{\s*TriplanarMaterialConstants\s+VoxelMaterials\s*\[([^\]]*)\]\s*;\s*\}\s*;?",RegexOptions.CultureInvariant);
        int found=constants.Matches(source).Count;
        if(found!=(pixel?1:0))throw new InvalidDataException("Voxel resident twin found "+found+" VoxelMaterialsConstants blocks.");
        if(!pixel)return source;
        // The stock block, unchanged, as one uniform block per group (set 3 binding 6, the b6 band; 128 descriptors): the same cbuffer
        // packing and the constant path, indexed by the draw's group (dynamically uniform per draw).
        source=constants.Replace(source,m=>"struct SevkVoxelMaterialBlock{TriplanarMaterialConstants entries["+m.Groups[1].Value+"];};\n"+
            "[[vk::binding(6,3)]] ConstantBuffer<SevkVoxelMaterialBlock> sevk_voxel_materials["+MaterialGroups+"];\n",1);
        // VoxelMaterials[expr] -> sevk_voxel_materials[sevk_group].entries[expr].
        var output=new System.Text.StringBuilder(source.Length);int at=0,uses=0;
        var reads=new Regex(@"(?<![.\w])VoxelMaterials\s*\[",RegexOptions.CultureInvariant);
        while(true){
            var m=reads.Match(source,at);if(!m.Success)break;
            output.Append(source,at,m.Index-at).Append("sevk_voxel_materials[sevk_group].entries[");at=m.Index+m.Length;uses++;}
        output.Append(source,at,source.Length-at);
        if(uses==0)throw new InvalidDataException("Voxel resident twin found no VoxelMaterials reads.");
        return output.ToString();
    }
    public static void VerifyMaterials(ShaderMetadata stockPixel)
    {
        var buffer=new ReflectedConstantBuffer(stockPixel,"VoxelMaterialsConstants");
        if(buffer.Bytes.Length!=MaterialBlockBytes)throw new InvalidDataException("VoxelMaterialsConstants is "+buffer.Bytes.Length+" bytes, not "+MaterialBlockBytes+".");
    }
    // The stock module's reflected Object block must have the offsets Apply hard-codes.
    public static void Verify(ShaderMetadata stock)
    {
        var buffer=new ReflectedConstantBuffer(stock,"Object");
        if(buffer.Bytes.Length!=ObjectBytes)throw new InvalidDataException("Voxel Object block is "+buffer.Bytes.Length+" bytes, not "+ObjectBytes+".");
        foreach(var f in Fields){int at=buffer.FloatOffsetOf("object_."+f.Field,f.Count);if(at!=f.Offset)throw new InvalidDataException("Voxel Object field "+f.Field+" moved to "+at+".");}
    }
}
