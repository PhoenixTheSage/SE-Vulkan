using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using Sandbox;
using VRage.Game;
using VRage;
using VRageMath;
using VRageRender;
using ClientPlugin.Rendering;
using ClientPlugin.Rendering.Scene;

namespace ScenePerformanceHarness;

// SE_VULKAN_SPECTATOR_FLIGHT=1: drives the spectator camera on a scripted path past
// the nearest asteroid and low over the nearest planet, with renderer defaults kept
// (like the camera sweep), and logs every presented frame: the present interval and
// the voxel work that ran since the previous present (clipmap update, cell applies,
// voxel-attributed launch joins, material page builds, foliage) plus GC counts.
// Diagnostic lane for voxel-streaming stutter; not a throughput benchmark.
public sealed partial class Plugin
{
    static bool FlightEnabled => Environment.GetEnvironmentVariable("SE_VULKAN_SPECTATOR_FLIGHT")=="1";
    static bool ProductCameraMode => CameraSweepEnabled||FlightEnabled;

    // Accumulator slots. Times in Stopwatch ticks, counts in calls; drained at every present.
    enum Acc { Update, Draw, Plan, Apply, Dispose, Copy, Join, MatCreate, MatPrepare, Foliage, NativeUpload, NativeRemove, DropRecipes, RenderDraw, RenderPresent, GameUpdate, FlushMessages, FlushMeshes, ClipmapUpdate, Count }
    static readonly long[] accTicks=new long[(int)Acc.Count],accCalls=new long[(int)Acc.Count];
    static readonly Dictionary<MethodBase,Acc> accOf=new();
    [ThreadStatic] static int voxelDepth;
    static volatile string flightPhase="load";
    static volatile bool flightRecording;
    static long lastPresent;
    static FieldInfo voxelsFieldFlight;

    struct FlightRow
    {
        public double T,Interval;public string Phase;
        public long[] Ticks,Calls;
        public long MeshUpdates,LodChanges,Groups,ResidentBytes,Recipes;
        public int Gc0,Gc1,Gc2;public double GcPauseMs;
        public double GameUpdateMaxMs;public string SlowPhases;public int Booms;
    }
    static readonly List<FlightRow> flightRows=new(1<<16);
    static long flightStartTicks;

