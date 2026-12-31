using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using ClientPlugin.Diagnostics;
using ClientPlugin.Rendering.Content;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Shaders;
using VRage;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
using VRageRender.Voxels;

namespace ClientPlugin.Rendering.Scene;
/// <summary>Owner-thread clipmap bridge. Game workers mesh; Vulkan owns copied geometry.</summary>
public sealed partial class VulkanVoxels : IDisposable
{
    private readonly NativeBackend backend;
    private readonly Dictionary<uint,Actor> actors=new Dictionary<uint,Actor>();
    private readonly VulkanVoxelProcessorProvider provider=new VulkanVoxelProcessorProvider();
    private ulong nextMesh=0x6000000000000000;
    private int thread;
    public VulkanVoxelMaterials Materials {get;}
    public VulkanFoliage Foliage {get;}
    public int ActorCount=>actors.Count;
    public int PlanetCount=>actors.Values.Count(a=>a.SpherizeRadius.HasValue);
    public int CellCount=>actors.Values.Sum(a=>a.Cells.Count);
    public int VisibleCells=>actors.Values.Sum(a=>a.Cells.Count(c=>c.Visible));
    public long MeshUpdates {get;private set;}
    public long Draws {get;private set;}
    public long LodChanges {get;private set;}
    public string LodStatus=>string.Join(",",actors.Values.SelectMany(a=>a.Cells).Where(c=>c.Visible).GroupBy(c=>c.Lod).OrderBy(g=>g.Key).Select(g=>g.Key+":"+g.Count()));
    private readonly Action beforeResourceChange;
    public VulkanVoxels(NativeBackend backend,VulkanTextureCache textures=null,Action beforeResourceChange=null)
    {
        this.backend=backend;
        this.beforeResourceChange=beforeResourceChange;
        var cache=textures??new VulkanTextureCache(backend);
        Materials=new VulkanVoxelMaterials(backend,cache){BeforeResourceChange=BeforeResourceChange};
        Foliage=new VulkanFoliage(backend,cache,Materials){BeforeResourceChange=BeforeResourceChange};
    }
    // A queued draw can still reference the old resources until the preceding launch
    // hands off recording. Native resource calls then wait for recording to finish.
    private void BeforeResourceChange()
    {
        RequireOwner();
        beforeResourceChange?.Invoke();
    }
    // Batched cell geometry (SE_VULKAN_VOXEL_BATCH=0 restores one native call per part): cell
    // applies and deletions queue their uploads and removals, and FlushMeshes sends them in one
    // native call after the clipmap update and after message replay. A part uploaded and deleted
    // before the flush never reaches native code. Ids are fresh per upload and never reused.
    public static bool BatchEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_BATCH")!="0";
    static readonly bool FlushJoin=Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_FLUSH_JOIN")=="1";
    // A clipmap batch commits up to several hundred cells at once when flying fast. Repacking each
    // multi-material part is pure per cell, so Commit runs it in parallel; uploads stay serial and in order.
    public static bool ParallelRepackEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_PARALLEL_REPACK")!="0";
    public static bool PrepareCopyEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_PREPARE_COPY")!="0";
    private readonly List<(ulong Id,VoxelGeometry Geometry)> pendingUploads=new();
    private readonly Dictionary<ulong,int> pendingUploadAt=new();private readonly List<ulong> pendingRemoves=new();
    public long BatchedFlushes {get;private set;}public long CancelledUploads {get;private set;}
    private void UploadMesh(ulong id,VoxelGeometry geometry)
    {
        if(!BatchEnabled){backend.UploadVoxelMesh(id,geometry);return;}
        pendingUploadAt.Add(id,pendingUploads.Count);pendingUploads.Add((id,geometry));
    }
    private void RemoveMesh(ulong id)
    {
        if(!BatchEnabled){backend.RemoveResource(3,id);return;}
        if(pendingUploadAt.TryGetValue(id,out int at)){pendingUploadAt.Remove(id);pendingUploads[at]=default;CancelledUploads++;return;}
        pendingRemoves.Add(id);
    }
    private void FlushMeshes()
    {
        if(pendingUploadAt.Count==0&&pendingRemoves.Count==0){pendingUploads.Clear();return;}
        // A capturing stage A's deferred batch replays in its own stage B, after the previous stage B's calls, so it
        // does not wait for that launch (about 0.1 ms a frame flying fast). Otherwise the launch finishes first.
        // SE_VULKAN_VOXEL_FLUSH_JOIN=1 always waits.
        RequireOwner();if(!(backend.VoxelDeferredMeshesAvailable&&backend.BuildCapturing&&!FlushJoin))BeforeResourceChange();
        if(pendingUploadAt.Count!=pendingUploads.Count)pendingUploads.RemoveAll(u=>u.Geometry==null);
        try
        {
            if(backend.VoxelDeferredMeshesAvailable)
            {
                ulong sequence=++meshSequence;foreach(var (_,geometry) in pendingUploads)geometry.BatchSequence=sequence;
                backend.ApplyVoxelMeshesDeferred(pendingUploads,pendingRemoves,sequence);DeferredFlushes++;
            }
            else backend.ApplyVoxelMeshes(pendingUploads,pendingRemoves);
            BatchedFlushes++;
        }
        finally{pendingUploads.Clear();pendingUploadAt.Clear();pendingRemoves.Clear();}
        ReleaseHeld(false);
    }
    // Geometry a deferred batch still reads waits here until native reports that batch applied.
    ulong meshSequence,meshApplied;readonly List<VoxelGeometry> heldGeometry=new();
    public long DeferredFlushes {get;private set;}public int HeldGeometry=>heldGeometry.Count;
    private void ReleaseGeometry(VoxelGeometry geometry)
    {
        if(geometry==null)return;
        if(geometry.BatchSequence>meshApplied){meshApplied=backend.VoxelMeshesApplied(false);if(geometry.BatchSequence>meshApplied){heldGeometry.Add(geometry);return;}}
        geometry.Dispose();
    }
    private void ReleaseHeld(bool wait)
    {
        if(heldGeometry.Count==0)return;
        try{meshApplied=backend.VoxelMeshesApplied(wait);}
        catch when(wait){meshApplied=ulong.MaxValue;} // No context left to read the memory.
        int kept=0;
        foreach(var geometry in heldGeometry){if(geometry.BatchSequence<=meshApplied)geometry.Dispose();else heldGeometry[kept++]=geometry;}
        heldGeometry.RemoveRange(kept,heldGeometry.Count-kept);
    }
    private void RequireOwner(){int current=Thread.CurrentThread.ManagedThreadId;if(thread==0)thread=current;if(thread!=current)throw new InvalidOperationException("Voxel scene callback must run on the render owner thread.");}
    // Frame split (milestone 4, slice 3): voxels are Build state. Their messages run in Apply: Process validates against
    // the Apply ID set, copies what the message carries and queues it in issue order. FlushMessages replays the queue on
    // the owner (the start of Update, BeginPlan and Draw), so the clipmap update, which Build runs at its start (or the
    // render thread when no frame is drawn), sees the messages first. BindOwnerThread hands the owner check to the thread
    // that holds voxels.
    private enum OpKind:byte{Create,Materials,Preload,Remove,Matrix,Dither}
    private struct Op{public OpKind Kind;public uint Id;public Vector3I Size;public MatrixD Matrix;public RenderFlags Flags;public float Dither;public IMyLodController Clipmap;public float? SpherizeRadius;public Vector3D SpherizeCenter;public MyRenderVoxelMaterialData[] Materials;public byte[] Preload;public bool Create;}
    private readonly List<Op> ops=new List<Op>();private readonly HashSet<uint> applyActors=new HashSet<uint>();
    // Frame split (milestone 6): with the build thread, Apply keeps appending to ops while Build replays, so the
    // hand-off moves ops into latchedOps (LatchMessages) and Build replays only those. Without it (one thread,
    // tests), FlushMessages latches and replays together, as before.
    public bool LatchedMessages;private readonly List<Op> latchedOps=new List<Op>();
    public void LatchMessages(){if(ops.Count==0)return;latchedOps.AddRange(ops);ops.Clear();}
    public void BindOwnerThread()=>thread=Thread.CurrentThread.ManagedThreadId;
    public bool Process(MyRenderMessageBase message)
    {
        switch(message.MessageType)
        {
            case MyRenderMessageEnum.VoxelCreate:
                var create=(MyRenderMessageVoxelCreate)message;
                if(applyActors.Contains(create.Id))throw new InvalidOperationException("Duplicate voxel actor id.");
                if(create.SpherizeRadius.HasValue && (!create.SpherizePosition.IsValid() || (float.IsNaN(create.SpherizeRadius.Value) || float.IsInfinity(create.SpherizeRadius.Value)) || create.SpherizeRadius.Value<=0))throw new InvalidOperationException("Invalid planet spherization parameters.");
                if(create.Clipmap==null)throw new ArgumentNullException(nameof(create.Clipmap));
                applyActors.Add(create.Id);ops.Add(new Op{Kind=OpKind.Create,Id=create.Id,Size=create.Size,Matrix=create.WorldMatrix,Flags=create.RenderFlags,Dither=create.Dithering,Clipmap=create.Clipmap,SpherizeRadius=create.SpherizeRadius,SpherizeCenter=create.SpherizePosition});return true;
            case MyRenderMessageEnum.CreateRenderVoxelMaterials:ops.Add(new Op{Kind=OpKind.Materials,Materials=(MyRenderVoxelMaterialData[])((MyRenderMessageCreateRenderVoxelMaterials)message).Materials?.Clone(),Create=true});return true;
            case MyRenderMessageEnum.UpdateRenderVoxelMaterials:ops.Add(new Op{Kind=OpKind.Materials,Materials=(MyRenderVoxelMaterialData[])((MyRenderMessageUpdateRenderVoxelMaterials)message).Materials?.Clone(),Create=false});return true;
            case MyRenderMessageEnum.PreloadVoxelMaterials:ops.Add(new Op{Kind=OpKind.Preload,Preload=(byte[])((MyRenderMessagePreloadVoxelMaterials)message).Materials?.Clone()});return true;
            case MyRenderMessageEnum.RemoveRenderObject:
                uint id=((MyRenderMessageRemoveRenderObject)message).ID;if(!applyActors.Remove(id))return false;ops.Add(new Op{Kind=OpKind.Remove,Id=id});return true;
            case MyRenderMessageEnum.UpdateRenderObject:
                var update=(MyRenderMessageUpdateRenderObject)message;if(!applyActors.Contains(update.ID))return false;
                try{RenderInputGuard.Clean(update.Data);if(update.Data.HasWorldMatrix)ops.Add(new Op{Kind=OpKind.Matrix,Id=update.ID,Matrix=update.Data.WorldMatrix});}finally{update.Data.Clean();}return true;
            case MyRenderMessageEnum.UpdateRenderEntity:
                var appearance=(MyRenderMessageUpdateRenderEntity)message;if(!applyActors.Contains(appearance.ID))return false;if(appearance.Dithering.HasValue)ops.Add(new Op{Kind=OpKind.Dither,Id=appearance.ID,Dither=appearance.Dithering.Value});return true;
        }
        return false;
    }
    // Part geometry is native memory: a plan-ahead worker that may read it (foliage) finishes before any replay,
    // clipmap update or cell disposal can free it.
    void WaitPlan(){if(planTask!=null)using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelPlanWait,false))planTask.Value.Wait();}
    public void FlushMessages()
    {
        WaitPlan();if(!LatchedMessages)LatchMessages();
        if(latchedOps.Count==0){FlushMeshes();return;}RequireOwner();CellsChanging();
        // Replay a snapshot: a failing create rethrows with the rest of the queue left for the next flush.
        var queued=latchedOps.ToArray();latchedOps.Clear();
        foreach(var op in queued)
        {
            switch(op.Kind)
            {
                case OpKind.Create:
                    var actor=new Actor(this,op.Id,op.Size,op.Matrix,op.Flags,op.Dither,op.Clipmap){SpherizeRadius=op.SpherizeRadius,SpherizeCenter=op.SpherizeCenter};actors.Add(op.Id,actor);
                    try{op.Clipmap.VoxelRenderDataProcessorProvider=provider;op.Clipmap.BindToActor(actor);actor.SetMatrix(op.Matrix);}catch{actors.Remove(op.Id);actor.Dispose();throw;}break;
                case OpKind.Materials:Materials.Update(op.Materials,op.Create);break;
                case OpKind.Preload:Materials.Preload(op.Preload);break;
                case OpKind.Remove:if(actors.TryGetValue(op.Id,out var removed)){removed.Dispose();actors.Remove(op.Id);}break;
                case OpKind.Matrix:if(actors.TryGetValue(op.Id,out var moved))moved.SetMatrix(op.Matrix);break;
                case OpKind.Dither:if(actors.TryGetValue(op.Id,out var changed))changed.Dither=op.Dither;break;
            }
        }
        FlushMeshes();
    }
    public void Update(MatrixD cameraWorld,BoundingFrustumD frustum,float far,bool smooth)
    {
        RequireOwner();FlushMessages();WaitPlan();foreach(var actor in actors.Values.ToArray())
        {actor.Clipmap.DoVisibilityUpdates=true;if(MyClipmap.EnableUpdate)actor.Clipmap.Update(ref cameraWorld,frustum,far,smooth);}
        FlushMeshes();
    }
    public float ProbeDrawDistance,ShadowDrawDistance;
    internal System.Func<BoundingBoxD, Vector3D, uint> CascadeMaskFor;
    // Single cell pass plus memoized material preparation; the previous two-pass
    // path stays for same-process parity lanes (VulkanScene.VoxelFastPathEnabled).
    public static bool FastPathEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_FAST_PATH")!="0";
    // Plan-ahead (SE_VULKAN_VOXEL_PLAN_AHEAD=0, or VulkanScene.VoxelPlanAheadEnabled, turns it off):
    // BeginPlan runs the cell cull and every surviving part's object constants and cascade mask on a
    // worker while the actor traversal runs. Draw joins it and does the render-thread work at the
    // same point and in the same order as before: foliage retirement, materials, recipes, packets,
    // foliage and visibility. Everything the plan reads is fixed before the shadow fit returns.
    public static bool PlanAheadEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_PLAN_AHEAD")!="0";
    RenderJobs.Job? planTask;Vector3D planCamera;long planTicks,emitTicks,emitDraws;
    // Emit-ahead (job graph, plan item 2.2; SE_VULKAN_VOXEL_EMIT_AHEAD=0 turns it off): the plan job
    // continues into material preparation and emission into its own packet emitter, overlapping the
    // actor traversal. Draw splices the emitter where voxels used to emit, so the merged packet list
    // is unchanged. Anything that needs the render thread (a material group or foliage material that
    // must be created through the texture cache) aborts the worker emission before changing state,
    // and Draw emits on the render thread as before.
    public static bool EmitAheadEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_EMIT_AHEAD")!="0";
    internal sealed class OwnerThreadRequired:Exception {}
    NativeBackend.PacketEmitter emitter;readonly List<uint> aheadVisible=new();bool emittedAhead;
    public long EmitAheadFrames {get;private set;}public long EmitAheadFallbacks {get;private set;}
    void EmitAhead(Vector3D camera)
    {
        emitter??=backend.CreateEmitter();var draws=Draws;aheadVisible.Clear();Materials.OffOwner=Foliage.OffOwner=true;
        try{using(backend.BindEmitter(emitter)){Materials.BeginFrame();Foliage.BeginFrame();Emit(camera,null);}emittedAhead=true;}
        catch(OwnerThreadRequired){backend.DiscardEmitter(emitter,false);Draws=draws;}
        catch{backend.DiscardEmitter(emitter,false);Draws=draws;throw;}
        finally{Materials.OffOwner=Foliage.OffOwner=false;}
    }
    void MarkVisible(HashSet<uint> visible,uint id){if(visible!=null)visible.Add(id);else aheadVisible.Add(id);}
    public void BeginPlan(Vector3D camera,BoundingFrustumD frustum)
    {
        RequireOwner();FlushMessages();DropPlan();
        if(ResidentActive()){BeginResidentCull(camera,frustum);return;}
        if(!FastPathEnabled||!PlanAheadEnabled||!backend.WorldLayouts.TryGetValue(20,out var single)||!backend.WorldLayouts.TryGetValue(21,out var triple))return;
        // First use of a layout fills shared reflection caches; do it on this thread.
        VoxelObjectConstants.Warm(single);VoxelObjectConstants.Warm(triple);
        planCamera=camera;bool ahead=EmitAheadEnabled;emittedAhead=false;planTask=RenderJobs.Start(()=>{long t0=System.Diagnostics.Stopwatch.GetTimestamp();Plan(camera,frustum,false);long t1=System.Diagnostics.Stopwatch.GetTimestamp();planTicks=t1-t0;if(ahead){long draws=Draws;EmitAhead(camera);emitTicks=System.Diagnostics.Stopwatch.GetTimestamp()-t1;emitDraws=Draws-draws;}});
    }
    void DropPlan(){var task=planTask;planTask=null;if(task==null)return;task.Value.Join();if(emittedAhead){emittedAhead=false;backend.DiscardEmitter(emitter,true);}foreach(var item in cellScratch)RecycleConstants(item);}
    void RecycleConstants(CellDraw item){for(int i=0;i<item.PartCount;i++)ReflectedConstantBuffer.Recycle(partConstants[item.PartStart+i]);}
    public void Draw(Vector3D camera,BoundingFrustumD frustum,HashSet<uint> visible)
    {
        RequireOwner();FlushMessages();
        if(ResidentActive()){DropPlan();Materials.BeginFrame();Foliage.BeginFrame();DrawResident(camera,frustum,visible);return;}
        DropResidentCull();
        if(planTask!=null&&planCamera==camera){var task=planTask.Value;planTask=null;task.Wait();
            // Plan and emission ran on a job (unscoped there); charge their time to this frame.
            RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelCull,planTicks);
            if(emittedAhead){RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelEmit,emitTicks,emitDraws);emittedAhead=false;using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelSplice,false))backend.SpliceEmitter(emitter);foreach(uint id in aheadVisible)visible.Add(id);EmitAheadFrames++;return;}
            if(EmitAheadEnabled)EmitAheadFallbacks++;
            Materials.BeginFrame();Foliage.BeginFrame();Emit(camera,visible);return;}
        Materials.BeginFrame();Foliage.BeginFrame();DropPlan();
        if(!FastPathEnabled){DrawTwoPass(camera,frustum,visible);return;}
        Plan(camera,frustum,true);Emit(camera,visible);
    }
    // Resident cells (SE_VULKAN_VOXEL_RESIDENT=0 turns them off): native keeps each cell's parts (one world recipe per
    // material part) and writes their object constants from one record per drawn cell, so a frame sends a record per
    // cell instead of a packet and a constant block per part. The cull, cascade mask, visibility, materials and
    // foliage stay here, per cell, as in Plan and Emit. A cell recommits when its meshes change, when material groups
    // change (its material ids may move) or when one of its recipes retired.
    public static bool ResidentEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_RESIDENT")!="0";
    public long ResidentCommits {get;private set;}public long ResidentDraws {get;private set;}
    ShaderMetadata residentSingle,residentTriple;uint residentSingleBytes,residentTripleBytes;ulong nextCellHandle;readonly List<NativeVoxelPart> commitScratch=new();
    bool ResidentActive()
    {
        if(!ResidentEnabled||!FastPathEnabled||!VoxelObjectConstants.Enabled||!backend.WorldReady||!backend.VoxelCellsAvailable)return false;
        if(!backend.WorldLayouts.TryGetValue(20,out var single)||!backend.WorldLayouts.TryGetValue(21,out var triple))return false;
        if(!ReferenceEquals(single,residentSingle)||!ReferenceEquals(triple,residentTriple))
        {
            VoxelObjectConstants.Warm(single);VoxelObjectConstants.Warm(triple);
            backend.SetVoxelLayout(0,VoxelObjectConstants.Describe(single));backend.SetVoxelLayout(1,VoxelObjectConstants.Describe(triple));
            residentSingleBytes=(uint)VoxelObjectConstants.Size(single);residentTripleBytes=(uint)VoxelObjectConstants.Size(triple);
            residentSingle=single;residentTriple=triple;
            // New layouts may come with a new world: every cell recommits.
            foreach(var actor in actors.Values)foreach(var cell in actor.Cells)cell.Dirty=true;
        }
        return true;
    }
    long maskTicks;
    static readonly bool FrontToBack=System.Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_FRONT_TO_BACK")!="0";
    static readonly System.Comparison<CellDraw> NearFirst=(a,b)=>a.Outside!=b.Outside?(a.Outside?1:-1):a.Distance.CompareTo(b.Distance);
    // Set each frame before Draw: the frame being built has a shadowed spot.
    internal bool SpotShadows;
    public static bool CascadeCullEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_CASCADE_CULL")!="0";
    uint MaskTimed(BoundingBoxD bounds,Vector3D camera){if(!RendererCpuProfiler.Enabled)return CascadeMaskFor?.Invoke(bounds,camera)??0xFFu;long t=System.Diagnostics.Stopwatch.GetTimestamp();uint m=CascadeMaskFor?.Invoke(bounds,camera)??0xFFu;maskTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-t;return m;}
    // Resident cull plan-ahead: the cull only reads cells, and every cell change runs on the owner thread through
    // CellsChanging, which waits for a running cull and marks it stale. BeginPlan starts it once the shadows are fitted
    // (cascade masks are final), overlapping the actor traversal; Draw takes it when nothing changed and the camera is
    // the same, else culls inline. Cells kept only for a shadowed spot are held apart: the spot state is known at Draw.
    // SE_VULKAN_VOXEL_RESIDENT_PLAN=0 culls inline.
    public static bool ResidentPlanEnabled=System.Environment.GetEnvironmentVariable("SE_VULKAN_VOXEL_RESIDENT_PLAN")!="0";
    RenderJobs.Job? residentCull;Vector3D residentCullCamera;BoundingFrustumD residentCullFrustum;bool residentCullStale,residentCullFailed;long residentCullTicks;
    readonly List<CellDraw> spotOnlyCells=new();readonly List<uint> residentVisible=new();
    public long ResidentPlanHits {get;private set;}public long ResidentPlanMisses {get;private set;}
    void CellsChanging(){if(residentCull==null)return;WaitResidentCull();residentCullStale=true;}
    void WaitResidentCull(){var task=residentCull;if(task==null)return;using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelPlanWait,false))task.Value.Wait();}
    void DropResidentCull(){if(residentCull==null)return;WaitResidentCull();residentCull=null;residentCullStale=false;}
    void BeginResidentCull(Vector3D camera,BoundingFrustumD frustum)
    {
        DropResidentCull();if(!ResidentPlanEnabled)return;
        residentCullCamera=camera;residentCullFrustum=frustum;residentCullStale=residentCullFailed=false;
        residentCull=RenderJobs.Start(()=>{long t0=System.Diagnostics.Stopwatch.GetTimestamp();
            try{CullResident(camera,frustum);}catch{residentCullFailed=true;}
            residentCullTicks=System.Diagnostics.Stopwatch.GetTimestamp()-t0;});
    }
    void DrawResident(Vector3D camera,BoundingFrustumD frustum,HashSet<uint> visible)
    {
        bool planned=false;
        if(residentCull!=null){WaitResidentCull();residentCull=null;
            planned=!residentCullStale&&!residentCullFailed&&residentCullCamera==camera&&ReferenceEquals(residentCullFrustum,frustum);residentCullStale=false;
            if(planned){ResidentPlanHits++;RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelCull,residentCullTicks);}else ResidentPlanMisses++;}
        if(!planned)using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelCull,false))CullResident(camera,frustum);
        foreach(uint id in residentVisible)visible.Add(id);
        // A shadowed spot takes any casting draw: the cells the cascade cull dropped come back.
        if(SpotShadows||!CascadeCullEnabled)foreach(var item in spotOnlyCells){cellScratch.Add(item);foreach(var part in item.Cell.Parts)frameMaterials.Add(part.Material);}
        if(maskTicks!=0){RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelCascadeMasks,maskTicks);maskTicks=0;}
        // Near to far: native keeps voxel submission order within a pipeline (SE_VULKAN_VOXEL_FRONT_TO_BACK).
        if(FrontToBack)cellScratch.Sort(NearFirst);
        DrawResidentCells(camera);
    }
    void CullResident(Vector3D camera,BoundingFrustumD frustum)
    {
        frameMaterials.Clear();cellScratch.Clear();retiredParts.Clear();spotOnlyCells.Clear();residentVisible.Clear();maskTicks=0;
        double probe=ProbeDrawDistance*(double)ProbeDrawDistance,shadow=ShadowDrawDistance*(double)ShadowDrawDistance,retire=Foliage.Distance*(double)Foliage.Distance*2.25;
        foreach(var actor in actors.Values)
        {
            if((actor.Flags&(RenderFlags.Visible|RenderFlags.SkipInMainView))!=RenderFlags.Visible)continue;
            bool casts=(actor.Flags&(RenderFlags.CastShadows|RenderFlags.SkipInDepth))==RenderFlags.CastShadows;bool seen=false;
            foreach(var cell in actor.Cells)
            {
                if(!cell.Visible)continue;
                // The cell's world matrix and bounds change only with its actor's matrix or its mesh bounds; at a
                // planet about 750 cells rebuilt both every frame.
                MatrixD matrix;BoundingBoxD bounds;
                if(cell.WorldStamp==actor.MatrixStamp&&cell.WorldOf==cell.Bounds){matrix=cell.WorldMatrix;bounds=cell.WorldBounds;}
                else{matrix=MatrixD.CreateScale(1<<cell.Lod)*MatrixD.CreateTranslation(cell.Offset)*actor.Matrix;bounds=new BoundingBoxD(cell.Bounds.Min,cell.Bounds.Max).TransformFast(matrix);
                    cell.WorldMatrix=matrix;cell.WorldBounds=bounds;cell.WorldOf=cell.Bounds;cell.WorldStamp=actor.MatrixStamp;}
                double distance=bounds.DistanceSquared(ref camera);
                bool outside=frustum!=null&&frustum.Contains(bounds)==ContainmentType.Disjoint;bool outsideProbe=distance>probe;
                bool culled=outside && outsideProbe && ((actor.Flags&RenderFlags.CastShadows)==0 || distance>shadow);
                // A shadow-only cell (outside the view and the probes) that no cascade updating this frame contains
                // draws nowhere, unless a shadowed spot is active (spot maps take any casting draw): at a planet such
                // cells were about 80% of the 8,000 voxel draws each frame, emitted, prepared, sorted and skipped.
                // SE_VULKAN_VOXEL_CASCADE_CULL=0 keeps them.
                uint cascades=casts&&!culled?MaskTimed(bounds,camera):0u;
                bool spotOnly=!culled&&outside&&outsideProbe&&cascades==0;
                if(!culled&&!spotOnly)foreach(var part in cell.Parts)frameMaterials.Add(part.Material);
                if(cell.Parts.Count==0)continue;
                if(distance>retire)foreach(var p in cell.Parts)if(p.Foliage!=null)retiredParts.Add(p);
                if(culled)continue;
                MatrixD relative=matrix;relative.Translation-=camera;
                (spotOnly?spotOnlyCells:cellScratch).Add(new CellDraw{Actor=actor,Cell=cell,Matrix=relative,Distance=distance,Outside=outside,OutsideProbe=outsideProbe,Casts=casts,
                    Origin=(Vector3)(bounds.Center-camera),Radius=(float)bounds.HalfExtents.Length(),Cascades=cascades,PartCount=cell.Parts.Count});
                seen|=!outside;
            }
            if(seen)residentVisible.Add(actor.Id);
        }
    }
    void DrawResidentCells(Vector3D camera)
    {
        bool timed=RendererCpuProfiler.Enabled;long retireAt=timed?System.Diagnostics.Stopwatch.GetTimestamp():0;
        foreach(var p in retiredParts){Foliage.Retire(p.Foliage);p.Foliage=null;}
        if(timed)RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelFoliageRetire,System.Diagnostics.Stopwatch.GetTimestamp()-retireAt,retiredParts.Count);
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelMaterials,false))Materials.Prepare(frameMaterials);
        using var emitProfile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelEmit,false);
        PrepareFoliage();
        bool grass=Foliage.Density>0;double grassRange=Foliage.Distance*(double)Foliage.Distance;
        staleCells.Clear();bool defined=backend.VoxelDefinedCommitsAvailable;
        foreach(var item in cellScratch)
        {
            var cell=item.Cell;bool stale=cell.Dirty||cell.ResolvedVersion!=Materials.GroupVersion;
            if(!stale&&cell.DefinedRevision!=0)stale=cell.DefinedRevision!=backend.ContextRevision||!defined;
            else if(!stale)foreach(var part in cell.Parts)if(part.Recipe==null||!part.Recipe.Alive){stale=true;break;}
            if(stale)staleCells.Add(cell);
        }
        if(staleCells.Count!=0)CommitCells(staleCells);
        long recordTicks=0,drawTicks=0,mark=timed?System.Diagnostics.Stopwatch.GetTimestamp():0;
        foreach(var item in cellScratch)
        {
            if(timed){long now=System.Diagnostics.Stopwatch.GetTimestamp();drawTicks+=now-mark;mark=now;}
            var cell=item.Cell;var actor=item.Actor;
            ref var r=ref backend.AddVoxelRecord();
            FillRecord(ref r,cell.Handle,item.Matrix,cell.Offset,cell.Lod,actor.Dither,actor.SpherizeRadius,actor.SpherizeCenter-camera);
            r.OriginX=item.Origin.X;r.OriginY=item.Origin.Y;r.OriginZ=item.Origin.Z;r.Radius=item.Radius;
            r.Flags=(item.Casts?0u:512u)|(item.Outside?4096u:0u)|(item.OutsideProbe?16384u:0u);r.Cascades=item.Cascades;
            Draws+=item.PartCount;ResidentDraws+=item.PartCount;
            if(timed){long now=System.Diagnostics.Stopwatch.GetTimestamp();recordTicks+=now-mark;mark=now;}
            if(item.Outside||item.Distance>=grassRange||!grass)continue;
            foreach(var part in cell.Parts)
            {
                if((part.Foliage==null || part.FoliageVersion!=Materials.Version || part.Density!=Foliage.Density)&&FoliageTurn(part)){long at=System.Diagnostics.Stopwatch.GetTimestamp();Foliage.Retire(part.Foliage);part.Foliage=Foliage.Generate(part.Geometry,part.Material,cell.Lod,actor.Matrix,part.PreparedFoliage);part.PreparedFoliage=null;part.FoliageVersion=Materials.Version;part.Density=Foliage.Density;long spent=System.Diagnostics.Stopwatch.GetTimestamp()-at;foliageTicks+=spent;foliageCount++;RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelFoliageUpload,spent);}
                if(part.Foliage!=null)Foliage.Draw(part.Foliage,MatrixD.CreateScale(1.0/(1<<cell.Lod))*item.Matrix,actor.Dither);
            }
        }
        if(timed){drawTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-mark;
            RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelRecords,recordTicks,cellScratch.Count);RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelFoliageDraw,drawTicks);}
        cellScratch.Clear();FinishFoliage();
        long flushAt=timed?System.Diagnostics.Stopwatch.GetTimestamp():0;
        Foliage.EndFrame();
        if(timed)RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelFoliageFlush,System.Diagnostics.Stopwatch.GetTimestamp()-flushAt);
    }
    // The record fields VoxelObjectConstants.Write would put in a part's block (native writes the same bytes).
    public static unsafe void FillRecord(ref NativeVoxelRecord r,ulong handle,MatrixD m,Vector3D offset,int lod,float dither,float? spherizeRadius,Vector3D spherizeCenter)
    {
        r.Handle=handle;
        r.Rows[0]=(float)m.M11;r.Rows[1]=(float)m.M21;r.Rows[2]=(float)m.M31;r.Rows[3]=(float)m.M41;
        r.Rows[4]=(float)m.M12;r.Rows[5]=(float)m.M22;r.Rows[6]=(float)m.M32;r.Rows[7]=(float)m.M42;
        r.Rows[8]=(float)m.M13;r.Rows[9]=(float)m.M23;r.Rows[10]=(float)m.M33;r.Rows[11]=(float)m.M43;
        r.OffsetX=(float)offset.X;r.OffsetY=(float)offset.Y;r.OffsetZ=(float)offset.Z;r.Lod=lod;r.Scale=1<<lod;r.Dither=dither;
        r.SpherizeRadius=spherizeRadius??0;r.SpherizeStart=spherizeRadius.HasValue?spherizeRadius.Value*1.1f:0;
        r.CenterX=(float)spherizeCenter.X;r.CenterY=(float)spherizeCenter.Y;r.CenterZ=(float)spherizeCenter.Z;
    }
    // Stale cells commit together: every recipe they lack registers in one native call, then each cell's parts go
    // to the commit list that stage B sends.
    readonly List<Cell> staleCells=new();NativeBackend.WorldRecipeRequest[] recipeRequests=new NativeBackend.WorldRecipeRequest[256];NativeBackend.WorldRecipe[] recipeResults=new NativeBackend.WorldRecipe[256];
    void CommitCells(List<Cell> cells)
    {
        if(backend.VoxelDefinedCommitsAvailable){CommitDefined(cells);return;}
        long at=System.Diagnostics.Stopwatch.GetTimestamp();int n=0;
        foreach(var cell in cells)n+=cell.Parts.Count;
        if(recipeRequests.Length<n){recipeRequests=new NativeBackend.WorldRecipeRequest[n*2];recipeResults=new NativeBackend.WorldRecipe[n*2];}
        int k=0;
        foreach(var cell in cells)foreach(var part in cell.Parts)
        {
            bool single=part.Material.SingleMaterial;
            recipeRequests[k++]=new NativeBackend.WorldRecipeRequest{Pipeline=single?20u:21u,Mesh=part.Mesh,Color=Materials.Get(part.Material),Bytes=(int)(single?residentSingleBytes:residentTripleBytes),Hint=part.Recipe};
        }
        long materialsAt=System.Diagnostics.Stopwatch.GetTimestamp();RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelCommitMaterials,materialsAt-at,n);
        backend.EnsureWorldRecipes(recipeRequests,n,recipeResults);
        RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelCommitRecipes,System.Diagnostics.Stopwatch.GetTimestamp()-materialsAt);
        k=0;
        foreach(var cell in cells)
        {
            if(cell.Handle==0)cell.Handle=++nextCellHandle;
            commitScratch.Clear();
            foreach(var part in cell.Parts){var recipe=part.Recipe=recipeResults[k++];commitScratch.Add(new NativeVoxelPart{Recipe=recipe.Handle,Layout=part.Material.SingleMaterial?0u:1u});}
            backend.CommitVoxelCell(cell.Handle,commitScratch);cell.Committed=true;cell.Dirty=false;cell.ResolvedVersion=Materials.GroupVersion;cell.DefinedRevision=0;ResidentCommits++;
        }
        Array.Clear(recipeRequests,0,n);Array.Clear(recipeResults,0,n);
        RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelCommit,System.Diagnostics.Stopwatch.GetTimestamp()-at,cells.Count);
    }
    // Defined commits: each part goes by its recipe definition and stage B's native commit keeps or registers the
    // recipe, so no registration call waits here for the in-flight recording. The cell then tracks the native context
    // instead of managed recipe handles (its native recipes retire only with its own meshes, which recommit it).
    readonly List<NativeVoxelDefinedPart> definedScratch=new();
    public long DefinedCommits {get;private set;}
    void CommitDefined(List<Cell> cells)
    {
        long at=System.Diagnostics.Stopwatch.GetTimestamp();uint revision=backend.ContextRevision;
        foreach(var cell in cells)
        {
            if(cell.Handle==0)cell.Handle=++nextCellHandle;
            definedScratch.Clear();
            foreach(var part in cell.Parts)
            {
                bool single=part.Material.SingleMaterial;
                definedScratch.Add(new NativeVoxelDefinedPart{Layout=single?0u:1u,Pipeline=single?20u:21u,ObjectBytes=single?residentSingleBytes:residentTripleBytes,Mesh=part.Mesh,Color=Materials.Get(part.Material)});
            }
            backend.CommitVoxelCell(cell.Handle,definedScratch);cell.Committed=true;cell.Dirty=false;cell.ResolvedVersion=Materials.GroupVersion;cell.DefinedRevision=revision;ResidentCommits++;DefinedCommits++;
        }
        RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelCommit,System.Diagnostics.Stopwatch.GetTimestamp()-at,cells.Count);
    }
    // One cell pass: the material set and the emitted packets both use the
    // same transform, bounds and cull decision, so survivors are recorded once
    // and emitted after the materials are prepared, in the same order.
    // Touches no shared mutable state: it may run on a worker.
    // The profiler's scopes belong to the render thread; a worker plan is not scoped.
    void Plan(Vector3D camera,BoundingFrustumD frustum,bool profile)
    {
        frameMaterials.Clear();cellScratch.Clear();retiredParts.Clear();partConstants.Clear();
        var cullProfile=profile?RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelCull,false):default;
        foreach(var actor in actors.Values)
        {
            if((actor.Flags&(RenderFlags.Visible|RenderFlags.SkipInMainView))!=RenderFlags.Visible)continue;
            bool casts=(actor.Flags&(RenderFlags.CastShadows|RenderFlags.SkipInDepth))==RenderFlags.CastShadows;
            foreach(var cell in actor.Cells)
            {
                if(!cell.Visible)continue;
                MatrixD matrix=MatrixD.CreateScale(1<<cell.Lod)*MatrixD.CreateTranslation(cell.Offset)*actor.Matrix;
                var bounds=new BoundingBoxD(cell.Bounds.Min,cell.Bounds.Max).TransformFast(matrix);
                double distance=bounds.DistanceSquared(ref camera);
                bool outside=frustum!=null&&frustum.Contains(bounds)==ContainmentType.Disjoint;bool outsideProbe=distance>ProbeDrawDistance*ProbeDrawDistance;
                bool culled=outside && outsideProbe && ((actor.Flags&RenderFlags.CastShadows)==0 || distance>ShadowDrawDistance*ShadowDrawDistance);
                if(!culled)foreach(var part in cell.Parts)frameMaterials.Add(part.Material);
                if(cell.Parts.Count==0)continue;
                if(distance>Foliage.Distance*Foliage.Distance*2.25)foreach(var p in cell.Parts)retiredParts.Add(p);
                if(culled)continue;
                MatrixD relative=matrix;relative.Translation-=camera;
                var draw=new CellDraw{Actor=actor,Cell=cell,Matrix=relative,Distance=distance,Outside=outside,OutsideProbe=outsideProbe,Casts=casts,
                    Origin=(Vector3)(bounds.Center-camera),Radius=(float)bounds.HalfExtents.Length(),Cascades=casts?(CascadeMaskFor?.Invoke(bounds,camera)??0xFFu):0u,PartStart=partConstants.Count,PartCount=cell.Parts.Count};
                foreach(var part in cell.Parts)partConstants.Add(VulkanVoxelMaterials.Object(backend.WorldLayouts[part.Material.SingleMaterial?20u:21u],relative,cell.Offset,cell.Lod,actor.Dither,actor.SpherizeRadius,actor.SpherizeCenter-camera));
                cellScratch.Add(draw);
            }
        }
        cullProfile.Dispose();
    }
    void Emit(Vector3D camera,HashSet<uint> visible)
    {
        foreach(var p in retiredParts){Foliage.Retire(p.Foliage);p.Foliage=null;}
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelMaterials,false))Materials.Prepare(frameMaterials);
        using var emitProfile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelEmit,false);
        PrepareFoliage();
        Actor seenActor=null;bool seen=false;
        foreach(var item in cellScratch)
        {
            var actor=item.Actor;var cell=item.Cell;MatrixD matrix=item.Matrix;double distance=item.Distance;bool outside=item.Outside,outsideProbe=item.OutsideProbe;
            if(!ReferenceEquals(actor,seenActor)){if(seen)MarkVisible(visible,seenActor.Id);seenActor=actor;seen=false;}
            for(int i=0;i<item.PartCount;i++)
            {
                var part=cell.Parts[i];var objectConstants=partConstants[item.PartStart+i];
                uint pipeline=part.Material.SingleMaterial?20u:21u;ulong material=Materials.Get(part.Material);
                if(backend.WorldRecipesEnabled)backend.EnsureWorldRecipe(ref part.Recipe,pipeline,part.Mesh,material,0,0,0,objectConstants.Length);
                backend.AddWorldPacket(pipeline,part.Mesh,material,0,0,0,objectConstants,null,1,(item.Casts?0u:512u)|(outside?4096u:0u)|(outsideProbe?16384u:0u),item.Cascades,item.Origin,item.Radius,recipe:part.Recipe);Draws++;
                if(!outside && distance<Foliage.Distance*Foliage.Distance && Foliage.Density>0){if((part.Foliage==null || part.FoliageVersion!=Materials.Version || part.Density!=Foliage.Density)&&FoliageTurn(part)){long at=System.Diagnostics.Stopwatch.GetTimestamp();Foliage.Retire(part.Foliage);part.Foliage=Foliage.Generate(part.Geometry,part.Material,cell.Lod,actor.Matrix,part.PreparedFoliage);part.PreparedFoliage=null;part.FoliageVersion=Materials.Version;part.Density=Foliage.Density;long spent=System.Diagnostics.Stopwatch.GetTimestamp()-at;foliageTicks+=spent;foliageCount++;RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelFoliageUpload,spent);}
                    if(part.Foliage!=null)Foliage.Draw(part.Foliage,MatrixD.CreateScale(1.0/(1<<cell.Lod))*matrix,actor.Dither);}
            }
            seen|=!outside;
        }
        if(seen)MarkVisible(visible,seenActor.Id);
        cellScratch.Clear();partConstants.Clear();FinishFoliage();
        Foliage.EndFrame();
    }
    public static bool FoliageParallelEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_FOLIAGE_PARALLEL")!="0";
    // Milliseconds of foliage generation and upload per emitted frame; 0 removes the limit. Fast flight brings
    // hundreds of parts into foliage range in one frame (about 0.13 ms each); the nearest are generated first and
    // the rest over the next frames, so grass fills in over a few frames instead of stalling one.
    public static double FoliageBudgetMs=double.TryParse(Environment.GetEnvironmentVariable("SE_VULKAN_FOLIAGE_BUDGET_MS"),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var budget)?budget:2;
    public long FoliageDeferred {get;private set;}
    readonly List<(Part Part,int Lod,MatrixD Matrix,double Distance)> foliageJobs=new();
    bool foliageSelected;long foliageStart,foliageTicks;int foliageCount;double foliageMsPerPart=.15;
    // Stale parts in range are ranked nearest first; within the budget their points are generated in parallel
    // here and uploaded in emission order below. A worker emit (OffOwner) cannot upload anyway.
    void PrepareFoliage()
    {
        foreach(var job in foliageJobs)job.Part.PreparedFoliage=null;foliageSelected=false;foliageJobs.Clear();foliageTicks=0;foliageCount=0;foliageStart=System.Diagnostics.Stopwatch.GetTimestamp();
        if(Foliage.OffOwner||!(Foliage.Density>0))return;
        double range=Foliage.Distance*Foliage.Distance;
        foreach(var item in cellScratch){if(item.Outside||item.Distance>=range)continue;
            for(int i=0;i<item.PartCount;i++){var part=item.Cell.Parts[i];if(part.Foliage==null||part.FoliageVersion!=Materials.Version||part.Density!=Foliage.Density)foliageJobs.Add((part,item.Cell.Lod,item.Actor.Matrix,item.Distance));}}
        if(foliageJobs.Count==0)return;
        if(FoliageBudgetMs>0){int take=Math.Max(4,(int)(FoliageBudgetMs/Math.Max(.01,foliageMsPerPart)));if(foliageJobs.Count>take){foliageJobs.Sort((a,b)=>a.Distance.CompareTo(b.Distance));FoliageDeferred+=foliageJobs.Count-take;foliageJobs.RemoveRange(take,foliageJobs.Count-take);}}
        if(!FoliageParallelEnabled||foliageJobs.Count<2){foreach(var job in foliageJobs)job.Part.PreparedFoliage=Foliage.Points(job.Part.Geometry,job.Part.Material,job.Lod,job.Matrix);}
        else{var jobs=foliageJobs;RenderJobs.For(jobs.Count,i=>{var job=jobs[i];job.Part.PreparedFoliage=Foliage.Points(job.Part.Geometry,job.Part.Material,job.Lod,job.Matrix);});}
        foliageSelected=true;RendererCpuProfiler.Add(RendererCpuProfiler.Phase.VoxelFoliagePrepare,System.Diagnostics.Stopwatch.GetTimestamp()-foliageStart,foliageJobs.Count);
    }
    // When a selection ran only its (prepared) parts generate this frame; otherwise the time budget alone decides.
    bool FoliageTurn(Part part)
    {
        if(part.PreparedFoliage!=null)return true;if(foliageSelected)return false;if(FoliageBudgetMs<=0)return true;
        return (System.Diagnostics.Stopwatch.GetTimestamp()-foliageStart)*1000.0/System.Diagnostics.Stopwatch.Frequency<FoliageBudgetMs;
    }
    void FinishFoliage()
    {
        foreach(var job in foliageJobs)job.Part.PreparedFoliage=null;foliageJobs.Clear();foliageSelected=false;
        if(foliageCount>0){double each=foliageTicks*1000.0/System.Diagnostics.Stopwatch.Frequency/foliageCount;foliageMsPerPart=foliageMsPerPart*.8+each*.2;}
    }
    void DrawTwoPass(Vector3D camera,BoundingFrustumD frustum,HashSet<uint> visible)
    {
        var frameMaterials=new List<MyVoxelMaterialTriple>();foreach(var actor in actors.Values){if((actor.Flags&(RenderFlags.Visible|RenderFlags.SkipInMainView))!=RenderFlags.Visible)continue;foreach(var cell in actor.Cells){if(!cell.Visible)continue;MatrixD transform=MatrixD.CreateScale(1<<cell.Lod)*MatrixD.CreateTranslation(cell.Offset)*actor.Matrix;var bounds=new BoundingBoxD(cell.Bounds.Min,cell.Bounds.Max).TransformFast(transform);if(frustum!=null && frustum.Contains(bounds)==ContainmentType.Disjoint && bounds.DistanceSquared(ref camera)>Math.Pow(Math.Max(ProbeDrawDistance,(actor.Flags&RenderFlags.CastShadows)!=0?ShadowDrawDistance:0),2))continue;foreach(var part in cell.Parts)frameMaterials.Add(part.Material);}}Materials.Prepare(frameMaterials);
        foreach(var actor in actors.Values)
        {
            if((actor.Flags&(RenderFlags.Visible|RenderFlags.SkipInMainView))!=RenderFlags.Visible)continue;bool seen=false;
            foreach(var cell in actor.Cells)
            {
                if(!cell.Visible||cell.Parts.Count==0)continue;
                MatrixD matrix=MatrixD.CreateScale(1<<cell.Lod)*MatrixD.CreateTranslation(cell.Offset)*actor.Matrix;
                var bounds=new BoundingBoxD(cell.Bounds.Min,cell.Bounds.Max).TransformFast(matrix);
                double distance=bounds.DistanceSquared(ref camera);if(distance>Foliage.Distance*Foliage.Distance*2.25)foreach(var p in cell.Parts){Foliage.Retire(p.Foliage);p.Foliage=null;}
                bool outside=frustum!=null&&frustum.Contains(bounds)==ContainmentType.Disjoint;bool outsideProbe=distance>ProbeDrawDistance*ProbeDrawDistance;
                if(outside && outsideProbe && ((actor.Flags&RenderFlags.CastShadows)==0 || distance>ShadowDrawDistance*ShadowDrawDistance))continue;
                matrix.Translation-=camera;
                bool casts=(actor.Flags&(RenderFlags.CastShadows|RenderFlags.SkipInDepth))==RenderFlags.CastShadows;
                Vector3 origin=(Vector3)(bounds.Center-camera);float radius=(float)bounds.HalfExtents.Length();
                uint cascades=casts?(CascadeMaskFor?.Invoke(bounds,camera)??0xFFu):0u;
                foreach(var part in cell.Parts)
                {
                    uint pipeline=part.Material.SingleMaterial?20u:21u;ulong material=Materials.Get(part.Material);
                    var objectConstants=VulkanVoxelMaterials.Object(backend.WorldLayouts[pipeline],matrix,cell.Offset,cell.Lod,actor.Dither,actor.SpherizeRadius,actor.SpherizeCenter-camera);
                    if(backend.WorldRecipesEnabled)backend.EnsureWorldRecipe(ref part.Recipe,pipeline,part.Mesh,material,0,0,0,objectConstants.Length);
                    backend.AddWorldPacket(pipeline,part.Mesh,material,0,0,0,objectConstants,null,1,(casts?0u:512u)|(outside?4096u:0u)|(outsideProbe?16384u:0u),cascades,origin,radius,recipe:part.Recipe);Draws++;
                    if(!outside && distance<Foliage.Distance*Foliage.Distance && Foliage.Density>0){if(part.Foliage==null || part.FoliageVersion!=Materials.Version || part.Density!=Foliage.Density){Foliage.Retire(part.Foliage);part.Foliage=Foliage.Generate(part.Geometry,part.Material,cell.Lod,actor.Matrix);part.FoliageVersion=Materials.Version;part.Density=Foliage.Density;}Foliage.Draw(part.Foliage,MatrixD.CreateScale(1.0/(1<<cell.Lod))*matrix,actor.Dither);}
                }
                seen|=!outside;
            }
            if(seen)visible.Add(actor.Id);
        }Foliage.EndFrame();
    }
    struct CellDraw {public Actor Actor;public Cell Cell;public MatrixD Matrix;public double Distance;public bool Outside,OutsideProbe,Casts;public Vector3 Origin;public float Radius;public uint Cascades;public int PartStart,PartCount;}
    readonly List<CellDraw> cellScratch=new();readonly List<MyVoxelMaterialTriple> frameMaterials=new();readonly List<Part> retiredParts=new();readonly List<byte[]> partConstants=new();
    public void Clear(){RequireOwner();DropPlan();DropResidentCull();ops.Clear();latchedOps.Clear();applyActors.Clear();foreach(var actor in actors.Values.ToArray())actor.Dispose();actors.Clear();FlushMeshes();ReleaseHeld(true);Foliage.Clear();Materials.ClearResident();}
    public void Dispose(){Clear();Foliage.Dispose();Materials.Dispose();}
    private sealed class Part {public NativeBackend.WorldRecipe Recipe;public ulong Mesh;public MyVoxelMaterialTriple Material;public VoxelGeometry Geometry;public List<VulkanFoliage.Stream> Foliage;public ArraySegment<NativeFoliagePoint>[] PreparedFoliage;public int FoliageVersion;public float Density;}
    private sealed class Actor : IMyVoxelActor,IDisposable
    {
        internal readonly VulkanVoxels Scene;internal readonly IMyLodController Clipmap;
        internal readonly HashSet<Cell> Cells=new HashSet<Cell>();// Pending changes are an Action or a CellMesh to apply: meshes are queued as themselves, since a closure and
        // two delegates per cell mesh update added up flying fast.
        private readonly List<object> pending=new List<object>();
        internal MatrixD Matrix;internal long MatrixStamp=1;internal readonly RenderFlags Flags;internal float Dither;internal bool Dead;
        internal float? SpherizeRadius;internal Vector3D SpherizeCenter;
        public uint Id {get;}
        public Vector3I Size {get;set;}
        private MyVoxelActorTransitionMode mode=MyVoxelActorTransitionMode.Immediate;
        public MyVoxelActorTransitionMode TransitionMode {get=>mode;set{if(IsBatching)throw new InvalidOperationException("Cannot change voxel transition mode during a batch.");mode=value;}}
        public bool IsBatching {get;private set;}
        public event VisibilityChange CellChange;
        public event ActionRef<MatrixD> Move;
        public Actor(VulkanVoxels scene,uint id,Vector3I size,MatrixD matrix,RenderFlags flags,float dither,IMyLodController clipmap){Scene=scene;Id=id;Size=size;Matrix=matrix;Flags=flags;Dither=dither;Clipmap=clipmap??throw new ArgumentNullException(nameof(clipmap));}
        public void SetMatrix(MatrixD matrix){if(Matrix.M11!=matrix.M11 || Matrix.M12!=matrix.M12 || Matrix.M13!=matrix.M13 || Matrix.M21!=matrix.M21 || Matrix.M22!=matrix.M22 || Matrix.M23!=matrix.M23 || Matrix.M31!=matrix.M31 || Matrix.M32!=matrix.M32 || Matrix.M33!=matrix.M33)foreach(var cell in Cells)foreach(var part in cell.Parts){Scene.Foliage.Retire(part.Foliage);part.Foliage=null;}Matrix=matrix;MatrixStamp++;Move?.Invoke(ref Matrix);}
        internal void Change(Action action){Scene.RequireOwner();if(Dead)return;Scene.CellsChanging();if(IsBatching)pending.Add(action);else action();}
        internal void Change(CellMesh mesh){Scene.RequireOwner();if(Dead)return;Scene.CellsChanging();if(IsBatching)pending.Add(mesh);else mesh.Owner.Apply(mesh);}
        internal void Notify(Cell cell,bool visible){CellChange?.Invoke(cell.Offset,cell.Lod,visible);Scene.LodChanges++;}
        public IMyVoxelActorCell CreateCell(Vector3D offset,int lod,bool notify=false)
        {Scene.RequireOwner();if(Dead||lod<0||lod>=16)throw new InvalidOperationException("Invalid voxel cell creation.");var cell=new Cell(this,offset,lod);Cells.Add(cell);if(notify)Change(()=>Notify(cell,true));return cell;}
        public void DeleteCell(IMyVoxelActorCell value,bool notify=false)
        {if(!(value is Cell cell)||cell.Actor!=this)throw new ArgumentException("Foreign voxel cell.");Change(()=>{cell.Dispose();Cells.Remove(cell);if(notify)Notify(cell,false);});}
        public void BeginBatch(MyVoxelActorTransitionMode? switchMode=null)
        {Scene.RequireOwner();if(IsBatching)throw new InvalidOperationException("Nested voxel batch.");if(switchMode.HasValue)TransitionMode=switchMode.Value;IsBatching=true;}
        public void EndBatch(bool justLoaded)
        {Scene.RequireOwner();if(!IsBatching)throw new InvalidOperationException("No open voxel batch.");IsBatching=false;var changes=pending.ToArray();pending.Clear();foreach(var change in changes)if(change is CellMesh mesh)mesh.Owner.Apply(mesh);else ((Action)change)();}
        public void Dispose(){if(Dead)return;Scene.RequireOwner();Dead=true;Clipmap.Unload();pending.Clear();foreach(var cell in Cells)cell.Dispose();Cells.Clear();}
    }
    private sealed class Batch : IMyVoxelUpdateBatch
    {
        public readonly List<CellMesh> Updates=new List<CellMesh>();public readonly List<CellMesh> Meshes=new List<CellMesh>();private bool committed;
        public void Commit(bool allowEmpty=false)
        {
            if(committed)throw new InvalidOperationException("Voxel upload batch already committed.");committed=true;
            if(ParallelRepackEnabled&&Meshes.Count>1){var meshes=Meshes;try{RenderJobs.For(meshes.Count,i=>meshes[i].Prepare());}finally{foreach(var mesh in meshes)mesh.ReleaseSource();}}
            Meshes.Clear();foreach(var update in Updates)update.Owner.Actor.Change(update);Updates.Clear();
        }
    }
    // One cell's copied mesh and its per-part geometry, all on the native heap. Prepare is pure (it reads only this
    // cell's geometry and per-thread scratch), runs once, and keeps the first-use vertex order of the owner-thread path.
    // Apply takes the part geometry; Release frees whatever was not taken.
    private sealed unsafe class CellMesh
    {
        // Parts and PartGeometry are pooled and longer than PartCount: they live only until the mesh applies or is
        // released (Recycle), and a copy of each per cell update was gen-1 garbage flying fast.
        public int PartCount;
        public void Recycle()
        {
            var parts=Parts;Parts=null;if(parts!=null)StagingPool<MyVoxelMeshPartIndex>.Return(parts);
            var geometry=PartGeometry;PartGeometry=null;if(geometry!=null){Array.Clear(geometry,0,geometry.Length);StagingPool<VoxelGeometry>.Return(geometry);}
        }
        public Cell Owner;public VoxelGeometry Full;public MyVoxelMeshPartIndex[] Parts;public BoundingBox Bounds;public VoxelGeometry[] PartGeometry;Exception error;bool prepared;
        // The game's copied cell data (validated by UpdateMesh): Prepare copies it to the native heap, so the copy runs in
        // the parallel repack instead of serially in the clipmap update (about 0.2 ms a slow frame flying fast). Workers
        // only read it; the owner disposes it (ReleaseSource), since the game's allocator records are not thread-safe.
        // SE_VULKAN_VOXEL_PREPARE_COPY=0 copies in UpdateMesh.
        public MyVoxelRenderCellData Source;public bool HasSource;
        public void ReleaseSource(){if(!HasSource)return;HasSource=false;Source.Dispose();Source=default;}
        unsafe void CopySource()
        {
            if(!HasSource||Full!=null)return;var data=Source;var full=new VoxelGeometry(data.VertexCount,data.IndexCount);
            try
            {
                Buffer.MemoryCopy((void*)data.Vertices.Ptr,full.Vertices,full.VertexCount*24L,full.VertexCount*24L);
                if(data.ShortIndices){var source=(ushort*)data.Indices.Ptr;var target=full.Indices;for(int i=0;i<full.IndexCount;++i)target[i]=source[i];}else Buffer.MemoryCopy((void*)data.Indices.Ptr,full.Indices,full.IndexCount*4L,full.IndexCount*4L);
            }
            catch{full.Dispose();throw;}
            Full=full;
        }
        [ThreadStatic]static int[] stamp,mapped;[ThreadStatic]static int generation;[ThreadStatic]static MyVertexFormatVoxelSingleData[] packed;[ThreadStatic]static uint[] ownScratch;
        public void Prepare()
        {
            if(prepared)return;
            try
            {
                CopySource();PartGeometry=StagingPool<VoxelGeometry>.Rent(PartCount);int vertexCount=Full.VertexCount,indexCount=Full.IndexCount;var vertices=Full.Vertices;var indices=Full.Indices;
                for(int p=0;p<PartCount;p++)
                {
                    var part=Parts[p];
                    if(part.StartIndex<0||part.IndexCount<0||part.IndexCount%3!=0||part.StartIndex>indexCount-part.IndexCount)throw new InvalidOperationException("Invalid voxel material index range.");if(part.IndexCount==0)continue;
                    // The worker already produces cell-local indices. A single full-range part keeps the cell geometry.
                    if(PartCount==1&&part.StartIndex==0&&part.IndexCount==indexCount)
                    {for(int i=0;i<indexCount;++i)if(indices[i]>=(uint)vertexCount)throw new InvalidOperationException("Voxel index out of bounds.");PartGeometry[p]=Full;Full=null;continue;}
                    if(stamp==null||stamp.Length<vertexCount){int size=Math.Max(vertexCount,stamp==null?4096:stamp.Length*2);stamp=new int[size];mapped=new int[size];generation=0;}
                    if(packed==null||packed.Length<Math.Min(vertexCount,part.IndexCount))packed=new MyVertexFormatVoxelSingleData[Math.Max(vertexCount,4096)];
                    if(++generation==int.MaxValue){Array.Clear(stamp,0,stamp.Length);generation=1;}
                    int gen=generation,count=0;if(ownScratch==null||ownScratch.Length<part.IndexCount)ownScratch=new uint[Math.Max(part.IndexCount,4096)];var own=ownScratch;int ownCount=part.IndexCount;
                    for(int i=0;i<ownCount;++i)
                    {
                        uint original=indices[part.StartIndex+i];if(original>=(uint)vertexCount)throw new InvalidOperationException("Voxel index out of bounds.");
                        if(stamp[original]!=gen){stamp[original]=gen;mapped[original]=count;packed[count++]=vertices[original];}own[i]=(uint)mapped[original];
                    }
                    var g=new VoxelGeometry(count,ownCount);PartGeometry[p]=g;
                    fixed(MyVertexFormatVoxelSingleData* src=packed)Buffer.MemoryCopy(src,g.Vertices,count*24L,count*24L);
                    fixed(uint* src=own)Buffer.MemoryCopy(src,g.Indices,ownCount*4L,ownCount*4L);
                }
                Full?.Dispose();Full=null;
            }
            catch(Exception e){error=e;ReleaseGeometry();}
            prepared=true;
        }
        public void ThrowIfInvalid(){if(error!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();}
        void ReleaseGeometry(){Full?.Dispose();Full=null;if(PartGeometry!=null)for(int p=0;p<PartGeometry.Length;p++){PartGeometry[p]?.Dispose();PartGeometry[p]=null;}}
        public void Release(){ReleaseSource();ReleaseGeometry();Recycle();}
    }
    private sealed class Cell : IMyVoxelActorCell,IDisposable
    {
        public readonly Actor Actor;public readonly List<Part> Parts=new List<Part>();internal BoundingBox Bounds;
        public Vector3D Offset {get;}
        public int Lod {get;}
        public bool Visible {get;private set;}
        private bool dead;
        // Ray scene records of this cell, dropped with its geometry or out of range.
        internal object[] RayMesh,RayVariants;internal int RayMaterials;
        // The distant-sun map this cell was last collected for.
        internal uint FarSunFill;
        // Resident cells: the native handle, whether native holds it, and what its committed parts were resolved against.
        internal ulong Handle;internal bool Committed,Dirty=true;internal int ResolvedVersion=-1;internal uint DefinedRevision;
        // DrawResident's cached world matrix and bounds, valid for WorldStamp (the actor's matrix) and WorldOf (Bounds).
        internal MatrixD WorldMatrix;internal BoundingBoxD WorldBounds;internal BoundingBox WorldOf;internal long WorldStamp;
        public Cell(Actor actor,Vector3D offset,int lod){Actor=actor;Offset=offset;Lod=lod;}
        public void SetVisible(bool visible,bool notify=true){Actor.Change(()=>{if(dead)return;bool changed=Visible!=visible;Visible=visible;if(notify&&changed)Actor.Notify(this,visible);});}
        public unsafe void UpdateMesh(ref MyVoxelRenderCellData data,ref IMyVoxelUpdateBatch updateBatch)
        {
            Actor.Scene.RequireOwner();VoxelGeometry full=null;MyVoxelMeshPartIndex[] parts;int partCount;BoundingBox bounds=data.CellBounds;
            try
            {
                if(data.VertexCount<0||data.IndexCount<0||data.Vertices==null||data.Indices==null||data.Vertices.Size<data.VertexCount*24L||data.Indices.Size<data.IndexCount*(data.ShortIndices?2L:4L))throw new InvalidOperationException("Invalid copied voxel render data.");
                partCount=data.Parts.Length;parts=StagingPool<MyVoxelMeshPartIndex>.Rent(partCount);Array.Copy(data.Parts,parts,partCount);
                if(PrepareCopyEnabled)
                {
                    if(updateBatch==null)updateBatch=new Batch();if(!(updateBatch is Batch owned))throw new InvalidOperationException("Foreign voxel upload batch.");
                    var deferred=new CellMesh{Owner=this,Parts=parts,PartCount=partCount,Bounds=bounds,Source=data,HasSource=true};data=default;owned.Meshes.Add(deferred);
                    owned.Updates.Add(deferred);return;
                }
                full=new VoxelGeometry(data.VertexCount,data.IndexCount);
                Buffer.MemoryCopy((void*)data.Vertices.Ptr,full.Vertices,full.VertexCount*24L,full.VertexCount*24L);
                if(data.ShortIndices){var source=(ushort*)data.Indices.Ptr;var target=full.Indices;for(int i=0;i<full.IndexCount;++i)target[i]=source[i];}else Buffer.MemoryCopy((void*)data.Indices.Ptr,full.Indices,full.IndexCount*4L,full.IndexCount*4L);
            }
            catch{full?.Dispose();throw;}
            finally{data.Dispose();}
            if(updateBatch==null)updateBatch=new Batch();if(!(updateBatch is Batch batch))throw new InvalidOperationException("Foreign voxel upload batch.");
            var mesh=new CellMesh{Owner=this,Full=full,Parts=parts,PartCount=partCount,Bounds=bounds};batch.Meshes.Add(mesh);
            batch.Updates.Add(mesh);
        }
        internal void Apply(CellMesh mesh)
        {
            if(dead||Actor.Dead){mesh.Release();return;}var uploaded=applyScratch;uploaded.Clear();var parts=mesh.Parts;int partCount=mesh.PartCount;var bounds=mesh.Bounds;
            mesh.Prepare();mesh.ReleaseSource();mesh.ThrowIfInvalid();
            bool anyIndices=false;for(int p=0;p<partCount;p++)if(parts[p].IndexCount!=0){anyIndices=true;break;}
            if(!BatchEnabled&&(Parts.Count!=0||anyIndices))Actor.Scene.BeforeResourceChange();
            try
            {
                for(int p=0;p<partCount;p++)
                {
                    if(mesh.PartGeometry[p]==null)continue;
                    var native=new Part{Mesh=Actor.Scene.nextMesh++,Material=parts[p].Materials,Geometry=mesh.PartGeometry[p]};mesh.PartGeometry[p]=null;uploaded.Add(native);
                    Actor.Scene.UploadMesh(native.Mesh,native.Geometry);
                }
                foreach(var old in Parts){Actor.Scene.Foliage.Retire(old.Foliage);Actor.Scene.RemoveMesh(old.Mesh);Actor.Scene.ReleaseGeometry(old.Geometry);old.Geometry=null;}Parts.Clear();RayMesh=null;Parts.AddRange(uploaded);uploaded.Clear();Bounds=bounds;Dirty=true;Actor.Scene.MeshUpdates++;
            }
            catch{foreach(var part in uploaded){Actor.Scene.RemoveMesh(part.Mesh);Actor.Scene.ReleaseGeometry(part.Geometry);part.Geometry=null;}uploaded.Clear();mesh.Release();throw;}
            mesh.Recycle();
        }
        // Apply runs on the owner thread only and does not nest.
        [ThreadStatic]static List<Part> applyScratchList;static List<Part> applyScratch=>applyScratchList??=new List<Part>();
        public void Dispose(){if(dead)return;if(Parts.Count!=0&&!BatchEnabled)Actor.Scene.BeforeResourceChange();dead=true;if(Committed){Actor.Scene.backend.RemoveVoxelCell(Handle);Committed=false;}foreach(var part in Parts){Actor.Scene.Foliage.Retire(part.Foliage);Actor.Scene.RemoveMesh(part.Mesh);Actor.Scene.ReleaseGeometry(part.Geometry);part.Geometry=null;}Parts.Clear();RayMesh=null;Visible=false;}
    }
}
