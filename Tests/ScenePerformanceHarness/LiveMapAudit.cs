using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Sandbox;
using VRageMath;
using VRageRender;
namespace ScenePerformanceHarness;

/// <summary>Opens Final Frontier's map in Anomaly's live view and moves a synthetic cursor. Anomaly is only reached
/// by reflection, so this harness still loads without it.</summary>
public sealed partial class Plugin
{
    static readonly bool HudMapAuditEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_HUD_MAP_AUDIT")=="1";
    const BindingFlags Any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    static int liveGesture;
    static long livePlaced;
    static object liveView;
    static readonly Stopwatch LiveClock=Stopwatch.StartNew();
    readonly List<object> livePhases=new();
    double liveOpened=-1,phaseAt,steadyAt=-1;
    int steadyTicks;
    int livePhase=-1,phaseTicks,liveShots;
    long phaseFrames,phaseBuilds;
    double liveSteadyRate;
    static void LivePlaced(object __instance){liveView=__instance;Interlocked.Increment(ref livePlaced);}
    static void LiveGesture(ref int kind)=>kind=liveGesture;
    static Vector2 LiveCursor(){float t=(float)LiveClock.Elapsed.TotalSeconds;return new Vector2(1000+t*150,600+MathF.Sin(t)*60);}
    static long LiveVersion()=>liveView==null?0:(int)liveView.GetType().GetField("version",Any).GetValue(liveView);
    void AuditLiveMap(double seconds)
    {
        if(liveOpened<0)
        {
            // A cold shader cache stalls the game for a while; phases measured then say nothing about the live view.
            if(steadyAt<0){steadyAt=seconds;steadyTicks=0;}
            ++steadyTicks;
            if(seconds-steadyAt<5)return;
            double rate=steadyTicks/(seconds-steadyAt);
            if(rate<57&&seconds<150){steadyAt=-1;return;}
            liveSteadyRate=rate;
            var types=AppDomain.CurrentDomain.GetAssemblies();
            Type Find(string name)=>types.Select(a=>a.GetType(name)).FirstOrDefault(t=>t!=null)??throw new Exception(name+" not loaded");
            if(!(bool)Find("ClientPlugin.RichHud.RichHudSupport").GetProperty("Available").GetValue(null))
            {if(seconds>90)throw new Exception("Rich HUD Master did not register");return;}
            var view=Find("ClientPlugin.RichHud.LiveView");var harmony=new Harmony("ScenePerformanceHarness.LiveMap");
            harmony.Patch(AccessTools.Method(view,"Place"),prefix:new HarmonyMethod(typeof(Plugin),nameof(LivePlaced)));
            harmony.Patch(AccessTools.Method(view,"Gesture"),prefix:new HarmonyMethod(typeof(Plugin),nameof(LiveGesture)));
            Find("ClientPlugin.RichHud.LiveOverlay").GetField("Cursor",Any).SetValue(null,(Func<Vector2>)LiveCursor);
            Find("ClientPlugin.Map.MapRuntime").GetMethod("RequestOpen",Any).Invoke(null,null);
            liveOpened=seconds;return;
        }
        double at=seconds-liveOpened;++phaseTicks;
        int phase=at<5?-1:at<8?0:at<12?1:at<14?2:3;
        if(phase!=livePhase)
        {
            if(livePhase>=0)
            {
                double length=at-phaseAt;
                livePhases.Add(new{Phase=livePhase==0?"rest":livePhase==1?"orbit":"pan",Seconds=length,FramesPerSecond=(Interlocked.Read(ref livePlaced)-phaseFrames)/length,
                    BuildsPerSecond=(LiveVersion()-phaseBuilds)/length,TicksPerSecond=phaseTicks/length,
                    BuildMs=liveView==null?0:(double)liveView.GetType().GetProperty("BuildMs",Any).GetValue(liveView),
                    Triangles=liveView==null?0:(int)liveView.GetType().GetProperty("TriangleCount",Any).GetValue(liveView)});
            }
            livePhase=phase;phaseAt=at;phaseTicks=0;phaseFrames=Interlocked.Read(ref livePlaced);phaseBuilds=LiveVersion();
            liveGesture=phase==1?1:phase==2?2:0;
        }
        double[] shots={7,9.5,11,13};
        if(liveShots<shots.Length&&at>=shots[liveShots])MyRenderProxy.TakeScreenshot(Vector2.One,Path.Combine(reports,"live-map-"+liveShots+++".png"),false,false,false);
        if(at<16)return;
        File.WriteAllText(Path.Combine(reports,"live-map.json"),JsonSerializer.Serialize(new{Backend=expected,TicksPerSecondBefore=liveSteadyRate,Opened=liveView!=null,Active=liveView!=null&&(bool)liveView.GetType().GetProperty("Active",Any).GetValue(liveView),
            Map=AppDomain.CurrentDomain.GetAssemblies().Select(a=>a.GetType("ClientPlugin.Map.MapRuntime")).First(t=>t!=null).GetProperty("Status",Any).GetValue(null),Phases=livePhases},new JsonSerializerOptions{WriteIndented=true}));
        finished=true;MySandboxGame.ExitThreadSafe();
    }
}
