using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ClientPlugin.Diagnostics;
using ClientPlugin.Rendering.Content;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Shaders;
using VRageMath;
using VRageMath.PackedVector;
using VRageRender;
using VRageRender.Import;
using VRageRender.Messages;

namespace ClientPlugin.Rendering.Scene;

// The native pass scene is the default when every policy it depends on is on.
// An explicit SE_VULKAN_NATIVE_PASS_SCENE=1 keeps the strict prerequisite
// check; =0, or any disabled prerequisite, selects the managed scene path.
internal static class NativePassPolicy
{
    static bool On(string name)=>Environment.GetEnvironmentVariable(name)!="0";
    public static readonly bool Explicit=Environment.GetEnvironmentVariable("SE_VULKAN_NATIVE_PASS_SCENE")=="1";
    public static readonly bool Enabled=Environment.GetEnvironmentVariable("SE_VULKAN_NATIVE_PASS_SCENE") switch{
        "1"=>true,"0"=>false,
        _=>On("SE_VULKAN_NEW_ACTOR_VIEWS")&&On("SE_VULKAN_GROUP_OCCLUSION")&&On("SE_VULKAN_STOCK_DEPTH_GEOMETRY")&&On("SE_VULKAN_STOCK_SHADOW_SCHEDULE")
            &&(Environment.GetEnvironmentVariable("SE_VULKAN_STOCK_SHADOW_FIT")??Environment.GetEnvironmentVariable("SE_VULKAN_STOCK_SHADOW_SCHEDULE"))!="0"
            &&Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE")!="1"&&Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_SCENE")!="1"};
}

public sealed partial class VulkanScene
{
    // Full resident preparation AND native group recording. This switch never
    // re-enters the prepared color packet producer for supported actors.
    public bool NativePassSceneEnabled {get;set;}=NativePassPolicy.Enabled;
    // Lane toggle for the native publication batch cache (SE_VULKAN_LIGHTING_PROPERTY=PassBatchCacheEnabled).
    bool passBatchCache=System.Environment.GetEnvironmentVariable("SE_VULKAN_PASS_BATCH_CACHE")=="1";
    public bool PassBatchCacheEnabled {get=>passBatchCache;set{passBatchCache=value;backend.SetPassBatchCache(value);}}    // Same-process toggle for the frozen-light lane's packet signature gate.
    // Same-process toggle for the frozen-light lane: spot lighting passes scissored to their cones (native default on).
    bool spotScissor=System.Environment.GetEnvironmentVariable("SE_VULKAN_SPOT_SCISSOR")!="0";
    public bool SpotScissorEnabled {get=>spotScissor;set{spotScissor=value;backend.SetSpotScissor(value);}}
    // Same-process toggle for the frozen-light lane: GPU tiled point-light selection (native default on).
    bool lightTiles=System.Environment.GetEnvironmentVariable("SE_VULKAN_LIGHT_TILES")!="0";
    public bool LightTilesEnabled {get=>lightTiles;set{lightTiles=value;backend.SetLightTiles(value);}}
    // Plan 3 milestone 3 (SE_VULKAN_BUILD_CAPTURE=1, or this property for the same-process lane): Build captures stage A's
    // frame inputs (non-scene deferrable native calls) and replays them where stage B starts (QueueWorld).
    public bool BuildCaptureEnabled {get;set;}=System.Environment.GetEnvironmentVariable("SE_VULKAN_BUILD_CAPTURE")=="1";
    // Same-process toggle for the Plan 3 milestone 1 gate: alternate two frame emissions every frame.
    public bool EmissionRotateEnabled {get=>backend.EmissionRotateEnabled;set=>backend.EmissionRotateEnabled=value;}
    public bool VoxelEmitAheadEnabled {get=>VulkanVoxels.EmitAheadEnabled;set=>VulkanVoxels.EmitAheadEnabled=value;}
    public bool ProbeStatsSnapshot {get=>NativeBackend.ProbeStatsSnapshotEnabled;set=>NativeBackend.ProbeStatsSnapshotEnabled=value;}
    public bool IndexExcludesOwnedActors {get=>IndexExcludesOwned;set{if(value==IndexExcludesOwned)return;IndexExcludesOwned=value;foreach(var actor in actors.Values)SyncIndexMembership(actor);}}
    // Async pass packing and deferred cell emission (native defaults follow their
    // environment switches); the setter exists for same-process parity lanes.
    bool asyncNativeWork=System.Environment.GetEnvironmentVariable("SE_VULKAN_ASYNC_PASS_PACKING")!="0"&&System.Environment.GetEnvironmentVariable("SE_VULKAN_DEFERRED_CELL_EMISSION")!="0";
    public bool AsyncNativeWorkEnabled {get=>asyncNativeWork;set{asyncNativeWork=value;backend.SetAsyncPolicy(value,value);}}
    public bool VoxelFastPathEnabled {get=>VulkanVoxels.FastPathEnabled;set=>VulkanVoxels.FastPathEnabled=value;}
    public bool VoxelPlanAheadEnabled {get=>VulkanVoxels.PlanAheadEnabled;set=>VulkanVoxels.PlanAheadEnabled=value;}
    public bool VoxelResidentEnabled {get=>VulkanVoxels.ResidentEnabled;set=>VulkanVoxels.ResidentEnabled=value;}
    // Stable main order: pass-owned actors carry a resident main-group order and are skipped by the
    // managed traversal. Turning it on re-commits every pass actor so native gets their orders.
    public bool StableMainOrderEnabled {get=>backend.StableMainOrderEnabled;set{if(value==backend.StableMainOrderEnabled)return;backend.ClearStableMainOrders();backend.StableMainOrderEnabled=value;foreach(var actor in actors.Values)SyncIndexMembership(actor);if(value)foreach(var actor in actors.Values)if(actor.PassOwned)DirtyNativePass(actor,appearance:false);}}
    public bool NativeMixedOpaqueEnabled {get;set;}=System.Environment.GetEnvironmentVariable("SE_VULKAN_NATIVE_MIXED_OPAQUE")!="0";
    public bool GpuHybridPassEnabled {get;set;}=System.Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_HYBRID")=="1";
    private sealed class PassFamily
    {
        public VulkanModel Root;
        public ulong Handle;
        public bool Metal,Unsupported,Mixed;
        public readonly Dictionary<string,MyTextureChange> Textures=new(StringComparer.Ordinal);
        public readonly Dictionary<int,ulong> Levels=new();
        public readonly HashSet<ActorData> Members=new();
    }
    private HashSet<ActorData> nativePassDirty=new();
    private readonly Dictionary<(VulkanModel,string,bool,bool),PassFamily> nativePassFamilies=new();
    private readonly Dictionary<ulong,PassFamily> nativePassFamilyByHandle=new();
    private readonly Dictionary<string,uint> nativePassMaterials=new(StringComparer.Ordinal);
    private readonly List<ulong> nativePassRetiredModels=new();
    private readonly HashSet<uint> previousNativeExclusions=new();
    private bool nativePassActive;
    private bool nativePassMixedActive;
    private long nativePassCommits,nativePassRegistrations,nativePassFallbacks;
    public object GetNativePassSceneStats()=>new{Enabled=NativePassSceneEnabled,Active=nativePassActive,Actors=actors.Values.Count(x=>x.PassOwned),Families=nativePassFamilies.Count,Commits=nativePassCommits,Registrations=nativePassRegistrations,Fallbacks=nativePassFallbacks};

