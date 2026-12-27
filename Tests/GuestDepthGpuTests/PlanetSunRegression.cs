using System.Globalization;
using System.Reflection;
using ClientPlugin.Rendering;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using ClientPlugin.Rendering.Shaders;
using VRageMath;
using VRageRender;

partial class Program
{
    /// <summary>
    /// Anomaly's planetSun product on Vulkan: the real Final Frontier pack compiles into the native sun stage and binds the
    /// product, and a pack reading it through AnomalyPlanetSun.hlsli gets Anomaly's own C# answer at each pixel's place.
    /// Select with ANOMALY_TEST_PLANET_SUN_ONLY=1 and --native-bindings-only.
    /// </summary>
    static int PlanetSunRegression(Assembly core,string output,NativeBackend backend,MatrixD projection,MyEnvironmentLightData light)
    {
        const BindingFlags any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
        int checks=0;void Check(bool ok,string message){if(!ok)throw new Exception(message);checks++;Console.WriteLine("PASS "+message);}
        object Call(string type,string method,params object[] args)=>core.GetType("ClientPlugin."+type,true).GetMethod(method,any).Invoke(null,args);
        string Error()=>core.GetType("ClientPlugin.Backend.GuestPostprocessStages",true).GetProperty("Error",any).GetValue(null) as string;
        core.GetType("ClientPlugin.Backend.GuestPostprocessStages",true).GetField("PreparationBound",any).SetValue(null,true);
        var submit=Delegate.CreateDelegate(typeof(Action<>).MakeGenericType(typeof(IReadOnlyList<>).MakeGenericType(core.GetType("ClientPlugin.Backend.GuestProgram",true))),core.GetType("ClientPlugin.Backend.GuestBridgeClient",true).GetMethod("Submit",any));
        var post=new VulkanPostprocess();post.Hbao.Enabled=false;post.Ssao.Enabled=false;post.Settings.BloomEnabled=false;post.Settings.EnableEyeAdaptation=false;
        backend.SetHdrQuality(true);backend.SetLightingDiagnostics(true);backend.SetLights(Array.Empty<NativeLight>());backend.SetSpots(256,Array.Empty<NativeSpot>());
        void Frame(string what)
        {
            Call("Backend.RenderHost","PrepareShaderGenerations");Check(Error()==null,what+" prepares: "+Error());
            backend.BeginPacketCollection();backend.ResolveRenderResolution(64,64);post.Configure(backend,64,64,true,view:MatrixD.Identity,projection:projection);
            backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light,postprocess:post.Settings),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));
            if(!backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black))throw new Exception("frame refused");
            Call("Backend.GuestFrame","Capture");Call("Backend.SceneView","Set",64,64,0d,0d,0d,0f,0f,-1f);Call("Backend.GuestPassList","SubmitFrame",submit);backend.EndFrame();
        }
        // EarthLike with the camera 500 m up in the dusk, and an airless moon beside it.
        var type=core.GetType("ClientPlugin.Shaders.PlanetSunShadow",true);
        var sun=Vector3D.Normalize(new Vector3D(.3,.2,-1));var up=Vector3D.CalculatePerpendicularVector(sun);var camera=new Vector3D(5e5,-2e5,1e5);
        var center=camera-(up*Math.Cos(.02)-sun*Math.Sin(.02))*60500;
        var bodies=Array.CreateInstance(type.GetNestedType("Body",any),2);
        bodies.SetValue(Call("Shaders.PlanetSunShadow","Describe",center,60000d,67200d,true,.0993,.061,.6),0);
        bodies.SetValue(Call("Shaders.PlanetSunShadow","Describe",center+up*2e5,9500d,9785d,false,.0993,.061,.6),1);
        var world=Activator.CreateInstance(type.GetNestedType("World",any),true);world.GetType().GetField("Bodies",any).SetValue(world,bodies);world.GetType().GetField("Sun",any).SetValue(world,sun);
        type.GetField("world",any).SetValue(null,world);
        var buffer=Activator.CreateInstance(core.GetType("ClientPlugin.Buffers.PublishedBuffer",true));
        void Publish(){buffer.GetType().GetMethod("PublishStructuredFloats").Invoke(buffer,new object[]{Call("Shaders.PlanetSunShadow","Pack",camera,bodies),16});Check(Call("Buffers.BufferCatalog","Publish","anomaly","planetSun",buffer) is true,"catalog takes planetSun");}
        string root=Path.Combine(output,"PlanetSunPack");Directory.CreateDirectory(Path.Combine(root,"Overlay/Lighting.Dir"));
        try
        {
            Frame("stock");var stock=backend.ReadbackLightingStage(0,64,64);
            string pack=Path.GetFullPath("../FinalFrontier/Assets/Celestial/PlanetShadow");
            if(Directory.Exists(pack))
            {
                Call("Shaders.ShaderBindRegistry","RequestSrv","Lighting.Dir","planetSun",9);Publish();
                Call("Backend.GuestPassList","RegisterRoot","finalfrontier.planetshadow",pack,null);Frame("Final Frontier's pack");
                var state=backend.GetPostprocessGeneration(256);Check(state.Active!=0&&state.Executions>0,"the native sun stage runs with Final Frontier's pack in it");
                Check(backend.GetStageBindingState().Resolved>=1&&backend.GetStageBindingState().Mismatched==0,"the stage binds planetSun as a structured buffer");
                Check(stock.SequenceEqual(backend.ReadbackLightingStage(0,64,64)),"open sky keeps its exact pixels");
                Call("Backend.GuestPassList","UnregisterRoot","finalfrontier.planetshadow");
            }
            else {Console.WriteLine("SKIP Final Frontier not beside SE-Vulkan");Publish();}
            string N(double v)=>v.ToString("R",CultureInfo.InvariantCulture);
            Vector3D Place(int x,int y)=>up*((y-20)*400.0)-sun*((x-32)*300.0);
            string V(Vector3D v)=>"float3("+N(v.X)+","+N(v.Y)+","+N(v.Z)+")";
            File.WriteAllText(Path.Combine(root,"anomaly.json"),"{\"id\":\"fixture.planetsun\",\"exclusive\":[\"Lighting.Dir\"]}");
            File.WriteAllText(Path.Combine(root,"Overlay/Lighting.Dir/LightDir.hlsl"),"#include <AnomalyPlanetSun.hlsli>\nStructuredBuffer<float4> Data:register(t9);\nfloat4 __pixel_shader(float4 p:SV_Position):SV_Target{float2 i=floor(p.xy);return float4(AnomalyPlanetSun(Data,"+V(up)+"*((i.y-20)*400)-"+V(sun)+"*((i.x-32)*300),"+V(sun)+"),1);}");
            Call("Backend.GuestPassList","RegisterRoot","fixture.planetsun",root,null);Frame("a pack using AnomalyPlanetSun.hlsli");
            var lit=backend.ReadbackLightingStage(0,64,64);double worst=0;int dusk=0,dark=0,bright=0;
            for(int y=0;y<64;y++)for(int x=0;x<64;x++)
            {
                var expected=(Vector3)Call("Shaders.PlanetSunShadow","Evaluate",camera+Place(x,y));int at=(y*64+x)*4;
                if(expected.X<.01)dark++;else if(expected.X>.99)bright++;else dusk++;
                worst=Math.Max(worst,Math.Max(Math.Abs(expected.X-lit[at]),Math.Max(Math.Abs(expected.Y-lit[at+1]),Math.Abs(expected.Z-lit[at+2]))));
            }
            Check(worst<.004&&dark>50&&dusk>50&&bright>50,"4096 places match C#: "+dark+" dark, "+dusk+" dusk, "+bright+" lit, largest difference "+worst.ToString("F5"));
            Call("Buffers.BufferCatalog","Unpublish","anomaly","planetSun");Frame("no provider");
            Check(backend.ReadbackLightingStage(0,64,64).Where((v,i)=>i%4<3).All(v=>v==1),"without a provider every place has full sun");
            Call("Backend.GuestPassList","UnregisterRoot","fixture.planetsun");Frame("unregistered");Check(stock.SequenceEqual(backend.ReadbackLightingStage(0,64,64)),"unregistering restores stock pixels");
            Check(backend.GetStats().ValidationEnabled!=0&&backend.GetStats().ValidationErrors==0,"validation is on and finds nothing");
        }
        finally{type.GetField("world",any).SetValue(null,null);Call("Backend.GuestPassList","UnregisterRoot","finalfrontier.planetshadow");Call("Backend.GuestPassList","UnregisterRoot","fixture.planetsun");backend.SetLightingDiagnostics(false);}
        return checks;
    }
}
