using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using HarmonyLib;
using Sandbox;
using VRage.Input;
using VRageMath;
using VRageRender;
namespace ScenePerformanceHarness;

/// <summary>Drags parts of Rich HUD Master's terminal with a synthetic mouse that goes through Master's own binds, and
/// counts how many rendered frames showed a new picture. Anomaly is only reached by reflection.</summary>
public sealed partial class Plugin
{
    static readonly bool HudDragAuditEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_HUD_DRAG_AUDIT")=="1";
    static volatile bool dragPressed;
    static Vector2 dragFrom,dragSpan;
    static long dragStart,dragFrames,dragChanged,dragLastTick;
    static System.Reflection.FieldInfo dragPlane;
    static int dragDirection,dragTurns;
    static readonly List<float[]> dragTrace=new(4096);
    static readonly bool dragTraced=Environment.GetEnvironmentVariable("SE_VULKAN_HUD_DRAG_TRACE")=="1";
    static Type dragSource;
    static double dragPicture,dragTickMax,dragTickSum;
    static int dragTicks;
    readonly List<object> dragPhases=new();
    Type dragLive,dragHud,dragTerminal;
    object dragWindow;
    IList dragPages;
    int dragPage=-1,dragStep,dragPasses;
    double dragAt,dragSteady=-1;
    int dragSteadyTicks;
    static readonly string[] DragNames={"window","resize","thumb","scroll"};
    static void DragKey(MyKeys __0,ref bool __result){if(__0==MyKeys.LeftButton)__result=dragPressed;}
    static Vector2 DragCursor()
    {
        if(dragStart==0)return dragFrom;
        double t=Stopwatch.GetElapsedTime(dragStart).TotalSeconds;
        return dragFrom+dragSpan*(float)((1-Math.Cos(t*3))/2);
    }
    static void DragPlaced(object slot,int __result,List<MyTriangleBillboard> quads)
    {
        if(__result<=0||dragStart==0)return;
        // In the terminal's plane, so that camera motion is not counted.
        var plane=(MatrixD)(dragPlane??=slot.GetType().GetField("Plane",Any)).GetValue(slot);
        Vector3D right=plane.Right/plane.Right.LengthSquared(),up=plane.Up/plane.Up.LengthSquared();
        float[] trace=null;
        if(dragTraced&&dragTrace.Count<4096)
        {
            var cursor=DragCursor();trace=new float[4+__result*2];
            trace[0]=(float)Stopwatch.GetElapsedTime(dragStart).TotalMilliseconds;trace[1]=cursor.X;trace[2]=cursor.Y;trace[3]=(int)DragMember(dragSource,"Passes");dragTrace.Add(trace);
        }
        double sum=0;for(int i=0;i<__result;i++){var at=quads[i].Position0-plane.Translation;if(trace!=null){trace[4+i*2]=(float)at.Dot(right);trace[5+i*2]=(float)at.Dot(up);}sum+=Math.Round(at.Dot(right)-at.Dot(up),1);}
        sum/=__result;++dragFrames;double step=sum-dragPicture;
        if(Math.Abs(step)>1e-6){++dragChanged;if(step*dragDirection<0)++dragTurns;dragDirection=Math.Sign(step);}
        dragPicture=sum;
    }
    static object DragMember(object on,string name)
    {
        var type=on as Type??on.GetType();var self=on is Type?null:on;
        for(var t=type;t!=null;t=t.BaseType)
        {
            var field=t.GetField(name,Any|System.Reflection.BindingFlags.DeclaredOnly);if(field!=null)return field.GetValue(self);
            var property=t.GetProperty(name,Any|System.Reflection.BindingFlags.DeclaredOnly);if(property!=null)return property.GetValue(self);
        }
        throw new MissingMemberException(type.FullName,name);
    }
    Vector2 ToPixels(Vector2 hud)
    {
        float scale=(float)DragMember(dragHud,"ResScale"),w=(float)DragMember(dragHud,"ScreenWidth"),h=(float)DragMember(dragHud,"ScreenHeight");
        var area=MyInput.Static.GetMouseAreaSize();
        return new Vector2((hud.X*scale+w/2)*area.X/w,(h/2-hud.Y*scale)*area.Y/h);
    }
    /// <summary>The visible slider thumb nearest to the window's middle.</summary>
    object FindSlider(bool scrollBar)
    {
        object best=null;float distance=float.MaxValue;var middle=(Vector2)DragMember(dragWindow,"Position");var half=(Vector2)DragMember(dragWindow,"Size")/2;
        void Walk(object node)
        {
            if(!(bool)DragMember(node,"Visible"))return;
            if(node.GetType().Name=="SliderBar"&&DragMember(node,"Parent").GetType().Name=="ScrollBar"==scrollBar&&(bool)DragMember(node,"SliderVisible"))
            {
                var at=(Vector2)DragMember(DragMember(node,"slider"),"Position");var off=at-middle;off=new Vector2(Math.Abs(off.X),Math.Abs(off.Y));
                if(off.X<half.X&&off.Y<half.Y-100&&off.Length()<distance){distance=off.Length();best=node;}
            }
            foreach(var child in (IEnumerable)DragMember(node,"children"))Walk(child);
        }
        Walk(dragWindow);return best;
    }
    void AuditTerminalDrags(double seconds)
    {
        long now=Stopwatch.GetTimestamp();
        if(dragStart!=0&&dragLastTick!=0){double ms=Stopwatch.GetElapsedTime(dragLastTick,now).TotalMilliseconds;dragTickMax=Math.Max(dragTickMax,ms);dragTickSum+=ms;++dragTicks;}
        dragLastTick=now;
        if(dragLive==null)
        {
            if(dragSteady<0){dragSteady=seconds;dragSteadyTicks=0;}
            ++dragSteadyTicks;if(seconds-dragSteady<5)return;
            if(dragSteadyTicks/(seconds-dragSteady)<57&&seconds<150){dragSteady=-1;return;}
            var assemblies=AppDomain.CurrentDomain.GetAssemblies();
            var anomaly=assemblies.First(a=>a.GetType("ClientPlugin.RichHud.TerminalLive")!=null);
            if(!(bool)DragMember(anomaly.GetType("ClientPlugin.RichHud.RichHudSupport"),"Available")){if(seconds>170)throw new Exception("Rich HUD Master did not register");return;}
            dragLive=anomaly.GetType("ClientPlugin.RichHud.TerminalLive");dragHud=anomaly.GetType("RichHudFramework.UI.Client.HudMain");dragTerminal=anomaly.GetType("RichHudFramework.UI.Client.RichHudTerminal");
            var harmony=new Harmony("ScenePerformanceHarness.TerminalDrag");
            foreach(var method in AccessTools.GetDeclaredMethods(MyInput.Static.GetType()).Where(m=>m.Name.EndsWith("IsKeyPress")))harmony.Patch(method,postfix:new HarmonyMethod(typeof(Plugin),nameof(DragKey)));
            harmony.Patch(AccessTools.Method(anomaly.GetType("ClientPlugin.RichHud.TerminalMirror"),"Place"),postfix:new HarmonyMethod(typeof(Plugin),nameof(DragPlaced)));
            dragFrom=new Vector2(5,5);anomaly.GetType("ClientPlugin.RichHud.LiveOverlay").GetField("Cursor",Any).SetValue(null,(Func<Vector2>)DragCursor);
            var hud=assemblies.Select(a=>a.GetType("RichHudFramework.UI.Server.HudMain")).Last(t=>t!=null&&t.GetField("Instance",Any)?.GetValue(null)!=null);
            dragTerminal.GetMethod("OpenMenu",Any).Invoke(null,null);
            dragWindow=DragMember(DragMember(hud.Assembly.GetType("RichHudFramework.UI.Server.RichHudTerminal"),"_instance"),"settingsMenu");
            dragAt=seconds;return;
        }
        if(dragPages==null)
        {
            // Packs mount their pages over a few ticks after the menu exists.
            if(seconds-dragAt<3)return;
            dragPages=new List<object>();
            void Collect(object root,object category)
            {
                foreach(var page in (IEnumerable)DragMember(category,"Pages"))if(page.GetType().Name=="ControlPage")dragPages.Add(new[]{root,page});
            }
            foreach(var root in (IEnumerable)DragMember(dragWindow,"ModRoots")){Collect(root,root);foreach(var category in (IEnumerable)DragMember(root,"Subcategories"))Collect(root,category);}
        }
        if(dragPage<0||FindSlider(false)==null||FindSlider(true)==null)
        {
            if(dragStep==0)
            {
                if(seconds-dragAt<.6)return;
                if(++dragPage>=dragPages.Count)throw new Exception("No terminal page shows both a slider and a scrollbar ("+dragPages.Count+" pages)");
                dragWindow.GetType().GetMethod("SetSelection",Any).Invoke(dragWindow,(object[])dragPages[dragPage]);dragAt=seconds;return;
            }
        }
        double at=seconds-dragAt;int phase=dragStep/3;
        if(phase>=DragNames.Length)
        {
            if(at<1)return;
            File.WriteAllText(Path.Combine(reports,"terminal-drag.json"),JsonSerializer.Serialize(new{Backend=expected,Failed=DragMember(dragLive,"failed"),Page=dragPage,Rejected=DragMember(dragLive,"Rejected"),Phases=dragPhases},new JsonSerializerOptions{WriteIndented=true}));
            finished=true;MySandboxGame.ExitThreadSafe();return;
        }
        if(dragStep%3==0)
        {
            if(at<.5)return;
            Vector2 middle=(Vector2)DragMember(dragWindow,"Position"),half=(Vector2)DragMember(dragWindow,"Size")/2;
            if(phase==0){dragFrom=ToPixels(middle+new Vector2(-half.X*.6f,half.Y-25));dragSpan=new Vector2(120,60);}
            else if(phase==1){dragFrom=ToPixels(middle+new Vector2(half.X-3,-half.Y+3));dragSpan=new Vector2(-90,-60);}
            else{var bar=FindSlider(phase==3)??throw new Exception("No "+DragNames[phase]+" to drag");dragFrom=ToPixels((Vector2)DragMember(DragMember(bar,"slider"),"Position"));dragSpan=(bool)DragMember(bar,"Vertical")?new Vector2(0,60):new Vector2(60,0);}
            dragStep++;dragAt=seconds;return;
        }
        if(dragStep%3==1)
        {
            if(at<.15)return;
            if(!dragPressed){dragPressed=true;return;}
            if(at<.3)return;
            dragFrames=dragChanged=0;dragDirection=dragTurns=0;dragTicks=0;dragTickMax=dragTickSum=0;dragPasses=(int)DragMember(dragLive,"Passes");dragTrace.Clear();dragSource=dragLive;dragStart=Stopwatch.GetTimestamp();
            dragStep++;dragAt=seconds;liveShots=0;return;
        }
        if(liveShots==0&&at>1.3){liveShots=1;MyRenderProxy.TakeScreenshot(Vector2.One,Path.Combine(reports,"terminal-"+DragNames[phase]+".png"),false,false,false);}
        if(at<2.5)return;
        dragPhases.Add(new{Phase=DragNames[phase],Drag=DragMember(dragLive,"drag").ToString(),FramesPerSecond=dragFrames/at,NewPicturesPerSecond=dragChanged/at,DirectionChanges=dragTurns,TicksPerSecond=dragTicks*1000/dragTickSum,LongestTickMs=dragTickMax,
            LayoutsBetweenTicksPerSecond=((int)DragMember(dragLive,"Passes")-dragPasses)/at,LayoutMs=DragMember(dragLive,"passMs"),WindowOffset=DragMember(dragWindow,"Offset").ToString(),WindowSize=DragMember(dragWindow,"Size").ToString()});
        dragPressed=false;dragStart=0;dragStep++;
        if(dragTraced)
        {
            using var file=new BinaryWriter(File.Create(Path.Combine(reports,"terminal-"+DragNames[phase]+".trace")));
            foreach(var row in dragTrace.ToArray()){file.Write(row.Length);foreach(float value in row)file.Write(value);}
        }
        dragAt=seconds;
    }
}
