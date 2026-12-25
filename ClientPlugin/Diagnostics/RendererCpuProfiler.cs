using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Runtime.InteropServices;

namespace ClientPlugin.Diagnostics;

// Diagnostic scopes are inclusive. Counters follow the render, build or launch
// thread executing the scope, including native calls there. Native recording
// workers have their own native profile. Frame CPU time names the render owner.
// GetThreadTimes is quantized and aliases short phases. Use it only for the
// whole-frame aggregate; phase CPU attribution uses QueryThreadCycleTime.
// Fine actor scopes use only QPC: thousands of OS counter calls would distort
// the workload. Their CPU/allocation fields are explicitly unavailable.
public static class RendererCpuProfiler
{
    public enum Phase
    {
        Frame, Draw, Messages, Clipmaps, Particles, Scene, TextureLoads,
        GuestScene, GuestSceneGate, GuestPreparationGate, GuestFrameGate,
        TransformsBefore, ActorUpdater, TransformsAfter, SpatialIndex,
        LightsAndExclusions, ShadowPoses, Skybox, Occlusion, ActorTraversal,
        CandidateQuery, ActorAncestorVisibility, ActorViewGate, ActorSizeTest, ActorOcclusionTest, ActorLodSelection, CascadeMembership,
        NewViewPlan, NewViewEmission, PreparedActors, PreparedRebuild, PreparedReplay, LegacyRigidActors,
        LegacyInstancedActors, SkinnedActors, LegacyOpaqueParts, GlassParts,
        VoxelsAndBillboards, ShadowFit, LightingSetup, QueueWorld, BlobPack,
        NativeWorldQueue, TransparencyPack, NativeTransparencyQueue,
        NativeBillboardQueue, DecalQueue, HighlightQueue, ExclusionQueue,
        EndUploads, FrameSlot, Sprites, NativeRecord,
        NativePassCommits, NativePassPublication, NativePassFrameInputs,
        NativePassPrepare, NativePassResources, NativePassQueries,
        NativePassPublish, NativePassFallbacks, NativePassEndVisibility,
        GpuFrameInputs, GpuTopologyPublication, GpuResidentQueue, GpuRootQueries,
        GpuVisibilityPublication,GpuOwnedVisible,
        MainOwnerDeclare, NewViewSpots, NewViewSelect, DrawWorldSetup, PreparedAppend, CandidatePlan, CellCommits, CellPublish, OffscreenTargets, OffscreenNative, VoxelCull, VoxelMaterials, VoxelEmit, Flares, Billboards, ParticleDraw, DecalDraw, EnvironmentDraw, GuestPreparation, PostprocessConfigure, ProbesConfigure, ProbeAmbient, ProbeFaceFrames, ProbeNative, GuestFrame, OcclusionBounds, OcclusionResults, PublicationJoin, ActorSnapshot, LightSnapshot, Handoff, BuildPrologue, BuildOps, HandoffFields, HandoffSceneState, HandoffDirty, HandoffLatches, PrologueCollection, PrologueSubmit, BuildJoin, BuildThread, SplitSerial, MainOrderQueue, NativeModelQueue, CellEmit, FrameConstants, PrologueClearPass, PrologueClearWorld, PrologueClearRigid, PrologueClearOther, ClearExclusions, ClearRecycle, ClearOcclusion, ClearHighlights, ClearWorldQueue, VoxelPlanWait, VoxelSplice, StageGate, LaunchJoin, VoxelFoliagePrepare, VoxelFoliageUpload, VoxelCommit, VoxelCommitMaterials, VoxelCommitRecipes, GpuActorCommits, GpuRootPoses, PassActorCommits, GpuDirtyActors, PassDirtyActors, VoxelCascadeMasks, VoxelRecords, VoxelFoliageDraw, VoxelFoliageFlush, VoxelFoliageRetire, ModelParse, ModelUpload, GpuPrepareInstances, GpuRootSkipped, GpuActorUpdates, GpuRootCarried, RayScene, Count
    }
    public static bool Enabled {get;}=Environment.GetEnvironmentVariable("SE_VULKAN_CPU_DETAIL")=="1";
    static readonly Counter[] Current=new Counter[(int)Phase.Count];
    // At most one render, one build and one launch overlap. Keep extra completed
    // rows for the synchronous Present postfix and diagnostic readers.
    const int RetainedFrames=16;
    internal sealed class FrameRow
    {
        internal long Sequence,Start,Overhead;
        internal uint Owner;
        internal int Remaining,Gen0,Gen1,Gen2;
        internal readonly Counter[] Phases=new Counter[(int)Phase.Count];
        internal readonly long[] MessageTicks=new long[MessageTypes];
        internal readonly int[] MessageCalls=new int[MessageTypes];
        internal readonly List<(Window Window,double DrawMs,long Revision)> Waiting=new();
    }
    static readonly object gate=new();
    static readonly FrameRow[] rows=Enabled?CreateRows():null;
    static FrameRow[] CreateRows(){var result=new FrameRow[RetainedFrames];for(int i=0;i<result.Length;i++)result[i]=new FrameRow();return result;}
    [ThreadStatic]static long laneSequence,drawPrefixStart;
    public static long CurrentSequence=>Enabled?laneSequence:0;
    public static void MarkDrawStart(long timestamp){if(Enabled)drawPrefixStart=timestamp;}
    public static long CurrentDrawStart=>Enabled&&laneSequence!=0?rows[laneSequence%RetainedFrames].Start:0;
    static FrameRow RowFor(long id){
        var row=rows[id%RetainedFrames];
        if(id<=0||row.Sequence!=id)throw new InvalidOperationException("Expired profiler frame "+id);
        return row;
    }
    static readonly Func<long> Allocated=GetAllocationCounter();
    static Scope frame;
    static bool active;
    static uint owner;
    static long sequence,completedSequence,readTicks;
    static int gen0,gen1,gen2;
    static Func<long> GetAllocationCounter()
    {
        var method=typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread",Type.EmptyTypes);
        return method==null?null:(Func<long>)Delegate.CreateDelegate(typeof(Func<long>),method);
    }
    // Exclusive wall ticks per render message type (MyRenderMessageEnum value); a DrawCommands
    // container keeps only its own time, its children count under their own types.
    const int MessageTypes=512,MessageNesting=8;
    static readonly long[] currentMessageTicks=new long[MessageTypes];
    static readonly int[] currentMessageCalls=new int[MessageTypes];
    static readonly long[] messageStart=new long[MessageNesting],messageChild=new long[MessageNesting];
    static int messageDepth;
    public static bool BeginMessage(){if(!Enabled||!active||messageDepth>=MessageNesting)return false;messageStart[messageDepth]=Stopwatch.GetTimestamp();messageChild[messageDepth]=0;messageDepth++;return true;}
    public static void EndMessage(int type){
        int d=--messageDepth;long total=Stopwatch.GetTimestamp()-messageStart[d];if(d>0)messageChild[d-1]+=total;
        if((uint)type<MessageTypes){currentMessageTicks[type]+=total-messageChild[d];currentMessageCalls[type]++;}
    }
    public static void BeginFrame()
    {
        if(!Enabled)return;
        Array.Clear(Current,0,Current.Length);readTicks=0;owner=GetCurrentThreadId();ownerManaged=Environment.CurrentManagedThreadId;active=true;
        lock(gate){
            laneSequence=++sequence;
            var row=rows[sequence%RetainedFrames];
            if(row.Remaining!=0)throw new InvalidOperationException("Profiler frame was reused before completion: "+row.Sequence);
            row.Sequence=sequence;row.Remaining=1;row.Owner=owner;row.Overhead=0;
            row.Start=drawPrefixStart!=0?drawPrefixStart:Stopwatch.GetTimestamp();drawPrefixStart=0;
            Array.Clear(row.Phases,0,row.Phases.Length);
        }
        Array.Clear(currentMessageTicks,0,MessageTypes);Array.Clear(currentMessageCalls,0,MessageTypes);messageDepth=0;
        gen0=GC.CollectionCount(0);gen1=GC.CollectionCount(1);gen2=GC.CollectionCount(2);
        frame=Measure(Phase.Frame);
    }
    public static void EndFrame()
    {
        if(!Enabled||!active)return;
        frame.Dispose();active=false;
        lock(gate){
            var row=RowFor(laneSequence);
            row.Overhead=readTicks;
            Array.Copy(currentMessageTicks,row.MessageTicks,MessageTypes);Array.Copy(currentMessageCalls,row.MessageCalls,MessageTypes);
            row.Gen0=GC.CollectionCount(0)-gen0;row.Gen1=GC.CollectionCount(1)-gen1;row.Gen2=GC.CollectionCount(2)-gen2;
            FinishLane(row,Current);
        }
    }
    static void FinishLane(FrameRow row,Counter[] values)
    {
        for(int i=0;i<values.Length;i++)Add(ref row.Phases[i],values[i]);
        if(--row.Remaining!=0)return;
        completedSequence=Math.Max(completedSequence,row.Sequence);
        foreach(var sample in row.Waiting)sample.Window.FinishAccepted(row,sample.DrawMs,sample.Revision);
        row.Waiting.Clear();
        Monitor.PulseAll(gate);
    }
    public static Scope Measure(Phase phase,bool counters=true)
    {
        if(!Enabled)return default;
        if(workerActive)return new Scope(phase,counters,workerCounters);
        if(active&&Environment.CurrentManagedThreadId==ownerManaged)return new Scope(phase,counters,Current);
        return default;
    }
    // Time measured off the profiled threads (a job), charged to the calling lane once joined.
    public static void Add(Phase phase,long ticks,long calls=1)
    {
        if(!Enabled)return;
        var target=workerActive?workerCounters:active&&Environment.CurrentManagedThreadId==ownerManaged?Current:null;
        if(target==null)return;ref var c=ref target[(int)phase];c.Calls+=calls;c.Wall+=ticks;
    }
    static int ownerManaged;
    [ThreadStatic]static Counter[] workerCounters;
    [ThreadStatic]static bool workerActive;
    [ThreadStatic]static Scope buildFrame;
    // Reserve the next lane before publishing work: it may finish before the
    // producer returns or after a newer render frame has already completed.
    public static long ReserveWorker(){
        if(!Enabled)return 0;
        lock(gate)RowFor(laneSequence).Remaining++;
        return laneSequence;
    }
    public static void BeginWorker(long id,bool build){
        if(!Enabled)return;
        laneSequence=id;workerCounters??=new Counter[(int)Phase.Count];Array.Clear(workerCounters,0,workerCounters.Length);
        workerActive=true;buildFrame=build?Measure(Phase.BuildThread):default;
    }
    public static void EndWorker(){
        if(!Enabled||!workerActive)return;
        buildFrame.Dispose();workerActive=false;
        lock(gate)FinishLane(RowFor(laneSequence),workerCounters);
        laneSequence=0;
    }
    static void Add(ref Counter t,in Counter c){t.Calls+=c.Calls;t.CpuCalls+=c.CpuCalls;t.CycleCalls+=c.CycleCalls;t.Wall+=c.Wall;t.Cpu+=c.Cpu;t.Cycles+=c.Cycles;t.Allocated+=c.Allocated;}
    public static Snapshot Capture()
    {
        lock(gate){
            if(completedSequence==0)return Describe(Current,0,0,0,0);
            var row=RowFor(completedSequence);return Describe(row.Phases,1,row.Sequence,row.Owner,row.Overhead);
        }
    }
    // One retained frame by sequence (its lanes so far), or null once it left the 16-frame ring. The explosion lane reads
    // the build lane a slow frame waited on (sequence-1) and the launch lane behind it (sequence-2).
    public static Snapshot CaptureSequence(long sequence)
    {
        if(!Enabled||sequence<=0)return null;
        lock(gate){var row=rows[sequence%RetainedFrames];return row.Sequence!=sequence?null:Describe(row.Phases,1,row.Sequence,row.Owner,row.Overhead);}
    }
    static Snapshot Describe(Counter[] values,long frames,long lastSequence,uint thread,long overhead)
    {
        var rows=new Row[values.Length];
        for(int i=0;i<rows.Length;i++){
            var c=values[i];double scale=1.0/Math.Max(1,frames);rows[i]=new Row{Phase=((Phase)i).ToString(),Calls=c.Calls*scale,
                WallMs=c.Wall*1000.0/Stopwatch.Frequency*scale,CpuMs=i==(int)Phase.Frame&&c.CpuCalls==c.Calls&&c.Calls!=0?c.Cpu*.0001*scale:(double?)null,
                CpuCycles=c.Cycles*scale,AllocatedBytes=c.Allocated*scale,CpuAvailable=c.CpuCalls==c.Calls&&c.Calls!=0,
                CyclesAvailable=c.CycleCalls==c.Calls&&c.Calls!=0,
                AllocationAvailable=Allocated!=null&&c.CycleCalls==c.Calls&&c.Calls!=0};
        }
        return new Snapshot{Enabled=Enabled,Frames=frames,Sequence=lastSequence,RenderThreadId=thread,
            CounterReadWallMs=overhead*1000.0/Stopwatch.Frequency/Math.Max(1,frames),Rows=rows};
    }
    // The harness calls this only on accepted completed frames, under its gate.
    // No per-frame snapshot arrays or diagnostic object allocations are needed.
    public sealed class Window
    {
        readonly Counter[] totals=new Counter[(int)Phase.Count];
        // Bounded diagnostic storage, allocated only when the profiler is enabled.
        // No frame snapshot, dictionary or phase array is allocated while sampling.
        const int Capacity=32768;
        readonly double[] walls=Enabled?new double[Capacity*(int)Phase.Count]:null;
        readonly FrameTail[] samples=Enabled?new FrameTail[Capacity]:null;
        int sampleCount;long dropped;
        long frames,lastSequence,overhead;uint thread;
        readonly long[] accepted=Enabled?new long[RetainedFrames]:null;
        long revision;
        int pending;
        public void AddCompleted()=>AddCompleted(double.NaN);
        public void AddCompleted(double completedDrawMs){
            if(!Enabled)return;
            lock(gate)if(completedSequence!=0)Accept(completedSequence,completedDrawMs);
        }
        public void Accept(long id,double completedDrawMs){
            if(!Enabled)return;
            lock(gate){
                var row=RowFor(id);
                int index=(int)(id%RetainedFrames);
                if(accepted[index]==id)return;
                accepted[index]=id;pending++;
                if(row.Remaining==0)FinishAccepted(row,completedDrawMs,revision);
                else row.Waiting.Add((this,completedDrawMs,revision));
            }
        }
        // Only the benchmark reporting thread waits, after closing acceptance.
        public void WaitForAccepted(TimeSpan timeout){
            if(!Enabled)return;
            var timer=Stopwatch.StartNew();
            lock(gate)while(pending!=0){
                var remaining=timeout-timer.Elapsed;
                if(remaining<=TimeSpan.Zero)throw new TimeoutException("Missing CPU lanes for "+pending+" accepted frames");
                Monitor.Wait(gate,remaining);
            }
        }
        internal void FinishAccepted(FrameRow row,double completedDrawMs,long acceptedRevision){
            if(acceptedRevision!=revision)return;
            pending--;
            if(frames==0)thread=row.Owner;else if(thread!=row.Owner)thread=0;
            var values=row.Phases;
            for(int i=0;i<totals.Length;i++)Add(ref totals[i],values[i]);
            if(sampleCount<Capacity){
                var c=values[(int)Phase.Frame];samples[sampleCount]=new FrameTail{Sequence=row.Sequence,CompletedDrawMs=completedDrawMs,
                    FrameWallMs=c.Wall*1000.0/Stopwatch.Frequency,FrameCpuMs=c.CpuCalls==c.Calls?c.Cpu*.0001:double.NaN,
                    AllocatedBytes=c.Allocated,Gen0Collections=row.Gen0,Gen1Collections=row.Gen1,Gen2Collections=row.Gen2};
                for(int i=0;i<totals.Length;i++)walls[sampleCount*totals.Length+i]=values[i].Wall*1000.0/Stopwatch.Frequency;
                sampleCount++;
            }else dropped++;
            frames++;lastSequence=Math.Max(lastSequence,row.Sequence);overhead+=row.Overhead;
            bool spike=values[(int)Phase.Messages].Wall*1000.0/Stopwatch.Frequency>=MessageSpikeMs;if(spike)messageSpikeFrames++;
            for(int i=0;i<MessageTypes;i++){if(row.MessageCalls[i]==0)continue;messageTicks[i]+=row.MessageTicks[i];messageCalls[i]+=row.MessageCalls[i];if(spike)messageSpikeTicks[i]+=row.MessageTicks[i];}
        }
        // A frame whose Messages phase reaches this wall time is a spike frame.
        public const double MessageSpikeMs=2.0;
        readonly long[] messageTicks=Enabled?new long[MessageTypes]:null,messageCalls=Enabled?new long[MessageTypes]:null,messageSpikeTicks=Enabled?new long[MessageTypes]:null;
        long messageSpikeFrames;
        public MessageSnapshot CaptureMessages(){lock(gate)return CaptureMessagesLocked();}
        MessageSnapshot CaptureMessagesLocked()
        {
            if(!Enabled||frames==0)return new MessageSnapshot{Enabled=Enabled,Rows=Array.Empty<MessageRow>()};
            double ms=1000.0/Stopwatch.Frequency;var rows=new System.Collections.Generic.List<MessageRow>();
            for(int i=0;i<MessageTypes;i++)if(messageCalls[i]!=0)rows.Add(new MessageRow{Type=((VRageRender.Messages.MyRenderMessageEnum)i).ToString(),CallsPerFrame=(double)messageCalls[i]/frames,MsPerFrame=messageTicks[i]*ms/frames,
                MsPerCall=messageTicks[i]*ms/messageCalls[i],MsPerSpikeFrame=messageSpikeFrames==0?0:messageSpikeTicks[i]*ms/messageSpikeFrames});
            rows.Sort((a,b)=>b.MsPerFrame.CompareTo(a.MsPerFrame));
            return new MessageSnapshot{Enabled=true,Frames=frames,SpikeFrames=messageSpikeFrames,SpikeThresholdMs=MessageSpikeMs,Rows=rows.ToArray()};
        }
        public Snapshot Capture(){lock(gate)return Describe(totals,frames,lastSequence,thread,overhead);}
        // Sorting every phase's samples takes tens of ms, and the render thread takes this gate for every frame it
        // accepts: held for the sort, it stalled the frame after each benchmark window closed (25-39 ms on the explosion
        // lane). Samples below sampleCount are written once until Reset bumps revision, so sort them unlocked and
        // repeat under the gate only if a Reset came in between.
        public TailSnapshot CaptureTails(){
            int count;long dropCount,rev;lock(gate){count=sampleCount;dropCount=dropped;rev=revision;}
            var snapshot=CaptureTailsFrom(count,dropCount);
            lock(gate)return revision==rev?snapshot:CaptureTailsFrom(sampleCount,dropped);
        }
        TailSnapshot CaptureTailsFrom(int sampleCount,long dropped)
        {
            if(!Enabled||sampleCount==0)return new TailSnapshot{Enabled=Enabled,Frames=0,DroppedSamples=dropped,Rows=Array.Empty<TailRow>(),Slowest=Array.Empty<SlowFrame>()};
            var order=new int[sampleCount];for(int i=0;i<order.Length;i++)order[i]=i;
            Array.Sort(order,(a,b)=>samples[a].FrameWallMs.CompareTo(samples[b].FrameWallMs));
            int tailStart=sampleCount-Math.Max(1,(int)Math.Ceiling(sampleCount*.05)),p95=Math.Max(0,(int)Math.Ceiling(sampleCount*.95)-1),gcTagged=0;
            for(int i=0;i<sampleCount;i++)if(samples[i].Gen0Collections+samples[i].Gen1Collections+samples[i].Gen2Collections>0)gcTagged++;
            var rows=new TailRow[totals.Length];var sorted=new double[sampleCount];
            for(int phase=0;phase<rows.Length;phase++){
                double all=0,tail=0;for(int i=0;i<sampleCount;i++){double value=walls[i*totals.Length+phase];all+=value;sorted[i]=value;}
                for(int i=tailStart;i<sampleCount;i++)tail+=walls[order[i]*totals.Length+phase];Array.Sort(sorted);
                rows[phase]=new TailRow{Phase=((Phase)phase).ToString(),MeanMs=all/sampleCount,P95Ms=sorted[p95],P99Ms=sorted[Math.Max(0,(int)Math.Ceiling(sampleCount*.99)-1)],MeanOnSlowest5PercentMs=tail/(sampleCount-tailStart)};
            }
            var slowest=new SlowFrame[Math.Min(16,sampleCount)];for(int i=0;i<slowest.Length;i++){
                int at=order[sampleCount-1-i];var phaseMs=new double[totals.Length];Array.Copy(walls,at*totals.Length,phaseMs,0,phaseMs.Length);
                slowest[i]=new SlowFrame{Frame=samples[at],PhaseWallMs=phaseMs};
            }
            // Each phase's single worst frame: a stall on the build or launch lane charges the frame it ran for, which
            // is not the frame that waited for it, so the slowest frames by total wall time miss it.
            var phaseMax=new PhaseMaxRow[totals.Length];for(int phase=0;phase<phaseMax.Length;phase++){int best=0;
                for(int i=1;i<sampleCount;i++)if(walls[i*totals.Length+phase]>walls[best*totals.Length+phase])best=i;
                phaseMax[phase]=new PhaseMaxRow{Phase=((Phase)phase).ToString(),MaxMs=walls[best*totals.Length+phase],Sequence=samples[best].Sequence};}
            return new TailSnapshot{Enabled=true,Frames=sampleCount,DroppedSamples=dropped,GcTaggedFrames=gcTagged,Rows=rows,Slowest=slowest,PhaseMax=phaseMax};
        }
        public void Reset(){lock(gate){revision++;pending=0;if(Enabled)Array.Clear(accepted,0,accepted.Length);Array.Clear(totals,0,totals.Length);frames=lastSequence=overhead=dropped=0;sampleCount=0;thread=0;
            if(Enabled){Array.Clear(messageTicks,0,MessageTypes);Array.Clear(messageCalls,0,MessageTypes);Array.Clear(messageSpikeTicks,0,MessageTypes);}messageSpikeFrames=0;Monitor.PulseAll(gate);}}
    }
    internal struct Counter {public long Calls,CpuCalls,CycleCalls,Wall,Cpu,Allocated;public ulong Cycles;}
    public struct Scope:IDisposable
    {
        readonly Phase phase;
        readonly bool live,counters,cpuOk,cyclesOk;
        readonly long wall,cpu,allocated;
        readonly ulong cycles;
        readonly Counter[] target;
        internal Scope(Phase phase,bool counters,Counter[] target)
        {
            this.phase=phase;this.counters=counters;this.target=target;live=true;
            long start=Stopwatch.GetTimestamp();cpu=0;cycles=0;allocated=0;cpuOk=cyclesOk=false;
            if(counters){if(phase==Phase.Frame)cpuOk=ReadCpu(out cpu);cyclesOk=QueryThreadCycleTime(new IntPtr(-2),out cycles);allocated=Allocated?.Invoke()??0;}
            wall=Stopwatch.GetTimestamp();if(target==Current)readTicks+=wall-start;
        }
        public void Dispose()
        {
            if(!live)return;
            long now=Stopwatch.GetTimestamp();ref var c=ref target[(int)phase];c.Calls++;c.Wall+=now-wall;
            if(counters){
                long allocationEnd=Allocated?.Invoke()??0;
                if(cpuOk&&ReadCpu(out long cpuEnd)){c.Cpu+=Math.Max(0,cpuEnd-cpu);c.CpuCalls++;}
                if(cyclesOk&&QueryThreadCycleTime(new IntPtr(-2),out ulong cycleEnd)&&cycleEnd>=cycles){c.Cycles+=cycleEnd-cycles;c.CycleCalls++;}
                c.Allocated+=Math.Max(0,allocationEnd-allocated);
            }
            if(target==Current)readTicks+=Stopwatch.GetTimestamp()-now;
        }
    }
    static bool ReadCpu(out long value)
    {
        bool ok=GetThreadTimes(new IntPtr(-2),out _,out _,out long kernel,out long user);value=kernel+user;return ok;
    }
    [DllImport("kernel32.dll")]static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]static extern bool GetThreadTimes(IntPtr thread,out long creation,out long exit,out long kernel,out long user);
    [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]static extern bool QueryThreadCycleTime(IntPtr thread,out ulong cycles);
    public sealed class Snapshot {public bool Enabled;public long Frames,Sequence;public uint RenderThreadId;public double CounterReadWallMs;public Row[] Rows;}
    public sealed class Row {public string Phase;public double Calls,WallMs,CpuCycles,AllocatedBytes;public double? CpuMs;public bool CpuAvailable,CyclesAvailable,AllocationAvailable;}
    public struct FrameTail {public long Sequence,AllocatedBytes;public double CompletedDrawMs,FrameWallMs,FrameCpuMs;public int Gen0Collections,Gen1Collections,Gen2Collections;}
    public sealed class SlowFrame {public FrameTail Frame;public double[] PhaseWallMs;}
    public sealed class TailRow {public string Phase;public double MeanMs,P95Ms,P99Ms,MeanOnSlowest5PercentMs;}
    public sealed class MessageRow {public string Type;public double CallsPerFrame,MsPerFrame,MsPerCall,MsPerSpikeFrame;}
    public sealed class MessageSnapshot {public bool Enabled;public long Frames,SpikeFrames;public double SpikeThresholdMs;public MessageRow[] Rows;}
    public sealed class TailSnapshot {public bool Enabled;public int Frames,GcTaggedFrames;public long DroppedSamples;public TailRow[] Rows;public SlowFrame[] Slowest;public PhaseMaxRow[] PhaseMax;}
    public sealed class PhaseMaxRow {public string Phase;public double MaxMs;public long Sequence;}
}
