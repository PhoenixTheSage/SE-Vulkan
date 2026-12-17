using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using ClientPlugin.Rendering.Interop;

namespace ClientPlugin.Rendering.Content;

// Active MWM material/depth/probe/highlight shaders consume vertex attributes;
// the SV_VertexID lookup path is guarded by USE_MERGE_INSTANCING, which this
// renderer does not use. Preserve every attribute and the complete index order.
public static class WorldMeshGeometry
{
    public static unsafe void Compact(NativeWorldVertex[] source,uint[] original,out NativeWorldVertex[] vertices,out uint[] indices)
    {
        if(source==null || original==null)throw new ArgumentNullException("World geometry is required.");
        indices=(uint[])original.Clone();var target=new NativeWorldVertex[source.Length];int used;
        fixed(NativeWorldVertex* s=source)fixed(NativeWorldVertex* t=target)fixed(uint* i=indices)used=CompactInto(s,source.Length,i,indices.Length,t);
        vertices=new NativeWorldVertex[used];Array.Copy(target,vertices,used);
    }
    // Model loads compact in native memory (VulkanModelCache): the managed source, remap and growing list were
    // per-load garbage. Vertices are kept in first-use order and indices rewritten in place, as Compact always did.
    // target holds sourceCount vertices; returns the number used.
    public static unsafe int CompactInto(NativeWorldVertex* source,int sourceCount,uint* indices,int indexCount,NativeWorldVertex* target)
    {
        if(sourceCount==0){if(indexCount!=0)throw new InvalidDataException("World part index outside source vertices.");return 0;}
        var map=(int*)Marshal.AllocHGlobal(checked(sourceCount*4));
        try
        {
            for(int i=0;i<sourceCount;i++)map[i]=-1;int used=0;
            for(int i=0;i<indexCount;i++)
            {
                uint old=indices[i];if(old>=(uint)sourceCount)throw new InvalidDataException("World part index outside source vertices.");
                int next=map[old];if(next<0){next=map[old]=used;target[used++]=source[old];}
                indices[i]=(uint)next;
            }
            return used;
        }
        finally{Marshal.FreeHGlobal((IntPtr)map);}
    }
}
public struct GeometryStorageStats
{
    public bool Compacted;
    public long ExpandedBaseVertexBytes,UploadedBaseVertexBytes,BaseIndexBytes,SkinVertexBytes,SkinIndexBytes;
    public string Scope=>"Logical current MWM/runtime geometry buffer bytes; excludes allocation overhead, terrain, textures and retired GPU resources.";
}
