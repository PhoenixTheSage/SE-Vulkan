using System.Diagnostics.Tracing;
using System.Text.Json;

// SE_VULKAN_FLIGHT_ALLOC=1: samples the runtime's allocation ticks (one about every 100 KB a thread allocates, with
// the type that crossed it) and GC starts per recorded flight leg, in this process, for both backends. Writes
// flight-allocations.json next to the other flight reports. Type names say what survives into gen 1; the CPU
// detail phases say where.
sealed class AllocationSampler : EventListener
{
    public static readonly bool Enabled=Environment.GetEnvironmentVariable("SE_VULKAN_FLIGHT_ALLOC")=="1";
    static AllocationSampler instance;
    public static volatile string Leg;
    readonly object gate=new();
    readonly Dictionary<string,Dictionary<string,(long Count,long Bytes)>> types=new();
    readonly Dictionary<string,long[]> collections=new();
    // Size of the object that crossed each tick, per type: tells a per-draw float[16] from a mesh-sized array.
    readonly Dictionary<string,Dictionary<string,Dictionary<long,long>>> sizes=new();
    public static void Start(){if(Enabled&&instance==null)instance=new AllocationSampler();}
    protected override void OnEventSourceCreated(EventSource source)
    {
        // GC keyword at verbose level carries GCAllocationTick.
        if(source.Name=="Microsoft-Windows-DotNETRuntime")EnableEvents(source,EventLevel.Verbose,(EventKeywords)0x1);
    }
    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        string leg=Leg;if(leg==null||e.Payload==null)return;
        if(e.EventName!=null&&e.EventName.StartsWith("GCAllocationTick",StringComparison.Ordinal))
        {
            string type=Field(e,"TypeName") as string??"?";long bytes=Convert.ToInt64(Field(e,"AllocationAmount64")??Field(e,"AllocationAmount")??0L);
            long size=Convert.ToInt64(Field(e,"ObjectSize")??0L);
            lock(gate){if(!types.TryGetValue(leg,out var byType))types[leg]=byType=new();byType.TryGetValue(type,out var entry);byType[type]=(entry.Count+1,entry.Bytes+bytes);
                if(!sizes.TryGetValue(leg,out var bySize))sizes[leg]=bySize=new();if(!bySize.TryGetValue(type,out var hist))bySize[type]=hist=new();hist.TryGetValue(size,out var n);hist[size]=n+1;}
        }
        else if(e.EventName!=null&&e.EventName.StartsWith("GCStart",StringComparison.Ordinal))
        {
            int depth=Convert.ToInt32(Field(e,"Depth")??0);
            lock(gate){if(!collections.TryGetValue(leg,out var counts))collections[leg]=counts=new long[3];if(depth>=0&&depth<3)counts[depth]++;}
        }
    }
    static object Field(EventWrittenEventArgs e,string name){int at=e.PayloadNames?.IndexOf(name)??-1;return at>=0?e.Payload[at]:null;}
    public static void Write(string reports)
    {
        var sampler=instance;if(sampler==null)return;
        object report;
        lock(sampler.gate)report=sampler.types.Keys.Union(sampler.collections.Keys).Select(leg=>new{
            Leg=leg,Collections=sampler.collections.TryGetValue(leg,out var c)?new{Gen0=c[0],Gen1=c[1],Gen2=c[2]}:null,
            Types=sampler.types.TryGetValue(leg,out var t)?t.OrderByDescending(x=>x.Value.Bytes).Take(60).Select(x=>new{Type=x.Key,Samples=x.Value.Count,MB=Math.Round(x.Value.Bytes/1048576.0,2),
                Sizes=sampler.sizes.TryGetValue(leg,out var bs)&&bs.TryGetValue(x.Key,out var h)?string.Join(" ",h.OrderByDescending(y=>y.Value).Take(6).Select(y=>y.Key+"x"+y.Value)):null}).ToArray():null}).ToArray();
        File.WriteAllText(Path.Combine(reports,"flight-allocations.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
    }
}
