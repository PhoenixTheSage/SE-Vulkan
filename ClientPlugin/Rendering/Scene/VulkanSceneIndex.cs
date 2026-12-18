using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Concurrent;
using VRage.Render.Scene;
using VRageMath;
using VRageRender.Messages;

namespace ClientPlugin.Rendering.Scene;

public sealed partial class VulkanScene
{
    private bool stockLodBounds=System.Environment.GetEnvironmentVariable("SE_VULKAN_STOCK_LOD_BOUNDS")=="1";
    public bool StockLodBoundsEnabled{get=>stockLodBounds;set{if(stockLodBounds==value)return;stockLodBounds=value;foreach(var actor in actors.Values)if(actor.ModelBoundsOwned)MarkGeometry(actor);}}
    private readonly HashSet<IMyActor> dirtyTransforms=new HashSet<IMyActor>();
    private readonly ConcurrentQueue<IMyActor> transformNotifications=new();
    private readonly ConcurrentQueue<(MyActor Actor,bool Hierarchy)> actorStateNotifications=new();
    private sealed class ResidentActorObserver:VRage.Render.Scene.Components.MyActorComponent
    {
        private readonly VulkanScene scene;
        public ResidentActorObserver(VulkanScene scene){this.scene=scene;}
        public override void OnUpdateBeforeDraw(){if(Owner is MyActor actor && scene.actors.TryGetValue(actor.ID,out var data))scene.RequestOldDecalShaders(data);}
        public override void OnVisibilityChange(){if(Owner is MyActor actor)scene.actorStateNotifications.Enqueue((actor,false));}
        public override void OnParentSet(){if(Owner is MyActor actor)scene.actorStateNotifications.Enqueue((actor,true));}
        public override void OnParentRemoved(){if(Owner is MyActor actor)scene.actorStateNotifications.Enqueue((actor,true));}
    }
    private void AcceptActorStateNotifications(){while(actorStateNotifications.TryDequeue(out var change)){if(change.Actor.IsDestroyed)continue;if(change.Hierarchy){MarkMembershipDirty();MarkTransforms(change.Actor);}MarkVisibility(change.Actor);}}
    private readonly HashSet<ActorData> spatialDirty=new HashSet<ActorData>(),shadowDirty=new HashSet<ActorData>(),skinnedActors=new HashSet<ActorData>(),staticGroups=new HashSet<ActorData>();
    private readonly MyDynamicAABBTreeD actorIndex=new MyDynamicAABBTreeD(Vector3D.Zero);
    private readonly List<ActorData> candidates=new List<ActorData>(),shadowWork=new List<ActorData>();
    uint candidateStamp;
    private readonly List<(Vector3D Center,float Radius)> removedShadowRegions=new List<(Vector3D,float)>();
    public long TransformUpdates {get;private set;}
    public int CandidateActors=>candidates.Count;