    void InstallFlight(Type renderer)
    {
        harmony.Patch(AccessTools.Method(renderer,"Present"),prefix:new HarmonyMethod(typeof(Plugin),nameof(FlightPresent)));
        // Whole-frame attribution: renderer Draw and Present bodies on the render thread, and the
        // game's update-thread tick (summed and max since the previous present).
        void Wall(MethodBase method,Acc slot){if(method==null)throw new Exception("Flight hook target missing for "+slot);accOf[method]=slot;
            PatchSlot(method,slot);}
        Wall(AccessTools.Method(renderer,"Draw"),Acc.RenderDraw);
        Wall(AccessTools.Method(renderer,"Present"),Acc.RenderPresent);
        Wall(AccessTools.Method(typeof(MySandboxGame),"Update"),Acc.GameUpdate);
        if(expected!="Vulkan")return;
        voxelsFieldFlight=AccessTools.Field(typeof(MyVulkanRender),"voxels");
        var cell=AccessTools.Inner(typeof(VulkanVoxels),"Cell");
        void Time(MethodBase method,Acc slot){if(method==null)throw new Exception("Flight hook target missing for "+slot);accOf[method]=slot;
            PatchSlot(method,slot);}
        Time(AccessTools.Method(typeof(VulkanVoxels),"Update"),Acc.Update);
        Time(AccessTools.Method(typeof(VulkanVoxels),"Draw"),Acc.Draw);
        Time(AccessTools.Method(typeof(VulkanVoxels),"BeginPlan"),Acc.Plan);
        Time(AccessTools.Method(cell,"Apply"),Acc.Apply);
        Time(AccessTools.Method(cell,"Dispose"),Acc.Dispose);
        Time(AccessTools.Method(cell,"UpdateMesh"),Acc.Copy);
        // Build-thread voxel update split: message replay (includes its mesh flush), mesh flushes, the game's clipmap update.
        Time(AccessTools.Method(typeof(VulkanVoxels),"FlushMessages"),Acc.FlushMessages);
        Time(AccessTools.Method(typeof(VulkanVoxels),"FlushMeshes"),Acc.FlushMeshes);
        Time(AccessTools.Method(typeof(VRage.Voxels.Clipmap.MyVoxelClipmap),"Update"),Acc.ClipmapUpdate);
        Time(AccessTools.Method(typeof(VulkanVoxelMaterials),"Create"),Acc.MatCreate);
        Time(AccessTools.Method(typeof(VulkanVoxelMaterials),"Prepare"),Acc.MatPrepare);
        Time(AccessTools.Method(typeof(VulkanFoliage),"Generate"),Acc.Foliage);
        // The voxel scene receives JoinLaunch as a delegate, so the patched body sees those calls.
        // Joins are attributed to voxels only inside VulkanVoxels.Update/Draw/BeginPlan on that thread.
        Time(AccessTools.Method(typeof(MyVulkanRender),"JoinLaunch"),Acc.Join);
        // Managed half of every kind-3 removal: scans the whole world recipe dictionary.
        Time(AccessTools.Method(typeof(ClientPlugin.Rendering.Interop.NativeBackend),"DropWorldRecipes"),Acc.DropRecipes);
        recipesField=AccessTools.Field(typeof(ClientPlugin.Rendering.Interop.NativeBackend),"worldRecipes");
        // GPU-resident opaque membership churn: every add/remove republishes the resident topology.
        var track=AccessTools.Method(typeof(VulkanScene),"TrackGpuVisibleActor");var drop=AccessTools.Method(typeof(VulkanScene),"RemoveGpuActor");
        if(track!=null&&drop!=null){harmony.Patch(track,prefix:new HarmonyMethod(typeof(Plugin),nameof(GpuActorAdded)));harmony.Patch(drop,prefix:new HarmonyMethod(typeof(Plugin),nameof(GpuActorRemoved)));}
    }
    // Each slot patches with its own closed SlotHook<T> class: Harmony's __originalMethod argument built a new
    // MethodBase on every call, about 160 MB over a 1500 m/s leg in the Vulkan process alone (the voxel cell hooks
    // run thousands of times a frame), which inflated its gen-0 and gen-1 counts against DX11.
    interface ISlotTag{Acc Slot{get;}}
    static class SlotHook<T> where T:struct,ISlotTag
    {
        static readonly Acc Slot=default(T).Slot;
        public static void Begin(out long __state)=>AccBegin(Slot,out __state);
        public static void End(long __state)=>AccEnd(Slot,__state);
    }
    struct TagUpdate:ISlotTag{public Acc Slot=>Acc.Update;} struct TagDraw:ISlotTag{public Acc Slot=>Acc.Draw;} struct TagPlan:ISlotTag{public Acc Slot=>Acc.Plan;}
    struct TagApply:ISlotTag{public Acc Slot=>Acc.Apply;} struct TagDispose:ISlotTag{public Acc Slot=>Acc.Dispose;} struct TagCopy:ISlotTag{public Acc Slot=>Acc.Copy;}
    struct TagJoin:ISlotTag{public Acc Slot=>Acc.Join;} struct TagMatCreate:ISlotTag{public Acc Slot=>Acc.MatCreate;} struct TagMatPrepare:ISlotTag{public Acc Slot=>Acc.MatPrepare;}
    struct TagFoliage:ISlotTag{public Acc Slot=>Acc.Foliage;} struct TagDropRecipes:ISlotTag{public Acc Slot=>Acc.DropRecipes;} struct TagRenderDraw:ISlotTag{public Acc Slot=>Acc.RenderDraw;}
    struct TagRenderPresent:ISlotTag{public Acc Slot=>Acc.RenderPresent;} struct TagGameUpdate:ISlotTag{public Acc Slot=>Acc.GameUpdate;} struct TagFlushMessages:ISlotTag{public Acc Slot=>Acc.FlushMessages;}
    struct TagFlushMeshes:ISlotTag{public Acc Slot=>Acc.FlushMeshes;} struct TagClipmapUpdate:ISlotTag{public Acc Slot=>Acc.ClipmapUpdate;}
    static readonly Dictionary<Acc,Type> slotTags=new(){{Acc.Update,typeof(TagUpdate)},{Acc.Draw,typeof(TagDraw)},{Acc.Plan,typeof(TagPlan)},{Acc.Apply,typeof(TagApply)},{Acc.Dispose,typeof(TagDispose)},
        {Acc.Copy,typeof(TagCopy)},{Acc.Join,typeof(TagJoin)},{Acc.MatCreate,typeof(TagMatCreate)},{Acc.MatPrepare,typeof(TagMatPrepare)},{Acc.Foliage,typeof(TagFoliage)},{Acc.DropRecipes,typeof(TagDropRecipes)},
        {Acc.RenderDraw,typeof(TagRenderDraw)},{Acc.RenderPresent,typeof(TagRenderPresent)},{Acc.GameUpdate,typeof(TagGameUpdate)},{Acc.FlushMessages,typeof(TagFlushMessages)},{Acc.FlushMeshes,typeof(TagFlushMeshes)},{Acc.ClipmapUpdate,typeof(TagClipmapUpdate)}};
    void PatchSlot(MethodBase method,Acc slot){var hook=typeof(SlotHook<>).MakeGenericType(slotTags[slot]);
        harmony.Patch(method,prefix:new HarmonyMethod(hook.GetMethod("Begin")),postfix:new HarmonyMethod(hook.GetMethod("End")));}
    static void AccBegin(Acc slot,out long __state)
    {
        if(slot<=Acc.Plan)voxelDepth++;
        if(slot==Acc.Update){nativeIndex[0]=0;nativeIndex[1]=0;}
        if(slot==Acc.RenderDraw)DissectBegin();
        __state=Stopwatch.GetTimestamp();
    }
    static void AccEnd(Acc slot,long __state)
    {
        long elapsed=Stopwatch.GetTimestamp()-__state;
        if(slot==Acc.RenderDraw)DissectEnd();
        if(slot<=Acc.Plan)voxelDepth--;
        if(slot==Acc.Join&&voxelDepth<=0)return;
        Interlocked.Add(ref accTicks[(int)slot],elapsed);Interlocked.Increment(ref accCalls[(int)slot]);
        if(slot==Acc.GameUpdate){long prior;do prior=Interlocked.Read(ref gameUpdateMax);while(elapsed>prior&&Interlocked.CompareExchange(ref gameUpdateMax,elapsed,prior)!=prior);}
    }
    static long gameUpdateMax;
    static readonly Dictionary<string,long[]> gpuChurn=new();
    static readonly Dictionary<Type,FieldInfo> modelFields=new(),nameFields=new();
    static FieldInfo CachedField(Dictionary<Type,FieldInfo> cache,Type type,string name){lock(cache){if(!cache.TryGetValue(type,out var field))cache[type]=field=AccessTools.Field(type,name);return field;}}
    static string ActorModel(object data){var model=CachedField(modelFields,data.GetType(),"Model")?.GetValue(data);return model==null?"(none)":CachedField(nameFields,model.GetType(),"Name")?.GetValue(model) as string??"(unnamed)";}
    static void Churn(object data,int which){if(!flightRecording)return;string name;try{name=ActorModel(data);}catch{name="?";}lock(gpuChurn){if(!gpuChurn.TryGetValue(name,out var c))gpuChurn[name]=c=new long[2];c[which]++;}}
    static void GpuActorAdded(object data)=>Churn(data,0);
    // A compiled read: FieldInfo.GetValue boxed the handle on every removal, which the allocation sampler counted.
    static readonly Dictionary<Type,Func<object,ulong>> handleReaders=new();
    static void GpuActorRemoved(object data){
        Func<object,ulong> read;lock(handleReaders){if(!handleReaders.TryGetValue(data.GetType(),out read)){var field=AccessTools.Field(data.GetType(),"GpuHandle");
            if(field!=null){var target=System.Linq.Expressions.Expression.Parameter(typeof(object));read=System.Linq.Expressions.Expression.Lambda<Func<object,ulong>>(System.Linq.Expressions.Expression.Field(System.Linq.Expressions.Expression.Convert(target,data.GetType()),field),target).Compile();}
            handleReaders[data.GetType()]=read;}}
        if(read!=null&&read(data)!=0)Churn(data,1);}
    ulong[] legTopology,legCosts;
    // Per recorded leg: the renderer's completed frames (all lanes of each frame together), so the
    // slowest frames keep a consistent phase breakdown. Needs SE_VULKAN_CPU_DETAIL=1.
    static readonly ClientPlugin.Diagnostics.RendererCpuProfiler.Window flightWindow=new();
    static string flightWindowLeg;
    readonly List<object> flightPhaseLegs=new();
    void CloseFlightWindow()
    {
        if(flightWindowLeg==null||!ClientPlugin.Diagnostics.RendererCpuProfiler.Enabled){flightWindowLeg=null;return;}
        long closeStart=Stopwatch.GetTimestamp();string closing=flightWindowLeg;try{CloseFlightWindowBody();}
        finally{lock(windowCloses)windowCloses.Add(new{Leg=closing,T=Math.Round((closeStart-flightStartTicks)/(double)Stopwatch.Frequency,3),Ms=Math.Round((Stopwatch.GetTimestamp()-closeStart)*1000.0/Stopwatch.Frequency,2)});}
    }
    // Leg-window closes on the update thread (start time and cost), written to slow-draws.json: the first close of a
    // run coincided with a blocked Vulkan Draw at the end of the first recorded leg.
    static readonly List<object> windowCloses=new();
    void CloseFlightWindowBody()
    {
        TakeSlowRecordings(flightWindowLeg);
        var totals=flightWindow.Capture();var tails=flightWindow.CaptureTails();var names=Enum.GetNames(typeof(ClientPlugin.Diagnostics.RendererCpuProfiler.Phase));
        var backend=(flightRenderer==null?null:BackendField?.GetValue(flightRenderer)) as ClientPlugin.Rendering.Interop.NativeBackend;ulong[] topology=null,costs=null;
        try{topology=backend?.GetGpuTopologyCounts();costs=backend?.GetGpuCpuCosts();}catch{}
        object churn;lock(gpuChurn){churn=gpuChurn.OrderByDescending(e=>e.Value[0]+e.Value[1]).Take(25).ToDictionary(e=>e.Key,e=>new{Added=e.Value[0],Removed=e.Value[1]});gpuChurn.Clear();}
        string[] costNames={"Snapshot","Capacity","Initialize","InitRanges","InitBuffers","InitPipeline","StockPublication","DeltaIndices","DeltaInputs","DeltaAppearance","FrameValidation","StockGeometry","RecordingMembership","OwnedBindings","PlaceNoSlots","PlaceNewFamily","PlaceNoSourceRows","PlaceCapacity","PlaceRanges","RangeRepartition","PublishTotal","PublishIdle","InitFills","AppendFamilies","QueueBody","QueueChanged","QueueApply","QueueChangedActors","AppendFamiliesPlan","AppendFamiliesIdle"};
        flightPhaseLegs.Add(new{Leg=flightWindowLeg,totals.Frames,GpuChurn=churn,
            Publications=topology!=null&&legTopology!=null?(long)(topology[5]-legTopology[5]):-1,TopologyCounts=topology,
            PublicationCostsMs=costs!=null&&legCosts!=null?costNames.Take(Math.Min(costs.Length,legCosts.Length)/2).Select((n,i)=>(n,calls:costs[i*2]-legCosts[i*2],ms:(costs[i*2+1]-legCosts[i*2+1])/1e6)).Where(x=>x.calls!=0).ToDictionary(x=>x.n,x=>new{Calls=x.calls,Ms=Math.Round(x.ms,1)}):null,
            VoxelCells=VoxelCellsLeg(),
            VoxelCalls=totals.Rows.Where(r=>(r.Phase.StartsWith("Voxel")||r.Phase.EndsWith("DirtyActors")||r.Phase=="GpuPrepareInstances"||r.Phase=="GpuRootSkipped"||r.Phase=="GpuActorUpdates"||r.Phase=="GpuRootCarried")&&r.Calls>0).ToDictionary(r=>r.Phase,r=>Math.Round(r.Calls,1)),
            MeanWallMs=totals.Rows.Where(r=>r.WallMs>=.005).OrderByDescending(r=>r.WallMs).ToDictionary(r=>r.Phase,r=>Math.Round(r.WallMs,3)),
            // Thread cycles (millions) and managed allocation (KB) per frame for the same phases: a phase far
            // above its cycles at the box's clock is mostly waiting.
            MeanMCycles=totals.Rows.Where(r=>r.WallMs>=.05&&r.CyclesAvailable).OrderByDescending(r=>r.WallMs).ToDictionary(r=>r.Phase,r=>Math.Round(r.CpuCycles/1e6,3)),
            MeanAllocatedKb=totals.Rows.Where(r=>r.AllocatedBytes>=1024).OrderByDescending(r=>r.AllocatedBytes).ToDictionary(r=>r.Phase,r=>Math.Round(r.AllocatedBytes/1024,1)),
            Slowest=tails.Slowest.Select(f=>new{f.Frame.Sequence,f.Frame.FrameWallMs,f.Frame.Gen0Collections,f.Frame.Gen1Collections,f.Frame.Gen2Collections,
                Phases=f.PhaseWallMs.Select((w,i)=>(w,i)).Where(x=>x.w>=1).OrderByDescending(x=>x.w).ToDictionary(x=>names[x.i],x=>Math.Round(x.w,2))}).ToArray(),
            PhaseMax=PhaseMaxima(tails)});
        flightWindowLeg=null;
    }
    // Each phase's worst single frame (2 ms and up). Separate and not inlined: pinned baseline plugins predate PhaseMax.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static object PhaseMaxima(ClientPlugin.Diagnostics.RendererCpuProfiler.TailSnapshot tails)
    {
        try{return PhaseMaximaRows(tails);}catch(Exception e)when(e is MissingMemberException||e is TypeLoadException){return null;}
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static object PhaseMaximaRows(ClientPlugin.Diagnostics.RendererCpuProfiler.TailSnapshot tails)=>
        tails.PhaseMax?.Where(r=>r.MaxMs>=2).OrderByDescending(r=>r.MaxMs).ToDictionary(r=>r.Phase,r=>new{Ms=Math.Round(r.MaxMs,2),r.Sequence});
    // Resident voxel cells per leg: native draws and stale parts against the parts managed recorded (a stale part is a
    // committed cell that did not draw). Separate and not inlined: pinned baseline plugins predate resident cells.
    long[] voxelCellsAt;
    object VoxelCellsLeg(){try{return VoxelCellsDelta();}catch(Exception e)when(e is MissingMemberException||e is TypeLoadException){return null;}}
    [MethodImpl(MethodImplOptions.NoInlining)]
    long[] VoxelCellsSnapshot()
    {
        var backend=(flightRenderer==null?null:BackendField?.GetValue(flightRenderer)) as ClientPlugin.Rendering.Interop.NativeBackend;var voxels=flightRenderer==null?null:voxelsFieldFlight?.GetValue(flightRenderer) as VulkanVoxels;
        if(backend==null||voxels==null)return null;var stats=backend.GetVoxelCellStats();
        return new[]{(long)stats.Frames,(long)stats.DrawsTotal,(long)stats.StaleTotal,voxels.ResidentDraws,voxels.ResidentCommits,stats.Cells,stats.Parts,
            (long)stats.MeshBatches,(long)stats.MeshUploads,(long)stats.MeshRemoves,(long)stats.MeshSettleNs,(long)stats.MeshUploadNs,(long)stats.MeshRemoveNs,(long)stats.RecipeBatches,(long)stats.RecipeCount,(long)stats.RecipeNs,(long)stats.RecipeValidateNs,(long)stats.RemoveInvalidateNs,(long)stats.RemoveCollectNs,(long)stats.RecipesReused,(long)stats.MeshWaits,(long)stats.MeshWaitNs,voxels.DeferredFlushes,voxels.HeldGeometry};
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    object VoxelCellsDelta()
    {
        var now=VoxelCellsSnapshot();var at=voxelCellsAt;if(now==null||at==null)return null;var voxels=voxelsFieldFlight?.GetValue(flightRenderer) as VulkanVoxels;if(voxels==null)return null;
        double Ms(int i)=>Math.Round((now[i]-at[i])/1e6,1);
        return new{Frames=now[0]-at[0],NativeDraws=now[1]-at[1],Stale=now[2]-at[2],ManagedParts=now[3]-at[3],Commits=now[4]-at[4],LiveCells=now[5],LiveParts=now[6],
            MeshBatches=now[7]-at[7],MeshUploads=now[8]-at[8],MeshRemoves=now[9]-at[9],MeshSettleMs=Ms(10),MeshUploadMs=Ms(11),MeshRemoveMs=Ms(12),RecipeBatches=now[13]-at[13],Recipes=now[14]-at[14],RecipeMs=Ms(15),RecipeValidateMs=Ms(16),RemoveInvalidateMs=Ms(17),RemoveCollectMs=Ms(18),RecipesReused=now[19]-at[19],DefinedCommits=voxels.DefinedCommits,MeshWaits=now[20]-at[20],MeshWaitMs=Ms(21),DeferredFlushes=now[22]-at[22],HeldGeometry=now[23]};
    }
    // SE_VULKAN_FLIGHT_RESIDENT_AB=1: during planet-hold the camera is still; resident cells go off, on, off in the same
    // process with a full-frame screenshot in each phase, so terrain parity is judged against an off/off control.
    static readonly bool residentAb=Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_RESIDENT_AB")=="1";
    int residentAbShot=-1;
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SetResident(bool on)=>VulkanVoxels.ResidentEnabled=on;
    void ResidentAb(FlightLeg leg,double t)
    {
        if(!residentAb||expected!="Vulkan")return;
        if(leg.Name!="planet-hold"){if(residentAbShot>=0){SetResident(true);residentAbShot=-1;}return;}
        int phase=Math.Min(2,(int)(t/3));SetResident(phase==1);
        if(t-phase*3>=2.5&&residentAbShot<phase){residentAbShot=phase;string[] names={"off","on","off-return"};var dir=Path.Combine(reports,"ResidentAB");Directory.CreateDirectory(dir);
            MyRenderProxy.TakeScreenshot(Vector2.One,Path.Combine(dir,names[phase]+".png"),debug:false,ignoreSprites:false,showNotification:false);}
    }
    // SE_VULKAN_FLIGHT_SHADING_AB=1: during each still hold (rock-hold, planet-hold) variable-rate voxel shading goes
    // full, contrast limit 0.05, limit 0.10, full again in the same process, 3 s each, with a full-frame screenshot at the
    // end of each phase (Reports/ShadingAB/<leg>-<phase>.png) and that frame's tile mix in shading-ab.json. The two full
    // phases are the temporal control. Holds need 12 s: set SE_VULKAN_FLIGHT_HOLD_SECONDS=13.
    static readonly bool flightShadingAb=Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_SHADING_AB")=="1";
    static void FlightShadingDraw(object __instance){if(BackendField?.GetValue(__instance) is ClientPlugin.Rendering.Interop.NativeBackend target)ApplyShadingRate(target);}
    string shadingAbLeg;int shadingAbShot=-1;readonly List<object> shadingAbShots=new();
    static readonly (string Name,bool On,float Threshold)[] shadingAbPhases={("full",false,0),("vrs05",true,.05f),("vrs10",true,.1f),("full-return",false,0)};
    void ShadingAb(FlightLeg leg,double t)
    {
        if(!flightShadingAb||expected!="Vulkan")return;
        if(leg.Name!="rock-hold"&&leg.Name!="planet-hold"&&leg.Name!="day-hold"){if(shadingAbLeg!=null){shadingRateEnabled=false;shadingAbLeg=null;}return;}
        if(shadingAbLeg!=leg.Name){shadingAbLeg=leg.Name;shadingAbShot=-1;}
        int phase=Math.Min(shadingAbPhases.Length-1,(int)(t/3));var p=shadingAbPhases[phase];
        shadingRateThreshold=p.On?p.Threshold:shadingRateThreshold;shadingRateEnabled=p.On;
        if(t-phase*3>=2.5&&shadingAbShot<phase){shadingAbShot=phase;var dir=Path.Combine(reports,"ShadingAB");Directory.CreateDirectory(dir);var file=Path.Combine(dir,leg.Name+"-"+p.Name+".png");
            MyRenderProxy.TakeScreenshot(Vector2.One,file,debug:false,ignoreSprites:false,showNotification:false);
            shadingAbShots.Add(new{Leg=leg.Name,Phase=p.Name,p.On,p.Threshold,AppliedOn=frameShadingRate,AppliedThreshold=shadingThresholdApplied,Stats=p.On?shadingRateFinal:null,Seconds=t});
            File.WriteAllText(Path.Combine(reports,"shading-ab.json"),JsonSerializer.Serialize(shadingAbShots,new JsonSerializerOptions{IncludeFields=true,WriteIndented=true}));}
    }
    // Pan legs: day-pan-warm loads the path's terrain; then full, 0.05, 0.10 and full again replay it, with a screenshot every
    // 30 update ticks taken right after the camera moves (Reports/ShadingAB/<leg>-<tick>.png). The rate image is built from
    // the previous frame, so a moving camera shows any lag; full vs full2 is the control.
    void ShadingPan(FlightLeg leg)
    {
        if(!flightShadingAb||expected!="Vulkan"||!leg.Ticked)return;
        string arm=leg.Name.Substring("day-pan-".Length);
        shadingRateEnabled=arm.StartsWith("vrs");if(shadingRateEnabled)shadingRateThreshold=arm=="vrs05"?.05f:.1f;
        int tick=flightLegTicks;if(arm=="warm"||tick%30!=0||tick==0||tick>300)return;
        var dir=Path.Combine(reports,"ShadingAB");Directory.CreateDirectory(dir);
        MyRenderProxy.TakeScreenshot(Vector2.One,Path.Combine(dir,leg.Name+"-"+tick.ToString("000")+".png"),debug:false,ignoreSprites:false,showNotification:false);
        shadingAbShots.Add(new{Leg=leg.Name,Tick=tick,AppliedOn=frameShadingRate,AppliedThreshold=shadingThresholdApplied,Stats=frameShadingRate?shadingRateFinal:null,Seconds=lifetime.Elapsed.TotalSeconds,Camera=MySpectator.Static.Position});
        File.WriteAllText(Path.Combine(reports,"shading-ab.json"),JsonSerializer.Serialize(shadingAbShots,new JsonSerializerOptions{IncludeFields=true,WriteIndented=true}));
    }
    // DX11 runs: SE's own always-on "GPUFrame" timestamp block (MyRender11 FullDraw) per frame, averaged per leg in
    // Reports/dx11-gpu.json, so a leg's DX11 GPU frame can be set beside Vulkan's GPU pass timing.
    static readonly Dictionary<string,double[]> dx11Gpu=new();
    bool dx11GpuHooked;string dx11GpuLeg;int dx11GpuTicks;
    void Dx11GpuFrames(FlightLeg leg)
    {
        if(expected=="Vulkan")return;
        if(!dx11GpuHooked){dx11GpuHooked=true;
            try{var type=AppDomain.CurrentDomain.GetAssemblies().Select(a=>a.GetType("VRage.Render11.Profiler.MyGpuProfiler",false)).FirstOrDefault(x=>x!=null);
                var ev=type?.GetEvent("OnBlockEnd",BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static);
                ev?.GetAddMethod(true)?.Invoke(null,new object[]{new Action<VRage.Library.Utils.MyTimeSpan,float,string,string>(Dx11GpuBlock)});
                if(Dx11PassTiming)PatchDx11Passes();}
            catch(Exception error){File.WriteAllText(Path.Combine(reports,"dx11-gpu-error.txt"),error.ToString());}}
        if(dx11GpuLeg!=leg.Name||++dx11GpuTicks%500==0){dx11GpuLeg=leg.Name;lock(dx11Gpu)File.WriteAllText(Path.Combine(reports,"dx11-gpu.json"),JsonSerializer.Serialize(dx11Gpu.ToDictionary(e=>e.Key,e=>new{Frames=e.Value[0],MeanMs=Math.Round(e.Value[1]/Math.Max(1,e.Value[0]),4),
            Passes=dx11Passes.TryGetValue(e.Key,out var passes)?passes.OrderByDescending(p=>p.Value[1]).ToDictionary(p=>p.Key,p=>new{Calls=Math.Round(p.Value[0]/Math.Max(1,e.Value[0]),2),Ms=Math.Round(p.Value[1]/Math.Max(1,e.Value[0]),4)}):null}),sweepJson));}
    }
    static void Dx11GpuBlock(VRage.Library.Utils.MyTimeSpan time,float value,string member,string file)
    {
        if(member.StartsWith("SEVK|",StringComparison.Ordinal)){string pass=member.Substring(5),at=flightPhase;
            lock(dx11Gpu){if(!dx11Passes.TryGetValue(at,out var passes))dx11Passes[at]=passes=new();if(!passes.TryGetValue(pass,out var p))passes[pass]=p=new double[2];p[0]++;p[1]+=time.Milliseconds;}return;}
        if(member!="FullDraw")return;string leg=flightPhase;
        lock(dx11Gpu){if(!dx11Gpu.TryGetValue(leg,out var c))dx11Gpu[leg]=c=new double[2];c[0]++;c[1]+=time.Milliseconds;}
    }
    // SE_VULKAN_FLIGHT_DX11_PASSES=1 (DX11 runs, diagnostic): SE's own per-pass GPU blocks are compiled out of release
    // builds (IC_BeginBlock is empty); only the "Always" blocks report. This wraps DX11's main passes in Always blocks
    // on the context that records them (the immediate context, or the deferred context passed as the first argument),
    // so dx11-gpu.json reports each pass's GPU time per frame beside Vulkan's frame marks. Deferred contexts' blocks
    // join the frame where the immediate context executes them, inside the consuming pass's own block. Adds a few dozen
    // timestamp queries a frame, so plain DX11 baselines leave it off.
    static readonly bool Dx11PassTiming=Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_DX11_PASSES")=="1";
    static readonly Dictionary<string,Dictionary<string,double[]>> dx11Passes=new();
    static Action<object,string,string,string> dx11BeginBlock;static Action<object,float,string,string> dx11EndBlock;static Func<object> dx11Immediate;
    interface IDx11Pass{int Id{get;}}
    static readonly string[] dx11PassNames={"DrawGameScene","GeometryOld","GeometryNew","ScreenDecals","Foliage","Occlusion","GBufferResolve","EnvProbes","ShadowResolve","HBAO","Lights","Transparent",
        "EyeAdaptation","Bloom","ToneMapping","Highlight","BillboardsLDR","FXAA","BillboardsPostPP","Sprites","Present"};
    struct D0:IDx11Pass{public int Id=>0;} struct D1:IDx11Pass{public int Id=>1;} struct D2:IDx11Pass{public int Id=>2;} struct D3:IDx11Pass{public int Id=>3;} struct D4:IDx11Pass{public int Id=>4;}
    struct D5:IDx11Pass{public int Id=>5;} struct D6:IDx11Pass{public int Id=>6;} struct D7:IDx11Pass{public int Id=>7;} struct D8:IDx11Pass{public int Id=>8;} struct D9:IDx11Pass{public int Id=>9;}
    struct D10:IDx11Pass{public int Id=>10;} struct D11:IDx11Pass{public int Id=>11;} struct D12:IDx11Pass{public int Id=>12;} struct D13:IDx11Pass{public int Id=>13;} struct D14:IDx11Pass{public int Id=>14;}
    struct D15:IDx11Pass{public int Id=>15;} struct D16:IDx11Pass{public int Id=>16;} struct D17:IDx11Pass{public int Id=>17;} struct D18:IDx11Pass{public int Id=>18;} struct D19:IDx11Pass{public int Id=>19;}
    struct D20:IDx11Pass{public int Id=>20;}
    static readonly Type[] dx11PassTags={typeof(D0),typeof(D1),typeof(D2),typeof(D3),typeof(D4),typeof(D5),typeof(D6),typeof(D7),typeof(D8),typeof(D9),typeof(D10),typeof(D11),typeof(D12),typeof(D13),typeof(D14),
        typeof(D15),typeof(D16),typeof(D17),typeof(D18),typeof(D19),typeof(D20)};
    static class Dx11Immediate<T> where T:struct,IDx11Pass
    {
        static readonly string Member="SEVK|"+dx11PassNames[default(T).Id];
        public static void Begin()=>dx11BeginBlock(dx11Immediate(),"SEVK",Member,"");
        public static void End()=>dx11EndBlock(dx11Immediate(),0f,Member,"");
    }
    static class Dx11OnContext<T> where T:struct,IDx11Pass
    {
        static readonly string Member="SEVK|"+dx11PassNames[default(T).Id];
        public static void Begin(object __0)=>dx11BeginBlock(__0??dx11Immediate(),"SEVK",Member,"");
        public static void End(object __0)=>dx11EndBlock(__0??dx11Immediate(),0f,Member,"");
    }
    void PatchDx11Passes()
    {
        try{
            var context=AccessTools.TypeByName("VRage.Render11.RenderContext.MyRenderContext");var render=AccessTools.TypeByName("VRageRender.MyRender11");
            var rc=System.Linq.Expressions.Expression.Parameter(typeof(object));var tag=System.Linq.Expressions.Expression.Parameter(typeof(string));var member=System.Linq.Expressions.Expression.Parameter(typeof(string));
            var file=System.Linq.Expressions.Expression.Parameter(typeof(string));var value=System.Linq.Expressions.Expression.Parameter(typeof(float));var typed=System.Linq.Expressions.Expression.Convert(rc,context);
            dx11BeginBlock=System.Linq.Expressions.Expression.Lambda<Action<object,string,string,string>>(System.Linq.Expressions.Expression.Call(typed,AccessTools.Method(context,"BeginProfilingBlockAlways"),tag,member,file),rc,tag,member,file).Compile();
            dx11EndBlock=System.Linq.Expressions.Expression.Lambda<Action<object,float,string,string>>(System.Linq.Expressions.Expression.Call(typed,AccessTools.Method(context,"EndProfilingBlockAlways"),value,member,file),rc,value,member,file).Compile();
            dx11Immediate=System.Linq.Expressions.Expression.Lambda<Func<object>>(System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.Property(null,AccessTools.Property(render,"RC")),typeof(object))).Compile();
            var missing=new List<string>();
            void Patch(int id,string type,string method,bool onContext){MethodInfo target;try{target=AccessTools.Method(AccessTools.TypeByName(type),method);}catch(AmbiguousMatchException){missing.Add(type+"."+method+" (overloaded)");return;}if(target==null){missing.Add(type+"."+method);return;}
                if(onContext&&(target.GetParameters().Length==0||target.GetParameters()[0].ParameterType!=context)){missing.Add(type+"."+method+" (no context argument)");return;}
                var hook=(onContext?typeof(Dx11OnContext<>):typeof(Dx11Immediate<>)).MakeGenericType(dx11PassTags[id]);
                harmony.Patch(target,prefix:new HarmonyMethod(hook.GetMethod("Begin")),postfix:new HarmonyMethod(hook.GetMethod("End")));}
            Patch(0,"VRageRender.MyRender11","DrawGameScene",false);
            Patch(1,"VRageRender.MyGeometryRendererOld","DoneFrame",false);
            Patch(2,"VRage.Render11.GeometryStage2.Rendering.MyGeometryRenderer","DoneFrame",false);
            Patch(3,"VRageRender.MyScreenDecals","ConsumeDrawDeferred",false);
            Patch(4,"VRageRender.MyFoliageRenderingPass","Consume",false);
            Patch(5,"VRage.Render11.Culling.Occlusion.MyOcclusionTask","Consume",false);
            Patch(6,"VRage.Render11.GBufferResolve.MyGBufferResolver","ConsumeWork",false);
            Patch(7,"VRage.Render11.LightingStage.EnvironmentProbe.MyEnvironmentProbe","FinalizeEnvProbes",true);
            Patch(8,"VRageRender.MyShadowCascades","PostProcess",true);
            Patch(9,"VRageRender.MyHBAO","Run",true);
            Patch(10,"VRage.Render11.LightingStage.MyLightsRendering","Render",true);
            Patch(11,"VRageRender.MyTransparentRendering","ConsumeWork",false);
            Patch(12,"VRageRender.MyEyeAdaptation","Run",true);
            Patch(13,"VRageRender.MyModernBloom","Run",true);
            Patch(14,"VRageRender.MyToneMapping","Run",false);
            Patch(15,"VRageRender.MyHighlight","Run",true);
            Patch(16,"VRageRender.MyBillboardRenderer","RenderLDR",true);
            Patch(17,"VRageRender.MyFXAA","Run",true);
            Patch(18,"VRageRender.MyBillboardRenderer","RenderPostPP",true);
            Patch(19,"VRageRender.MyRender11","ConsumeMainSprites",false);
            if(missing.Count!=0)File.WriteAllText(Path.Combine(reports,"dx11-passes-missing.txt"),string.Join(Environment.NewLine,missing));
        }catch(Exception error){File.WriteAllText(Path.Combine(reports,"dx11-passes-error.txt"),error.ToString());}
    }
    // SE_VULKAN_FLIGHT_SHOTS=1: one full-frame screenshot 2 s into every hold leg, on either backend, so the two
    // backends' views of a leg can be compared (Reports/LegShots/<leg>.png).
    static readonly bool legShots=Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_SHOTS")=="1";
    readonly HashSet<string> legShotsTaken=new HashSet<string>();
    void LegShot(FlightLeg leg,double t)
    {
        if(!legShots||!leg.Name.EndsWith("-hold")||t<2||!legShotsTaken.Add(leg.Name))return;
        var dir=Path.Combine(reports,"LegShots");Directory.CreateDirectory(dir);
        MyRenderProxy.TakeScreenshot(Vector2.One,Path.Combine(dir,leg.Name+".png"),debug:false,ignoreSprites:false,showNotification:false);
    }
    // With SE_VULKAN_CPU_DETAIL=1, a slow present interval records the latest completed renderer
    // frame's largest wall phases (pipelined: may be the frame before the one being presented).
    static string SlowPhases()
    {
        if(!ClientPlugin.Diagnostics.RendererCpuProfiler.Enabled)return "";
        var snap=ClientPlugin.Diagnostics.RendererCpuProfiler.Capture();
        return snap.Sequence+":"+string.Join(" ",snap.Rows.Where(r=>r.WallMs>=2).OrderByDescending(r=>r.WallMs).Take(12).Select(r=>r.Phase+"="+r.WallMs.ToString("F1",CultureInfo.InvariantCulture)))+LanePhases(snap.Sequence);
    }
    // The frames a slow frame waited on, as " || <age>@<sequence> Phase=wall/Mcycles ..." for this frame and the two before
    // it (the build lane joined is sequence-1, the launch lane it joined is sequence-2): wall well above cycles at the
    // box's clock is a thread not running (blocked or preempted). Separate and not inlined: pinned baselines predate it.
    static string LanePhases(long sequence){try{return LanePhasesOf(sequence);}catch(Exception e)when(e is MissingMemberException||e is TypeLoadException){return "";}}
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string LanePhasesOf(long sequence)
    {
        var text=new System.Text.StringBuilder();
        for(int age=0;age<3;age++){
            var snap=ClientPlugin.Diagnostics.RendererCpuProfiler.CaptureSequence(sequence-age);if(snap==null)continue;
            text.Append(" || ").Append(age).Append('@').Append(snap.Sequence);
            foreach(var r in snap.Rows.Where(r=>r.WallMs>=.5).OrderByDescending(r=>r.WallMs).Take(24))
                text.Append(' ').Append(r.Phase).Append('=').Append(r.WallMs.ToString("F2",CultureInfo.InvariantCulture)).Append('/').Append(r.CyclesAvailable?(r.CpuCycles/1e6).ToString("F2",CultureInfo.InvariantCulture):"na");
        }
        return text.ToString();
    }
    // The managed NativeBackend wrappers are inlined into the cell code, so Harmony cannot see them.
    // Instead the native function-pointer delegates are replaced with timed pass-throughs. Each call
    // is also bucketed by its index within the clipmap update: cost that grows with the index means
    // per-call work proportional to what the same frame already did.
    static readonly long[] bucketEdges={1,10,100,1000,5000,long.MaxValue};
    static readonly long[,] bucketTicks=new long[2,6],bucketCalls=new long[2,6];
    static readonly int[] nativeIndex=new int[2];
    static bool nativeWrapped;static FieldInfo recipesField;static object backendForRecipes;
    public static void NativeTimed(int which,long start)
    {
        long elapsed=Stopwatch.GetTimestamp()-start;
        Interlocked.Add(ref accTicks[(int)Acc.NativeUpload+which],elapsed);Interlocked.Increment(ref accCalls[(int)Acc.NativeUpload+which]);
        if(!flightRecording)return;
        int index=nativeIndex[which]++;int b=0;while(index>=bucketEdges[b])b++;
        bucketTicks[which,b]+=elapsed;bucketCalls[which,b]++;
    }
    static Delegate WrapNative(Delegate original,int which,Func<System.Linq.Expressions.ParameterExpression[],System.Linq.Expressions.Expression> filter=null)
    {
        var type=original.GetType();var invoke=type.GetMethod("Invoke");
        var ps=invoke.GetParameters().Select(p=>System.Linq.Expressions.Expression.Parameter(p.ParameterType,p.Name)).ToArray();
        var start=System.Linq.Expressions.Expression.Variable(typeof(long),"start");var result=System.Linq.Expressions.Expression.Variable(typeof(int),"result");
        var now=System.Linq.Expressions.Expression.Call(typeof(Stopwatch).GetMethod(nameof(Stopwatch.GetTimestamp)));
        var record=System.Linq.Expressions.Expression.Call(typeof(Plugin).GetMethod(nameof(NativeTimed)),System.Linq.Expressions.Expression.Constant(which),start);
        System.Linq.Expressions.Expression after=filter==null?record:System.Linq.Expressions.Expression.IfThen(filter(ps),record);
        var body=System.Linq.Expressions.Expression.Block(new[]{start,result},
            System.Linq.Expressions.Expression.Assign(start,now),
            System.Linq.Expressions.Expression.Assign(result,System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(original),ps)),
            after,result);
        return System.Linq.Expressions.Expression.Lambda(type,body,ps).Compile();
    }
    static void WrapNativeOnce(object renderer)
    {
        if(nativeWrapped||BackendField==null)return;
        var backend=BackendField.GetValue(renderer);if(backend==null)return;backendForRecipes=backend;
        var backendType=typeof(ClientPlugin.Rendering.Interop.NativeBackend);
        var voxelApi=AccessTools.Property(backendType,"VoxelApi").GetValue(backend);
        var meshField=AccessTools.Field(voxelApi.GetType(),"Mesh");
        meshField.SetValue(voxelApi,WrapNative((Delegate)meshField.GetValue(voxelApi),0));
        // Batched cell geometry (one call per clipmap update) counts as upload time; absent on older plugins.
        var applyField=AccessTools.Field(voxelApi.GetType(),"Apply");
        if(applyField!=null)applyField.SetValue(voxelApi,WrapNative((Delegate)applyField.GetValue(voxelApi),0));
        var api=AccessTools.Field(backendType,"api").GetValue(null);
        var removeField=AccessTools.Field(api.GetType(),"RemoveResource");
        // Only world meshes (kind 3), which is what voxel cells release.
        removeField.SetValue(api,WrapNative((Delegate)removeField.GetValue(api),1,ps=>System.Linq.Expressions.Expression.Equal(ps[1],System.Linq.Expressions.Expression.Constant(3u))));
        nativeWrapped=true;
    }
    static object flightRenderer;
    static void FlightPresent(object __instance)
    {
        flightRenderer=__instance;WrapNativeOnce(__instance);
        long now=Stopwatch.GetTimestamp();
        if(!flightRecording){lastPresent=now;Interlocked.Exchange(ref gameUpdateMax,0);for(int i=0;i<(int)Acc.Count;i++){Interlocked.Exchange(ref accTicks[i],0);Interlocked.Exchange(ref accCalls[i],0);}return;}
        var row=new FlightRow{T=(now-flightStartTicks)*1000.0/Stopwatch.Frequency,Interval=lastPresent==0?0:(now-lastPresent)*1000.0/Stopwatch.Frequency,Phase=flightPhase,
            Ticks=new long[(int)Acc.Count],Calls=new long[(int)Acc.Count],Gc0=GC.CollectionCount(0),Gc1=GC.CollectionCount(1),Gc2=GC.CollectionCount(2),GcPauseMs=GC.GetTotalPauseDuration().TotalMilliseconds};
        lastPresent=now;row.GameUpdateMaxMs=Interlocked.Exchange(ref gameUpdateMax,0)*1000.0/Stopwatch.Frequency;
        row.Booms=Interlocked.Exchange(ref boomsSincePresent,0);if(row.Interval>=(ExplosionsEnabled?7:40))row.SlowPhases=SlowPhases();
        flightWindow.AddCompleted();
        for(int i=0;i<(int)Acc.Count;i++){row.Ticks[i]=Interlocked.Exchange(ref accTicks[i],0);row.Calls[i]=Interlocked.Exchange(ref accCalls[i],0);}
        if(voxelsFieldFlight?.GetValue(__instance) is VulkanVoxels voxels){row.MeshUpdates=voxels.MeshUpdates;row.LodChanges=voxels.LodChanges;row.Groups=voxels.Materials.ResidentGroups;row.ResidentBytes=voxels.Materials.ResidentBytes;}
        if(backendForRecipes!=null&&recipesField?.GetValue(backendForRecipes) is System.Collections.ICollection recipes)row.Recipes=recipes.Count;
        lock(flightRows)flightRows.Add(row);
    }

