using System.Reflection;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using ClientPlugin.Rendering.Shaders;
using VRage.Library.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

partial class Program
{
    // Audit P3 step 4: SE-RT's SoftwareVulkan composes a real GBuffer scene through the tenant session.
    static int SertSceneRegression(NativeBackend backend,VulkanScene scene,string content,string output,Action<bool,string> check)
    {
        int checks=0;void Check(bool ok,string text){check(ok,text);checks++;}
        VulkanScene.RayInlineVertices=long.MaxValue;
        var sert=Assembly.LoadFrom(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../../SE-RT/ClientPlugin/bin/Release/net10.0/SERT.dll")));
        string assets=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../../SE-RT/Assets")),shaders=Path.Combine(content,"Shaders");
        // The compile Anomaly's RayScene.CompileShader performs on Vulkan: game shaders as the first include root.
        var compiler=VulkanShaderCompiler.CreateBundled(Path.Combine(output,"SertSpirv"));
        byte[] Compile(string path,int profile)=>SpirvRuntimeModule.Prepare(File.ReadAllBytes(compiler.Compile(new VulkanShaderRequest{SourcePath=path,
            EntryPoint=profile==0?"__vertex_shader":profile==1?"__pixel_shader":"__compute_shader",Profile=profile==0?"vs_5_0":profile==1?"ps_5_0":profile==4?"cs_6_5":"cs_5_0",
            ContentDirectory=shaders,IncludeDirectories=new List<string>{Path.GetDirectoryName(path)!,shaders}}).SpirvPath));
        var hostType=sert.GetType("SERT.Integration.AnomalyHost",true)!;var host=Activator.CreateInstance(hostType,new object[]{(Func<string,int,byte[]>)Compile})!;
        var softwareType=sert.GetType("SERT.Rendering.SoftwareVulkan",true)!;
        // Tiny pieces, so even this small scene arrives over several frames as a station does.
        softwareType.GetField("stagePiece",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!.SetValue(null,4096L);softwareType.GetField("stageBytes",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!.SetValue(null,8192L);
        var software=Activator.CreateInstance(softwareType,host,(Func<string>)(()=>assets),false,false)!;
        var settingsType=sert.GetType("SERT.Core.ShadowSettings",true)!;var debugType=sert.GetType("SERT.Core.ShadowDebugView",true)!;
        string denoiser="BuiltIn";void View(string name){var s=settingsType.GetProperty("Default")!.GetValue(null)!;settingsType.GetField("Denoiser")!.SetValue(s,Enum.Parse(sert.GetType("SERT.Core.DenoiserChoice",true)!,denoiser));settingsType.GetField("DebugView")!.SetValue(s,Enum.Parse(debugType,name));softwareType.GetMethod("SetShadowSettings")!.Invoke(software,new[]{s});}
        var assembler=sert.GetType("SERT.Core.SceneAssembler",true)!;var capture=typeof(VulkanScene).GetMethod("CollectRayScene",BindingFlags.Instance|BindingFlags.NonPublic)!;
        MatrixD projection=MatrixD.CreatePerspectiveFieldOfView(Math.PI/2,1,.1,100);projection.M13=projection.M14-projection.M13;projection.M23=projection.M24-projection.M23;projection.M33=projection.M34-projection.M33;projection.M43=projection.M44-projection.M43;
        var light=MyEnvironmentLightData.Default;light.SunLightDirection=Vector3.Forward;light.SunColorRaw=new Vector3(2);light.SunDiffuseFactor=1;light.SunDiscIntensity=0;
        var session=backend.TenantSession();uint index=0;object geometry=null!;bool rendered=false;
        var devices=new object[]{"vulkan",session,0xFFFF000000000001UL,0xFFFF000000000002UL,0xFFFF000000000003UL,0xFFFF000000000004UL,0xFFFF000000000005UL,0UL,
            0xFFFF000000000024UL,0xFFFF000000000020UL,0xFFFF000000000021UL,0xFFFF000000000022UL,0xFFFF000000000023UL};
        float[] Row(MatrixD m)=>new[]{(float)m.M11,(float)m.M12,(float)m.M13,(float)m.M14,(float)m.M21,(float)m.M22,(float)m.M23,(float)m.M24,(float)m.M31,(float)m.M32,(float)m.M33,(float)m.M34,(float)m.M41,(float)m.M42,(float)m.M43,(float)m.M44};
        // Distant sun: Build collects the map's casters, the ray scene hands it over, Anomaly's DeliverVulkan wraps it.
        bool farSun=false;int farMaps=0;using var voxels=new VulkanVoxels(backend,scene.TextureCache);const BindingFlags hidden=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
        float traceScale=1;
        byte[] Frame(bool trace)
        {
            backend.BeginPacketCollection();scene.SetCamera(Vector3D.Zero,MyTimeSpan.Zero,1f/60);scene.Draw(backend);
            if(farSun){typeof(VulkanScene).GetMethod("RequestFarSun",hidden)!.Invoke(scene,null);typeof(VulkanScene).GetMethod("CollectFarSun",hidden)!.Invoke(scene,new object[]{voxels,Vector3D.Backward});}
            backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light,renderSettings:scene.RenderSettings),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));
            if(!backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black))throw new Exception("SE-RT scene frame missing");
            try{
                if(trace){
                    // The v1 frame Anomaly's DeliverVulkan builds from the same capture.
                    var c=(object[])capture.Invoke(scene,null)!;index++;
                    var frame=new object[]{1,1,index,c[5],c[0],c[1],c[2],devices,new[]{64,64},new float[]{0,0,1,1,2,2,2,index>1?1:0,.1f,.1f,.1f,Convert.ToSingle(c[6])},
                        Row(projection),Row(projection),Array.Empty<object[]>(),c[3],c[4],null!};
                    if(farSun&&typeof(VulkanScene).GetMethod("FarSunProduct",hidden)!.Invoke(scene,null) is object[] map){frame[15]=new object[]{1,index,map[0],map[1],double.NaN,0L,map[3],1};farMaps++;}
                    geometry??=assembler.GetMethod("Build")!.Invoke(null,new object[]{frame})!;
                    rendered=(bool)softwareType.GetMethod("Render")!.Invoke(software,new object[]{frame,geometry,traceScale,1f})!;
                }
            }finally{backend.EndFrame();}
            return backend.Readback(64,64);
        }
        try{
            var baseline=Frame(false);int armor=(32*64+32)*4;
            Check(baseline[armor]+baseline[armor+1]+baseline[armor+2]>0,"the armor block is lit natively at the image center");
            View("RayCoverage");var watch=System.Diagnostics.Stopwatch.StartNew();byte[] coverage=baseline;
            while(!rendered&&watch.Elapsed.TotalSeconds<300){coverage=Frame(true);if(!rendered)Thread.Sleep(50);}
            Console.WriteLine("SERT status: "+softwareType.GetProperty("Status")!.GetValue(software));
            Check(rendered&&backend.TenantStats().Rejected==0,"SoftwareVulkan renders the captured scene with no rejected commands");
            for(int i=0;i<2;i++)coverage=Frame(true);
            bool Green(byte[] p,int at)=>p[at+1]>200&&p[at]<60&&p[at+2]<60;bool Magenta(byte[] p,int at)=>p[at]>200&&p[at+2]>200&&p[at+1]<60;
            int covered=0,green=0,changed=0;for(int at=0;at<coverage.Length;at+=4){if(Green(coverage,at)||Magenta(coverage,at))covered++;if(Green(coverage,at))green++;if(coverage[at]!=baseline[at]||coverage[at+1]!=baseline[at+1]||coverage[at+2]!=baseline[at+2])changed++;}
            Console.WriteLine("SERT coverage: covered="+covered+" green="+green+" changed="+changed+" center="+coverage[armor]+","+coverage[armor+1]+","+coverage[armor+2]);
            // A pixel centred on a shared triangle edge can miss the BVH (DX11 traces the same way), so a few surface pixels stay untraced.
            Check(covered>=300&&green>=covered*9/10,"the ray-coverage view marks the armor surface as traced (green) on at least 90% of its pixels");
            View("Lighting");byte[] lit=coverage;for(int i=0;i<4;i++)lit=Frame(true);
            int differs=0;for(int at=0;at<lit.Length;at+=4)if(lit[at]!=baseline[at]||lit[at+1]!=baseline[at+1]||lit[at+2]!=baseline[at+2])differs++;
            Console.WriteLine("SERT lighting: differs="+differs+" center="+lit[armor]+","+lit[armor+1]+","+lit[armor+2]+" baseline="+baseline[armor]+","+baseline[armor+1]+","+baseline[armor+2]);
            Check(rendered&&differs>0&&lit[armor]+lit[armor+1]+lit[armor+2]>0,"traced lighting replaces native lighting on the armor and stays lit");
            var stats=backend.TenantStats();Check(stats.Rejected==0&&stats.Frames>=7,"every traced frame runs its whole tenant list");

            // Option C: the same stack traced through tenant BLAS/TLAS ray queries matches the software BVH.
            if(!stats.RayQuery){Console.WriteLine("SKIP ray query scene checks: device has no ray query");return checks;}
            softwareType.GetMethod("Dispose")!.Invoke(software,null);software=Activator.CreateInstance(softwareType,host,(Func<string>)(()=>assets),false,true)!;rendered=false;
            ulong builds=backend.TenantStats().Builds;
            View("RayCoverage");watch.Restart();byte[] hardware=baseline;
            while(!rendered&&watch.Elapsed.TotalSeconds<300){hardware=Frame(true);if(!rendered)Thread.Sleep(50);}
            Console.WriteLine("SERT ray query status: "+softwareType.GetProperty("Status")!.GetValue(software));
            Check(rendered&&backend.TenantStats().Rejected==0&&backend.TenantStats().Builds>builds,"the ray-query stack builds its BLAS/TLAS and renders with no rejected commands");
            for(int i=0;i<2;i++)hardware=Frame(true);
            int hardwareGreen=0;for(int at=0;at<hardware.Length;at+=4)if(Green(hardware,at))hardwareGreen++;
            Console.WriteLine("SERT ray query coverage: green="+hardwareGreen+" software green="+green);
            Check(hardwareGreen>=covered*9/10&&Math.Abs(hardwareGreen-green)<=covered/20,"ray-query coverage traces the armor like the software BVH (within 5% of its pixels)");
            View("Lighting");byte[] hardwareLit=hardware;for(int i=0;i<4;i++)hardwareLit=Frame(true);
            double error=0;int surface=0;for(int at=0;at<lit.Length;at+=4)if(lit[at]!=baseline[at]||lit[at+1]!=baseline[at+1]||lit[at+2]!=baseline[at+2]){surface++;for(int c=0;c<3;c++)error+=Math.Abs(lit[at+c]-hardwareLit[at+c]);}
            error/=Math.Max(1,surface*3);Console.WriteLine("SERT ray query lighting: mean abs diff="+error.ToString("F2")+" over "+surface+" traced pixels; center="+hardwareLit[armor]+","+hardwareLit[armor+1]+","+hardwareLit[armor+2]);
            Check(error<=6,"ray-query traced lighting matches the software BVH result (mean difference at most 6/255)");

            // Sun shadows: a caster 400 m towards the sun is outside the ray scene and reaches SE-RT only through the distant map.
            View("SunVisibility");farSun=true;byte[] Sunlit(){byte[] image=hardwareLit;for(int i=0;i<16;i++)image=Frame(true);return image;}
            string FarStatus(){var data=Activator.CreateInstance(sert.GetType("SERT.Rendering.RendererDiagnostics",true)!)!;softwareType.GetMethod("FillDiagnostics")!.Invoke(software,new[]{data});return (string)data.GetType().GetField("FarSunCoverage")!.GetValue(data)!;}
            var open=Sunlit();Console.WriteLine("SERT far sun open: center="+open[armor]+","+open[armor+1]+","+open[armor+2]+" maps="+farMaps+" "+FarStatus());
            Check(farMaps>0&&FarStatus().StartsWith("rays, with distant casters",StringComparison.Ordinal)&&open[armor]>200,"SE-RT takes the distant-sun map and the armor is sunlit without distant casters");
            scene.Process(new MyRenderMessageCreateRenderEntity{ID=9400,Model=Path.Combine(content,"Models/Cubes/large/ArmorCenter.mwm"),DebugName="distant sun caster",WorldMatrix=MatrixD.CreateScale(16)*MatrixD.CreateTranslation(0,0,400),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
            Thread.Sleep(1100);var blocked=Sunlit();Console.WriteLine("SERT far sun blocked: center="+blocked[armor]+","+blocked[armor+1]+","+blocked[armor+2]+" "+FarStatus());
            Check(blocked[armor]<40&&!instancesHold(9400),"a caster 400 m away, absent from the ray scene, shadows the armor through the map");
            scene.Process(new MyRenderMessageRemoveRenderObject{ID=9400});Thread.Sleep(1100);var reopened=Sunlit();
            Console.WriteLine("SERT far sun reopened: center="+reopened[armor]+" "+FarStatus()+"; validation errors "+backend.GetStats().ValidationErrors);
            Check(reopened[armor]>200&&backend.TenantStats().Rejected==0,"the next map drops the removed caster");farSun=false;
            bool instancesHold(uint id)=>((object[][])((object[])capture.Invoke(scene,null)!)[1]).Any(i=>(uint)i[0]==id);

            // Each denoiser over the same rays: it must run what it says, keep the scene's light, and be accepted by the device.
            string Running(){var data=Activator.CreateInstance(sert.GetType("SERT.Rendering.RendererDiagnostics",true)!)!;softwareType.GetMethod("FillDiagnostics")!.Invoke(software,new[]{data});return (string)data.GetType().GetField("Denoiser")!.GetValue(data)!;}
            double Mean(byte[] p){double sum=0;int n=0;for(int at=0;at<p.Length;at+=4)if(lit[at]!=baseline[at]||lit[at+1]!=baseline[at+1]||lit[at+2]!=baseline[at+2]){n+=3;sum+=p[at]+p[at+1]+p[at+2];}return sum/Math.Max(1,n);}
            byte[] Settle(string choice,string view){denoiser=choice;View(view);byte[] image=hardwareLit;for(int i=0;i<24;i++)image=Frame(true);return image;}
            foreach(string view in new[]{"Lighting","DirectLighting","IndirectLighting"}){
                double reference=Mean(Settle("BuiltIn",view));Check(Running().StartsWith("built-in",StringComparison.Ordinal),"the built-in filter runs when it is chosen");
                foreach(var (choice,name) in new[]{("Nrd","NVIDIA NRD"),("RayReconstruction","NVIDIA DLSS Ray Reconstruction")}){
                    double mean=Mean(Settle(choice,view));string running=Running();Console.WriteLine("SERT "+view+" "+choice+": mean "+mean.ToString("F2")+" built-in "+reference.ToString("F2")+"; "+running+"; validation errors "+backend.GetStats().ValidationErrors);
                    if(choice=="RayReconstruction"&&!running.StartsWith(name,StringComparison.Ordinal)){Console.WriteLine("SKIP Ray Reconstruction: "+running);continue;}
                    Check(running.StartsWith(name,StringComparison.Ordinal)&&rendered&&backend.TenantStats().Rejected==0,name+" runs with no rejected commands ("+view+")");
                    Check(Math.Abs(mean-reference)<=Math.Max(3,reference*.12),name+" keeps the "+view+" energy of the built-in filter");
                }
            }
            // Automatic resolution: the next size is made over several frames while the last one keeps drawing.
            bool Resizing()=>(bool)softwareType.GetProperty("Resizing")!.GetValue(software)!;int TraceWidth()=>(int)softwareType.GetField("width",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(software)!;
            foreach(string choice in new[]{"BuiltIn","Nrd","RayReconstruction"}){
                double before=Mean(Settle(choice,"Lighting"));traceScale=.75f;int waited=0;double least=double.MaxValue;
                do{least=Math.Min(least,Mean(Frame(true)));waited++;}while(Resizing()&&waited<200);
                Console.WriteLine("SERT step to 3/4 size, "+choice+": "+waited+" frames, mean "+before.ToString("F2")+" least "+least.ToString("F2"));
                Check(waited<200&&TraceWidth()==48&&rendered&&backend.TenantStats().Rejected==0&&least>before*.7,"a smaller trace size arrives while every frame stays lit ("+choice+")");
                traceScale=.6f;for(int i=0;i<200&&(i==0||Resizing());i++)Frame(true);int smaller=TraceWidth();bool kept=rendered&&Running().StartsWith(choice=="BuiltIn"?"built-in":choice=="Nrd"?"NVIDIA NRD":"NVIDIA DLSS",StringComparison.Ordinal);traceScale=.75f;for(int i=0;i<200&&(i==0||Resizing());i++)Frame(true);
                Console.WriteLine("SERT smaller size, "+choice+": width "+TraceWidth()+" rendered "+rendered+" rejected "+backend.TenantStats().Rejected+" "+Running()+" / "+softwareType.GetProperty("Status")!.GetValue(software));
                Check(smaller==39&&kept&&TraceWidth()==48&&rendered&&backend.TenantStats().Rejected==0,"smaller and larger again keeps the denoiser running ("+choice+")");
                traceScale=1;for(int i=0;i<200&&(i==0||Resizing());i++)Frame(true);Check(TraceWidth()==64&&rendered&&backend.TenantStats().Rejected==0,"and back to the full size ("+choice+")");
            }
        }finally{softwareType.GetMethod("Dispose")!.Invoke(software,null);compiler.Dispose();}
        return checks;
    }
}
