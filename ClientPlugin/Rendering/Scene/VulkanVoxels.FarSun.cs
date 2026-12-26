using System;
using System.Collections.Generic;
using ClientPlugin.Rendering.Interop;
using VRageMath;
using VRageRender;

namespace ClientPlugin.Rendering.Scene;

public sealed partial class VulkanVoxels
{
    readonly List<Cell> farSunCells=new();int farSunCursor;
    /// <summary>Rock cells drawn into the distant-sun map being filled.</summary>
    internal int FarSunCells{get;private set;}
    /// <summary>Lists the cells a new distant-sun map must look at.</summary>
    internal void BeginFarSun()
    {
        RequireOwner();farSunCells.Clear();farSunCursor=FarSunCells=0;
        foreach(var actor in actors.Values)if(FarSunCaster(actor))farSunCells.AddRange(actor.Cells);
    }
    static bool FarSunCaster(Actor actor)=>(actor.Flags&(RenderFlags.Visible|RenderFlags.CastShadows|RenderFlags.SkipInDepth))==(RenderFlags.Visible|RenderFlags.CastShadows);
    /// <summary>Continues the fill. Returns whether every listed cell was looked at.</summary>
    internal bool CollectFarSun(in VulkanScene.FarSunView view,Vector3D camera,uint fill,Func<int,bool> spent)
    {
        RequireOwner();FlushMeshes();
        while(farSunCursor<farSunCells.Count)
        {
            int packets=FarSunCell(farSunCells[farSunCursor++],view,camera,fill);
            if((packets!=0||(farSunCursor&255)==0)&&spent(packets))return false;
        }
        return true;
    }
    /// <summary>Adds the cells that appeared since the fill began.</summary>
    internal void SweepFarSun(in VulkanScene.FarSunView view,Vector3D camera,uint fill)
    {
        farSunCells.Clear();
        foreach(var actor in actors.Values)if(FarSunCaster(actor))foreach(var cell in actor.Cells)if(cell.FarSunFill!=fill)FarSunCell(cell,view,camera,fill);
    }
    int FarSunCell(Cell cell,in VulkanScene.FarSunView view,Vector3D camera,uint fill)
    {
        // A hidden cell is looked at again by the sweep: it may be shown before the map is finished.
        if(!cell.Visible||cell.Parts.Count==0)return 0;
        cell.FarSunFill=fill;var actor=cell.Actor;
        var world=MatrixD.CreateScale(1<<cell.Lod)*MatrixD.CreateTranslation(cell.Offset)*actor.Matrix;
        var bounds=new BoundingBoxD(cell.Bounds.Min,cell.Bounds.Max).TransformFast(world);
        if(!VulkanScene.FarSunBeyond(bounds,view)||!view.Covers(bounds))return 0;
        world.Translation-=camera;
        foreach(var part in cell.Parts)
        {
            uint pipeline=part.Material.SingleMaterial?20u:21u;ulong material=Materials.Get(part.Material);
            backend.AddWorldPacket(pipeline,part.Mesh,material,0,0,0,VulkanVoxelMaterials.Object(backend.WorldLayouts[pipeline],world,cell.Offset,cell.Lod,actor.Dither,actor.SpherizeRadius,actor.SpherizeCenter-camera),
                null,1,4096|16384,NativeBackend.FarSunMask,recordLogical:false);
        }
        FarSunCells++;return cell.Parts.Count;
    }
}
