using System.Text.Json;
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using ClientPlugin.Rendering.Shaders;
string content=Path.GetFullPath(args.Length>0?args[0]:"T:/SteamLibrary/steamapps/common/SpaceEngineers/Content/Shaders"),output=Path.GetFullPath("TestResults/GpuOpaqueStockShaders");Directory.CreateDirectory(output);
var library=new VulkanShaderLibrary(Path.GetFullPath("Assets/Shaders/Vanilla"),content);
using var compiler=VulkanShaderCompiler.CreateBundled(Path.Combine(output,"Cache"));using var batch=compiler.CreateBatch(content);
var results=new List<object>();
// --voxel-indexed: the voxel G-buffer draw-index twins (20, 21) of every quality tier read the Object block from set 3
// binding 128 and carry its offset to the pixel stage, and the stock layout has the offsets the adapter hard-codes.
// --voxel-resident: the bindless twins additionally read material arrays (set 3 binding 129) and the material
// constants (binding 130) instead of set 0's 6 and 138-143, and carry the material group to the pixel stage.
if(args.Contains("--voxel-indexed")||args.Contains("--voxel-resident")){bool resident=args.Contains("--voxel-resident");
    var tiers=new[]{VoxelShaderVariants.Materials}.Concat(VoxelShaderVariants.Quality).ToArray();int stages=0;
    foreach(var tier in tiers)foreach(var spec in tier.Where(t=>t.Id==20||t.Id==21)){
        VoxelIndexedShaderAdapter.Verify(library.Load(spec.Vertex).Layout);if(resident)VoxelIndexedShaderAdapter.VerifyMaterials(library.Load(spec.Pixel).Layout);
        foreach(var (variant,stage) in new[]{(spec.Vertex,"Vertex"),(spec.Pixel,"Pixel")}){
            var request=library.VoxelIndexedRequest(variant,resident);var result=batch.Compile(request);var m=result.Metadata;
            if(m.SourceTransform!=VoxelIndexedShaderAdapter.ContractFor(request)||m.BaseSpirvSha256!=request.VoxelIndexedBaseModule)throw new Exception("voxel indexed provenance missing");
            if(m.Descriptors.Any(d=>d.Set==0&&d.Binding==2))throw new Exception($"{spec.Id} {stage} still binds the Object uniform block");
            if(!m.Descriptors.Any(d=>d.Set==3&&d.Binding==128))throw new Exception($"{spec.Id} {stage} lacks the set 3 object buffer");
            if(m.Descriptors.Any(d=>d.Set!=0&&d.Set!=3))throw new Exception($"{spec.Id} {stage} binds outside sets 0 and 3");
            var stock=library.Load(variant).Layout;
            var extra=m.Descriptors.Where(d=>d.Set==0).Select(d=>d.Binding).Except(stock.Descriptors.Where(d=>d.Set==0).Select(d=>d.Binding)).ToArray();
            if(extra.Length>0)throw new Exception($"{spec.Id} {stage} binds set 0 resources the stock module does not: {string.Join(",",extra)}");
            bool flat=m.Interface.Any(i=>i.Name.EndsWith("SEVK_OBJECT")&&i.Direction==(stage=="Vertex"?"Output":"Input")&&i.Flat);
            if(!flat)throw new Exception($"{spec.Id} {stage} lacks the flat SEVK_OBJECT varying");
            if(resident){bool group=m.Interface.Any(i=>i.Name.EndsWith("SEVK_GROUP")&&i.Direction==(stage=="Vertex"?"Output":"Input")&&i.Flat);if(!group)throw new Exception($"{spec.Id} {stage} lacks the flat SEVK_GROUP varying");
                if(stage=="Pixel"){if(m.Descriptors.Any(d=>d.Set==0&&(d.Binding==6||(d.Binding>=138&&d.Binding<=143))))throw new Exception($"{spec.Id} pixel still reads per-draw voxel materials");
                    if(!m.Descriptors.Any(d=>d.Set==3&&d.Binding==129)||!m.Descriptors.Any(d=>d.Set==3&&d.Binding==6&&d.DescriptorType=="UniformBuffer"&&d.DescriptorCount==128))throw new Exception($"{spec.Id} pixel lacks the bindless material bindings");}}
            Console.WriteLine($"PASS voxel {(resident?"resident":"indexed")} {spec.Id} {stage} {variant.Substring(0,8)} set3 objects, flat offset");stages++;}}
    batch.VerifyBatchToolchain();Console.WriteLine($"Validated {stages} voxel indexed stages");return;
}
var work=NativePassShaderVariants.Materials.SelectMany(s=>new[]{(Kind:"NEW",s.Id,Stage:"Vertex",Variant:s.Vertex),(Kind:"NEW",s.Id,Stage:"Pixel",Variant:s.Pixel)})
    .Concat(WorldShaderVariants.Materials.Where(s=>new uint[]{0,2,3,4,5,7,8,32,34,35,36,37,39,40}.Contains(s.Id)).SelectMany(s=>new[]{(Kind:"OLD",s.Id,Stage:"Vertex",Variant:s.Vertex),(Kind:"OLD",s.Id,Stage:"Pixel",Variant:s.Pixel)})).ToArray();
