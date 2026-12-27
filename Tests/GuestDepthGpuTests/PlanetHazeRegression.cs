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
    /// Final Frontier's planet shadow in the native atmosphere stage: 500 m above an EarthLike planet, looking along the
    /// horizon, at noon, through dusk and at midnight. Runs with PlanetSunRegression.
    /// </summary>
    static int PlanetHazeRegression(Assembly core,NativeBackend backend,MyEnvironmentLightData light)
    {
        const BindingFlags any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
        const string id="finalfrontier.planetshadow";
        string pack=Path.GetFullPath("../FinalFrontier/Assets/Celestial/PlanetShadow");
        if(!File.Exists(Path.Combine(pack,"Inject/Atmosphere.hlsli"))){Console.WriteLine("SKIP Final Frontier not beside SE-Vulkan");return 0;}
        int checks=0;void Check(bool ok,string message){if(!ok)throw new Exception(message);checks++;Console.WriteLine("PASS "+message);}
        object Call(string type,string method,params object[] args)=>core.GetType("ClientPlugin."+type,true).GetMethod(method,any).Invoke(null,args);
        var programType=core.GetType("ClientPlugin.Backend.GuestProgram",true);
        var submit=Delegate.CreateDelegate(typeof(Action<>).MakeGenericType(typeof(IReadOnlyList<>).MakeGenericType(programType)),core.GetType("ClientPlugin.Backend.GuestBridgeClient",true).GetMethod("Submit",any));
        var read=typeof(NativeBackend).GetMethod("GuestReadback",BindingFlags.Instance|BindingFlags.NonPublic);
        var post=new VulkanPostprocess();post.Hbao.Enabled=false;post.Ssao.Enabled=false;post.Settings.BloomEnabled=false;post.Settings.EnableEyeAdaptation=false;
        // No far plane, as in the game: haze starts a kilometre out.
        var projection=(MatrixD)Matrix.CreatePerspectiveFovRhInfiniteComplementary((float)Math.PI/2,1,.05f);
        // EarthLike's own air.
        const float radius=60000,unit=radius/6360000;var center=new Vector3D(0,-(radius*1.01+500),0);
        var c=new ReflectedConstantBuffer(backend.EnvironmentLayouts[1],"AtmosphereConstants");c.Set("PlanetCenter",0,(float)center.Y,0);c.Set("RadiusAtmosphere",7632000);c.Set("RadiusGround",6423600);c.Set("BetaRayleighScattering",5.8e-6f/100,1.35e-5f/84,3.31e-5f/63);c.Set("BetaMieScattering",2e-5f/44,2e-5f/62,2e-5f/150);c.Set("MieG",.99983f);c.Set("HeightScaleRayleighMie",8000*36,1200*200);c.Set("PlanetScaleFactor",unit);c.Set("AtmosphereScaleFactor",.4f);c.Set("Intensity",35);c.Set("FogIntensity",1);c.Set("WorldViewProj",NativeBackend.MatrixValues(projection));
        var atmosphere=NativeEnvironmentDraw.Create(0,94777,c.Bytes);
        var type=core.GetType("ClientPlugin.Shaders.PlanetSunShadow",true);
        var bodies=Array.CreateInstance(type.GetNestedType("Body",any),1);bodies.SetValue(Call("Shaders.PlanetSunShadow","Describe",center,(double)radius,67200d,true,.0993,.061,.6),0);
        var buffer=Activator.CreateInstance(core.GetType("ClientPlugin.Buffers.PublishedBuffer",true));
        // A recompiled shader rounds differently in the last bits of a half float.
        double Apart(float[] x,float[] y)=>x.Zip(y,(a,b)=>Math.Abs(a-b)/Math.Max(Math.Abs(b),1e-4)).Max();
        // Sun height above the horizon in degrees, to the right of the view.
        double[] heights={90,30,0,-4,-7,-12,-20,-90};
        float[] Frame(double height)
        {
            double a=height*Math.PI/180;light.SunLightDirection=(Vector3)(-new Vector3D(Math.Cos(a),Math.Sin(a),0));
            Call("Backend.RenderHost","PrepareShaderGenerations");var error=core.GetType("ClientPlugin.Backend.GuestPostprocessStages",true).GetProperty("Error",any).GetValue(null) as string;if(error!=null)throw new Exception("pack does not prepare: "+error);
            backend.BeginPacketCollection();post.Configure(backend,64,64,false,view:MatrixD.Identity,projection:projection);backend.QueueEnvironment(new(){atmosphere});
            backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light,postprocess:post.Settings),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));
            if(!backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black))throw new Exception("frame refused");
            Call("Backend.GuestFrame","Capture");Call("Backend.SceneView","Set",64,64,0d,0d,0d,0f,0f,-1f);Call("Backend.GuestPassList","SubmitFrame",submit);backend.EndFrame();
            var history=((System.Collections.IEnumerable)Call("Backend.GuestPassList","Snapshot")).Cast<object>().Single(p=>(string)programType.GetField("Id").GetValue(p)=="anomaly.owned.HistoryCopy");
            var bytes=new byte[64*64*8];read.Invoke(backend,new object[]{(ulong)programType.GetField("StorageImage").GetValue(history),bytes});
            return Enumerable.Range(0,64*64*4).Where(i=>i%4<3).Select(i=>(float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(bytes,i*2))).ToArray();
        }
        backend.SetHdrQuality(true);backend.SetLights(Array.Empty<NativeLight>());backend.SetSpots(256,Array.Empty<NativeSpot>());
        try
        {
            var stock=heights.Select(Frame).ToArray();
            Check(stock[0].Average()>.002&&stock.All(s=>s.All(float.IsFinite)),"the game's own sky is lit at noon: "+stock[0].Average());
            Call("Shaders.ShaderBindRegistry","RequestSrv","Atmosphere","planetSun",9);
            Call("Backend.GuestPassList","RegisterRoot",id,pack,null);
            var empty=heights.Select(Frame).ToArray();
            Check(backend.GetPostprocessGeneration(513).Active!=0&&backend.GetPostprocessGeneration(513).Executions>0,"the native atmosphere stage runs with the pack in it");
            double untouched=empty.Zip(stock,Apart).Max();Check(untouched<.002,"without a provider every sky keeps its pixels, "+untouched.ToString("P3")+" apart at most");
            buffer.GetType().GetMethod("PublishStructuredFloats").Invoke(buffer,new object[]{Call("Shaders.PlanetSunShadow","Pack",Vector3D.Zero,bodies),16});Call("Buffers.BufferCatalog","Publish","anomaly","planetSun",buffer);
            var dark=heights.Select(Frame).ToArray();var left=new double[heights.Length];var away=new double[heights.Length];
            for(int i=0;i<heights.Length;i++)
            {
                left[i]=dark[i].Sum(v=>(double)v)/Math.Max(stock[i].Sum(v=>(double)v),1e-9);
                // The left quarter looks away from the sun; the right side sees past the day/night line on so small a planet.
                away[i]=dark[i].Where((v,at)=>at/3%64<16).Average();
                Console.WriteLine($"sun {heights[i],4} degrees: game {stock[i].Average():G4}, planet shadow {dark[i].Average():G4}, {left[i]:P1} left, away from the sun {away[i]:G4}");
                // The same coarse scattering is only ever scaled down.
                Check(dark[i].Zip(stock[i],(x,y)=>float.IsFinite(x)&&x>=0&&x<=y*1.002f+1e-6f).All(v=>v),"sun "+heights[i]+": no pixel gains light");
            }
            Check(Apart(dark[0],stock[0])<.002,"the noon sky keeps its pixels, "+Apart(dark[0],stock[0]).ToString("P3")+" apart at most");
            Check(left[1]>.98&&dark[7].Average()<1e-5,"a high sun keeps the sky and midnight loses it");
            Check(Enumerable.Range(1,6).All(i=>dark[i+1].Average()<=dark[i].Average()&&away[i+1]<=away[i]),"the sky only gets darker as the sun sinks");
            Check(away[2]>away[1]*.1&&away[5]<away[0]*.01,"dusk still has a sky, and away from the sun it is night once the last peaks are dark");
            Call("Backend.GuestPassList","UnregisterRoot",id);Check(Frame(-7).SequenceEqual(stock[4]),"unregistering restores the game's sky");
            Check(backend.GetStats().ValidationEnabled!=0&&backend.GetStats().ValidationErrors==0,"validation is on and finds nothing");
        }
        finally{Call("Backend.GuestPassList","UnregisterRoot",id);Call("Buffers.BufferCatalog","Unpublish","anomaly","planetSun");}
        return checks;
    }
}