    // carriedPose: a root-carried descendant (see AcceptTransformNotification); Build decides whether its GPU commit is needed.
    private void DirtyNativePass(ActorData actor,bool bindings=false,bool appearance=true,bool carriedPose=false,[System.Runtime.CompilerServices.CallerMemberName]string caller="",[System.Runtime.CompilerServices.CallerLineNumber]int line=0){
        if(DebugDirtyCallers)DirtyCallerCensus(caller,line);
        if(carriedPose&&!bindings&&!appearance){if(!building){applyPassDirty.Add(actor);applyCellPoseDirty.Add(actor);applyGpuCarried.Add(actor);return;}
            nativePassDirty.Add(actor);cellPoseDirty.Add(actor);if(!GpuRootCarries(actor))gpuDirty.Add(actor);return;}
        if(!building){applyPassDirty.Add(actor);if(bindings||appearance)applyCellDirty.Add(actor);else applyCellPoseDirty.Add(actor);applyGpuDirty.Add(actor);
            actor.ApplyDirtyBits|=(byte)((bindings?DirtyGpuBinding|DirtyPassBinding:0)|(appearance||bindings?DirtyGpuAppearance:0)|(appearance?DirtyPassAppearance:0));return;}
        nativePassDirty.Add(actor);if(bindings||appearance)cellDirty.Add(actor);else cellPoseDirty.Add(actor);gpuDirty.Add(actor);actor.GpuBindingDirty|=bindings;actor.GpuAppearanceDirty|=appearance||bindings;actor.PassBindingDirty|=bindings;actor.PassAppearanceDirty|=appearance;}
    // SE_VULKAN_DEBUG_MOVERS=1 (diagnostic): every 2,000 frames, log which callers marked actors for native-pass
    // and GPU-actor commits.
    static readonly bool DebugDirtyCallers=System.Environment.GetEnvironmentVariable("SE_VULKAN_DEBUG_MOVERS")=="1";
    readonly Dictionary<string,int> dirtyCallers=new();long dirtyCallerFrame=-1;int dirtyCallerFrames;
    void DirtyCallerCensus(string caller,int line){
        lock(dirtyCallers){if(dirtyCallerFrame!=FrameCounter){dirtyCallerFrame=FrameCounter;if(++dirtyCallerFrames%2000==0){var text=new System.Text.StringBuilder("Dirty caller census (2000 frames):");
            foreach(var e in dirtyCallers)text.Append(' ').Append(e.Key).Append('=').Append(e.Value);VRage.Utils.MyLog.Default?.WriteLine(text.ToString());dirtyCallers.Clear();}}
        string key=caller+":"+line;dirtyCallers.TryGetValue(key,out int n);dirtyCallers[key]=n+1;}}
    private uint PassMaterialId(string name){name??=string.Empty;if(!nativePassMaterials.TryGetValue(name,out uint id)){id=checked((uint)nativePassMaterials.Count+1);nativePassMaterials.Add(name,id);}return id;}
    // A plain loop: the capturing All() lambda allocated on every dirty actor commit.
    private static bool PassModelSupported(VulkanModel model,bool mixed=false){
        if(model.SharedMesh==0||model.Parts.Count==0)return false;
        foreach(var p in model.Parts)if(!(p.Technique==MyMeshDrawTechnique.MESH||p.Technique==MyMeshDrawTechnique.ALPHA_MASKED||p.Technique==MyMeshDrawTechnique.ALPHA_MASKED_SINGLE_SIDED||p.Technique==MyMeshDrawTechnique.DECAL_CUTOUT||(mixed&&p.Technique==MyMeshDrawTechnique.GLASS)))return false;
        return true;
    }
    private bool PassActorSupported(ActorData actor)=>actor.Model!=null&&!KnownStockOldPipeline(actor)&&actor.InstanceBuffer==uint.MaxValue&&actor.StaticInstances==null&&actor.SkinMatrices==null&&actor.Dithering==0&&!HasHighlight(actor.Id)&&!buildLights.Excluded.Contains(actor.Id)&&PassModelSupported(actor.Model,NativeMixedOpaqueEnabled)&&models.IsStockNewModel(actor.Model);

