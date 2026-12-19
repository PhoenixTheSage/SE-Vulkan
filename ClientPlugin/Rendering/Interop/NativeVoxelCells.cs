using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ClientPlugin.Rendering.Interop;

[StructLayout(LayoutKind.Sequential,Pack=4)] public struct NativeVoxelLayout {public uint Size,Bytes,Lod,Offset,Scale,Radius,Start,Center,Row0,Row1,Row2,Color,Emissive,Alpha,Reserved0,Reserved1;}
[StructLayout(LayoutKind.Sequential,Pack=8)] public struct NativeVoxelCommit {public ulong Handle;public uint PartOffset,PartCount;}
[StructLayout(LayoutKind.Sequential,Pack=8)] public struct NativeVoxelPart {public ulong Recipe;public uint Layout,Reserved;}
// A part named by its recipe definition: native keeps or registers the recipe when the cell commits.
[StructLayout(LayoutKind.Sequential,Pack=8)] public struct NativeVoxelDefinedPart {public uint Layout,Pipeline,ObjectBytes,Reserved;public ulong Mesh,Color,Normal,Extensions,Alpha;}
[StructLayout(LayoutKind.Sequential,Pack=8)] public unsafe struct NativeVoxelRecord
{
    public ulong Handle;public fixed float Rows[12];
    public float OffsetX,OffsetY,OffsetZ,Lod,Scale,Dither,SpherizeRadius,SpherizeStart;
    public float CenterX,CenterY,CenterZ,OriginX,OriginY,OriginZ,Radius;
    public uint Flags,Cascades,Reserved;
}
[StructLayout(LayoutKind.Sequential,Pack=8)] public struct NativeVoxelCellStats {public uint Size,Cells,Parts,Records,Draws,Stale,Frames,Reserved;public ulong ObjectBytes,DrawsTotal,StaleTotal,MeshBatches,MeshUploads,MeshRemoves,MeshSettleNs,MeshUploadNs,MeshRemoveNs,RecipeBatches,RecipeCount,RecipeNs,RecipeValidateNs,RemoveInvalidateNs,RemoveCollectNs,RecipesReused,MeshWaits,MeshWaitNs,IndexedRunsTotal,IndexedDrawsTotal;}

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
    // Older native libraries take a shorter form: 176 bytes (before the indexed runs), 160 (before the mesh waits), 152
    // (before recipes_reused).
    static readonly uint[] voxelStatsSizes={192,176,160,152};int voxelStatsForm;
    public NativeVoxelCellStats GetVoxelCellStats()
    {
        var stats=new NativeVoxelCellStats{Size=voxelStatsSizes[voxelStatsForm]};if(!VoxelCellsAvailable)return stats;
        while(voxelStats(context,ref stats)!=0)
        {
            if(voxelStatsForm+1>=voxelStatsSizes.Length){Check(-1,context);break;}
            stats=new NativeVoxelCellStats{Size=voxelStatsSizes[++voxelStatsForm]};
        }
        return stats;
    }
    // Defined commits (sevk_voxel_cells_queue_defined): stage B registers the recipes the cells lack, so stage A makes
    // no registration call (a plain call, which waits for the in-flight recording). SE_VULKAN_VOXEL_DEFINED_COMMITS=0
    // keeps managed registration; older native libraries lack the export.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int VoxelQueueDefinedFn(IntPtr context,IntPtr commits,uint commitCount,IntPtr parts,uint partCount,IntPtr records,uint recordCount);
    VoxelQueueDefinedFn voxelQueueDefined;int voxelDefinedProbe;
    public static bool VoxelDefinedCommitsEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_DEFINED_COMMITS")!="0";
    public bool VoxelDefinedCommitsAvailable
    {
        get
        {
            if(!VoxelDefinedCommitsEnabled||!VoxelCellsAvailable)return false;
            if(voxelDefinedProbe==0){try{voxelQueueDefined=(VoxelQueueDefinedFn)Marshal.GetDelegateForFunctionPointer(GetSymbol("sevk_voxel_cells_queue_defined"),typeof(VoxelQueueDefinedFn));voxelDefinedProbe=1;}
                catch(EntryPointNotFoundException){voxelDefinedProbe=-1;}}
            return voxelDefinedProbe>0;
        }
    }
    readonly List<NativeVoxelDefinedPart> voxelDefinedParts=new();NativeVoxelDefinedPart[] definedArray=Array.Empty<NativeVoxelDefinedPart>();
    // One queue holds one kind of part: switching kinds (the toggle) first sends the other kind's commits.
    public void CommitVoxelCell(ulong handle,List<NativeVoxelDefinedPart> parts)
    {
        if(handle==0||parts.Count==0)throw new ArgumentException("A voxel cell commit needs a handle and parts.");
        if(voxelParts.Count!=0)throw new InvalidOperationException("Handle and defined voxel parts cannot share a queue.");
        voxelCommits.Add(new NativeVoxelCommit{Handle=handle,PartOffset=(uint)voxelDefinedParts.Count,PartCount=(uint)parts.Count});voxelDefinedParts.AddRange(parts);
    }
    readonly List<NativeVoxelCommit> voxelCommits=new();readonly List<NativeVoxelPart> voxelParts=new();NativeVoxelCommit[] commitArray=Array.Empty<NativeVoxelCommit>();NativeVoxelPart[] partArray=Array.Empty<NativeVoxelPart>();
    public void CommitVoxelCell(ulong handle,List<NativeVoxelPart> parts)
    {
        if(handle==0||parts.Count==0)throw new ArgumentException("A voxel cell commit needs a handle and parts.");
        if(voxelDefinedParts.Count!=0)throw new InvalidOperationException("Handle and defined voxel parts cannot share a queue.");
        voxelCommits.Add(new NativeVoxelCommit{Handle=handle,PartOffset=(uint)voxelParts.Count,PartCount=(uint)parts.Count});voxelParts.AddRange(parts);
    }
    public void RemoveVoxelCell(ulong handle){if(handle!=0)voxelCommits.Add(new NativeVoxelCommit{Handle=handle});}
    public ref NativeVoxelRecord AddVoxelRecord()
    {
        var e=E;if(e.VoxelRecordCount==e.VoxelRecords.Length)Array.Resize(ref e.VoxelRecords,Math.Max(256,e.VoxelRecords.Length*2));
        ref var record=ref e.VoxelRecords[e.VoxelRecordCount++];record=default;return ref record;
    }
    bool voxelEmissionPending;
    // Commits and removals are stage A's until it seals its frame: SealFrameEmission moves them into the frame's
    // emission, which only that frame's stage B reads. One shared list was appended to by stage A (cell disposals in
    // the clipmap update) while stage B copied and cleared it; a removal between the two was lost.
    // A caller with no bound emission (one stage, tests) seals its own commits at the queue.
    void SealVoxelCommits(FrameEmission e)
    {
        if(voxelCommits.Count==0)return;
        if(e.VoxelParts.Count!=0&&voxelDefinedParts.Count!=0||e.VoxelDefinedParts.Count!=0&&voxelParts.Count!=0)throw new InvalidOperationException("Handle and defined voxel parts cannot share a queue.");
        uint at=(uint)(voxelDefinedParts.Count!=0?e.VoxelDefinedParts.Count:e.VoxelParts.Count);
        foreach(var commit in voxelCommits){var c=commit;if(c.PartCount!=0)c.PartOffset+=at;e.VoxelCommits.Add(c);}
        e.VoxelParts.AddRange(voxelParts);e.VoxelDefinedParts.AddRange(voxelDefinedParts);
        voxelCommits.Clear();voxelParts.Clear();voxelDefinedParts.Clear();
    }
    // Stage B, after the world queue and before the stage report (the next stage A commits only after it).
    unsafe void QueueVoxelCells()
    {
        var e=E;if(boundEmission==null)SealVoxelCommits(e);
        var voxelCommits=e.VoxelCommits;var voxelParts=e.VoxelParts;var voxelDefinedParts=e.VoxelDefinedParts;
        int records=e.VoxelRecordCount;e.VoxelRecordCount=0;
        if(voxelCommits.Count==0&&records==0||voxelQueue==null)return;
        // Copied into arrays: net48 has no span over a List.
        if(commitArray.Length<voxelCommits.Count)commitArray=new NativeVoxelCommit[Math.Max(voxelCommits.Count,256)];voxelCommits.CopyTo(commitArray);
        if(voxelDefinedParts.Count!=0)
        {
            if(definedArray.Length<voxelDefinedParts.Count)definedArray=new NativeVoxelDefinedPart[Math.Max(voxelDefinedParts.Count,1024)];voxelDefinedParts.CopyTo(definedArray);
            fixed(NativeVoxelCommit* c=commitArray)fixed(NativeVoxelDefinedPart* p=definedArray)fixed(NativeVoxelRecord* r=e.VoxelRecords)
                Check(voxelQueueDefined(context,(IntPtr)c,(uint)voxelCommits.Count,(IntPtr)p,(uint)voxelDefinedParts.Count,(IntPtr)r,(uint)records),context);
        }
        else
        {
            if(partArray.Length<voxelParts.Count)partArray=new NativeVoxelPart[Math.Max(voxelParts.Count,1024)];voxelParts.CopyTo(partArray);
            fixed(NativeVoxelCommit* c=commitArray)fixed(NativeVoxelPart* p=partArray)fixed(NativeVoxelRecord* r=e.VoxelRecords)
                Check(voxelQueue(context,(IntPtr)c,(uint)voxelCommits.Count,(IntPtr)p,(uint)voxelParts.Count,(IntPtr)r,(uint)records),context);
        }
        voxelCommits.Clear();voxelParts.Clear();voxelDefinedParts.Clear();voxelEmissionPending|=records!=0;
    }
}
