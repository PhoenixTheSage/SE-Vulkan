using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using VRage;
using VRage.Library;
using VRage.Library.Collections;
using VRageMath;
using VRageRender.Voxels;

namespace ClientPlugin.Rendering.Scene;
// Meshing workers own this processor. It never accesses scene state or Vulkan.
// GetData transfers native-array ownership to the cell callback, including failure paths.
public sealed class VulkanVoxelProcessorProvider : IMyVoxelRenderDataProcessorProvider
{
    public IMyVoxelRenderDataProcessor GetRenderDataProcessor(int vertexCount,int indexCount,int partsCount)
        =>new VulkanVoxelProcessor(vertexCount,indexCount,partsCount);
}
// Power-of-two buckets of staging arrays shared by the meshing and foliage workers (net48 has no public ArrayPool).
// Each bucket keeps up to 4 MB of arrays (at least 16): a foliage flush returns hundreds of small arrays at once, and a
// count cap of 16 sent most of them to the collector. The rest go to the collector.
internal static class StagingPool<T>
{
    static readonly ConcurrentBag<T[]>[] buckets=CreateBuckets();
    static ConcurrentBag<T[]>[] CreateBuckets(){var result=new ConcurrentBag<T[]>[31];for(int i=0;i<result.Length;i++)result[i]=new ConcurrentBag<T[]>();return result;}
    static int Bucket(int length){int b=0;while((1<<b)<length)b++;return b;}
    static readonly int ElementBytes=SizeOfElement();static int SizeOfElement(){try{return System.Runtime.InteropServices.Marshal.SizeOf(typeof(T));}catch(ArgumentException){return 64;}}
    public static T[] Rent(int length){int b=Bucket(Math.Max(length,16));if(b>=24)return new T[length];return buckets[b].TryTake(out var array)?array:new T[1<<b];}
    public static void Return(T[] array){int b=Bucket(array.Length);if(b>=24||(1<<b)!=array.Length||buckets[b].Count>=Math.Max(16,(4<<20)/Math.Max(1,ElementBytes<<b)))return;buckets[b].Add(array);}
}
internal sealed class VulkanVoxelArray : NativeArray { public VulkanVoxelArray(int bytes):base(bytes){} }
internal sealed class VulkanVoxelProcessor : IMyVoxelRenderDataProcessor
{
    private readonly MyVertexFormatVoxelSingleData[] vertices;
    private readonly uint[] indices;
    private readonly List<MyVoxelMeshPartIndex> parts=new List<MyVoxelMeshPartIndex>();
    private int vertexOffset,indexOffset;
    private bool disposed;
    // The arrays are only staging for the native copy in GetDataAndDispose, so they are rented and returned there. One
    // per meshed cell was about 1.5 GB of vertex and index arrays over a 1500 m/s planet leg, most of the plugin's
    // allocation. A processor the game abandons leaves its arrays to the collector. SE_VULKAN_VOXEL_PROCESSOR_POOL=0
    // allocates them.
    static readonly bool Pooled=Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_PROCESSOR_POOL")!="0";
    public VulkanVoxelProcessor(int vc,int ic,int pc)
    {
        if(vc<0||ic<0||pc<0||vc>10000000||ic>30000000)throw new ArgumentOutOfRangeException();
        if(Pooled){vertices=StagingPool<MyVertexFormatVoxelSingleData>.Rent(vc);indices=StagingPool<uint>.Rent(ic);capacityVertices=vc;capacityIndices=ic;}
        else{vertices=new MyVertexFormatVoxelSingleData[vc];indices=new uint[ic];capacityVertices=vc;capacityIndices=ic;}
    }
    private readonly int capacityVertices,capacityIndices;
    public unsafe void AddPart(MyList<MyVertexFormatVoxelSingleData> source,ushort* input,int count,MyVoxelMaterialTriple material)
    {
        if(disposed||source==null||count<0||count%3!=0||(count>0&&input==null)||source.Count>capacityVertices-vertexOffset||count>capacityIndices-indexOffset)throw new InvalidOperationException("Invalid voxel processor part.");
        Array.Copy(source.GetInternalArray(),0,vertices,vertexOffset,source.Count);
        for(int i=0;i<count;++i){if(input[i]>=source.Count)throw new ArgumentOutOfRangeException("voxel index");indices[indexOffset+i]=(uint)(vertexOffset+input[i]);}
        parts.Add(new MyVoxelMeshPartIndex{Materials=material,StartIndex=indexOffset,IndexCount=count});vertexOffset+=source.Count;indexOffset+=count;
    }
    public unsafe void GetDataAndDispose(ref MyVoxelRenderCellData data)
    {
        if(disposed)throw new ObjectDisposedException(nameof(VulkanVoxelProcessor));disposed=true;
        NativeArray va=null,ia=null;
        try
        {
            va=new VulkanVoxelArray(checked(vertexOffset*24));ia=new VulkanVoxelArray(checked(indexOffset*4));
            fixed(MyVertexFormatVoxelSingleData* p=vertices)Buffer.MemoryCopy(p,(void*)va.Ptr,va.Size,va.Size);
            fixed(uint* p=indices)Buffer.MemoryCopy(p,(void*)ia.Ptr,ia.Size,ia.Size);
            var bounds=BoundingBox.CreateInvalid();for(int i=0;i<vertexOffset;++i)bounds.Include(vertices[i].Position);
            data.Vertices=va;data.Indices=ia;data.Normals=null;data.Parts=parts.ToArray();data.ShortIndices=false;data.VertexCount=vertexOffset;data.IndexCount=indexOffset;data.CellBounds=bounds;
        }
        catch{va?.Dispose();ia?.Dispose();throw;}
        finally{if(Pooled){StagingPool<MyVertexFormatVoxelSingleData>.Return(vertices);StagingPool<uint>.Return(indices);}}
    }
}