    private PassFamily GetPassFamily(ActorData actor)
    {
        if(actor.PassFamily!=null&&!actor.PassBindingDirty)return actor.PassFamily;
        bool metal=(actor.Flags&RenderFlags.MetalnessColorable)!=0;
        var identity=new StringBuilder();var textures=new Dictionary<string,MyTextureChange>(StringComparer.Ordinal);
        foreach(var pair in actor.Materials.OrderBy(x=>x.Key,StringComparer.Ordinal)){
            var t=pair.Value.Textures;if(t.ColorMetalFileName==null&&t.NormalGlossFileName==null&&t.ExtensionsFileName==null&&t.AlphamaskFileName==null)continue;
            textures.Add(pair.Key,t);foreach(string value in new[]{pair.Key,t.ColorMetalFileName,t.NormalGlossFileName,t.ExtensionsFileName,t.AlphamaskFileName}){if(value==null)identity.Append("-:");else identity.Append(value.Length).Append(':').Append(value);}
        }
        var key=(actor.Model,identity.ToString(),metal,NativeMixedOpaqueEnabled);
        if(!nativePassFamilies.TryGetValue(key,out var family)){
            family=new PassFamily{Root=actor.Model,Metal=metal,Mixed=NativeMixedOpaqueEnabled,Handle=backend.RegisterPassFamily(actor.Model.LodDistances)};
            foreach(var item in textures)family.Textures.Add(item.Key,item.Value);
            nativePassFamilies.Add(key,family);nativePassFamilyByHandle.Add(family.Handle,family);
        }
        actor.PassFamily?.Members.Remove(actor);actor.PassFamily=family;family.Members.Add(actor);actor.PassBindingDirty=false;return family;
    }
    private void ResolvePassLevel(PassFamily family,int lod)
    {
        var model=models.GetLod(family.Root,lod);
        if(!PassModelSupported(model,family.Mixed)){family.Unsupported=true;foreach(var member in family.Members)DirtyNativePass(member);return;}
        var opaque=(model.NewParts??model.Parts).Where(p=>p.Technique!=MyMeshDrawTechnique.GLASS).ToArray();
        var parts=new NativePassPart[opaque.Length];
        for(int i=0;i<parts.Length;i++){
            var part=opaque[i];family.Textures.TryGetValue(part.MaterialName??string.Empty,out var t);
            bool masked=part.Technique==MyMeshDrawTechnique.ALPHA_MASKED||part.Technique==MyMeshDrawTechnique.ALPHA_MASKED_SINGLE_SIDED;
            bool cutout=part.Technique==MyMeshDrawTechnique.DECAL_CUTOUT;
            // Shader presence macros come from the authored stock material;
            // a replacement binding does not rewrite its preprocessed technique.
            uint textureMask=(!string.IsNullOrEmpty(part.ColorTexture)?1u:0u)|(!string.IsNullOrEmpty(part.NormalTexture)?2u:0u)|(!string.IsNullOrEmpty(part.ExtensionTexture)?4u:0u);
            uint shader=cutout?4+textureMask*2+(family.Metal?1u:0u):(masked?1u:0u)+(family.Metal?2u:0u);
            parts[i]=new NativePassPart{Mesh=model.SharedMesh,First=part.IndexStart,Count=(uint)part.Indices.Length,Material=PassMaterialId(part.MaterialName),Shader=shader,Flags=(masked?1u:0u)|(part.Technique==MyMeshDrawTechnique.ALPHA_MASKED?2u:0u)|(cutout?4u:0u)|(part.Technique!=MyMeshDrawTechnique.MESH?8u:0u),
                Color=TextureCache.GetTexture(t.ColorMetalFileName??part.ColorTexture),Normal=TextureCache.GetWorldNormal(t.NormalGlossFileName??part.NormalTexture),Extensions=TextureCache.GetWorldExtensions(t.ExtensionsFileName??part.ExtensionTexture),Alpha=TextureCache.GetWorldAlpha(t.AlphamaskFileName??part.AlphaTexture)};
        }
        bool glass=model.Parts.Any(p=>p.Technique==MyMeshDrawTechnique.GLASS);
        ulong replacement=family.Mixed?backend.RegisterMixedPassModel(parts,glass):backend.RegisterPassModel(parts);backend.BindPassLevel(family.Handle,(uint)lod,replacement);
        if(family.Levels.TryGetValue(lod,out ulong previous))nativePassRetiredModels.Add(previous);
        family.Levels[lod]=replacement;
    }
    private static unsafe NativePassAppearance PassAppearance(uint material,Color tint,float emissivity,bool visible)
    {
        ulong packed=new HalfVector4(new Vector4(tint.ToVector3(),emissivity)).PackedValue;
        var value=new NativePassAppearance{Material=material,Visible=visible?1u:0u};for(int i=0;i<4;i++)value.Color[i]=(ushort)(packed>>(16*i));return value;
    }
    private unsafe NativePassActor PassActorInput(ActorData data,PassFamily family,List<NativePassAppearance> appearance,bool replaceAppearance=true)
    {
        var actorFrame=BuildFrameOf(data);var matrix=actorFrame.World;var bounds=actorFrame.Bounds;
        var actor=new NativePassActor{Handle=data.PassHandle,Owner=data.Id,Family=family.Handle,Group=data.OcclusionGroup?.QueryId??0,Scale=(float)actorFrame.ForwardScale,Lod=data.NewLod.Export(),HaveCamera=data.HaveNewViewCamera?1u:0u,AppearanceOffset=(uint)appearance.Count};
        if(!(actor.Scale>0))actor.Scale=1;
        actor.Flags=32u|(actorFrame.Visible?1u:0u)|((data.Flags&RenderFlags.SkipInMainView)!=0?2u:0u)|((data.Flags&RenderFlags.SkipInForward)!=0?4u:0u)|((data.Flags&RenderFlags.CastShadows)!=0?8u:0u)|((data.Flags&RenderFlags.SkipInDepth)==0?16u:0u)|(data.DynamicShadow?64u:0u);
        actor.Translation[0]=matrix.M41;actor.Translation[1]=matrix.M42;actor.Translation[2]=matrix.M43;
        actor.Bounds[0]=bounds.Min.X;actor.Bounds[1]=bounds.Min.Y;actor.Bounds[2]=bounds.Min.Z;actor.Bounds[3]=bounds.Max.X;actor.Bounds[4]=bounds.Max.Y;actor.Bounds[5]=bounds.Max.Z;
        actor.Basis[0]=(float)matrix.M11;actor.Basis[1]=(float)matrix.M21;actor.Basis[2]=(float)matrix.M31;actor.Basis[3]=(float)matrix.M12;actor.Basis[4]=(float)matrix.M22;actor.Basis[5]=(float)matrix.M32;actor.Basis[6]=(float)matrix.M13;actor.Basis[7]=(float)matrix.M23;actor.Basis[8]=(float)matrix.M33;
        ulong key=new HalfVector4(new Vector4(data.Hsv+colorizeHsv,0)).PackedValue;for(int i=0;i<3;i++)actor.KeyColor[i]=(ushort)(key>>(16*i));
        actor.LastCamera[0]=data.NewViewCamera.X;actor.LastCamera[1]=data.NewViewCamera.Y;actor.LastCamera[2]=data.NewViewCamera.Z;
        if(replaceAppearance){
            appearance.Add(PassAppearance(uint.MaxValue,data.Color,1,true));
            foreach(var pair in data.Materials){var item=pair.Value;bool shown=(item.Flags.Add&RenderFlags.SkipInMainView)==0&&(item.Flags.Remove&RenderFlags.Visible)==0;appearance.Add(PassAppearance(PassMaterialId(pair.Key),item.Color??data.Color,item.Emissivity,shown));}
        }else actor.Flags|=128; // Transform/ownership input preserves native resident materials.
        actor.AppearanceCount=(uint)appearance.Count-actor.AppearanceOffset;return actor;
    }
    private void RemoveNativePassActor(ActorData actor,bool handoff=true,bool gpu=true,bool markSpots=true)
    {
        if(gpu)RemoveGpuActor(actor,handoff);if(actor.PassHandle==0)return;
        if(handoff){var state=actor.NewLod.Export();var camera=actor.NewViewCamera;bool have=actor.HaveNewViewCamera;backend.PassActorSelector(actor.PassHandle,false,ref state,ref camera,ref have);actor.NewLod.Import(state);actor.NewViewCamera=camera;actor.HaveNewViewCamera=have;}
        backend.RemovePassResource(2,actor.PassHandle);actor.PassHandle=0;actor.PassOwned=false;SyncIndexMembership(actor);if(backend.StableMainOrderEnabled)backend.RemoveResidentMainOwner(actor.Id);actor.PassFamily?.Members.Remove(actor);actor.PassFamily=null;actor.PassBindingDirty=true;actor.PassAppearanceDirty=true;
        // Releases queued from messages pass markSpots:false: their marks went to a light frame that was then reset.
        if(markSpots&&actor.HaveShadowPose){MarkSpots(actor.ShadowCenter,actor.ShadowRadius,false);MarkSpots(actor.ShadowCenter,actor.ShadowRadius,true);}
    }
    readonly List<NativePassActor> passUpdates=new();readonly List<NativePassAppearance> passAppearance=new();
    NativePassActor[] passUpdateArray=Array.Empty<NativePassActor>();NativePassAppearance[] passAppearanceArray=Array.Empty<NativePassAppearance>();
    private void CommitNativePassActors()
    {
        using var profile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassCommits);
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.GpuActorCommits))CommitGpuActors();using var passProfile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.PassActorCommits);bool enabled=NativePassSceneEnabled&&backend.NativePassReady&&(!gpuActive||GpuHybridPassEnabled);
        bool prerequisites=NewActorViewsEnabled&&GroupOcclusionEnabled&&backend.SharedModelGeometryEnabled&&ShadowSystem!=null&&ShadowSystem.StockSchedulingEnabled&&ShadowSystem.StockFittingEnabled;
        // Default ownership yields to the managed path whenever a prerequisite
        // policy is off; only an explicitly requested native scene is strict.
        if(enabled&&!prerequisites){if(NativePassPolicy.Explicit)throw new InvalidOperationException("Native pass scene requires stock new views, group occlusion, shared depth geometry and stock shadow fitting/scheduling.");enabled=false;}
        if(enabled!=nativePassActive){nativePassActive=enabled;if(enabled){RefreshGroupBounds();nativePassDirty.UnionWith(buildActors.Values);}else{foreach(var data in buildActors.Values)RemoveNativePassActor(data,gpu:false);backend.ClearPassFrame();}}
        if(!enabled)return;
        if(nativePassMixedActive!=NativeMixedOpaqueEnabled){nativePassMixedActive=NativeMixedOpaqueEnabled;foreach(var actor in buildActors.Values){actor.PassBindingDirty=true;DirtyNativePass(actor);}}
        foreach(uint id in previousNativeExclusions)if(!buildLights.Excluded.Contains(id)&&buildActors.TryGetValue(id,out var old))DirtyNativePass(old,appearance:false);
        foreach(uint id in buildLights.Excluded)if(!previousNativeExclusions.Contains(id)&&buildActors.TryGetValue(id,out var current))DirtyNativePass(current,appearance:false);
        previousNativeExclusions.Clear();previousNativeExclusions.UnionWith(buildLights.Excluded);
        RendererCpuProfiler.Add(RendererCpuProfiler.Phase.PassDirtyActors,0,nativePassDirty.Count);
        var updates=passUpdates;var appearance=passAppearance;updates.Clear();appearance.Clear();
        foreach(var data in nativePassDirty){
            if(BuildFrameOf(data).Destroyed||!buildActors.ContainsKey(data.Id))continue;
            // The GPU and native CPU selectors own disjoint actor sets.
            if(data.GpuOwned||!PassActorSupported(data)){RemoveNativePassActor(data,gpu:false);continue;}
            var family=GetPassFamily(data);if(family.Unsupported){RemoveNativePassActor(data,gpu:false);continue;}
            if(!family.Levels.ContainsKey(0))ResolvePassLevel(family,0);
            if(data.PassHandle==0){var localAppearance=new List<NativePassAppearance>();var input=PassActorInput(data,family,localAppearance);data.PassHandle=backend.RegisterPassActor(ref input,localAppearance.ToArray());data.PassOwned=true;SyncIndexMembership(data);nativePassRegistrations++;}
            else updates.Add(PassActorInput(data,family,appearance,data.PassAppearanceDirty));
            data.PassAppearanceDirty=false;
            // Same key the traversal would declare for this actor's root.
            if(backend.StableMainOrderEnabled)backend.SetResidentMainOwner(data.Id,(data.Flags&RenderFlags.SkipInMainView)==0?MainGroupKey(data,true):null);
        }
        nativePassDirty.Clear();if(updates.Count!=0){
            // Reused buffers: the native call copies what it needs before returning.
            if(passUpdateArray.Length<updates.Count)passUpdateArray=new NativePassActor[updates.Count*2];if(passAppearanceArray.Length<appearance.Count)passAppearanceArray=new NativePassAppearance[appearance.Count*2];
            updates.CopyTo(passUpdateArray);appearance.CopyTo(passAppearanceArray);
            backend.UpdatePassActors(passUpdateArray,updates.Count,passAppearanceArray,appearance.Count);nativePassCommits+=updates.Count;}
    }
    private static unsafe NativePassView PassView(uint id,uint kind,BoundingFrustumD frustum,MyPassLoddingSetting lod,uint flags=1,uint light=0,double minimum=0,double maximum=0)
    {
        var view=new NativePassView{Id=id,Kind=kind,Flags=flags,Light=light,MinimumLod=lod.MinLod,Shift=lod.LodShift,VisibleShift=lod.LodShiftVisible,MinimumSizeSquared=minimum,MaximumDistance=maximum};
        if(frustum!=null){
            view.Flags|=2;var m=frustum.Matrix;
            // Same six stock zero-to-one clip inequalities. Normalization is
            // unnecessary for AABB rejection and divides by zero for the
            // infinite complementary probe projection's unbounded plane.
            PlaneD[] planes={new(-m.M13,-m.M23,-m.M33,-m.M43),new(-m.M14+m.M13,-m.M24+m.M23,-m.M34+m.M33,-m.M44+m.M43),new(-m.M14-m.M11,-m.M24-m.M21,-m.M34-m.M31,-m.M44-m.M41),new(-m.M14+m.M11,-m.M24+m.M21,-m.M34+m.M31,-m.M44+m.M41),new(-m.M14+m.M12,-m.M24+m.M22,-m.M34+m.M32,-m.M44+m.M42),new(-m.M14-m.M12,-m.M24-m.M22,-m.M34-m.M32,-m.M44-m.M42)};
            for(int i=0;i<6;i++){view.Planes[i*4]=planes[i].Normal.X;view.Planes[i*4+1]=planes[i].Normal.Y;view.Planes[i*4+2]=planes[i].Normal.Z;view.Planes[i*4+3]=planes[i].D;}
        }
        return view;
    }
    // Early pass preparation (opt-in, see EarlyPassPrepareEnabled):
    // BeginNativePassPrepare builds the views from the probe plan and starts the native prepare on its
    // worker before voxel emission and LightingSetup. Publication rebuilds the views from the published
    // probe state and keeps the early preparation only if both are byte-identical; otherwise it cancels
    // and prepares again, so the output never depends on the prediction.
    // Default (SE_VULKAN_EARLY_PASS_PREPARE=0 turns it off). It was slower until its native call became a scene call
    // and the probe plan stopped reading GetProbeStats, both of which waited for the in-flight recording.
    public bool EarlyPassPrepareEnabled {get;set;}=System.Environment.GetEnvironmentVariable("SE_VULKAN_EARLY_PASS_PREPARE")!="0";
    public long EarlyPrepareHits {get;private set;}public long EarlyPrepareMisses {get;private set;}
    bool earlyPrepared;NativePassFrame earlyFrame;NativePassView[] earlyViews=new NativePassView[32];int earlyViewCount;
    public void BeginNativePassPrepare(float[] probeProjections,uint probeFaces)
    {
        earlyPrepared=false;if(!EarlyPassPrepareEnabled||!nativePassActive||gpuActive||probeProjections==null)return;
        var views=BuildNativeViews(out earlyFrame,probeProjections,probeFaces);earlyViewCount=views.Count;
        if(earlyViews.Length<earlyViewCount)earlyViews=new NativePassView[earlyViewCount*2];views.CopyTo(earlyViews);
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassPrepare))backend.PreparePassFrameAsync(ref earlyFrame,earlyViews,earlyViewCount);earlyPrepared=true;
    }
    static unsafe bool SameBytes(byte* a,byte* b,int bytes){for(int i=0;i<bytes;i++)if(a[i]!=b[i])return false;return true;}
    unsafe bool EarlyPreparationMatches(ref NativePassFrame frame,List<NativePassView> views)
    {
        if(views.Count!=earlyViewCount)return false;var early=earlyFrame;var current=frame;
        if(!SameBytes((byte*)&early,(byte*)&current,sizeof(NativePassFrame)))return false;
        if(passViewArray.Length<views.Count)passViewArray=new NativePassView[Math.Max(views.Count,passViewArray.Length*2)];views.CopyTo(passViewArray);
        fixed(NativePassView* a=earlyViews)fixed(NativePassView* b=passViewArray)return SameBytes((byte*)a,(byte*)b,views.Count*sizeof(NativePassView));
    }
    readonly NativePassPreparationBuffer passPreparation=new();NativePassQueryResult[] passResults=Array.Empty<NativePassQueryResult>();NativePassTransparent[] passTransparent=Array.Empty<NativePassTransparent>();
    // Phase 4 step 1 (SE_VULKAN_OVERLAP_PUBLICATION=1, needs early preparation): the native preparation starts right
    // after the native commits (overlapping the traversal, through PrepareInputs), and the native publish runs as a
    // render job between BeginNativePassPublication (after the traversal) and FinishNativePassPublication (after
    // lighting setup), overlapping voxels, flares and lighting setup. The publish uses the views prepared from the
    // probe plan; Finish rebuilds them from the configured probes and, on a mismatch (rare: a probe reset), publishes
    // again synchronously, so the frame never keeps a prediction that differs. Queries still run after the traversal,
    // in the same order as before.
    public static readonly bool OverlapPublicationEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_OVERLAP_PUBLICATION")=="1";
    // The probe plan for the early preparation: (face projections, face mask). Set by the renderer.
    public Func<(float[] Projections,uint Faces)> PrepareInputs;
    bool overlapPublication,publishPending,deferredPublication;int publishCount;RenderJobs.Job? publishJob;public long PublicationRepublishes{get;private set;}
    void BeginEarlyPassPrepare(){if(!OverlapPublicationEnabled||!EarlyPassPrepareEnabled||PrepareInputs==null||!nativePassActive||gpuActive)return;var inputs=PrepareInputs();BeginNativePassPrepare(inputs.Projections,inputs.Faces);earlyFromScene=true;}
    bool earlyFromScene;
    // Overlapped publish timing (ms per publish): queue delay before a worker took it, its run time, the render
    // thread's wait at the join, and how long the result waited for the join.
    long publishQueueTicks,publishRunTicks,publishJoinTicks,publishSlackTicks,publishEnd,publishJobs;
    public string PublicationTiming(){double k=1000.0/System.Diagnostics.Stopwatch.Frequency/Math.Max(1,publishJobs);return "queue "+(publishQueueTicks*k).ToString("0.000")+" ms, run "+(publishRunTicks*k).ToString("0.000")+" ms, join wait "+(publishJoinTicks*k).ToString("0.000")+" ms, ready early "+(publishSlackTicks*k).ToString("0.000")+" ms";}
    public void PublishNativePassScene(){BeginNativePassPublication(false);FinishNativePassPublication();}
    // Prepared (or prepares), resolves missing levels and queries, and publishes, as a job when overlapping.
    public unsafe void BeginNativePassPublication(bool overlap=true)
    {
        overlapPublication=false;publishJob=null;deferredPublication=false;
        // Overlap only from a scene-started early preparation; it is checked against the configured probes in Finish.
        // Without one, the whole publication waits for Finish (after probes.Configure), exactly as before.
        if(overlap&&!(earlyPrepared&&earlyFromScene)){deferredPublication=true;earlyFromScene=false;return;}
        PublishGpuScene();if(!nativePassActive)return;using var profile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassPublication);
        bool early=earlyPrepared;
        if(overlap){overlapPublication=true;earlyPrepared=false;}
        else{
            var views=BuildNativeViews(out NativePassFrame frame);earlyPrepared=false;
            if(early&&EarlyPreparationMatches(ref frame,views))EarlyPrepareHits++;
            else{
                if(early){EarlyPrepareMisses++;backend.CancelPassFrame();}
                if(passViewArray.Length<views.Count)passViewArray=new NativePassView[Math.Max(views.Count,passViewArray.Length*2)];views.CopyTo(passViewArray);
                using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassPrepare))backend.PreparePassFrame(ref frame,passViewArray,views.Count);
            }
        }
        earlyFromScene=false;publishPending=true;
        try{ResolveAndQuery();}
        catch{publishPending=false;backend.CancelPassFrame();throw;}
        if(overlapPublication){int count=publishCount;long launched=System.Diagnostics.Stopwatch.GetTimestamp();publishJob=RenderJobs.Start(()=>{long start=System.Diagnostics.Stopwatch.GetTimestamp();backend.PublishPassFrame(passResults,count);long end=System.Diagnostics.Stopwatch.GetTimestamp();publishQueueTicks+=start-launched;publishRunTicks+=end-start;publishEnd=end;});}
        else{try{using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassPublish))backend.PublishPassFrame(passResults,publishCount);publishPending=false;}catch{publishPending=false;backend.CancelPassFrame();throw;}}
    }
    void ResolveAndQuery()
    {
        var preparation=passPreparation;
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassResources)){
            backend.GetPassPreparation(preparation);for(int i=0;i<preparation.MissingCount;i++){var request=preparation.Missing[i];ResolvePassLevel(nativePassFamilyByHandle[request.Family],(int)request.Lod);}
        }
        int resultCount=preparation.QueryCount;
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassQueries)){
        if(passResults.Length<resultCount)passResults=new NativePassQueryResult[Math.Max(resultCount,passResults.Length*2)];var results=passResults;
        for(int i=0;i<resultCount;i++){var query=preparation.Queries[i];ulong hidden=0;if(buildActors.TryGetValue(query.Representative,out var actor)){if((query.Views&1)!=0&&QueryGroupVisibility(query.Representative))hidden|=1;uint cascades=(uint)(query.Views>>1)&255u;hidden|=(ulong)(cascades&~FilterShadowGroupCascades(actor,cascades))<<1;}results[i]=new NativePassQueryResult{Group=query.Group,HiddenViews=hidden};}
        }
        publishCount=resultCount;
    }
    // Joins an overlapped publish, republishes if the configured probe views differ from the plan, then emits
    // glass and fallbacks, publishes the cells and ends visibility.
    public unsafe void FinishNativePassPublication()
    {
        if(deferredPublication){deferredPublication=false;BeginNativePassPublication(false);}
        if(!nativePassActive){if(gpuActive)FinishPassVisibility();return;}
        using var profile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassPublication);
        if(publishJob is RenderJobs.Job job){publishJob=null;
            try{long joinStart=System.Diagnostics.Stopwatch.GetTimestamp();using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.PublicationJoin))job.Wait();long joined=System.Diagnostics.Stopwatch.GetTimestamp();publishJoinTicks+=joined-joinStart;publishSlackTicks+=Math.Max(0,joinStart-publishEnd);publishJobs++;publishPending=false;}
            catch{publishPending=false;throw;}
            var views=BuildNativeViews(out NativePassFrame frame);
            if(EarlyPreparationMatches(ref frame,views))EarlyPrepareHits++;
            else{
                // The probe configuration differs from the plan: prepare and publish again from the configured views.
                EarlyPrepareMisses++;PublicationRepublishes++;
                if(passViewArray.Length<views.Count)passViewArray=new NativePassView[Math.Max(views.Count,passViewArray.Length*2)];views.CopyTo(passViewArray);
                using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassPrepare))backend.PreparePassFrame(ref frame,passViewArray,views.Count);
                try{ResolveAndQuery();using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassPublish))backend.PublishPassFrame(passResults,publishCount);}
                catch{backend.CancelPassFrame();throw;}
            }
        }
        else if(publishPending){publishPending=false;}
        var preparation=passPreparation;
        if(NativeMixedOpaqueEnabled){int tickets=backend.GetPassTransparentRequests(ref passTransparent);for(int i=0;i<tickets;i++)DrawNativePassGlass(passTransparent[i]);}
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassFallbacks)){
        backend.GetPassPreparation(preparation);
        for(int f=0;f<preparation.FallbackCount;f++){var fallback=preparation.Fallbacks[f];if(buildActors.TryGetValue(fallback.Owner,out var data)){
            nativePassFallbacks++;RemoveNativePassActor(data,gpu:false);data.NewLod.Import(fallback.Lod);DirtyNativePass(data);DrawNativePassFallback(data);
        }}
        }
        PublishCells();
        FinishPassVisibility();
    }
    private void FinishPassVisibility()
    {
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassEndVisibility)){
        foreach(ulong model in nativePassRetiredModels)backend.RemovePassResource(0,model);nativePassRetiredModels.Clear();
        EndOcclusion();EndShadowGroupOcclusion();backend.ShadowExclusions=frameShadowExclusions.ToArray();backend.SetSpotRedraw(buildLights.SpotStatic,buildLights.SpotDynamic);
        }
    }
    // Reused each frame; the native prepare copies the views it is given.
    readonly List<NativePassView> passViews=new();NativePassView[] passViewArray=new NativePassView[32];
    // View frusta are rebuilt every frame: reuse one object per probe face (0-5) and per spot (6+); PassView only reads planes.
    readonly List<BoundingFrustumD> frustumPool=new();
    BoundingFrustumD PooledFrustum(int index,MatrixD matrix){while(frustumPool.Count<=index)frustumPool.Add(new BoundingFrustumD(MatrixD.Identity));var frustum=frustumPool[index];frustum.Matrix=matrix;return frustum;}
    private List<NativePassView> BuildNativeViews(out NativePassFrame frame)=>BuildNativeViews(out frame,backend.CurrentProbeConfig.Projections,backend.CurrentProbeFaceMask());
    private unsafe List<NativePassView> BuildNativeViews(out NativePassFrame frame,float[] probeProjections,uint probeFaces)
    {
        var views=passViews;views.Clear();
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativePassFrameInputs)){
        var global=actorLodSettings.Global;frame=new NativePassFrame{Coefficient=lodFov>0?(float)(Math.Tan(lodFov*.5)/Math.Tan(70*Math.PI/360))*1080/Math.Max(1,backend.PresentationHeight):1,Delta=FrameView.LastFrameDelta,GlobalFlags=(global.EnableLodSelection?1u:0u)|(global.IsUpdateEnabled?2u:0u),Selection=global.LodSelection,SmoothDistance=global.MaxDistanceForSmoothCameraMovement};
        frame.Camera[0]=FrameView.CameraPosition.X;frame.Camera[1]=FrameView.CameraPosition.Y;frame.Camera[2]=FrameView.CameraPosition.Z;
        frame.Global[0]=global.HisteresisRatio;frame.Global[1]=global.TransitionDeadZoneConst;frame.Global[2]=global.TransitionDeadZoneDistanceMult;frame.Global[3]=global.MaxTransitionInSeconds;frame.Global[4]=global.MinTransitionInSeconds;frame.Global[5]=global.ObjectDistanceAdd;frame.Global[6]=global.ObjectDistanceMult;
        views.Add(PassView(0,0,frustum,actorLodSettings.GBuffer));
        for(int c=0;c<8;c++)if((ShadowSystem.UpdateMask&(1u<<c))!=0){var lod=c<actorLodSettings.CascadeDepths.Length?actorLodSettings.CascadeDepths[c]:actorLodSettings.SingleDepth;float threshold=ShadowSystem.Settings.Cascades[c].SkippingSmallObjectThreshold,factor=ShadowSystem.ProjectionFactors[c];views.Add(PassView((uint)c+1,1,ShadowSystem.CasterFrustum(c),lod,minimum:threshold*threshold/(factor*factor)));}
        uint faces=probeFaces;
        if(ProbeDrawDistance>0)for(int face=0;face<6;face++)if((faces&(1u<<face))!=0){var p=probeProjections;int at=face*16;var relative=new MatrixD(p[at],p[at+1],p[at+2],p[at+3],p[at+4],p[at+5],p[at+6],p[at+7],p[at+8],p[at+9],p[at+10],p[at+11],p[at+12],p[at+13],p[at+14],p[at+15]);var world=MatrixD.CreateTranslation(-FrameView.CameraPosition)*relative;views.Add(PassView((uint)face+9,2,PooledFrustum(face,world),actorLodSettings.Forward,maximum:ProbeDrawDistance));}
        for(int slot=0;slot<buildLights.Spots.Count;slot++){var spot=buildLights.Spots[slot];var spotFrustum=PooledFrustum(6+slot,spot.WorldProjection);views.Add(PassView((uint)(15+slot*2),1,spotFrustum,actorLodSettings.SingleDepth,1|8,(uint)spot.Index));views.Add(PassView((uint)(16+slot*2),1,spotFrustum,actorLodSettings.SingleDepth,1|4,(uint)spot.Index));}
        }
        return views;
    }
    private void DrawNativePassFallback(ActorData data)
    {
        if(data.Model==null||!BuildFrameOf(data).Visible)return;var bounds=data.Bounds;bool probeOnly=(data.Flags&RenderFlags.SkipInMainView)!=0||frustum!=null&&frustum.Contains(bounds)==ContainmentType.Disjoint;
        double distance=Vector3D.Distance(bounds.Center,FrameView.CameraPosition);bool outside=ProbeDrawDistance<=0||distance>ProbeDrawDistance+bounds.HalfExtents.Length();
        bool hidden=!probeOnly&&QueryActorVisibility(data.Id,bounds);if(!probeOnly)visible.Add(data.Id);
        DrawActorLods(backend,data,BuildFrameOf(data).World,probeOnly,hidden,outside,bounds);
    }
    // Pass glass cache (plan 1a′ step 1): a pass actor's glass parts for one LOD model, resolved once. Each part keeps
    // its mesh, textures, glass material bytes and an Object constants template; per ticket only the world matrix and
    // the alpha are written into a copy. Valid while the model, materials, colour, HSV, dithering, texture
    // generation and the transparent multipliers hold. On by default (pair a1: publication -0.12 ms);
    // SE_VULKAN_PASS_GLASS_CACHE=0, or the PassGlassCacheEnabled lane toggle, turns it off.
    internal sealed class PassGlassEntry
    {
        public VulkanModel Model;public uint MaterialRevision;public Color Color;public Vector3 Hsv;public float Dithering;public long Textures;
        public Vector4 ColorMultiplier;public float ReflectivityMultiplier,FresnelMultiplier,GlossMultiplier;public int Unsupported;public PassGlassPart[] Parts;
    }
    internal readonly struct PassGlassPart
    {
        public readonly ulong Mesh,Color,Normal;public readonly byte[] Material,Constants;public readonly bool Culling;
        public PassGlassPart(ulong mesh,ulong color,ulong normal,byte[] material,byte[] constants,bool culling){Mesh=mesh;Color=color;Normal=normal;Material=material;Constants=constants;Culling=culling;}
    }
    public bool PassGlassCacheEnabled {get;set;}=System.Environment.GetEnvironmentVariable("SE_VULKAN_PASS_GLASS_CACHE")!="0";
    int glassAlphaOffset=-1;ShaderMetadata glassAlphaLayout;WorldConstants.MatrixRows glassRows;
    PassGlassEntry PassGlassFor(ActorData actor,VulkanModel model)
    {
        var settings=RenderSettings;Vector3 hsv=actor.Hsv+colorizeHsv;long textures=TextureCache.Generation;var entries=actor.PassGlass;
        if(entries!=null)foreach(var e in entries)if(ReferenceEquals(e.Model,model)){
            if(e.MaterialRevision==actor.MaterialRevision&&e.Color==actor.Color&&e.Hsv==hsv&&e.Dithering==actor.Dithering&&e.Textures==textures&&e.ColorMultiplier==settings.TransparentColorMultiplier&&e.ReflectivityMultiplier==settings.TransparentReflectivityMultiplier&&e.FresnelMultiplier==settings.TransparentFresnelMultiplier&&e.GlossMultiplier==settings.TransparentGlossMultiplier)return e;
            break;
        }
        var layout=backend.GlassLayouts[0];
        if(!ReferenceEquals(layout,glassAlphaLayout)){glassAlphaLayout=layout;glassAlphaOffset=new ReflectedConstantBuffer(layout,"Object").OffsetOf("object_.custom_alpha");glassRows=WorldConstants.ObjectRows(layout);}
        var entry=new PassGlassEntry{Model=model,MaterialRevision=actor.MaterialRevision,Color=actor.Color,Hsv=hsv,Dithering=actor.Dithering,Textures=textures,
            ColorMultiplier=settings.TransparentColorMultiplier,ReflectivityMultiplier=settings.TransparentReflectivityMultiplier,FresnelMultiplier=settings.TransparentFresnelMultiplier,GlossMultiplier=settings.TransparentGlossMultiplier};
        var parts=new List<PassGlassPart>();bool complete=true;
        foreach(var part in model.Parts){
            if(part.Technique!=MyMeshDrawTechnique.GLASS)continue;
            if(!MyTransparentMaterials.TryGetMaterial(VRage.Utils.MyStringId.GetOrCompute(part.MaterialName??string.Empty),out var glass)){entry.Unsupported++;continue;}
            actor.Materials.TryGetValue(part.MaterialName??string.Empty,out var material);
            if(material!=null&&((material.Flags.Add&RenderFlags.SkipInMainView)!=0||(material.Flags.Remove&RenderFlags.Visible)!=0))continue;
            // The template carries everything but the matrix and the alpha, which are written per ticket.
            var template=WorldConstants.Object(layout,MatrixD.Identity,(material?.Color??actor.Color).ToVector3(),hsv,material?.Emissivity??1,0,null,actor.Dithering,false,255);
            string colorPath=material?.Textures.ColorMetalFileName??glass.Texture,normalPath=material?.Textures.NormalGlossFileName??glass.GlossTexture;
            ulong color=TextureCache.GetTexture(colorPath),normal=TextureCache.GetTexture(normalPath,false);
            // Off the texture owner a texture still loading returns 0; such an entry is used once, not kept.
            if(color==0&&!string.IsNullOrWhiteSpace(colorPath)||normal==0&&!string.IsNullOrWhiteSpace(normalPath))complete=false;
            parts.Add(new PassGlassPart(part.Mesh,color,normal,NativeBackend.GlassMaterial(glass,model.Bounds.HalfExtents.X,RenderSettings),template,glass.TriangleFaceCulling));
        }
        entry.Parts=parts.ToArray();
        if(!complete)return entry;
        // One entry per LOD model the actor has shown glass at; replace a stale entry for the same model in place. No lambda:
        // one capturing `model` made C# allocate its closure on entry, on every call and cache hit (~150 MB per combat leg).
        if(entries==null)actor.PassGlass=new[]{entry};
        else{int i=-1;for(int k=0;k<entries.Length;k++)if(ReferenceEquals(entries[k].Model,model)){i=k;break;}if(i>=0)entries[i]=entry;else{Array.Resize(ref entries,entries.Length+1);entries[entries.Length-1]=entry;actor.PassGlass=entries;}}
        return entry;
    }
    private void DrawNativePassGlass(NativePassTransparent ticket)
    {
        if(!RenderSettings.DrawTransparentModelsInstanced)return;
        if(!buildActors.TryGetValue(ticket.Owner,out var actor)||!actor.PassOwned||actor.PassHandle!=ticket.Actor)return;
        var model=models.GetLod(actor.Model,(int)ticket.Lod);var world=BuildFrameOf(actor).World;world.Translation-=FrameView.CameraPosition;
        using var profile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.GlassParts,false);
        if(PassGlassCacheEnabled){
            var entry=PassGlassFor(actor,model);UnsupportedMaterialDraws+=entry.Unsupported;
            foreach(var part in entry.Parts){
                var constants=(byte[])part.Constants.Clone();WorldConstants.WriteMatrix(constants,glassRows,world);unsafe{fixed(byte* raw=constants)*(float*)(raw+glassAlphaOffset)=ticket.Alpha;}
                backend.AddGlassPacket(0,part.Mesh,part.Color,part.Normal,constants,part.Material,triangleFaceCulling:part.Culling);DrawnMeshes++;
            }
            return;
        }
        foreach(var part in model.Parts){
            if(part.Technique!=MyMeshDrawTechnique.GLASS)continue;
            if(!MyTransparentMaterials.TryGetMaterial(VRage.Utils.MyStringId.GetOrCompute(part.MaterialName??string.Empty),out var glass)){UnsupportedMaterialDraws++;continue;}
            actor.Materials.TryGetValue(part.MaterialName??string.Empty,out var material);
            if(material!=null&&((material.Flags.Add&RenderFlags.SkipInMainView)!=0||(material.Flags.Remove&RenderFlags.Visible)!=0))continue;
            var constants=WorldConstants.Object(backend.GlassLayouts[0],world,(material?.Color??actor.Color).ToVector3(),actor.Hsv+colorizeHsv,material?.Emissivity??1,ticket.Alpha,null,actor.Dithering,false,255);
            backend.AddGlassPacket(0,part.Mesh,TextureCache.GetTexture(material?.Textures.ColorMetalFileName??glass.Texture),TextureCache.GetTexture(material?.Textures.NormalGlossFileName??glass.GlossTexture,false),constants,NativeBackend.GlassMaterial(glass,model.Bounds.HalfExtents.X,RenderSettings),triangleFaceCulling:glass.TriangleFaceCulling);DrawnMeshes++;
        }
    }
    private void ClearNativePassScene()
    {
        ClearGpuOwnership();if(backend.NativePassReady)backend.ClearPassFrame();
        foreach(var family in nativePassFamilies.Values){foreach(ulong model in family.Levels.Values)backend.RemovePassResource(0,model);backend.RemovePassResource(1,family.Handle);}
        foreach(ulong model in nativePassRetiredModels)backend.RemovePassResource(0,model);
        nativePassFamilies.Clear();nativePassFamilyByHandle.Clear();nativePassMaterials.Clear();nativePassRetiredModels.Clear();nativePassDirty.Clear();previousNativeExclusions.Clear();nativePassActive=false;
    }
}
