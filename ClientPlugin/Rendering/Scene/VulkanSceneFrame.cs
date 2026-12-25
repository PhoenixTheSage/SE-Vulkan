using System;
using System.Collections.Generic;
using ClientPlugin.Diagnostics;
using ClientPlugin.Rendering.Interop;
using VRage.Render.Scene;
using VRageMath;
using VRageRender;

namespace ClientPlugin.Rendering.Scene;

// Phase 4 frame split, milestone 1 (Docs/planning/PLAN-2026-10-25-MEET-DX11.md, item 0): the scene's per-frame
// inputs have an Apply side and a Build side. Apply (message handlers, the renderer's frame setup, the scene
// update) writes Next, the game-facing Environment and the Apply light frame; LatchFrame copies them into the
// fields Build reads at the hand-off, so a later Apply never changes a frame Build is still assembling.
// Environment stays Apply-side because the game's RenderDirect components read it during the actor update;
// Build reads FrameView. On one thread Draw runs UpdateScene, LatchFrame and BuildScene back to back.
public sealed partial class VulkanScene
{
    public sealed class FrameInputs
    {
        public MyRenderSettings RenderSettings;
        public MyShadowsSettings.Struct ShadowSettings=MyShadowsSettings.Struct.Default;
        public float ProbeDrawDistance,ShadowDrawDistance,HighlightSepia;
        public long ExternalDepthRevision;
        public BoundingFrustumD Frustum,LightFarFrustum;
        public float LodFov,GroupNear=.1f;
        public Matrix SizeFallbackProjection;public float SizeFov,SizeNear,SizeOffsetX,SizeOffsetY;public bool HaveSizeProjection;
    }
    // Written by Apply; latched into the Build fields by LatchFrame.
    public readonly FrameInputs Next=new();
    // Gate toggle (SE_VULKAN_APPLY_BUILD_ORDER=0, or the property for the same-process frozen-light lane): off runs the
    // scene update at its old place inside Build (after the guest scene callback, shadow fit and voxel plan) and
    // collects billboards there, so the lane compares the old and new order in one process.
    public static bool ApplyBuildOrderEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_APPLY_BUILD_ORDER")!="0";
    public bool ApplyBuildOrder{get=>ApplyBuildOrderEnabled;set=>ApplyBuildOrderEnabled=value;}
    // Build's copy of Environment (camera, frame time, delta).
    public MyEnvironment FrameView;
    // Apply-side camera world (stock MyEnvironmentMatrices.InvViewD); SE 1.211 billboards parented to
    // MyBillboard.PARENT_ID_CAMERA resolve against it when collected.
    public MatrixD CameraWorld = MatrixD.Identity;
    // The game's own camera from the last SetCameraViewMatrix (translation = its CameraPosition). Differs from
    // CameraWorld while motion interpolation blends the drawn camera between updates; HUD billboards that the
    // game placed from this camera are rebased onto the drawn one when collected.
    public MatrixD GameCameraWorld = MatrixD.Identity;
    // Lights selected for a frame: Apply fills one (SubmitLights, PrepareExcludedActors, spot marks during the
    // update); Build reads the latched one and adds its own spot marks. Native light submission is Build's.
    sealed class LightFrame
    {
        public readonly List<LiveSpot> Spots=new();
        public readonly Dictionary<uint,uint> SpotActors=new();
        public readonly HashSet<uint> Excluded=new();
        public ulong SpotStatic,SpotDynamic;
        public NativeLight[] Lights=Array.Empty<NativeLight>();public NativeSpot[] SpotPackets=Array.Empty<NativeSpot>();
        // Light and spot packets with their float arrays, kept across frames: one frame owns this LightFrame at a time
        // (Apply fills it, Build submits it after LatchFrame), and native copies packets on submission. Combat lights
        // came and went every frame and allocated four float arrays each (docs: Performance-2026-12-22-ExplosionStall).
        readonly List<NativeLight> lightPool=new();readonly List<NativeSpot> spotPool=new();
        public NativeLight LightPacket(int index){
            while(lightPool.Count<=index)lightPool.Add(new NativeLight{PositionRange=new float[4],ColorIntensity=new float[4],DirectionCone=new float[4]});
            var packet=lightPool[index];packet.Flags=packet.Reserved0=packet.Reserved1=packet.Reserved2=0;return packet;}
        public NativeSpot SpotPacket(int index){while(spotPool.Count<=index)spotPool.Add(new NativeSpot{Projection=new float[16]});return spotPool[index];}
        // Exact-length arrays for submission (SetLights/SetSpots marshal Length entries); reallocated only when the count changes.
        public void Publish(List<NativeLight> lights,List<NativeSpot> spots){
            if(Lights.Length!=lights.Count)Lights=new NativeLight[lights.Count];lights.CopyTo(Lights);
            if(SpotPackets.Length!=spots.Count)SpotPackets=new NativeSpot[spots.Count];spots.CopyTo(SpotPackets);}
        public readonly List<NativeLight> LightScratch=new();public readonly List<NativeSpot> SpotScratch=new();
        // The render limits this selection used; Build sends them to native ahead of the lights.
        public RenderLimitValues Limits=RenderLimitValues.Default;
        // Every scene light as of the end of Apply (milestone 2, slice 5): flares, guest shadow inputs and the ray
        // scene read these, never the live light components and owners. Entries are reused; Count is the length.
        public readonly List<LightSnapshot> All=new();public int Count;
    }
    sealed class LightSnapshot
    {
        public VulkanLightComponent Light;public uint OwnerId;public bool HasOwner,Destroyed,Visible;public MatrixD World;
        public VRageRender.Messages.UpdateRenderLightData Data,Effective;
        // The light's DataRevision and the owner's WorldMatrixIndex as of the copies above.
        public uint Revision;public int WorldIndex=-1;
    }
    // End of Apply: copy every light's owner state and data into the Apply light frame.
    void SnapshotLights()
    {
        using var profile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.LightSnapshot);
        var frame=applyLights;frame.Count=0;
        foreach(var light in lights)
        {
            if(frame.Count==frame.All.Count)frame.All.Add(new LightSnapshot());
            var snapshot=frame.All[frame.Count++];var owner=light.Owner;
            bool same=ReferenceEquals(snapshot.Light,light);
            snapshot.Light=light;snapshot.HasOwner=owner!=null;snapshot.Destroyed=owner?.IsDestroyed??true;snapshot.Visible=owner!=null&&IsVisible(owner);
            bool live=owner!=null&&!owner.IsDestroyed;snapshot.OwnerId=live?owner.ID:0;
            if(!live){snapshot.World=MatrixD.Identity;snapshot.WorldIndex=-1;}
            else{int index=owner.WorldMatrixIndex;if(!same||index!=snapshot.WorldIndex||snapshot.WorldIndex<0){snapshot.World=owner.WorldMatrix;snapshot.WorldIndex=index;}}
            if(!same||snapshot.Revision!=light.DataRevision){snapshot.Data=light.Data;snapshot.Effective=light.EffectiveData;snapshot.Revision=light.DataRevision;}
        }
        for(int i=frame.Count;i<frame.All.Count;i++){frame.All[i].Light=null;frame.All[i].WorldIndex=-1;}
    }
    LightFrame applyLights=new(),buildLights=new();
    // True on the thread running Build (BeginBuild to EndBuild, or to the next UpdateScene); code shared by both
    // sides (spot marks, billboard misting) picks its frame with it.
    [ThreadStatic] static bool building;
    LightFrame SideLights=>building?buildLights:applyLights;
    internal Vector3D SideCamera=>building?FrameView.CameraPosition:Environment.CameraPosition;
    public void LatchFrame()
    {
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.HandoffDirty)){
        RenderSettings=Next.RenderSettings;ShadowSettings=Next.ShadowSettings;
        ProbeDrawDistance=Next.ProbeDrawDistance;ShadowDrawDistance=Next.ShadowDrawDistance;HighlightSepia=Next.HighlightSepia;ExternalDepthRevision=Next.ExternalDepthRevision;
        frustum=Next.Frustum;lodFov=Next.LodFov;groupNear=Next.GroupNear;
        sizeFallbackProjection=Next.SizeFallbackProjection;sizeFov=Next.SizeFov;sizeNear=Next.SizeNear;sizeOffsetX=Next.SizeOffsetX;sizeOffsetY=Next.SizeOffsetY;haveSizeProjection=Next.HaveSizeProjection;
        FrameView=Environment;
        (applyLights,buildLights)=(buildLights,applyLights);
        LatchActorFrames();
        }
        FoldApplyState();
    }
    public void EndBuild()=>building=false;
    // Whether the frame being built has a shadowed spot (its maps take any casting draw, inside the view or not).
    public bool SpotShadowsActive {get;private set;}
    // Frame split, milestone 6: with the build thread, runtime models replaced during Apply release their meshes at
    // the hand-off (FlushModelReleases), after the Build that may still draw them has joined.
    public bool FrameSplit{get=>models.DeferReleases;set=>models.DeferReleases=value;}
    public void FlushModelReleases()=>models.FlushReleases();
    public bool HasModelReleases=>models.HasReleases;
    // Build prologue: the native light and spot submission of the latched frame.
    NativeBackend limitsTarget;RenderLimitValues sentLimits;
    void CommitLights(NativeBackend target)
    {
        var limits=buildLights.Limits;
        if(limitsTarget!=target||!sentLimits.Equals(limits)){target.SetRenderLimits((uint)limits.Particles,(uint)limits.PointLights,(uint)limits.ShadowedSpots);limitsTarget=target;sentLimits=limits;}
        target.SetLights(buildLights.Lights);
        SpotShadowsActive=false;foreach(var spot in buildLights.SpotPackets)if((spot.Flags&1)!=0){SpotShadowsActive=true;break;}
        if(target.WorldReady){int resolution=RenderSettings.User.ShadowMemoryQuality.ShadowSpotResolution();target.SetSpots((uint)Math.Max(256,resolution),buildLights.SpotPackets);}
    }
}