    private void TrackTransforms(MyActor actor)
    {
        actor.OnMove+=()=>MarkTransforms(actor);
        MarkTransforms(actor);
    }
    private void MarkTransforms(IMyActor actor)
    {
        // RenderDirect/game callbacks may run outside the render owner. Publish
        // only an identity; actor collections and descendants are touched when
        // the owner drains this queue before its spatial/visibility snapshot.
        if(actor!=null)transformNotifications.Enqueue(actor);
    }
    // SE_VULKAN_DEBUG_MOVERS=1 (diagnostic): every 2,000 frames, log which actors reached the transform path and how
    // many of them kept the same world matrix as the last time they did.
    static readonly bool DebugMovers=System.Environment.GetEnvironmentVariable("SE_VULKAN_DEBUG_MOVERS")=="1";
    readonly Dictionary<uint,MatrixD> moverLast=new();readonly Dictionary<string,int[]> moverNames=new();long moverFrame=-1;int moverFrames;
    void MoverCensus(MyActor actor){
        if(moverFrame!=FrameCounter){moverFrame=FrameCounter;if(++moverFrames%2000==0){var text=new System.Text.StringBuilder("Mover census (2000 frames: name changed/unchanged):");
            foreach(var e in moverNames.OrderByDescending(e=>e.Value[0]+e.Value[1]).Take(25))text.Append(' ').Append(e.Key).Append('=').Append(e.Value[0]).Append('/').Append(e.Value[1]);
            VRage.Utils.MyLog.Default?.WriteLine(text.ToString());moverNames.Clear();}}
        var world=actor.WorldMatrix;bool same=moverLast.TryGetValue(actor.ID,out var last)&&last.Equals(world);moverLast[actor.ID]=world;
        string name=actor.DebugName??"?";if(name.Length>40)name=name.Substring(0,40);if(!moverNames.TryGetValue(name,out var c))moverNames[name]=c=new int[2];c[same?1:0]++;
    }
    // SE raises an actor's OnMove only when its own matrix or relative transform changes; a child whose parent moved is
    // only marked world-dirty. The descendants walked here from a moved root (carried) keep their pose relative to their
    // group root, which the GPU scene's root pose already moves: they skip the GPU actor commit (each about 0.8 us; a
    // few hundred a frame for a moving grid) unless Build finds them otherwise dirty or unbound
    // (SE_VULKAN_GPU_ROOT_CARRY=0 commits them all). A moved non-root changes its descendants' root-relative pose, so
    // carrying restarts at the next root below it, and an actor reached carried and then notified itself is uncarried
    // with the descendants that carry no longer covers.
    static readonly bool GpuRootCarryEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_GPU_ROOT_CARRY")!="0";
    private readonly HashSet<IMyActor> carriedTransforms=new HashSet<IMyActor>();
    private void AcceptTransformNotification(IMyActor actor,bool carried=false)
    {
        if(actor==null || actor.IsDestroyed)return;
        if(!dirtyTransforms.Add(actor)){if(!carried&&carriedTransforms.Remove(actor))UncarryTransform(actor);return;}
        if(DebugMovers&&actor is MyActor census)MoverCensus(census);
        InvalidateOcclusion("Transforms");
        if(carried)carriedTransforms.Add(actor);
        if(actor is MyActor owned)
        {
            if(actors.TryGetValue(owned.ID,out var data)){spatialDirty.Add(data);shadowDirty.Add(data);DirtyGroup(data);DirtyNativePass(data,appearance:false,carriedPose:carried);}
            bool carry=GpuRootCarryEnabled&&(carried||owned.IsRoot());
            foreach(var child in owned.Children)AcceptTransformNotification(child,carry);
        }
    }
    private void UncarryTransform(IMyActor actor)
    {
        if(actor is not MyActor owned)return;
        if(actors.TryGetValue(owned.ID,out var data))DirtyNativePass(data,appearance:false);
        if(!owned.IsRoot())foreach(var child in owned.Children)if(carriedTransforms.Remove(child))UncarryTransform(child);
    }
    private void MarkGeometry(ActorData data)
    {
        DirtyNativePass(data,true);
        InvalidateOcclusion("Geometry");
        DirtyGroup(data);
        data.GeometryDirty=true;shadowDirty.Add(data);spatialDirty.Add(data);
        Updater.AddToNextUpdate(data.Actor);
    }
    private void MarkVisibility(MyActor actor)
    {
        if(actors.TryGetValue(actor.ID,out var data))MarkGeometry(data);
        foreach(var child in actor.Children)if(child is MyActor owned)MarkVisibility(owned);
    }
    private void MarkInstanceGeometry(uint id)
    {
        foreach(var data in actors.Values)if(data.A.InstanceBuffer==id)MarkGeometry(data);
    }
    private void RefreshSpatialIndex()
    {
        foreach(var data in spatialDirty)
        {
            NoteActorFrame(data);
            if(data.Actor.IsDestroyed || data.A.Model==null){buildOps.Add(new BuildOp{Kind=BuildOpKind.SpatialRefresh,Data=data,Removed=true});continue;}
            // Message-authored and RenderDirect-authored local bounds take
            // ownership from model bounds. A quality toggle must preserve them.
            if(data.ModelBoundsOwned&&data.Actor.LocalAabb!=data.InstalledModelBounds)data.ModelBoundsOwned=false;
            if(data.ModelBoundsOwned){var a=data.A;var bounds=stockLodBounds&&!KnownStockOldPipelineApply(data)&&a.InstanceBuffer==uint.MaxValue&&a.StaticInstances==null&&a.SkinMatrices==null?models.StockNewCullingBounds(a.Model):a.Model.Bounds;if(data.Actor.LocalAabb!=bounds)data.Actor.SetLocalAabb(bounds);data.InstalledModelBounds=bounds;}
            data.Bounds=data.Actor.CalculateAabb();
            double radius=data.Bounds.HalfExtents.Length();
            // Enclose the same conservative bounding sphere used by the old
            // shadow/probe distance test, including long/thin models.
            BoundingBoxD sphereBox=new BoundingBoxD(data.Bounds.Center-new Vector3D(radius),data.Bounds.Center+new Vector3D(radius));
            // The candidate tree is Build's: the proxy update replays at the start of BuildScene.
            buildOps.Add(new BuildOp{Kind=BuildOpKind.SpatialRefresh,Data=data,Sphere=sphereBox,Static=data.A.StaticInstances!=null});
        }
        spatialDirty.Clear();
    }
    // Under stable main order the traversal skips native-owned actors (pass or cell), so the managed candidate
    // index leaves them out and the per-frame query stops returning them (SE_VULKAN_INDEX_OWNED=1 keeps them).
    public static bool IndexExcludesOwned=System.Environment.GetEnvironmentVariable("SE_VULKAN_INDEX_OWNED")!="1";
    bool InManagedIndex(ActorData data)=>!(IndexExcludesOwned&&backend.StableMainOrderEnabled&&(data.PassOwned||data.CellOwned||data.GpuOwned));
    // GPU-owned actors leave the index like pass-owned ones: resident main orders, and their main-view visible set from
    // one flat frustum pass (gpuOwnedActors) instead of the per-candidate traversal.
    bool GpuOwnedOutOfIndex=>IndexExcludesOwned&&backend.StableMainOrderEnabled;
    // Ownership changed after this frame's index refresh: bring the actor in or out of the index now.
    void SyncIndexMembership(ActorData data)
    {
        var frame=BuildFrameOf(data);if(frame.Destroyed||data.Model==null)return;
        if(!InManagedIndex(data)){if(data.Proxy>=0){actorIndex.RemoveProxy(data.Proxy);data.Proxy=-1;}return;}
        if(data.Proxy>=0)return;
        double radius=frame.Bounds.HalfExtents.Length();var sphereBox=new BoundingBoxD(frame.Bounds.Center-new Vector3D(radius),frame.Bounds.Center+new Vector3D(radius));
        data.Proxy=actorIndex.AddProxy(ref sphereBox,data,0);
    }
    private IEnumerable<ActorData> DrawCandidates(bool native)
    {
        if(!native || frustum==null)return buildActors.Values;
        double reach=Math.Max(0,Math.Max(ProbeDrawDistance,ShadowDrawDistance));
        BoundingBoxD query=BoundingBoxD.CreateFromPoints(frustum.GetCorners());
        query.Min=Vector3D.Min(query.Min,FrameView.CameraPosition-new Vector3D(reach));
        query.Max=Vector3D.Max(query.Max,FrameView.CameraPosition+new Vector3D(reach));
        if(!query.Min.IsValid() || !query.Max.IsValid())return buildActors.Values;
        actorIndex.OverlapAllBoundingBox(ref query,candidates);
        // Static groups historically bypass actor-level main frustum rejection.
        // Preserve that contract even when their imported model bound is small.
        if(staticGroups.Count>0){uint stamp=++candidateStamp;foreach(var data in candidates)data.CandidateStamp=stamp;foreach(var data in staticGroups)if(data.CandidateStamp!=stamp){data.CandidateStamp=stamp;candidates.Add(data);}}
        return candidates;
    }
    private void RefreshShadowPoses()
    {
        foreach(var region in removedShadowRegions){MarkSpots(region.Center,region.Radius,false);MarkSpots(region.Center,region.Radius,true);}removedShadowRegions.Clear();
        shadowWork.Clear();foreach(var data in shadowDirty)shadowWork.Add(data);
        foreach(var data in skinnedActors)if(!shadowDirty.Contains(data))shadowWork.Add(data);
        shadowDirty.Clear();
        foreach(var data in shadowWork)
        {
            if(data.Actor.IsDestroyed || data.A.Model==null)continue;
            NoteShadowPose(data);
            if(data.A.DynamicShadow && data.A.SkinMatrices==null)shadowDirty.Add(data); // settle moving rigid casters back into the static map next frame
        }
    }
}
