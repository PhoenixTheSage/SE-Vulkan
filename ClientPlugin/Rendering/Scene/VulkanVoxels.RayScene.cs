using System;
using System.Collections.Generic;
using System.Threading;
using VRageMath;
using VRageRender;
using VRage.Import;

namespace ClientPlugin.Rendering.Scene;

public sealed partial class VulkanVoxels
{
    // New cells are converted for at most this many vertices a frame (at least one cell), so fast flight spreads the cost.
    // Meanwhile a reader gets the last complete list: a rock changes its detail level all at once, with no holes between.
    const int RayVerticesPerFrame=30000,RayStaleFrames=60;
    readonly List<RayCell> rayComplete=new();int rayStale;
    /// <summary>One rock cell of the ray scene. World and bounds are absolute, so any later reader can apply its own camera.</summary>
    public readonly struct RayCell(uint actor,object[] mesh,object[] variants,MatrixD world,BoundingBoxD bounds)
    {
        public readonly uint Actor=actor;public readonly object[] Mesh=mesh,Variants=variants;public readonly MatrixD World=world;public readonly BoundingBoxD Bounds=bounds;
    }
    bool rayActive;
    /// <summary>Whether every cell in range was listed at least once since a reader appeared.</summary>
    public bool RaySceneReady{get;private set;}
    /// <summary>
    /// Lists the visible rock cells within range for a RayScene v1 frame, with the records Anomaly's DX11 capture makes: one
    /// voxel mesh per cell whose UV holds the first two material blend weights, and 24 texture slots per part. All cells
    /// carry their voxel actor's id. A cell keeps its mesh until its geometry changes and its variants until its materials
    /// do. Runs on the voxel owner thread (Build); the list travels with the frame to the launch stage, which must not read
    /// the cells themselves. Without a reader (wanted false) it only drops what it kept.
    /// </summary>
    public void CollectRayScene(Vector3D camera,double range,bool wanted,List<RayCell> cells)
    {
        cells.Clear();if(!wanted){RaySceneReady=false;rayComplete.Clear();rayStale=0;}if(!wanted&&!rayActive)return;
        RequireOwner();rayActive=wanted;bool complete=true;if(wanted)Materials.RefreshRaySets();int budget=RayVerticesPerFrame;
        foreach(var actor in actors.Values)
        {
            bool shown=wanted&&(actor.Flags&RenderFlags.Visible)!=0;var near=Vector3D.Transform(camera,MatrixD.Invert(actor.Matrix));
            foreach(var cell in actor.Cells)
            {
                double scale=1<<cell.Lod;
                if(!shown||!cell.Visible||cell.Parts.Count==0||
                    new BoundingBoxD(cell.Offset+(Vector3D)cell.Bounds.Min*scale,cell.Offset+(Vector3D)cell.Bounds.Max*scale).DistanceSquared(near)>range*range)
                {cell.RayMesh=null;cell.RayVariants=null;continue;}
                if(cell.RayMesh==null)
                {
                    if(budget<=0){complete=false;continue;}
                    cell.RayMesh=RayMesh(cell,ref VulkanScene.rayMeshRevision,out int count);cell.RayVariants=null;budget-=count;
                }
                if(cell.RayVariants==null||cell.RayMaterials!=Materials.RayStamp)
                {
                    var parts=(object[][])cell.RayMesh[3];var variants=new object[parts.Length];
                    for(int p=0;p<parts.Length;p++)variants[p]=Materials.RayVariant(cell.Parts[p].Material,(int)parts[p][0],(int)parts[p][1]);
                    cell.RayVariants=variants;cell.RayMaterials=Materials.RayStamp;
                }
                var world=MatrixD.CreateScale(scale)*MatrixD.CreateTranslation(cell.Offset)*actor.Matrix;
                cells.Add(new(actor.Id,cell.RayMesh,cell.RayVariants,world,new BoundingBoxD(cell.Bounds.Min,cell.Bounds.Max).TransformFast(world)));
            }
        }
        if(wanted&&complete){rayComplete.Clear();rayComplete.AddRange(cells);rayStale=0;}
        else if(wanted&&RaySceneReady&&rayStale++<RayStaleFrames){cells.Clear();cells.AddRange(rayComplete);}
        RaySceneReady=wanted&&(complete||RaySceneReady);
    }
    static unsafe object[] RayMesh(Cell cell,ref int revision,out int vertexCount)
    {
        vertexCount=0;int indexCount=0;foreach(var part in cell.Parts){vertexCount+=part.Geometry.VertexCount;indexCount+=part.Geometry.IndexCount;}
        var vertices=new float[vertexCount*16];var indices=new int[indexCount];var parts=new object[cell.Parts.Count][];int vertexBase=0,start=0;
        for(int p=0;p<parts.Length;p++)
        {
            var geometry=cell.Parts[p].Geometry;var source=geometry.Vertices;var own=geometry.Indices;
            for(int v=0;v<geometry.VertexCount;v++)
            {
                var position=source[v].Position;var normal=VF_Packer.UnpackNormal(source[v].PackedNormal);uint slot=source[v].Material.PackedValue>>24;int at=(vertexBase+v)*16;
                vertices[at]=position.X;vertices[at+1]=position.Y;vertices[at+2]=position.Z;
                vertices[at+3]=normal.X;vertices[at+4]=normal.Y;vertices[at+5]=normal.Z;
                vertices[at+6]=slot==0?1:0;vertices[at+7]=slot==1?1:0;
            }
            for(int i=0;i<geometry.IndexCount;i++)indices[start+i]=(int)own[i]+vertexBase;
            var material=cell.Parts[p].Material;
            // Textures follow the instance's variants; the mesh only names its parts.
            parts[p]=new object[]{start,geometry.IndexCount,0,"voxel:"+material.I0+":"+material.I1+":"+material.I2,new string[24],"VOXEL",new[]{1f,1f,1f}};
            vertexBase+=geometry.VertexCount;start+=geometry.IndexCount;
        }
        return new object[]{Interlocked.Increment(ref revision),vertices,indices,parts,true};
    }
}
