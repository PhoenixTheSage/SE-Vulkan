using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using ClientPlugin.Rendering.Content;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Shaders;
using VRageMath;
using VRageRender;

namespace ClientPlugin.Rendering.Scene;

/// <summary>
/// The distant-sun depth map of the RayScene frame. The ray scene holds, whole, everything whose bounds touch the
/// <see cref="RayRange"/> sphere, so sun rays need this map only for casters beyond it: hills, stations, asteroids up to
/// 32 km towards the sun. Casters are chosen per object, not per pixel: an object in both the map and the ray scene is far
/// from every traced surface, so it cannot shadow itself by the map's coarse texels.
/// A map fills over several frames within a time budget and replaces the published one when it is complete. The published
/// map stays fixed in the world; each frame carries its matrix for that frame's camera.
/// </summary>
public sealed partial class VulkanScene
{
    internal const int FarSunResolution=2048;
    // Casters nearer to the map's center than RayRange less this are left to the ray scene, and the map reaches as far past
    // it: how far the camera may move before a caster could be in neither.
    const double FarSunMargin=32,FarSunReach=32000;
    // Beyond this move, bounce receivers could leave the map or reach a caster drawn in it.
    const double FarSunMaximumMove=96,FarSunRefreshMove=16,FarSunUrgentMove=32;
    static readonly long FarSunBudget=Stopwatch.Frequency/2500;// 0.4 ms
    static readonly long FarSunInterval=Stopwatch.Frequency;// 1 s between fills of a still camera
    const int FarSunPacketsPerFrame=256;
    // At a low frame rate the budgets would take seconds, and a fast camera would leave the map behind: past this age a fill finishes at once.
    static readonly long FarSunFillTime=Stopwatch.Frequency/4;
    /// <summary>Which casters belong in one map, and where.</summary>
    internal struct FarSunView
    {
        public Vector3D Center,Right,Up,Sun;public MatrixD World;public double Inner,Radius;
        public readonly bool Covers(BoundingBoxD box)
        {
            var h=box.HalfExtents;var c=box.Center-Center;
            if(Math.Abs(Vector3D.Dot(c,Right))>Radius+Extent(h,Right)||Math.Abs(Vector3D.Dot(c,Up))>Radius+Extent(h,Up))return false;
            // Anything wholly behind the receivers cannot shadow them.
            double along=Vector3D.Dot(c,Sun),half=Extent(h,Sun);return along+half>-Radius&&along-half<FarSunReach;
        }
        static double Extent(Vector3D h,Vector3D axis)=>Math.Abs(h.X*axis.X)+Math.Abs(h.Y*axis.Y)+Math.Abs(h.Z*axis.Z);
        public static FarSunView Create(Vector3D camera,Vector3D sun,double range=RayRangeDefault)
        {
            var up=Math.Abs(Vector3D.Dot(sun,Vector3D.Up))>.95?Vector3D.Right:Vector3D.Up;
            var right=Vector3D.Normalize(Vector3D.Cross(up,sun));up=Vector3D.Normalize(Vector3D.Cross(sun,right));
            // Whole texels, so a new map of an unmoved scene has the same edges.
            double radius=range+FarSunMargin,texel=2*radius/FarSunResolution;double x=Vector3D.Dot(camera,right),y=Vector3D.Dot(camera,up);
            var center=camera+right*(Math.Round(x/texel)*texel-x)+up*(Math.Round(y/texel)*texel-y);
            var projection=(MatrixD)Matrix.CreateOrthographic((float)(radius*2),(float)(radius*2),1,(float)(FarSunReach+radius));
            return new FarSunView{Center=camera,Right=right,Up=up,Sun=sun,Inner=range-FarSunMargin,Radius=radius,World=MatrixD.CreateLookAt(center+sun*FarSunReach,center,up)*projection};
        }
    }
    /// <summary>Whether the ray scene may not hold this caster for every camera the map serves.</summary>
    internal static bool FarSunBeyond(BoundingBoxD bounds,in FarSunView view)=>bounds.DistanceSquared(view.Center)>view.Inner*view.Inner;
    /// <summary>Off (SE_VULKAN_FAR_SUN=0): ray tenants are refused the map and keep native sun shadows in the mix.</summary>
    public static bool FarSunEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_FAR_SUN")!="0";
    int farSunDemand;
    FarSunView farSunFill,farSunMap;bool farSunFilling,farSunReady,farSunUrgent;
    uint farSunFillId,farSunPiece,farSunTarget;long farSunStarted,farSunFailed=long.MinValue/2;int farSunCursor,farSunCasters,farSunSkipped;
    ActorData[] farSunActors=Array.Empty<ActorData>();int farSunActorCount;
    string farSunStatus="Not requested";
    internal void RequestFarSun()=>Volatile.Write(ref farSunDemand,30);
    /// <summary>{image id, matrix, resolution, status} for the frame being built, or null while no map covers its camera.</summary>
    object[] FarSunProduct()=>farSunReady&&Vector3D.DistanceSquared(farSunMap.Center,FrameView.CameraPosition)<=FarSunMaximumMove*FarSunMaximumMove
        ?new object[]{NativeBackend.FarSunImage+(1-farSunTarget),RayMatrix((Matrix)(MatrixD.CreateTranslation(FrameView.CameraPosition)*farSunMap.World)),FarSunResolution,farSunStatus}:null;
    void ReleaseFarSunActors(){Array.Clear(farSunActors,0,farSunActorCount);farSunActorCount=0;}
    /// <summary>Build stage: starts or continues a map while a ray tenant asks for one.</summary>
    internal void CollectFarSun(VulkanVoxels voxels,Vector3D sun)
    {
        if(Volatile.Read(ref farSunDemand)<=0||Interlocked.Decrement(ref farSunDemand)<0||!sun.IsValid()||sun.LengthSquared()<.5)
        {farSunFilling=farSunReady=false;if(farSunActorCount!=0)ReleaseFarSunActors();farSunStatus="Not requested";return;}
        sun.Normalize();var camera=FrameView.CameraPosition;long now=Stopwatch.GetTimestamp();
        // The sun turned (or a new world put it elsewhere): the map's shadows point the wrong way. 1 degree is two sun widths.
        if(farSunReady&&Vector3D.Dot(farSunMap.Sun,sun)<.99985)farSunReady=false;
        // A fill the camera left behind (a jump) would never cover it.
        if(farSunFilling&&(Vector3D.DistanceSquared(farSunFill.Center,camera)>FarSunMaximumMove*FarSunMaximumMove||Vector3D.Dot(farSunFill.Sun,sun)<.99985))farSunFilling=false;
        if(!farSunFilling)
        {
            // An error would repeat every frame.
            if(now-farSunFailed<FarSunInterval*5)return;
            if(farSunReady&&now-farSunStarted<FarSunInterval&&Vector3D.DistanceSquared(farSunMap.Center,camera)<FarSunRefreshMove*FarSunRefreshMove)return;
            farSunFill=FarSunView.Create(camera,sun,RayRange);farSunFilling=true;farSunStarted=now;farSunFillId++;farSunPiece=0;
            // Twice the refresh distance in one step: at this speed and frame rate a fill over several frames ends too far behind.
            farSunUrgent=farSunReady&&Vector3D.DistanceSquared(farSunMap.Center,camera)>FarSunUrgentMove*FarSunUrgentMove;farSunCursor=farSunCasters=farSunSkipped=0;
            ReleaseFarSunActors();farSunActorCount=buildActors.Count;if(farSunActors.Length<farSunActorCount)farSunActors=new ActorData[farSunActorCount+farSunActorCount/4];
            buildActors.Values.CopyTo(farSunActors,0);voxels.BeginFarSun();
        }
        try
        {
            int packets=0;bool late=farSunUrgent||now-farSunStarted>FarSunFillTime;bool Spent(int added)=>!late&&(packets+=added)>=FarSunPacketsPerFrame||!late&&Stopwatch.GetTimestamp()-now>=FarSunBudget;
            bool done=true;
            for(;farSunCursor<farSunActorCount;)
            {
                var actor=farSunActors[farSunCursor++];
                if(buildActors.TryGetValue(actor.Id,out var live)&&ReferenceEquals(live,actor)&&Spent(FarSunActor(actor))){done=false;break;}
                // Skipped actors cost no packets, but there can be tens of thousands.
                if((farSunCursor&255)==0&&Spent(0)){done=false;break;}
            }
            if(done)done=voxels.CollectFarSun(farSunFill,camera,farSunFillId,Spent);
            // What appeared since the fill began (a cell's next LOD, a streamed actor) belongs in the map too.
            if(done){foreach(var actor in buildActors.Values)if(actor.FarSunFill!=farSunFillId)FarSunActor(actor);voxels.SweepFarSun(farSunFill,camera,farSunFillId);}
            backend.FillFarSun(NativeBackend.MatrixValues(MatrixD.CreateTranslation(camera)*farSunFill.World),FarSunResolution,farSunTarget,farSunPiece++);
            if(!done)return;
            farSunCasters+=voxels.FarSunCells;farSunFilling=false;farSunReady=true;farSunMap=farSunFill;farSunTarget=1-farSunTarget;ReleaseFarSunActors();
            farSunStatus=farSunCasters+" distant casters in "+farSunPiece+" frames"+(farSunSkipped!=0?", "+farSunSkipped+" waiting for resources":"");
        }
        catch(Exception error){farSunFilling=farSunReady=false;farSunFailed=now;ReleaseFarSunActors();farSunStatus="Unavailable: "+error.Message;}
    }
    /// <summary>Adds one actor to the map if it belongs there. Returns the packets it took.</summary>
    int FarSunActor(ActorData actor)
    {
        actor.FarSunFill=farSunFillId;
        if((actor.Flags&(RenderFlags.CastShadows|RenderFlags.SkipInDepth))!=RenderFlags.CastShadows)return 0;
        var frame=BuildFrameOf(actor);if(frame.Destroyed||!frame.Visible)return 0;
        var bounds=frame.Bounds;
        if(!bounds.Valid||bounds.Size.LengthSquared()<=0||!FarSunBeyond(bounds,farSunFill)||!farSunFill.Covers(bounds))return 0;
        var model=actor.RenderModel??actor.Model;if(model==null)return 0;
        for(int lod=1;!model.Parts.Any(p=>DepthGeometrySegments.DrawsDepth(p.Technique))&&actor.Model!=null&&lod<=actor.Model.LodDescriptors.Length;lod++)model=models.GetLod(actor.Model,lod);
        if(actor.InstanceBuffer!=uint.MaxValue&&!instances.ContainsKey(actor.InstanceBuffer)){farSunSkipped++;return 0;}
        var previous=actor.RenderModel;int packets=0;
        try
        {
            actor.RenderModel=model;PrepareInstances(actor,out uint type,out uint count,out byte[] stream,out _);
            // A character's shadow is under a texel at this distance.
            if(count==0||type==1||type==0&&model.BlendWeights?.Length>0)return 0;
            var world=frame.World;world.Translation-=FrameView.CameraPosition;
            foreach(var part in model.Parts)
            {
                if(!DepthGeometrySegments.DrawsDepth(part.Technique)||(part.Flags&4)!=0)continue;
                actor.Materials.TryGetValue(part.MaterialName??string.Empty,out var material);
                uint pipeline=WorldShaderVariants.Pipeline(part.Technique,type,(part.Flags&1)!=0,(actor.Flags&RenderFlags.MetalnessColorable)!=0);
                // Depth reads the cutout mask alone; the other textures are not loaded for an off-screen caster.
                string alphaPath=material?.Textures.AlphamaskFileName??part.AlphaTexture;ulong alpha=TextureCache.GetWorldAlpha(alphaPath);
                if(!string.IsNullOrWhiteSpace(alphaPath)&&alpha==0){farSunSkipped++;continue;}
                backend.AddWorldPacket(pipeline,part.Mesh,0,0,0,alpha,WorldConstants.Object(backend.WorldLayouts[pipeline],world,Vector3.Zero,Vector3.Zero,1,0,null,actor.Dithering,true),
                    stream,count,4096|16384,NativeBackend.FarSunMask,recordLogical:false);
                packets++;
            }
        }
        finally{actor.RenderModel=previous;}
        if(packets!=0)farSunCasters++;return packets;
    }
}
