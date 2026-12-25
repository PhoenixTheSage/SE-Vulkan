using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Sandbox;
using Sandbox.Engine.Utils;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRageMath;
using VRageRender;

namespace ScenePerformanceHarness;

/// <summary>
/// Run-Isolated -CompareFrameGen: SE-FG off and on in alternating legs of one process, so the cost is not a difference
/// between two launches. The camera swings the same path in every leg; a still camera would hide ordering faults.
/// </summary>
public sealed partial class Plugin
{
    static bool FrameGenAbEnabled => Environment.GetEnvironmentVariable("SE_VULKAN_FRAMEGEN_AB")=="1";
    const double FrameGenSettle=3, FrameGenSample=7;
    static readonly bool[] FrameGenLegs={false,true,false,true,false,true};
    double frameGenReal,frameGenShown,frameGenPolled;
    int frameGenPolls;
    readonly List<object> frameGenRows=new();
    int frameGenLeg=-1;
    double frameGenLegAt,frameGenCounted;
    long frameGenCounter;
    static long Dx11Frames()=>Convert.ToInt64(AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name=="VRage.Render11")?.GetType("VRageRender.MyCommon",false)?.GetProperty("FrameCounter",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)?.GetValue(null)??0L,CultureInfo.InvariantCulture);
    bool frameGenSampling;
    MatrixD frameGenBasis;
    Vector3D frameGenPosition;
    static readonly System.Text.RegularExpressions.Regex FrameGenRates=new(@"FPS\s+(\d+) game · (\d+) displayed");
    string FrameGenStatus()=>expected=="Vulkan"?FrameGenCall("ClientPlugin.FrameGen.FrameGenVulkan","StatusText"):FrameGenCall("ClientPlugin.FrameGen.Dx11Bridge","get_StatusText");
    static Type FrameGenType(string name)=>AppDomain.CurrentDomain.GetAssemblies().Where(a=>a.GetName().Name.StartsWith("SpaceEngineersFrameGen",StringComparison.Ordinal)||a.GetType("ClientPlugin.FrameGen.FrameGenVulkan",false)!=null).Select(a=>a.GetType(name,false)).FirstOrDefault(t=>t!=null);
    static string FrameGenCall(string type,string method){try{return FrameGenType(type)?.GetMethod(method,BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic,null,Type.EmptyTypes,null)?.Invoke(null,null) as string;}catch(Exception error){return error.GetBaseException().Message;}}
    static string FrameGenProperty(string type,string property){try{return FrameGenType(type)?.GetProperty(property,BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)?.GetValue(null)?.ToString();}catch(Exception error){return error.GetBaseException().Message;}}
    static void SetFrameGen(bool enabled)
    {
        var type=FrameGenType("ClientPlugin.Config")??throw new Exception("SE-FG is not loaded in this profile.");
        object current=type.GetField("Current",BindingFlags.Static|BindingFlags.Public)?.GetValue(null)??throw new Exception("SE-FG configuration is not available.");
        type.GetProperty("ShowOverlay").SetValue(current,true);
        type.GetProperty("Enabled").SetValue(current,enabled);
    }
    void CompareFrameGeneration(double seconds)
    {
        if(seconds<15)return;
        double now=lifetime.Elapsed.TotalSeconds;
        if(frameGenLeg<0)
        {
            frameGenBasis=MySector.MainCamera.WorldMatrix;frameGenPosition=frameGenBasis.Translation;
            MySession.Static.SetCameraController(MyCameraControllerEnum.Spectator,null,frameGenPosition);
            MySpectator.Static.SpectatorCameraMovement=MySpectatorCameraMovementEnum.None;
            // The warning box covers the corner in which the overlay line is drawn.
            MySandboxGame.Config.EnablePerformanceWarnings=false;
            frameGenLeg=0;frameGenLegAt=now;SetFrameGen(FrameGenLegs[0]);
        }
        double elapsed=now-frameGenLegAt;
        var direction=Vector3D.TransformNormal(frameGenBasis.Forward,MatrixD.CreateFromAxisAngle(frameGenBasis.Up,MathHelper.ToRadians(20)*Math.Sin(elapsed*Math.PI/2.5)));
        MySpectator.Static.Position=frameGenPosition;MySpectator.Static.SetTarget(frameGenPosition+direction,frameGenBasis.Up);
        if(!frameGenSampling&&elapsed>=FrameGenSettle){frameGenSampling=true;frameGenLegAt=now-FrameGenSettle;frameGenReal=frameGenShown=0;frameGenPolls=0;frameGenPolled=now;frameGenCounter=Dx11Frames();frameGenCounted=now;return;}
        // The plugin rolls its rates every half second.
        if(frameGenSampling&&now-frameGenPolled>=.5){frameGenPolled=now;var rates=FrameGenRates.Match(FrameGenStatus()??"");if(rates.Success){frameGenReal+=double.Parse(rates.Groups[1].Value,CultureInfo.InvariantCulture);frameGenShown+=double.Parse(rates.Groups[2].Value,CultureInfo.InvariantCulture);frameGenPolls++;}}
        if(elapsed<FrameGenSettle+FrameGenSample)return;
        bool on=FrameGenLegs[frameGenLeg];
        int polls=Math.Max(1,frameGenPolls);
        // On DX11 SE-FG's own counters stand still while it is off.
        if(!on&&expected!="Vulkan"){frameGenReal=frameGenShown=(Dx11Frames()-frameGenCounter)/(now-frameGenCounted);polls=1;}
        frameGenRows.Add(new{FrameGen=on,RealFps=Math.Round(frameGenReal/polls,1),ShownFps=Math.Round(frameGenShown/polls,1),
            Overlay=expected=="Vulkan"?FrameGenCall("ClientPlugin.FrameGen.FrameGenVulkan","OverlayText"):FrameGenCall("ClientPlugin.FrameGen.FrameGenRuntime","GetOverlayText"),
            Status=FrameGenStatus(),
            Path=FrameGenProperty("ClientPlugin.FrameGen.FrameGenRuntime","LastPath"),Pacing=FrameGenProperty("ClientPlugin.FrameGen.FrameGenRuntime","PacingEvidence")});
        MyRenderProxy.TakeScreenshot(Vector2.One,Path.Combine(reports,"framegen-"+frameGenLeg.ToString(CultureInfo.InvariantCulture)+(on?"-on":"-off")+".png"),debug:false,ignoreSprites:false,showNotification:false);
        File.WriteAllText(Path.Combine(reports,"framegen-ab.json"),JsonSerializer.Serialize(frameGenRows,new JsonSerializerOptions{WriteIndented=true}));
        frameGenSampling=false;frameGenLegAt=now;
        if(++frameGenLeg<FrameGenLegs.Length){SetFrameGen(FrameGenLegs[frameGenLeg]);return;}
        File.WriteAllText(Path.Combine(reports,"vulkan-status.txt"),ClientPlugin.Diagnostics.VulkanDiagnostics.Report());
        finished=true;MySandboxGame.ExitThreadSafe();
    }
}
