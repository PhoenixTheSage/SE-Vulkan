using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using HarmonyLib;

namespace ScenePerformanceHarness;

// Slow-Draw dissection (Docs/Performance-2026-12-22-ExplosionStall.md). The first explosion volley of a session cost
// one Draw of about 100 ms while the renderer's own profiled frame for it stayed small. For every renderer Draw (both
// backends) slower than 40 ms this records:
// - the thread's CPU cycles during it, so a blocked or descheduled render thread shows as wall time without cycles;
// - JIT methods compiled on the render thread and their compile time, for first-use cost;
// - GC count and pause deltas, monitor lock contention;
// Written to slow-draws.json with the flight leg and the booms since the last present.
public sealed partial class Plugin
{
    [DllImport("kernel32.dll")] static extern bool QueryThreadCycleTime(IntPtr thread,out ulong cycles);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    struct DrawState {public long Start;public ulong Cycles;public long JitTicks;public int JitMethods,Gc0,Gc1,Gc2;public TimeSpan Pause;public long Contention;}
    sealed class SlowDraw {public string Leg="";public double T,WallMs,CpuMcycles,JitMs,GcPauseMs;public int JitMethods,Gc0,Gc1,Gc2,BoomsPending;public long LockContention;}
    static readonly List<SlowDraw> slowDraws=new();
    // Slow native recordings (SE_VULKAN_CRITICAL_PROFILE=1, SE_VULKAN_CRITICAL_STRIDE=1): taken at each leg close, timed
    // on the flight clock (the native steady clock and Stopwatch share QueryPerformanceCounter on Windows).
    sealed class SlowRecording {public string Leg="";public double T;public Dictionary<string,double[]> Rows=new();}
    static readonly List<SlowRecording> slowRecordings=new();
    static readonly string[] criticalNames={"QueueOwner","QueueTasks","PassPrepare","PassPublish","WorldPrepare","MainGeometry","CascadeGeometry","CascadeWorkers","CascadeJoin","SpotRecord","ProbeRecord","LightingPostRecord","RecordOwner","CommandAPI","DescriptorAPI","BarrierAPI","SubmitAPI","WaitAPI","AcquireAPI","PresentJoin","PoolAPI","FlushAPI"};
    void TakeSlowRecordings(string leg){try{TakeSlowRecordingsOf(leg);}catch(Exception e)when(e is MissingMemberException||e is TypeLoadException||e is EntryPointNotFoundException){}}
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    unsafe void TakeSlowRecordingsOf(string leg)
    {
        if(Environment.GetEnvironmentVariable("SE_VULKAN_CRITICAL_PROFILE")!="1")return;
        var backend=(flightRenderer==null?null:BackendField?.GetValue(flightRenderer)) as ClientPlugin.Rendering.Interop.NativeBackend;if(backend==null)return;
        double startNs=flightStartTicks*1e9/Stopwatch.Frequency;
        foreach(var r in backend.TakeSlowRecordings()){
            var entry=new SlowRecording{Leg=leg??"",T=Math.Round((r.EndNs-startNs)/1e9,4)};
            for(int i=0;i<criticalNames.Length;i++){double wall=r.WallNs[i]/1e6;if(wall>=.2)entry.Rows[criticalNames[i]]=new[]{Math.Round(wall,2),Math.Round(r.Cycles[i]/1e6,2)};}
            lock(slowRecordings)if(slowRecordings.Count<20000)slowRecordings.Add(entry);
        }
    }

    // Called from the flight's RenderDraw slot hook (SpectatorFlight AccBegin/AccEnd): a second Harmony patch on the
    // renderer's Draw made Harmony emit an invalid wrapper (InvalidProgramException).
    [ThreadStatic] static DrawState dissectState;
    static void DissectBegin(){
        QueryThreadCycleTime(GetCurrentThread(),out ulong cycles);
        dissectState=new DrawState{Cycles=cycles,JitTicks=System.Runtime.JitInfo.GetCompilationTime(true).Ticks,JitMethods=(int)System.Runtime.JitInfo.GetCompiledMethodCount(true),
            Gc0=GC.CollectionCount(0),Gc1=GC.CollectionCount(1),Gc2=GC.CollectionCount(2),Pause=GC.GetTotalPauseDuration(),Contention=Monitor.LockContentionCount,Start=Stopwatch.GetTimestamp()};
    }
    static void DissectEnd(){
        var __state=dissectState;
        long now=Stopwatch.GetTimestamp();double ms(long ticks)=>ticks*1000.0/Stopwatch.Frequency;double wall=ms(now-__state.Start);if(wall<40)return;
        QueryThreadCycleTime(GetCurrentThread(),out ulong cycles);
        var entry=new SlowDraw{Leg=flightPhase??"",T=ms(now-flightStartTicks)/1000.0,WallMs=Math.Round(wall,2),CpuMcycles=Math.Round((cycles-__state.Cycles)/1e6,1),
            JitMs=Math.Round(new TimeSpan(System.Runtime.JitInfo.GetCompilationTime(true).Ticks-__state.JitTicks).TotalMilliseconds,2),JitMethods=(int)System.Runtime.JitInfo.GetCompiledMethodCount(true)-__state.JitMethods,
            Gc0=GC.CollectionCount(0)-__state.Gc0,Gc1=GC.CollectionCount(1)-__state.Gc1,Gc2=GC.CollectionCount(2)-__state.Gc2,GcPauseMs=Math.Round((GC.GetTotalPauseDuration()-__state.Pause).TotalMilliseconds,2),
            LockContention=Monitor.LockContentionCount-__state.Contention,BoomsPending=Volatile.Read(ref boomsSincePresent)};
        lock(slowDraws)if(slowDraws.Count<500)slowDraws.Add(entry);
    }
    void WriteDrawDissection(){
        lock(slowDraws)File.WriteAllText(Path.Combine(reports,"slow-draws.json"),JsonSerializer.Serialize(new{Note="Draws over 40 ms; CpuMcycles: render-thread cycles (millions) during the Draw.",Draws=slowDraws,WindowCloses=windowCloses,Recordings=slowRecordings},new JsonSerializerOptions{WriteIndented=true,IncludeFields=true}));
    }
}