    sealed class FlightLeg
    {
        public string Name;public double Duration;public bool Record=true;public bool Ticked;
        // Called every update after the camera moves (explosion legs detonate from here).
        public Action<double,FlightLeg> Tick;
        public Func<double,(Vector3D Position,Vector3D Forward,Vector3D Up)> At;
    }
    List<FlightLeg> flightLegs;int flightLeg;int flightLegTicks;double flightLegAt;readonly List<object> flightEvidence=new();

    static double Triangle(double distance,double half){double period=4*half;double x=((distance+half)%period+period)%period;return x<2*half?x-half:3*half-x;}
    static double TriangleSign(double distance,double half){double period=4*half;double x=((distance+half)%period+period)%period;return x<2*half?1:-1;}

    List<FlightLeg> PlanFlight(Vector3D spawn)
    {
        if(ExplosionsEnabled)return PlanExplosions(spawn);
        var maps=MySession.Static.VoxelMaps.Instances.ToList();
        var planet=maps.OfType<MyPlanet>().OrderBy(p=>Vector3D.Distance(p.PositionComp.GetPosition(),spawn)).FirstOrDefault();
        var rock=maps.Where(v=>v is not MyPlanet&&v.RootVoxel==v).OrderBy(v=>Vector3D.Distance(v.PositionComp.WorldVolume.Center,spawn)).FirstOrDefault();
        var legs=new List<FlightLeg>();
        if(rock!=null)
        {
            var c=rock.PositionComp.WorldVolume.Center;double r=rock.PositionComp.WorldVolume.Radius;
            var d=Vector3D.Normalize(spawn-c);if(!d.IsValid()||d.LengthSquared()<.5)d=Vector3D.Forward;
            var u=Vector3D.Normalize(Vector3D.Cross(d,Math.Abs(d.Y)<.9?Vector3D.Up:Vector3D.Right));var up=Vector3D.Cross(u,d);
            var hold=c+d*(r*1.5);
            (Vector3D,Vector3D,Vector3D) Hold(double _)=>(hold,Vector3D.Normalize(c-hold),up);
            Func<double,(Vector3D,Vector3D,Vector3D)> Pass(double speed){double half=r*2+500;return t=>{double s=t*speed;return (c+d*(r*.6)+u*Triangle(s,half),u*TriangleSign(s,half),d);};}
            legs.Add(new FlightLeg{Name="rock-settle",Duration=10,Record=false,At=Hold});
            legs.Add(new FlightLeg{Name="rock-hold",Duration=10,At=Hold});
            legs.Add(new FlightLeg{Name="rock-150",Duration=20,At=Pass(150)});
            legs.Add(new FlightLeg{Name="rock-600",Duration=20,At=Pass(600)});
            flightEvidence.Add(new{Target="asteroid",rock.StorageName,Center=c,Radius=r});
        }
        if(planet!=null)
        {
            var center=planet.PositionComp.GetPosition();var start=planet.GetClosestSurfacePointGlobal(spawn);
            var up0=Vector3D.Normalize(start-center);var tangent=Vector3D.Normalize(Vector3D.Cross(up0,Math.Abs(up0.Y)<.9?Vector3D.Up:Vector3D.Right));
            double radius=planet.AverageRadius;const double altitude=150;
            double travelled=0;
            (Vector3D,Vector3D,Vector3D) Along(double s){double a=s/radius;var dir=Math.Cos(a)*up0+Math.Sin(a)*tangent;var probe=center+dir*radius;var surface=planet.GetClosestSurfacePointGlobal(probe);var up=Vector3D.Normalize(surface-center);var forward=Vector3D.Normalize(-Math.Sin(a)*up0+Math.Cos(a)*tangent);return (surface+up*altitude,forward,up);}
            Func<double,(Vector3D,Vector3D,Vector3D)> Fly(double speed,double from)=>t=>Along(from+t*speed);
            legs.Add(new FlightLeg{Name="planet-settle",Duration=12,Record=false,At=_=>Along(0)});
            legs.Add(new FlightLeg{Name="planet-hold",Duration=10,At=_=>Along(0)});
            legs.Add(new FlightLeg{Name="planet-500",Duration=20,At=Fly(500,travelled)});travelled+=500*20;
            legs.Add(new FlightLeg{Name="planet-1500",Duration=20,At=Fly(1500,travelled)});
            flightEvidence.Add(new{Target="planet",planet.StorageName,Center=center,planet.AverageRadius,Altitude=altitude});
            if(flightShadingAb)
            {
                // Sunlit terrain for the shading A/B: a point 30 degrees off the sub-solar point (so slopes cast shadows),
                // viewed from 150 m looking 25 degrees down. The pan legs replay one path by update tick (60 m/s and
                // 15 degrees/s of yaw), so each arm shows the same camera at the same tick.
                var sun=Vector3D.Normalize((Vector3D)MySector.DirectionToSunNormalized);
                var side=Vector3D.Normalize(Vector3D.Cross(sun,Math.Abs(sun.Y)<.9?Vector3D.Up:Vector3D.Right));
                var dayUp0=Vector3D.Normalize(sun*Math.Cos(Math.PI/6)+side*Math.Sin(Math.PI/6));var dayTangent=Vector3D.Normalize(Vector3D.Cross(dayUp0,side));
                (Vector3D,Vector3D,Vector3D) Day(double s,double yaw){double a=s/radius;var dir=Math.Cos(a)*dayUp0+Math.Sin(a)*dayTangent;var surface=planet.GetClosestSurfacePointGlobal(center+dir*radius);var up=Vector3D.Normalize(surface-center);
                    var ahead=Vector3D.Normalize(-Math.Sin(a)*dayUp0+Math.Cos(a)*dayTangent);var right=Vector3D.Cross(ahead,up);var heading=Vector3D.Normalize(ahead*Math.Cos(yaw)+right*Math.Sin(yaw));
                    const double pitch=25*Math.PI/180;return (surface+up*altitude,Vector3D.Normalize(heading*Math.Cos(pitch)-up*Math.Sin(pitch)),Vector3D.Normalize(up*Math.Cos(pitch)+heading*Math.Sin(pitch)));}
                (Vector3D,Vector3D,Vector3D) Pan(double t){t=Math.Min(t,5);return Day(t*60,t*15*Math.PI/180);}
                legs.Add(new FlightLeg{Name="day-settle",Duration=25,Record=false,At=_=>Day(0,0)});
                legs.Add(new FlightLeg{Name="day-hold",Duration=10,At=_=>Day(0,0)});
                foreach(var arm in new[]{"warm","full","vrs05","vrs10","full2"})legs.Add(new FlightLeg{Name="day-pan-"+arm,Duration=6,Record=false,Ticked=true,At=Pan});
                flightEvidence.Add(new{Target="planet-day",SunDirection=sun,Start=Day(0,0).Item1});
            }
        }
        if(legs.Count==0)throw new Exception("No voxel maps in the flight world.");
        // SE_VULKAN_FLIGHT_LEGS=planet-hold,...: fly only these legs (each keeps its target's settle leg).
        // SE_VULKAN_FLIGHT_HOLD_SECONDS=<s>: longer holds, for steady-state measurement.
        var only=Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_LEGS");
        if(!string.IsNullOrWhiteSpace(only)){var keep=new HashSet<string>(only.Split(',').Select(n=>n.Trim()));
            var targets=new HashSet<string>(keep.Select(n=>n.Split('-')[0]));
            legs=legs.Where(l=>keep.Contains(l.Name)||l.Name.EndsWith("-settle")&&targets.Contains(l.Name.Split('-')[0])).ToList();
            if(legs.Count==0)throw new Exception("SE_VULKAN_FLIGHT_LEGS matched no legs: "+only);}
        if(double.TryParse(Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_HOLD_SECONDS"),NumberStyles.Float,CultureInfo.InvariantCulture,out double holdSeconds)&&holdSeconds>0)
            foreach(var l in legs)if(l.Name.EndsWith("-hold"))l.Duration=holdSeconds;
        return legs;
    }

    void Fly(double seconds)
    {
        if(seconds<20)return;
        double now=lifetime.Elapsed.TotalSeconds;
        if(flightLegs==null)
        {
            var camera=MySector.MainCamera??throw new Exception("Main camera missing.");
            var spawn=camera.Position;
            flightLegs=PlanFlight(spawn);flightLeg=0;flightLegAt=now;
            MySession.Static.SetCameraController(MyCameraControllerEnum.Spectator,null,spawn);
            if(MySession.Static.LocalCharacter!=null)MySession.Static.LocalCharacter.Render.Visible=false;
            MySpectator.Static.SpectatorCameraMovement=MySpectatorCameraMovementEnum.None;
            flightStartTicks=Stopwatch.GetTimestamp();
            File.WriteAllText(Path.Combine(reports,"flight-plan.json"),JsonSerializer.Serialize(new{Spawn=spawn,Targets=flightEvidence,Legs=flightLegs.Select(l=>new{l.Name,l.Duration,l.Record})},sweepJson));
        }
        var leg=flightLegs[flightLeg];double t=now-flightLegAt;
        if(t>=leg.Duration)
        {
            if(++flightLeg>=flightLegs.Count){CloseFlightWindow();FinishFlight();return;}
            leg=flightLegs[flightLeg];flightLegAt=now;t=0;flightLegTicks=0;
        }
        if(leg.Ticked)t=flightLegTicks++/60.0;
        if(flightWindowLeg!=(leg.Record?leg.Name:null)){CloseFlightWindow();if(leg.Record){flightWindow.Reset();flightWindowLeg=leg.Name;lock(gpuChurn)gpuChurn.Clear();
            try{voxelCellsAt=VoxelCellsSnapshot();}catch(Exception e)when(e is MissingMemberException||e is TypeLoadException){voxelCellsAt=null;}
            var backend=(flightRenderer==null?null:BackendField?.GetValue(flightRenderer)) as ClientPlugin.Rendering.Interop.NativeBackend;try{legTopology=backend?.GetGpuTopologyCounts();legCosts=backend?.GetGpuCpuCosts();}catch{legTopology=legCosts=null;}}}
        flightPhase=leg.Name;flightRecording=leg.Record;AllocationSampler.Start();AllocationSampler.Leg=leg.Record?leg.Name:null;ResidentAb(leg,t);ShadingAb(leg,t);LegShot(leg,t);Dx11GpuFrames(leg);FlightTimingReports(leg);
        var (position,forward,up)=leg.At(t);
        MySpectator.Static.Position=position;MySpectator.Static.SetTarget(position+forward,up);
        ShadingPan(leg);
        leg.Tick?.Invoke(t,leg);
        SampleConditions(leg.Name,now);
    }

    // Native timing reports (SE_VULKAN_GPU_PASS_TIMING / SE_VULKAN_RECORD_TIMING) cover the legs named in
    // SE_VULKAN_FLIGHT_TIMING_LEGS only (default: the legs SE_VULKAN_FLIGHT_LEGS names, else planet-hold); they are
    // written at shutdown. The first leg always applies its state, so a timed first leg resets the counters and the
    // loading frames recorded before it drop out.
    static readonly HashSet<string> timingLegs=new((Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_TIMING_LEGS") is {Length:>0} t?t
        :Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_LEGS") is {Length:>0} l?l:"planet-hold").Split(',').Select(n=>n.Trim()));
    static int flightTimingActive=-1;
    static void FlightTimingReports(FlightLeg leg){int active=timingLegs.Contains(leg.Name)?1:0;
        if(!timingReports||flightRenderer is not MyVulkanRender||active==flightTimingActive)return;flightTimingActive=active;ApplyTimingReports(flightRenderer,active==1);}
    void FinishFlight()
    {
        flightRecording=false;
        FlightRow[] rows;lock(flightRows)rows=flightRows.ToArray();
        var csv=new StringBuilder();
        csv.Append("t_ms,phase,interval_ms");
        foreach(var name in Enum.GetNames(typeof(Acc)).Take((int)Acc.Count))csv.Append(',').Append(name.ToLowerInvariant()).Append("_ms,").Append(name.ToLowerInvariant()).Append("_n");
        csv.AppendLine(",mesh_updates,lod_changes,groups,resident_mb,gc0,gc1,gc2,gc_pause_ms,recipes,gameupdate_max_ms,booms,slow_phases");
        double ms(long ticks)=>ticks*1000.0/Stopwatch.Frequency;
        foreach(var r in rows)
        {
            csv.Append(r.T.ToString("F3",CultureInfo.InvariantCulture)).Append(',').Append(r.Phase).Append(',').Append(r.Interval.ToString("F3",CultureInfo.InvariantCulture));
            for(int i=0;i<(int)Acc.Count;i++)csv.Append(',').Append(ms(r.Ticks[i]).ToString("F3",CultureInfo.InvariantCulture)).Append(',').Append(r.Calls[i]);
            csv.Append(',').Append(r.MeshUpdates).Append(',').Append(r.LodChanges).Append(',').Append(r.Groups).Append(',').Append((r.ResidentBytes/1048576.0).ToString("F1",CultureInfo.InvariantCulture))
               .Append(',').Append(r.Gc0).Append(',').Append(r.Gc1).Append(',').Append(r.Gc2).Append(',').Append(r.GcPauseMs.ToString("F3",CultureInfo.InvariantCulture)).Append(',').Append(r.Recipes)
               .Append(',').Append(r.GameUpdateMaxMs.ToString("F3",CultureInfo.InvariantCulture)).Append(',').Append(r.Booms).Append(',').Append('"').Append(r.SlowPhases).Append('"').AppendLine();
        }
        File.WriteAllText(Path.Combine(reports,"flight-frames.csv"),csv.ToString());
        var buckets=new List<object>();string[] labels={"0","1-9","10-99","100-999","1000-4999","5000+"};
        for(int which=0;which<2;which++)for(int b=0;b<6;b++)buckets.Add(new{Call=which==0?"upload_voxel_mesh":"remove_world_mesh",IndexInUpdate=labels[b],Calls=bucketCalls[which,b],MeanUs=bucketCalls[which,b]==0?0:bucketTicks[which,b]*1e6/Stopwatch.Frequency/bucketCalls[which,b]});
        File.WriteAllText(Path.Combine(reports,"flight-phases.json"),JsonSerializer.Serialize(flightPhaseLegs,sweepJson));AllocationSampler.Leg=null;AllocationSampler.Write(reports);
        File.WriteAllText(Path.Combine(reports,"flight-native.json"),JsonSerializer.Serialize(buckets,sweepJson));
        if(ExplosionsEnabled)WriteExplosions();
        WriteConditions();WriteDrawDissection();
        if(expected=="Vulkan")File.WriteAllText(Path.Combine(reports,"vulkan-status.txt"),ClientPlugin.Diagnostics.VulkanDiagnostics.Report());
        File.WriteAllText(Path.Combine(reports,"result.json"),JsonSerializer.Serialize(new{SpectatorFlight=true,Frames=rows.Length,Backend=expected,Scope="Scripted spectator flight; per-present intervals with voxel work drained at each present. Renderer defaults kept."},sweepJson));
        finished=true;MySandboxGame.ExitThreadSafe();
    }
}
