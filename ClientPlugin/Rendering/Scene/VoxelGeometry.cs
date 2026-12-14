using System;
using System.Runtime.InteropServices;
using System.Threading;
using VRage;
using VRageRender;

namespace ClientPlugin.Rendering.Scene;
/// <summary>
/// One voxel part's CPU-side geometry, on the native heap. Fast flight streams thousands of cells a second;
/// as managed arrays their geometry lived as long as the cell (foliage reads it later), was promoted out of
/// gen 0 and made gen-1/gen-2 collections expensive. Native memory keeps it out of the GC entirely.
/// The owner disposes it when the part retires; the finalizer only covers a missed release.
/// </summary>
public sealed unsafe class VoxelGeometry : IDisposable
{
    IntPtr vertices,indices;
    static long liveBytes,liveCount;
    public int VertexCount {get;}
    public int IndexCount {get;}
    public MyVertexFormatVoxelSingleData* Vertices=>(MyVertexFormatVoxelSingleData*)vertices;
    public uint* Indices=>(uint*)indices;
    public bool Disposed=>vertices==IntPtr.Zero;
    // The deferred mesh batch that uploaded it (0: none); native reads the memory until that batch applies.
    internal ulong BatchSequence;
    long Bytes=>VertexCount*24L+IndexCount*4L;
    /// <summary>Native bytes and instances currently held by undisposed geometry (diagnostics and tests).</summary>
    public static long LiveBytes=>Interlocked.Read(ref liveBytes);
    public static long LiveCount=>Interlocked.Read(ref liveCount);
    public VoxelGeometry(int vertexCount,int indexCount)
    {
        if(vertexCount<0||indexCount<0)throw new ArgumentOutOfRangeException();
        VertexCount=vertexCount;IndexCount=indexCount;
        vertices=Marshal.AllocHGlobal((IntPtr)Math.Max(1L,vertexCount*24L));
        try{indices=Marshal.AllocHGlobal((IntPtr)Math.Max(1L,indexCount*4L));}catch{Marshal.FreeHGlobal(vertices);vertices=IntPtr.Zero;throw;}
        Interlocked.Add(ref liveBytes,Bytes);Interlocked.Increment(ref liveCount);
    }
    public static VoxelGeometry From(MyVertexFormatVoxelSingleData[] vertices,uint[] indices)
    {
        var g=new VoxelGeometry(vertices.Length,indices.Length);
        fixed(MyVertexFormatVoxelSingleData* v=vertices)Buffer.MemoryCopy(v,g.Vertices,vertices.Length*24L,vertices.Length*24L);
        fixed(uint* i=indices)Buffer.MemoryCopy(i,g.Indices,indices.Length*4L,indices.Length*4L);
        return g;
    }
    public MyVertexFormatVoxelSingleData[] CopyVertices(){var r=new MyVertexFormatVoxelSingleData[VertexCount];fixed(MyVertexFormatVoxelSingleData* p=r)Buffer.MemoryCopy(Vertices,p,r.Length*24L,r.Length*24L);return r;}
    public uint[] CopyIndices(){var r=new uint[IndexCount];fixed(uint* p=r)Buffer.MemoryCopy(Indices,p,r.Length*4L,r.Length*4L);return r;}
    public void Dispose(){Free();GC.SuppressFinalize(this);}
    ~VoxelGeometry()=>Free();
    void Free()
    {
        var v=Interlocked.Exchange(ref vertices,IntPtr.Zero);if(v==IntPtr.Zero)return;
        Marshal.FreeHGlobal(v);Marshal.FreeHGlobal(indices);indices=IntPtr.Zero;
        Interlocked.Add(ref liveBytes,-Bytes);Interlocked.Decrement(ref liveCount);
    }
}
