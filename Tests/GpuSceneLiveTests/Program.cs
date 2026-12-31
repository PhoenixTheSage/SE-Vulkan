using System.Reflection;
using System.Runtime.Loader;
using ClientPlugin.Rendering;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using ClientPlugin.Rendering.Shaders;
using VRage.FileSystem;
using VRage.Library.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
partial class Program {
    static int Main(string[] args){string bin=Path.GetFullPath(args[0]);AssemblyLoadContext.Default.Resolving+=(_,n)=>{string p=Path.Combine(bin,n.Name+".dll");return File.Exists(p)?AssemblyLoadContext.Default.LoadFromAssemblyPath(p):null;};return Run(bin,args.Contains("--auxiliary-only"),args.Contains("--motion-only"),args.Contains("--mixed-order-only"),args.Contains("--new-group-only"),args.Contains("--new-mixed-only"),args.Contains("--shadow-cache-only"),args.Contains("--old-resource-order-only"),args.Contains("--staged-publication-only"));}
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]static int Run(string bin,bool auxiliaryOnly,bool motionOnly,bool mixedOrderOnly,bool newGroupOnly,bool newMixedOnly,bool shadowCacheOnly,bool oldResourceOnly,bool stagedPublicationOnly){
        int checks=0;void Check(bool value,string message){if(!value)throw new Exception(message);checks++;Console.WriteLine("PASS "+message);}
        VulkanScene.GpuRegisterInterval=1; // Checks expect same-frame GPU ownership unless they opt into the registration window.
        string content=Path.GetFullPath(Path.Combine(bin,"../Content")),output=Path.GetFullPath("TestResults/GpuSceneLiveTests");Directory.CreateDirectory(output);MyFileSystem.Init(content,output);ParallelTasks.Parallel.Scheduler=new ParallelTasks.FakeTaskScheduler();
        var library=new VulkanShaderLibrary(Path.GetFullPath("Assets/Shaders/Vanilla"),Path.Combine(content,"Shaders"),Path.Combine(bin,"VRage.Render11.dll"));using var backend=new NativeBackend(null);backend.Create(64,64,0,true,Path.Combine(output,"Cache"));backend.InitializeGBuffer(library.Load(VanillaGBufferShaders.VertexId),library.Load(VanillaGBufferShaders.PixelId));backend.ConfigureWorld(library,Path.Combine(content,"Shaders"));backend.SharedModelGeometryEnabled=true;backend.ConfigureNativePasses(library);
        Check(backend.GpuSceneReady,"GPU scene stock shader admission completes");using var scene=new VulkanScene(backend){NewActorViewsEnabled=true,GroupOcclusionEnabled=true,NativePassSceneEnabled=true,GpuHybridPassEnabled=true};scene.InitializeStockOldIdentities(false);scene.ContentFailed+=(p,e)=>throw new Exception(p,e);
        var shadowType=typeof(VulkanScene).Assembly.GetType("ClientPlugin.Rendering.VulkanShadows",true)!;var shadows=Activator.CreateInstance(shadowType,true)!;shadowType.GetProperty("StockSchedulingEnabled")!.SetValue(shadows,true);shadowType.GetProperty("StockFittingEnabled")!.SetValue(shadows,true);typeof(VulkanScene).GetField("ShadowSystem",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(scene,shadows);
        scene.Process(new MyRenderMessageCreateManualCullObject{ID=100,DebugName="GPU root",WorldMatrix=MatrixD.Identity});scene.Process(new MyRenderMessageCreateRenderEntity{ID=200,Model=Path.Combine(content,"Models/Cubes/Large/ArmorCenter.mwm"),DebugName="GPU live actor",WorldMatrix=MatrixD.CreateTranslation(0,0,-5),Flags=RenderFlags.Visible|RenderFlags.CastShadows});scene.Process(new MyRenderMessageSetParentCullObject{ID=200,CullObjectID=100,ChildToParent=Matrix.CreateTranslation(0,0,-5)});
        var projection=MatrixD.CreatePerspectiveFieldOfView(Math.PI/2,1,.1,100);projection.M13=projection.M14-projection.M13;projection.M23=projection.M24-projection.M23;projection.M33=projection.M34-projection.M33;projection.M43=projection.M44-projection.M43;var light=MyEnvironmentLightData.Default;light.SunLightDirection=Vector3.Forward;light.SunColorRaw=new Vector3(2);light.SunDiffuseFactor=1;
        Vector3D renderCamera=Vector3D.Zero;
        byte[] FrameCore(bool readback){backend.BeginUploads();backend.BeginPacketCollection();scene.SetCamera(renderCamera,MyTimeSpan.Zero,1f/60);scene.Draw(backend);backend.EndUploads();scene.PublishNativePassScene();backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light,renderSettings:scene.RenderSettings),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));Check(backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black),"live frame begins");if(readback)backend.RequestReadback();backend.EndFrame();return readback?backend.Readback((int)backend.PresentationWidth,(int)backend.PresentationHeight):Array.Empty<byte>();}
        byte[] Frame()=>FrameCore(true);
        if(stagedPublicationOnly){
            StagedPublicationChecks(backend,scene,projection,light,Frame,Check);
            Console.WriteLine(checks+" staged GPU publication checks passed");return 0;
        }
        var actorMap=(System.Collections.IDictionary)typeof(VulkanScene).GetField("actors",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(scene)!;bool Owned()=> (bool)actorMap[200u]!.GetType().GetProperty("GpuOwned")!.GetValue(actorMap[200u])!;int Packets()=>((System.Collections.ICollection)typeof(NativeBackend).GetField("worldPackets",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(backend)!).Count;
        var first=Frame();Check(Owned()&&Packets()==0,"game actor owns GPU selection and bypasses managed packet emission");Check(Frame().SequenceEqual(first),"GPU live publication survives both slots");
        if(System.Environment.GetCommandLineArgs().Contains("--nonfinite-only")){var before=backend.GetStats();NonfiniteInputChecks(scene,Frame,Check);Check(before.ValidationEnabled!=0&&backend.GetStats().ValidationErrors==before.ValidationErrors,"nonfinite input raises no validation error");Console.WriteLine(checks+" nonfinite input checks passed.");return 0;}
        if(System.Environment.GetCommandLineArgs().Contains("--model-reload-only")){ModelReloadChecks(backend,scene,content,Frame,Check);Console.WriteLine(checks+" model reload checks passed.");return 0;}
        if(auxiliaryOnly){IndexedAuxiliaryChecks(backend,scene,Frame,Owned,Packets,value=>projection=value,Check);Console.WriteLine(checks+" indexed GPU auxiliary checks passed.");return 0;}
        if(motionOnly){IndexedMotionChecks(backend,scene,content,projection,Frame,()=>FrameCore(false),Owned,Packets,value=>projection=value,value=>renderCamera=value,Check);Console.WriteLine(checks+" indexed GPU motion checks passed.");return 0;}
        if(mixedOrderOnly){MixedOrderingChecks(backend,scene,Frame,Check);Console.WriteLine(checks+" mixed-source ordering checks passed.");return 0;}
        if(newGroupOnly){NewGroupOrderingChecks(backend,scene,Frame,Check);Console.WriteLine(checks+" NEW group ordering checks passed.");return 0;}
        if(newMixedOnly){MixedNewOwnerChecks(backend,scene,Frame,Check);Console.WriteLine(checks+" mixed NEW ownership checks passed.");return 0;}
        if(shadowCacheOnly){ShadowCacheOwnerChecks(backend,scene,projection,Frame,Check);Console.WriteLine(checks+" shadow-cache owner checks passed.");return 0;}
        if(oldResourceOnly){OldResourceOrderChecks(backend,scene,Frame,Check);Console.WriteLine(checks+" focused OLD resource identity/ownership/order checks passed.");return 0;}
        scene.Process(new MyRenderMessageUpdateRenderEntity{ID=200,DiffuseColor=Color.Red});var coloured=Frame();var root=(VRage.Render.Scene.MyActor)actorMap[100u]!.GetType().GetField("Actor")!.GetValue(actorMap[100u])!;var pose=MatrixD.CreateTranslation(.5,0,0);root.SetMatrix(ref pose);Frame();pose=MatrixD.Identity;root.SetMatrix(ref pose);Check(Frame().SequenceEqual(coloured),"hierarchy pose roundtrip preserves resident appearance");int familiesBefore=(int)scene.GetGpuSceneStats().GetType().GetProperty("Families")!.GetValue(scene.GetGpuSceneStats())!;var modelForAppearance=actorMap[200u]!.GetType().GetField("Model")!.GetValue(actorMap[200u])!;var modelParts=(System.Collections.IList)modelForAppearance.GetType().GetField("Parts")!.GetValue(modelForAppearance)!;var materialName=(string)modelParts[0]!.GetType().GetField("MaterialName")!.GetValue(modelParts[0])!;scene.Process(new MyRenderMessageUpdateColorEmissivity{ID=200,MaterialName=VRage.Utils.MyStringId.GetOrCompute(materialName),DiffuseColor=Color.Blue,Emissivity=.5f});Frame();Check((int)scene.GetGpuSceneStats().GetType().GetProperty("Families")!.GetValue(scene.GetGpuSceneStats())! ==familiesBefore,"appearance-only material override retains immutable model family");root.SetVisibility(false);Frame();Check(Owned(),"parent visibility commits retain GPU ownership");root.SetVisibility(true);Frame();
        scene.Process(new MyRenderMessageUpdateModelHighlight{ID=200,Thickness=2,OutlineColor=Color.Yellow,InstanceIndex=-1});Frame();Check(!Owned()&&Packets()>0,"highlight uses identity fallback with selector handoff");scene.Process(new MyRenderMessageUpdateModelHighlight{ID=200,Thickness=0,InstanceIndex=-1});Frame();Check(Owned()&&Packets()==0,"highlight removal resumes GPU ownership");
        // A family not yet published registers on the next registration window; until then the CPU path draws it.
        int interval=VulkanScene.GpuRegisterInterval;VulkanScene.GpuRegisterInterval=VulkanScene.GpuInPlaceMembership?8:1;bool PassOwned()=>(bool)actorMap[200u]!.GetType().GetField("PassOwned")!.GetValue(actorMap[200u])!;
        scene.Process(new MyRenderMessageChangeModel{ID=200,Model=Path.Combine(content,"Models/Cubes/Large/Shelf_1.mwm"),Scale=1});Frame();
        if(VulkanScene.GpuInPlaceMembership){Check(!Owned()&&(Packets()>0||PassOwned()),"new-family registration waits for its window and draws through the CPU path");for(int f=0;f<8&&!Owned();f++)Frame();}
        Check(Owned()&&Packets()==0,"model replacement remains resident");VulkanScene.GpuRegisterInterval=interval;scene.Process(new MyRenderMessageUpdateRenderObjectVisibility{ID=200,Visible=false});Frame();scene.Process(new MyRenderMessageUpdateRenderObjectVisibility{ID=200,Visible=true});Frame();
        scene.GpuOpaqueOwnershipEnabled=false;var fallback=Frame();Check(!Owned()&&(bool)actorMap[200u]!.GetType().GetField("PassOwned")!.GetValue(actorMap[200u])!,"whole-path disable hands selection to native CPU pass fallback");scene.GpuOpaqueOwnershipEnabled=true;var resumed=Frame();Check(Owned()&&Packets()==0&&resumed.SequenceEqual(fallback),"whole-path reentry matches fallback color in both ownership directions");
        var data=actorMap[200u]!;var flags=data.GetType().GetProperty("Flags")!;var mark=typeof(VulkanScene).GetMethod("MarkGeometry",BindingFlags.Instance|BindingFlags.NonPublic)!;flags.SetValue(data,RenderFlags.Visible|RenderFlags.CastShadows|RenderFlags.ForceOldPipeline);mark.Invoke(scene,new[]{data});Frame();Check(Owned()&&(bool)data.GetType().GetField("GpuOld")!.GetValue(data)!,"NEW to OLD pipeline change uses completed selector handoff: "+data.GetType().GetField("GpuFallbackReason")!.GetValue(data));flags.SetValue(data,RenderFlags.Visible|RenderFlags.CastShadows);mark.Invoke(scene,new[]{data});Frame();Check(Owned()&&!(bool)data.GetType().GetField("GpuOld")!.GetValue(data)!,"OLD to NEW pipeline change restores resident ownership");
        flags.SetValue(data,RenderFlags.Visible|RenderFlags.CastShadows|RenderFlags.SkipInMainView);mark.Invoke(scene,new[]{data});Frame();Check(!((System.Collections.IEnumerable)typeof(VulkanScene).GetField("visible",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(scene)!).Cast<uint>().Contains(200u),"GPU visible-owner notifications honor SkipInMainView");flags.SetValue(data,RenderFlags.Visible|RenderFlags.CastShadows);mark.Invoke(scene,new[]{data});Frame();backend.Resize(96,96,0);Frame();backend.Resize(64,64,0);Frame();Check(Owned(),"resident ownership survives resize and both fenced slots");scene.Process(new MyRenderMessageSetInstanceBuffer{ID=200,InstanceBufferId=300,InstanceCount=1,InstanceData=new[]{new VRage.MyInstanceData(Matrix.Identity)},LocalAabb=new BoundingBox(new Vector3(-2),new Vector3(2))});Frame();Check(Owned()&&(bool)data.GetType().GetField("GpuOld")!.GetValue(data)!,"generic source admission owns OLD instance stream");scene.Process(new MyRenderMessageUpdateRenderInstanceBufferRange{ID=300,StartOffset=0,Trim=true,InstanceData=new[]{new VRage.MyInstanceData(Matrix.CreateTranslation(.5f,0,0))}});var changedSource=Frame();var changedSourceGbuffer=Enumerable.Range(0,4).Select(i=>backend.ReadbackWorldGbuffer((uint)i,64,64)).ToArray();Check(Owned(),"instance source replacement preserves resident ownership");scene.GpuOpaqueOwnershipEnabled=false;var sourceFallback=Frame();File.WriteAllBytes(Path.Combine(output,"instance-resident.rgba8"),changedSource);File.WriteAllBytes(Path.Combine(output,"instance-fallback.rgba8"),sourceFallback);for(int g=0;g<4;g++){File.WriteAllBytes(Path.Combine(output,"instance-resident-g"+g+".bin"),changedSourceGbuffer[g]);File.WriteAllBytes(Path.Combine(output,"instance-fallback-g"+g+".bin"),backend.ReadbackWorldGbuffer((uint)g,64,64));}Check(sourceFallback.SequenceEqual(changedSource),"updated OLD source and appearance match canonical fallback image");Check(changedSourceGbuffer.Select((a,i)=>a.SequenceEqual(backend.ReadbackWorldGbuffer((uint)i,64,64))).All(v=>v),"OLD resident source preserves every fallback GBuffer channel");scene.GpuOpaqueOwnershipEnabled=true;Check(Frame().SequenceEqual(changedSource)&&Owned(),"updated source reentry matches both frame slots");pose=MatrixD.CreateScale(1.1)*MatrixD.CreateRotationY(.12);root.SetMatrix(ref pose);var oldPose=Frame();scene.GpuOpaqueOwnershipEnabled=false;Check(Frame().SequenceEqual(oldPose),"OLD parent rotation and scale match fallback");scene.GpuOpaqueOwnershipEnabled=true;Check(Frame().SequenceEqual(oldPose)&&Frame().SequenceEqual(oldPose),"OLD retained defaults preserve current pose in both slots");scene.Process(new MyRenderMessageUpdateRenderEntity{ID=200,DiffuseColor=Color.Green});var oldAppearance=Frame();scene.GpuOpaqueOwnershipEnabled=false;Check(Frame().SequenceEqual(oldAppearance),"OLD appearance change refreshes retained defaults");scene.GpuOpaqueOwnershipEnabled=true;Check(Frame().SequenceEqual(oldAppearance)&&Frame().SequenceEqual(oldAppearance),"OLD appearance reentry matches both slots");pose=MatrixD.Identity;root.SetMatrix(ref pose);Frame();
        var sourceMaterialBaseline=Frame();
        var sourceMaterialNames=modelParts.Cast<object>().Select(p=>(string)p.GetType().GetField("MaterialName")!.GetValue(p)!).Distinct().ToArray();
        foreach(string name in sourceMaterialNames)scene.Process(new MyRenderMessageUpdateColorEmissivity{ID=200,MaterialName=VRage.Utils.MyStringId.GetOrCompute(name),DiffuseColor=Color.Red,Emissivity=name==materialName ? .5f : 1});
        var sourceMaterialResident=Frame();Check(sourceMaterialResident.SequenceEqual(sourceMaterialBaseline)&&Owned()&&Packets()==0,"genuine generic resident instances ignore material tint as stock DX11 does");
        scene.GpuOpaqueOwnershipEnabled=false;Check(Frame().SequenceEqual(sourceMaterialResident),"genuine generic fallback preserves stock ignored material tint");
        scene.GpuOpaqueOwnershipEnabled=true;Check(Frame().SequenceEqual(sourceMaterialResident)&&Owned()&&Packets()==0,"ignored generic material tint retains GPU ownership on reentry");
        foreach(string name in sourceMaterialNames)scene.Process(new MyRenderMessageUpdateColorEmissivity{ID=200,MaterialName=VRage.Utils.MyStringId.GetOrCompute(name),DiffuseColor=name==materialName?Color.Blue:Color.White,Emissivity=name==materialName ? .5f : 1});
        Check(Frame().SequenceEqual(sourceMaterialBaseline),"generic material tint roundtrip preserves source pixels");
        var beforeDistanceFade=Frame();var savedFadeSettings=scene.RenderSettings;var fadeSettings=savedFadeSettings;fadeSettings.User.DistanceFade=1;scene.RenderSettings=fadeSettings;
        flags.SetValue(data,RenderFlags.Visible|RenderFlags.CastShadows|RenderFlags.DistanceFade);mark.Invoke(scene,new[]{data});
        var residentFade=Frame();Check(Owned()&&Packets()==0,"distance-fade flag retains actual OLD GPU ownership without managed packets");
        scene.GpuOpaqueOwnershipEnabled=false;var fallbackFade=Frame();Check(!fallbackFade.SequenceEqual(beforeDistanceFade),"distance-fade control changes visible geometry in the real fallback path");
        Check(residentFade.SequenceEqual(fallbackFade),"resident distance-fade result matches actual fallback pixels");
        scene.GpuOpaqueOwnershipEnabled=true;Check(Frame().SequenceEqual(fallbackFade)&&Owned()&&Packets()==0,"distance-fade resident reentry preserves pixels and GPU ownership");
        byte[] priorVisibleFade=null;
        foreach(float threshold in new[]{10000f,5.1234f}){
            fadeSettings.User.DistanceFade=threshold;scene.RenderSettings=fadeSettings;var visibleResidentFade=Frame();
            Check(Owned()&&Packets()==0,"visible distance-fade variant remains GPU-owned at threshold "+threshold);
            scene.GpuOpaqueOwnershipEnabled=false;var visibleFallbackFade=Frame();
            Check(!visibleFallbackFade.SequenceEqual(fallbackFade),"visible distance-fade control differs from full disappearance at threshold "+threshold);
            if(priorVisibleFade!=null)Check(!priorVisibleFade.SequenceEqual(visibleFallbackFade),"intermediate distance fade changes visible geometry from its near-field control");
            Check(visibleResidentFade.SequenceEqual(visibleFallbackFade),"visible resident fade preserves fallback color and tint policy at threshold "+threshold);
            scene.GpuOpaqueOwnershipEnabled=true;Check(Frame().SequenceEqual(visibleFallbackFade)&&Owned()&&Packets()==0,"visible distance-fade reentry preserves GPU ownership at threshold "+threshold);priorVisibleFade=visibleFallbackFade;
        }
        var spotSettings=scene.RenderSettings;spotSettings.User.ShadowQuality=MyShadowsQuality.HIGH;spotSettings.User.ShadowMemoryQuality=MyRenderQualityEnum.LOW;spotSettings.User.DistanceFade=10000;scene.RenderSettings=spotSettings;
        var spotLights=new List<VRage.Render.Scene.Components.MyLightComponent>();
        foreach(float x in new[]{0f,30f}){
            var lamp=scene.ActorFactory.CreateLight("resident fade spotlight");lamp.Owner.SetID((uint)(600+x));
            var lampData=new UpdateRenderLightData{Position=new Vector3D(x,0,0),SpotLightOn=true,SpotIntensity=1,CastShadows=true,PositionChanged=true,AabbChanged=true,SpotLight=new MySpotLightLayout{Direction=Vector3.Forward,Up=Vector3.Up,ApertureCos=.5f,Light=new MyLightLayout{Color=Vector3.One,Range=20,Falloff=1,GlossFactor=1,DiffuseFactor=1}}};
            lamp.UpdateData(ref lampData);spotLights.Add(lamp);
        }
        Frame();var nearSpot=backend.ReadbackSpot(0,256);Check(nearSpot.Any(v=>v<1)&&Owned()&&Packets()==0,"actual GPU-owned fade caster fills a cached spotlight map");
        foreach(float threshold in new[]{10000f,1f,1f,10000f}){
            spotSettings.User.DistanceFade=threshold;scene.RenderSettings=spotSettings;Frame();var depth=backend.ReadbackSpot(0,256);
            Check(threshold==1?depth.All(v=>v==1):depth.SequenceEqual(nearSpot),"GPU-owned cached spot honors fade threshold roundtrip: "+threshold+" covered="+depth.Count(v=>v<1));
            Check(backend.ReadbackSpot(1,256).All(v=>v==1),"off-cone GPU spotlight remains empty under fade changes");
        }
        spotSettings.User.DistanceFade=8;scene.RenderSettings=spotSettings;Frame();var cameraSpot=backend.ReadbackSpot(0,256);Check(cameraSpot.Any(v=>v<1),"GPU camera-fade control retains real spotlight depth");
        foreach(double z in new[]{5.0,5.0,0.0,0.0}){
            renderCamera=new Vector3D(0,0,z);Frame();var depth=backend.ReadbackSpot(0,256);
            Check(z==5?depth.All(v=>v==1):depth.SequenceEqual(cameraSpot),"GPU cached spot reacts to camera-relative fade and roundtrip: "+z+" covered="+depth.Count(v=>v<1));
            Check(Owned()&&Packets()==0,"camera-relative spot fade retains actual GPU ownership");
        }
        spotSettings.User.DistanceFade=10000;scene.RenderSettings=spotSettings;flags.SetValue(data,RenderFlags.Visible|RenderFlags.CastShadows);mark.Invoke(scene,new[]{data});Frame();var fixedGpuSpot=backend.ReadbackSpot(0,256);
        scene.Process(new MyRenderMessageCreateRenderEntity{ID=202,Model=Path.Combine(content,"Models/Cubes/Large/Shelf_1.mwm"),DebugName="CPU fade beside fixed GPU caster",WorldMatrix=MatrixD.CreateTranslation(3,0,-5),Flags=RenderFlags.Visible|RenderFlags.CastShadows|RenderFlags.ForceOldPipeline|RenderFlags.DistanceFade});
        scene.Process(new MyRenderMessageSetInstanceBuffer{ID=202,InstanceBufferId=300,InstanceCount=1,LocalAabb=new BoundingBox(new Vector3(-2),new Vector3(2))});
        // Highlight identity forces the managed path under every GPU policy.
        // Dummy overrides no longer force fallback with sparse appearance enabled.
        scene.Process(new MyRenderMessageUpdateOverlappingModelsForHighlight{OverlappingModelID=202,Enable=true});
        Frame();var cpuFadeActor=actorMap[202u]!;Check(!(bool)cpuFadeActor.GetType().GetProperty("GpuOwned")!.GetValue(cpuFadeActor)!&&!(bool)cpuFadeActor.GetType().GetField("PassOwned")!.GetValue(cpuFadeActor)!,"hybrid fade fixture has an actual managed caster under every admission policy");
        var mixedSpot=backend.ReadbackSpot(0,256);Check(Owned()&&Packets()>0&&!mixedSpot.SequenceEqual(fixedGpuSpot),"hybrid cached spotlight includes a managed fade caster beside a fixed GPU caster");
        foreach(float threshold in new[]{10000f,1f,1f,10000f}){
            spotSettings.User.DistanceFade=threshold;scene.RenderSettings=spotSettings;Frame();var depth=backend.ReadbackSpot(0,256);
            Check(depth.SequenceEqual(threshold==1?fixedGpuSpot:mixedSpot),"CPU-only fade dependency refreshes GPU-conditional hybrid spotlight: "+threshold);
            Check(backend.ReadbackSpot(1,256).All(v=>v==1),"off-cone hybrid spotlight stays empty");
        }
        scene.Process(new MyRenderMessageRemoveRenderObject{ID=202});Frame();Check(backend.ReadbackSpot(0,256).SequenceEqual(fixedGpuSpot),"hybrid fade caster removal restores exact fixed GPU depth");
        foreach(var lamp in spotLights)lamp.Owner.Destruct();Frame();
        flags.SetValue(data,RenderFlags.Visible|RenderFlags.CastShadows);mark.Invoke(scene,new[]{data});scene.RenderSettings=savedFadeSettings;
        Check(Frame().SequenceEqual(beforeDistanceFade)&&Owned(),"removing distance fade restores the prior resident family and pixels");
        // This section explicitly compares sparse OFF/ON/OFF, independently of
        // the launch policy used by the preceding coverage checks.
        scene.GpuSparseAppearanceEnabled=false;
        scene.Process(new MyRenderMessageCreateRenderEntity{ID=201,Model=Path.Combine(content,"Models/Cubes/Large/ArmorCenter.mwm"),DebugName="CPU native fallback",WorldMatrix=MatrixD.CreateTranslation(2,0,-5),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
        for(int m=0;m<32;m++)scene.Process(new MyRenderMessageUpdateColorEmissivity{ID=201,MaterialName=VRage.Utils.MyStringId.GetOrCompute("admission-test-"+m),DiffuseColor=Color.White,Emissivity=1});
        var hybrid=Frame();var cpuActor=actorMap[201u]!;bool CpuOwned()=> (bool)cpuActor.GetType().GetField("PassOwned")!.GetValue(cpuActor)!;
        Check(Owned()&&CpuOwned()&&Packets()==0,"GPU actor and admission fallback simultaneously use native groups");
        scene.GpuSparseAppearanceEnabled=true;var sparseLive=Frame();Check(Owned()&&!CpuOwned()&&Packets()==0&&sparseLive.SequenceEqual(hybrid),"large override dictionary uses GPU ownership with unchanged control pixels");
        root.SetVisibility(false);Frame();root.SetVisibility(true);Check(Frame().SequenceEqual(hybrid),"pose-only sparse commits preserve authored colour and appearance across slots");
        scene.GpuSparseAppearanceEnabled=false;Check(Frame().SequenceEqual(hybrid)&&CpuOwned(),"sparse admission disable returns the large actor to native CPU ownership");
        scene.GpuOpaqueOwnershipEnabled=false;Check(Frame().SequenceEqual(hybrid)&&CpuOwned(),"hybrid to CPU ownership preserves both actors' image");
        scene.GpuOpaqueOwnershipEnabled=true;Check(Frame().SequenceEqual(hybrid)&&Owned()&&CpuOwned(),"CPU to hybrid ownership preserves image and disjoint selectors");
        scene.GpuHybridPassEnabled=false;var legacyHybrid=Frame();File.WriteAllBytes(Path.Combine(output,"hybrid.rgba"),hybrid);File.WriteAllBytes(Path.Combine(output,"legacy-hybrid.rgba"),legacyHybrid);Console.WriteLine("Hybrid handoff diagnostics: cpu="+CpuOwned()+" packets="+Packets()+" changed="+hybrid.Zip(legacyHybrid,(a,b)=>a!=b).Count(x=>x));Check(legacyHybrid.Zip(hybrid,(a,b)=>Math.Abs(a-b)).Max()<=1&&legacyHybrid.Where((_,i)=>i%4==3).SequenceEqual(hybrid.Where((_,i)=>i%4==3))&&!CpuOwned()&&Packets()>0,"disabling hybrid retains explicit managed fallback coverage");scene.GpuHybridPassEnabled=true;Check(Frame().SequenceEqual(hybrid)&&CpuOwned(),"hybrid reentry restores native fallback without losing GPU owner");
        scene.Clear();Frame();Check(!actorMap.Contains(200u),"scene clear retires GPU ownership and root queries");
        DeformedProducerChecks(backend,scene,actorMap,output,Frame,value=>projection=value,Check);
        var stats=backend.GetStats();Check(stats.ValidationEnabled!=0&&stats.ValidationErrors==0,"live path has zero core/synchronization errors: "+stats.Detail);Console.WriteLine(checks+" live GPU scene checks passed");return 0;
    }
}