if(args.Length>1&&args[1]=="first")work=work.Take(2).ToArray();
foreach(var item in work){
    var request=library.GpuOpaqueRequest(item.Variant);var result=batch.Compile(request);
    if(result.Metadata.SourceTransform!=GpuOpaqueShaderAdapter.Contract||result.Metadata.BaseSpirvSha256!=request.GpuOpaqueBaseModule)throw new Exception("Derived source provenance missing");
    var descriptors=result.Metadata.Descriptors;
    if(descriptors.Any(d=>d.Set>1))throw new Exception("Indexed stock descriptor set exceeded contract");
    if(item.Stage=="Vertex"&&result.Metadata.Interface.Any(i=>i.Direction=="Input"&&new[]{"TEXCOORD1","TEXCOORD2","TEXCOORD3","TEXCOORD4","TEXCOORD5","TEXCOORD6","TEXCOORD7","TEXCOORD8","TEXCOORD9","TEXCOORD10"}.Contains(i.Name.Split('.').Last())))throw new Exception("Indexed stock variant still consumes CPU instance attributes: "+item+" "+string.Join(",",result.Metadata.Interface.Where(i=>i.Direction=="Input").Select(i=>i.Name+":"+i.Type)));
    if(args.Contains("--generation"))
    {
        string relative=Path.GetRelativePath(content,request.SourcePath).Replace('\\','/');
        byte[] bytes=System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(request.SourcePath)+"\n// captured pack source generation fixture\n");
        var generation=library.CaptureSourceGeneration("gpu-owned-generation-fixture",new Dictionary<string,byte[]>{{relative,bytes}});
        var derivedRequest=library.DerivedRequest(item.Variant,generation);
        derivedRequest.GpuOpaque=true;derivedRequest.GpuOpaqueBaseModule=request.GpuOpaqueBaseModule;derivedRequest.GpuOpaqueBaseDependencies=request.GpuOpaqueBaseDependencies;
        var derived=compiler.Compile(derivedRequest);
        if(derived.Metadata.SourceTransform!=GpuOpaqueShaderAdapter.Contract || derived.Metadata.BaseSpirvSha256!=request.GpuOpaqueBaseModule || derived.Metadata.SourceGenerationSha256!=generation.Fingerprint ||
            JsonSerializer.Serialize(derived.Metadata.Descriptors)!=JsonSerializer.Serialize(result.Metadata.Descriptors) || JsonSerializer.Serialize(derived.Metadata.Interface)!=JsonSerializer.Serialize(result.Metadata.Interface))
            throw new Exception("Captured source generation changed the GPU-owned resource/interface contract or lost stock provenance");
        if(derived.Metadata.CacheKey==result.Metadata.CacheKey)throw new Exception("Captured source generation reused the stock generation cache identity");
        Console.WriteLine($"PASS {item.Kind} {item.Id} {item.Stage} captured active-source generation retains stock provenance and indexed interfaces; same SPIR-V={derived.Metadata.SpirvSha256==result.Metadata.SpirvSha256}");
    }
    results.Add(new{item.Kind,item.Id,item.Stage,item.Variant,result.SpirvPath,result.MetadataPath,result.Metadata.SpirvSha256,result.Metadata.BaseSpirvSha256,result.Metadata.SourceTransform,result.Metadata.Capabilities,Descriptors=descriptors,Interface=result.Metadata.Interface});
    Console.WriteLine($"PASS {item.Kind} {item.Id} {item.Stage} authenticated indexed stock inputs");
}
batch.VerifyBatchToolchain();File.WriteAllText(Path.Combine(output,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine($"Validated {results.Count} authenticated GPU opaque shader stages; raster parity pending");
