using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClientPlugin.Rendering.Content;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Shaders;
using VRage;
using VRage.Import;
using VRageMath;
using VRageRender;
using VRageRender.Voxels;

namespace ClientPlugin.Rendering.Scene;
/// <summary>Persistent point streams; stock GS expands/shades grass and pebbles.</summary>
public sealed class VulkanFoliage : IDisposable
{
    private sealed class Material {public int Version;public ulong Color,Normal;public uint Kind;}
    public sealed class Stream {public ulong Mesh;public byte Material;}
    private readonly NativeBackend backend;
    private readonly VulkanTextureCache textures;
    private readonly VulkanVoxelMaterials materials;
    private readonly Dictionary<byte,Material> resident=new Dictionary<byte,Material>();
    private readonly List<NativeFoliageDraw> packets=new List<NativeFoliageDraw>();
    private readonly byte[] table=new byte[4096];
    private ulong next=0x7100000000000000;
    public float Distance=250,Density=1;
    public long GeneratedPoints {get;private set;}
    public VulkanFoliage(NativeBackend backend,VulkanTextureCache textures,VulkanVoxelMaterials materials){this.backend=backend;this.textures=textures;this.materials=materials;}
    public void BeginFrame(){packets.Clear();rawCount=0;}
    // Packets go to native as SevkFoliageDraw bytes written here: a per-layout template of the object constants with
    // only the matrix rows and dither written per draw. About 390 draws a frame each built a reflected buffer by field
    // name (a new array) and were marshalled one by one. SE_VULKAN_FOLIAGE_RAW_PACKETS=0 builds them as before.
    public static bool RawPacketsEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_FOLIAGE_RAW_PACKETS")!="0";
    public const int PacketBytes=168;const int ConstantsAt=40;
    private byte[] raw=new byte[PacketBytes*512];private int rawCount;
    private ShaderMetadata templateLayout;private PacketTemplate template;
    public sealed class PacketTemplate {public byte[] Constants;public WorldConstants.MatrixRows Rows;public int Alpha;}
    public static PacketTemplate Template(ShaderMetadata layout)
    {
        var bytes=WorldConstants.Object(layout,MatrixD.Identity,Vector3.One,Vector3.Zero,1,0);
        if(bytes.Length!=128)throw new InvalidDataException("foliage object constants are not 128 bytes");
        return new PacketTemplate{Constants=bytes,Rows=WorldConstants.ObjectRows(layout),Alpha=new ReflectedConstantBuffer(layout,"Object").OffsetOf("object_.custom_alpha")};
    }
    // Writes packet `index` of `raw` as the SevkFoliageDraw that WorldConstants.Object(layout,matrix,One,Zero,1,dither) would fill.
    public static unsafe void WritePacket(byte[] raw,int index,PacketTemplate template,uint kind,ulong mesh,ulong color,ulong normal,MatrixD matrix,float dither)
    {
        if(raw.Length<(index+1)*PacketBytes)throw new ArgumentException("foliage packet bytes");
        fixed(byte* bytes=raw)fixed(byte* source=template.Constants)
        {
            byte* p=bytes+index*PacketBytes;
            *(uint*)p=PacketBytes;*(uint*)(p+4)=kind;*(ulong*)(p+8)=0;
            *(ulong*)(p+16)=mesh;*(ulong*)(p+24)=color;*(ulong*)(p+32)=normal;
            byte* c=p+ConstantsAt;Buffer.MemoryCopy(source,c,128,128);var rows=template.Rows;
            float* r=(float*)(c+rows.Row0);r[0]=(float)matrix.M11;r[1]=(float)matrix.M21;r[2]=(float)matrix.M31;r[3]=(float)matrix.M41;
            r=(float*)(c+rows.Row1);r[0]=(float)matrix.M12;r[1]=(float)matrix.M22;r[2]=(float)matrix.M32;r[3]=(float)matrix.M42;
            r=(float*)(c+rows.Row2);r[0]=(float)matrix.M13;r[1]=(float)matrix.M23;r[2]=(float)matrix.M33;r[3]=(float)matrix.M43;
            *(float*)(c+template.Alpha)=dither;
        }
    }
    private void AddRaw(Material material,ulong mesh,MatrixD matrix,float dither)
    {
        var layout=backend.EnvironmentLayouts[4];
        if(!ReferenceEquals(layout,templateLayout)){template=Template(layout);templateLayout=layout;}
        if(raw.Length<(rawCount+1)*PacketBytes)Array.Resize(ref raw,raw.Length*2);
        WritePacket(raw,rawCount,template,material.Kind,mesh,material.Color,material.Normal,matrix,dither);
        rawCount++;
    }
    // Set while voxel emission runs on a worker; see VulkanVoxelMaterials.OffOwner.
    internal bool OffOwner;
    internal Action BeforeResourceChange;
    private void PrepareResourceChange()
    {
        if(OffOwner)throw new VulkanVoxels.OwnerThreadRequired();
        BeforeResourceChange?.Invoke();
    }
    // Stream uploads and removals wait here until Flush sends them in one deferrable native call (EndFrame, Clear).
    // Per-stream calls waited for the recording and the cell-emission job each time. A stream uploaded and retired
    // before the flush never reaches native code. Removals keep their order with the draws: the flush runs right
    // before the queue that stops drawing them. SE_VULKAN_FOLIAGE_BATCH=0 restores one call per stream.
    public static bool BatchEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_FOLIAGE_BATCH")!="0";
    private readonly List<(ulong Id,ArraySegment<NativeFoliagePoint> Points)> pendingUploads=new();private readonly Dictionary<ulong,int> pendingAt=new();private readonly List<ulong> pendingRemoves=new();
    public long Flushes {get;private set;}
    public void Flush()
    {
        if(pendingUploads.Count==0&&pendingRemoves.Count==0)return;
        if(OffOwner)throw new VulkanVoxels.OwnerThreadRequired();
        try{backend.ApplyFoliage(pendingUploads,pendingRemoves);Flushes++;}
        finally{foreach(var u in pendingUploads)ReturnPoints(u.Points);pendingUploads.Clear();pendingAt.Clear();pendingRemoves.Clear();}
    }
    public void EndFrame(){Flush();if(RawPacketsEnabled)backend.QueueFoliage(raw,rawCount,table);else backend.QueueFoliage(packets,table);}
    private Material Get(byte id)
    {
        if(resident.TryGetValue(id,out var cached)&&cached.Version==materials.Version)return cached;
        PrepareResourceChange();
        if(cached!=null){backend.RemoveResource(5,cached.Color);backend.RemoveResource(5,cached.Normal);resident.Remove(id);}
        if(!materials.TryGetFoliage(id,out var definition) || definition.Entries==null || definition.Entries.Length==0)throw new InvalidDataException("Foliage definition missing for material "+id);
        if(definition.Entries.Length>256)throw new InvalidDataException("Foliage texture count exceeds atlas limit.");
        var material=new Material{Version=materials.Version,Color=next++,Normal=next++,Kind=definition.Type==MyFoliageType.Grass?0u:1u};
        try{ulong[] cm=definition.Entries.Select(e=>textures.GetTexture(e.ColorAlphaTexture,true)).ToArray(),ng=definition.Entries.Select(e=>textures.GetTexture(e.NormalGlossTexture,false)).ToArray();if(cm.Any(t=>t==0)||ng.Any(t=>t==0))throw new FileNotFoundException("Foliage texture unavailable for material "+id);
            backend.BuildVoxelArray(material.Color,512,true,cm);backend.BuildVoxelArray(material.Normal,512,false,ng);
            var first=definition.Entries[0];int at=id*16;foreach(float f in new[]{first.Size.X,first.Size.Y,first.SizeVariation}){Buffer.BlockCopy(BitConverter.GetBytes(f),0,table,at,4);at+=4;}Buffer.BlockCopy(BitConverter.GetBytes((uint)definition.Entries.Length),0,table,at,4);resident.Add(id,material);return material;
        }catch{backend.RemoveResource(5,material.Color);backend.RemoveResource(5,material.Normal);throw;}
    }
    // Point generation only: reads the part geometry and the material definitions, touches no renderer state,
    // so many parts can run on workers while the owner thread waits. Null for a slot with no foliage.
    // The slots' points are pooled arrays (SE_VULKAN_FOLIAGE_POINT_POOL=0 allocates exact arrays): they live only until the
    // upload batch copies them into its staging, and an exact array per slot was about 100 MB per 1500 m/s leg, most of
    // it on the large object heap. A prepared set dropped without uploading leaves its arrays to the collector.
    static readonly bool PointPool=Environment.GetEnvironmentVariable("SE_VULKAN_FOLIAGE_POINT_POOL")!="0";
    static NativeFoliagePoint[] Exact(ArraySegment<NativeFoliagePoint> points){if(points.Array==null)return Array.Empty<NativeFoliagePoint>();if(points.Offset==0&&points.Count==points.Array.Length)return points.Array;var exact=new NativeFoliagePoint[points.Count];Array.Copy(points.Array,points.Offset,exact,0,points.Count);return exact;}
    static void ReturnPoints(ArraySegment<NativeFoliagePoint> points){if(PointPool&&points.Array!=null&&points.Count>0)StagingPool<NativeFoliagePoint>.Return(points.Array);}
    public unsafe ArraySegment<NativeFoliagePoint>[] Points(VoxelGeometry geometry,MyVoxelMaterialTriple triple,int lod,MatrixD actor)
    {
        var result=new ArraySegment<NativeFoliagePoint>[3];byte[] ids={triple.I0,triple.I1,triple.I2};
        for(int slot=0;slot<3;++slot){byte id=ids[slot];if(id==255 || !materials.TryGetFoliage(id,out var definition) || !(definition.Density>0) || (definition.Entries==null || definition.Entries.Length==0))continue;
            result[slot]=GeneratePointsInto(geometry.Vertices,geometry.Indices,geometry.IndexCount,slot,id,definition.Density*Density/(1<<lod),1<<lod,actor,PointPool);}
        return result;
    }
    public List<Stream> Generate(VoxelGeometry geometry,MyVoxelMaterialTriple triple,int lod,MatrixD actor,ArraySegment<NativeFoliagePoint>[] prepared=null)
    {
        var streams=new List<Stream>();
        try{var all=prepared??Points(geometry,triple,lod,actor);byte[] ids={triple.I0,triple.I1,triple.I2};for(int slot=0;slot<3;++slot){byte id=ids[slot];var points=all[slot];
            if(points.Array==null||points.Count==0)continue;var stream=new Stream{Mesh=next++,Material=id};if(BatchEnabled){if(OffOwner)throw new VulkanVoxels.OwnerThreadRequired();pendingAt[stream.Mesh]=pendingUploads.Count;pendingUploads.Add((stream.Mesh,points));}else{PrepareResourceChange();backend.UploadFoliage(stream.Mesh,Exact(points));ReturnPoints(points);}streams.Add(stream);GeneratedPoints+=points.Count;
        }return streams;}catch{Retire(streams);throw;}
    }
    public void Draw(List<Stream> streams,MatrixD matrix,float dither)
    {
        foreach(var stream in streams){var material=Get(stream.Material);if(RawPacketsEnabled){AddRaw(material,stream.Mesh,matrix,dither);continue;}packets.Add(new NativeFoliageDraw{Size=168,Kind=material.Kind,Mesh=stream.Mesh,Color=material.Color,Normal=material.Normal,Constants=Shaders.WorldConstants.Object(backend.EnvironmentLayouts[4],matrix,Vector3.One,Vector3.Zero,1,dither)});}
    }
    public void Retire(List<Stream> streams)
    {
        if(streams==null||streams.Count==0)return;
        if(!BatchEnabled){PrepareResourceChange();foreach(var stream in streams)backend.RemoveResource(3,stream.Mesh);streams.Clear();return;}
        if(OffOwner)throw new VulkanVoxels.OwnerThreadRequired();
        foreach(var stream in streams){if(pendingAt.TryGetValue(stream.Mesh,out int at)){ReturnPoints(pendingUploads[at].Points);pendingUploads[at]=(stream.Mesh,default);pendingAt.Remove(stream.Mesh);}else pendingRemoves.Add(stream.Mesh);}
        streams.Clear();
    }
    public void Clear(){Flush();packets.Clear();rawCount=0;foreach(var m in resident.Values){backend.RemoveResource(5,m.Color);backend.RemoveResource(5,m.Normal);}resident.Clear();Array.Clear(table,0,table.Length);}
    public void Dispose()=>Clear();
    // Source: FoliageStreaming.hlsl. Copy triangle distribution and Park-Miller
    // sequence once per replacement, avoiding Vulkan transform-feedback extensions.
    public static unsafe NativeFoliagePoint[] GeneratePoints(MyVertexFormatVoxelSingleData[] vertices,uint[] indices,int slot,byte material,float density,float scale,MatrixD rotation)
    {
        foreach(uint index in indices)if(index>=(uint)vertices.Length)throw new IndexOutOfRangeException("foliage vertex index");
        fixed(MyVertexFormatVoxelSingleData* v=vertices)fixed(uint* i=indices)return GeneratePoints(v,i,indices.Length,slot,material,density,scale,rotation);
    }
    // Indices are validated against the vertex count when the part geometry is prepared.
    public static unsafe NativeFoliagePoint[] GeneratePoints(MyVertexFormatVoxelSingleData* vertices,uint* indices,int indexCount,int slot,byte material,float density,float scale,MatrixD rotation)
        =>Exact(GeneratePointsInto(vertices,indices,indexCount,slot,material,density,scale,rotation,false));
    static unsafe ArraySegment<NativeFoliagePoint> GeneratePointsInto(MyVertexFormatVoxelSingleData* vertices,uint* indices,int indexCount,int slot,byte material,float density,float scale,MatrixD rotation,bool pooled)
    {
        var result=pointScratch??=new List<NativeFoliagePoint>(4096);result.Clear();
        unchecked{for(int i=0;i+2<indexCount;i+=3){var a=vertices[indices[i]];var b=vertices[indices[i+1]];var c=vertices[indices[i+2]];Vector3 p0=a.Position*scale,p1=b.Position*scale,p2=c.Position*scale;
            float weight=(((a.Material.PackedValue>>24)==slot?1:0)+((b.Material.PackedValue>>24)==slot?1:0)+((c.Material.PackedValue>>24)==slot?1:0))/3f;
            if(weight==0)continue;uint Seed(float v)=> (uint)(v*10+.5f);uint seed=Seed(p0.X)^(Seed(p1.X)*10)^(Seed(p2.X)*1000)^Seed(p0.Y)^(Seed(p1.Y)*10)^(Seed(p2.Y)*1000)^Seed(p0.Z)^(Seed(p1.Z)*10)^(Seed(p2.Z)*1000)^material;
            var random=new StockRandom(0x12345678^seed);float spawn=Vector3.Cross(p1-p0,p2-p0).Length()*.5f*density*weight;int count=Math.Min(24,(int)spawn+(random.Float()<spawn-(float)Math.Floor(spawn)?1:0));
            Vector3 normal=Vector3.Normalize(VF_Packer.UnpackNormal(a.PackedNormal)+VF_Packer.UnpackNormal(b.PackedNormal)+VF_Packer.UnpackNormal(c.PackedNormal));normal=Vector3.Normalize(Vector3.TransformNormal(normal,(Matrix)rotation));uint packed=(uint)((normal.X*.5f+.5f)*255)|(((uint)((normal.Z*.5f+.5f)*127)|(normal.Y>0?128u:0))<<8);
            for(int point=0;point<count;++point){float r1=random.Float(),r2=random.Float(),root=(float)Math.Sqrt(r1);uint r=random.Int();Vector3 p=(1-root)*p0+(1-r2)*root*p1+r2*root*p2;result.Add(new NativeFoliagePoint{X=p.X,Y=p.Y,Z=p.Z,NormalSeedMaterial=packed|((r&255)<<16)|((uint)material<<24)});if(result.Count>4000000)throw new InvalidDataException("Foliage cell exceeds four million point limit.");}
        }}if(result.Count==0)return default;var points=pooled?StagingPool<NativeFoliagePoint>.Rent(result.Count):new NativeFoliagePoint[result.Count];result.CopyTo(points);return new ArraySegment<NativeFoliagePoint>(points,0,result.Count);
    }
    [ThreadStatic]static List<NativeFoliagePoint> pointScratch;
    private struct StockRandom
    {
        private int seed;
        public StockRandom(uint initial){seed=unchecked((int)initial);Cycle();}
        private void Cycle(){unchecked{seed^=123459876;int k=(int)((uint)seed/127773u);seed=(int)(16807*((uint)seed-(uint)k*127773u)-2836*(uint)k);if(seed<0)seed+=2147483647;seed^=123459876;}}
        public float Float(){Cycle();return (1f/2147483647)*seed;}
        public uint Int(){Cycle();return unchecked((uint)seed);}
    }
}
