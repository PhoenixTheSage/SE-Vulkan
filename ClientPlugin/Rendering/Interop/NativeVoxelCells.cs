using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ClientPlugin.Rendering.Interop;

[StructLayout(LayoutKind.Sequential,Pack=4)] public struct NativeVoxelLayout {public uint Size,Bytes,Lod,Offset,Scale,Radius,Start,Center,Row0,Row1,Row2,Color,Emissive,Alpha,Reserved0,Reserved1;}
[StructLayout(LayoutKind.Sequential,Pack=8)] public struct NativeVoxelCommit {public ulong Handle;public uint PartOffset,PartCount;}
[StructLayout(LayoutKind.Sequential,Pack=8)] public struct NativeVoxelPart {public ulong Recipe;public uint Layout,Reserved;}
[StructLayout(LayoutKind.Sequential,Pack=8)] public unsafe struct NativeVoxelRecord
{
    public ulong Handle;public fixed float Rows[12];
    public float OffsetX,OffsetY,OffsetZ,Lod,Scale,Dither,SpherizeRadius,SpherizeStart;
    public float CenterX,CenterY,CenterZ,OriginX,OriginY,OriginZ,Radius;
    public uint Flags,Cascades,Reserved;
}
[StructLayout(LayoutKind.Sequential,Pack=8)] public struct NativeVoxelCellStats {public uint Size,Cells,Parts,Records,Draws,Stale,Frames,Reserved;public ulong ObjectBytes,DrawsTotal,StaleTotal,MeshBatches,MeshUploads,MeshRemoves,MeshSettleNs,MeshUploadNs,MeshRemoveNs,RecipeBatches,RecipeCount,RecipeNs,RecipeValidateNs,RemoveInvalidateNs,RemoveCollectNs;}

// Resident voxel cells (se_voxel_cells.h). Stage A commits changed cells and adds one record per drawn cell to the
// frame's emission; stage B queues both right after the world queue, before the cell emission that appends the
// voxel draws. Commits stay queued until a world queue takes them (a frame without one keeps them for the next);
// records belong to their frame.
public sealed partial class NativeBackend
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int VoxelLayoutFn(IntPtr context,uint layout,ref NativeVoxelLayout value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int VoxelQueueFn(IntPtr context,IntPtr commits,uint commitCount,IntPtr parts,uint partCount,IntPtr records,uint recordCount);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int VoxelStatsFn(IntPtr context,ref NativeVoxelCellStats stats);
    VoxelLayoutFn voxelLayout;VoxelQueueFn voxelQueue;VoxelStatsFn voxelStats;int voxelCellsProbe;
    // Needs the recipe blob queue (the path that emits cells) and a native library with the exports.
    public bool VoxelCellsAvailable
    {
        get
        {
            if(!WorldRecipesEnabled||!RetainedSubmissionEnabled||ObjectRetentionEnabled)return false;
            if(voxelCellsProbe==0){try{voxelQueue=(VoxelQueueFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_voxel_cells_queue"),typeof(VoxelQueueFn));
                    voxelLayout=(VoxelLayoutFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_voxel_layout"),typeof(VoxelLayoutFn));
                    voxelStats=(VoxelStatsFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_voxel_cells_stats"),typeof(VoxelStatsFn));voxelCellsProbe=1;}
                catch(EntryPointNotFoundException){voxelCellsProbe=-1;}}
            return voxelCellsProbe>0;
        }
    }
    public void SetVoxelLayout(uint layout,NativeVoxelLayout value){value.Bytes=value.Size;Check(voxelLayout(context,layout,ref value),context);}
    public NativeVoxelCellStats GetVoxelCellStats(){var stats=new NativeVoxelCellStats{Size=152};if(VoxelCellsAvailable)Check(voxelStats(context,ref stats),context);return stats;}
    readonly List<NativeVoxelCommit> voxelCommits=new();readonly List<NativeVoxelPart> voxelParts=new();NativeVoxelCommit[] commitArray=Array.Empty<NativeVoxelCommit>();NativeVoxelPart[] partArray=Array.Empty<NativeVoxelPart>();
    public void CommitVoxelCell(ulong handle,List<NativeVoxelPart> parts)
    {
        if(handle==0||parts.Count==0)throw new ArgumentException("A voxel cell commit needs a handle and parts.");
        voxelCommits.Add(new NativeVoxelCommit{Handle=handle,PartOffset=(uint)voxelParts.Count,PartCount=(uint)parts.Count});voxelParts.AddRange(parts);
    }
    public void RemoveVoxelCell(ulong handle){if(handle!=0)voxelCommits.Add(new NativeVoxelCommit{Handle=handle});}
    public ref NativeVoxelRecord AddVoxelRecord()
    {
        var e=E;if(e.VoxelRecordCount==e.VoxelRecords.Length)Array.Resize(ref e.VoxelRecords,Math.Max(256,e.VoxelRecords.Length*2));
        ref var record=ref e.VoxelRecords[e.VoxelRecordCount++];record=default;return ref record;
    }
    bool voxelEmissionPending;
    // Stage B, after the world queue and before the stage report (the next stage A commits only after it).
    unsafe void QueueVoxelCells()
    {
        var e=E;int records=e.VoxelRecordCount;e.VoxelRecordCount=0;
        if(voxelCommits.Count==0&&records==0||voxelQueue==null)return;
        // Copied into arrays: net48 has no span over a List.
        if(commitArray.Length<voxelCommits.Count)commitArray=new NativeVoxelCommit[Math.Max(voxelCommits.Count,256)];voxelCommits.CopyTo(commitArray);
        if(partArray.Length<voxelParts.Count)partArray=new NativeVoxelPart[Math.Max(voxelParts.Count,1024)];voxelParts.CopyTo(partArray);
        fixed(NativeVoxelCommit* c=commitArray)fixed(NativeVoxelPart* p=partArray)fixed(NativeVoxelRecord* r=e.VoxelRecords)
            Check(voxelQueue(context,(IntPtr)c,(uint)voxelCommits.Count,(IntPtr)p,(uint)voxelParts.Count,(IntPtr)r,(uint)records),context);
        voxelCommits.Clear();voxelParts.Clear();voxelEmissionPending|=records!=0;
    }
}
