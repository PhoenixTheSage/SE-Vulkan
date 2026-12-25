using System.Runtime.Loader;
using System.Runtime.InteropServices;
using System.Reflection;
using ClientPlugin.Rendering;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Shaders;
using VRage.FileSystem;
using VRageMath;
using VRageRender;
using VRage.Import;
partial class Program {
// This fixture publishes one actor, one batch, three views, twelve references and four draws per view.
// Read the native verification ABI so overlapping GPU writes cannot pass solely because their pixels coincide.
static unsafe void CheckRetainedSpotReferences(NativeBackend backend, Action<bool,string> check)
{
    const int views=3, references=12, draws=4*views;
    var symbol=(IntPtr)typeof(NativeBackend).GetMethod("GetSymbol",BindingFlags.NonPublic|BindingFlags.Static)!
        .Invoke(null,new object[]{"sevk_opaque_reference_readback"})!;
    var context=(IntPtr)typeof(NativeBackend).GetField("context",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(backend)!;
    var read=(delegate* unmanaged[Cdecl]<IntPtr,NativeGpuOpaqueSelector*,uint,byte*,uint,byte*,uint,byte*,byte*,uint,uint*,uint,uint*,int>)symbol;
    NativeGpuOpaqueSelector selector;
    byte* selections=stackalloc byte[views*16];
    byte* rows=stackalloc byte[references*80];
    byte* args=stackalloc byte[draws*20];
    byte* records=stackalloc byte[draws*16];
    uint* counts=stackalloc uint[views];
    uint errors=0;
    check(read(context,&selector,1,selections,views,rows,references,args,records,draws,counts,views,&errors)==0,
        "read completed main and retained spotlight references");
    check(errors==0&&counts[0]==1&&counts[1]==0&&counts[2]==0,
        "only the main view allocated a draw for the unchanged caster");
    // Each reference begins with actor, packed view, material. This slot is fresh after publication.
    check(((uint*)rows)[1]==0&&((uint*)rows)[2]==10,"the allocated reference belongs to the main material");
    check(new ReadOnlySpan<byte>(rows+80,(references-1)*80).IndexOfAnyExcept((byte)0)<0,
        "a retained spotlight leaves every unallocated reference untouched");
}
static int Main(string[] args){
    string bin=Path.GetFullPath(args.Length>0?args[0]:"T:/SteamLibrary/steamapps/common/SpaceEngineers/Bin64");
    AssemblyLoadContext.Default.Resolving+=(_,n)=>{string file=Path.Combine(bin,n.Name+".dll");return File.Exists(file)?AssemblyLoadContext.Default.LoadFromAssemblyPath(file):null;};
    bool parallel=args.Contains("--parallel-main-only");
    bool parallelSpots=args.Contains("--parallel-spot-only");
    string geometryMutation=args.Contains("--stock-geometry-replace-only")?"replace":args.Contains("--stock-geometry-remove-only")?"remove":null;
    if(parallel)PrepareParallelMainAudit();
    if(parallelSpots)PrepareParallelSpotAudit();
    if(geometryMutation!=null&&string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SE_VULKAN_RECORD_TIMING")))
        throw new ArgumentException("The stock geometry fixture requires SE_VULKAN_RECORD_TIMING to point to its recording report.");
    int result=Run(bin,args.Contains("--placeholder-only"),args.Contains("--conditional-spot-only"),parallel,geometryMutation,parallelSpots);
    if(parallel)VerifyParallelMainAudit();
    if(parallelSpots)VerifyParallelSpotAudit();
    if(geometryMutation!=null)VerifyGeometryCacheCounters();
    return result;
}
[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static unsafe int Run(string bin,bool placeholderOnly,bool conditionalSpotOnly,bool parallelMainOnly,string geometryMutation,bool parallelSpotsOnly){int checks=0;void Check(bool value,string label){if(!value)throw new Exception(label);checks++;Console.WriteLine("PASS "+label);}
 Environment.SetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE","1");
 Check(Marshal.SizeOf<NativeGpuOpaqueActor>()==320&&Marshal.SizeOf<NativeGpuOpaquePart>()==196&&Marshal.SizeOf<NativeGpuOpaqueFamily>()==80&&Marshal.SizeOf<NativeGpuOpaqueView>()==296&&Marshal.SizeOf<NativeGpuOpaqueFrame>()==80,"indexed resident ABI");
 string content=Path.GetFullPath(Path.Combine(bin,"../Content")),output=Path.GetFullPath("TestResults/GpuOpaqueStockRaster");Directory.CreateDirectory(output);MyFileSystem.Init(content,output);
 var library=new VulkanShaderLibrary(Path.GetFullPath("Assets/Shaders/Vanilla"),Path.Combine(content,"Shaders"),Path.Combine(bin,"VRage.Render11.dll"));
 using var compiler=VulkanShaderCompiler.CreateBundled(Path.Combine(output,"CompilerCache"));using var batch=compiler.CreateBatch(Path.Combine(content,"Shaders"));
 using var backend=new NativeBackend(null);backend.Create(64,64,0,true,Path.Combine(output,"Cache"));backend.InitializeGBuffer(library.Load(VanillaGBufferShaders.VertexId),library.Load(VanillaGBufferShaders.PixelId));backend.ConfigureWorld(library,Path.Combine(content,"Shaders"));backend.ConfigureNativePasses(library);
 foreach(uint id in new uint[]{0,4,8}){var spec=NativePassShaderVariants.Materials.Single(s=>s.Id==id);var vs=batch.Compile(library.GpuOpaqueRequest(spec.Vertex));var ps=batch.Compile(library.GpuOpaqueRequest(spec.Pixel));backend.InitializeGpuStockPipeline(id,false,VulkanShaderArtifact.FromCompilation(vs,"gpu-new-"+id+"-vs"),VulkanShaderArtifact.FromCompilation(ps,"gpu-new-"+id+"-ps"));}
 var projection=MatrixD.CreatePerspectiveFieldOfView(Math.PI/2,1,.1,100);projection.M13=projection.M14-projection.M13;projection.M23=projection.M24-projection.M23;projection.M33=projection.M34-projection.M33;projection.M43=projection.M44-projection.M43;
 var shadow=MatrixD.CreateLookAt(new Vector3D(0,0,10),new Vector3D(0,0,-5),Vector3D.Up)*MatrixD.CreateOrthographic(20,20,1,100);backend.SetShadowQuality(256,0);backend.SetShadowCascades(NativeBackend.MatrixValues(shadow),new[]{100f});backend.SetShadowSchedule(true,1,1);
 NativeWorldVertex V(float x,float y){uint normal=VF_Packer.PackNormal(Vector3.Backward);return new(){Material=new(){X=x,Y=y,Z=0,Scale=1,NormalX=normal&65535,NormalY=normal>>16,TangentX=1,TangentW=1},WeightX=1};}
 backend.UploadWorldMesh(1,new[]{V(-1,-1),V(1,-1),V(0,1)},new uint[]{0,1,2});backend.UploadTexture(10,1,1,0,new byte[]{180,180,180,0},true);backend.UploadTexture(11,1,1,0,new byte[]{128,128,255,100},false);backend.UploadTexture(12,1,1,0,new byte[]{0,1,0,0},false);
 var light=MyEnvironmentLightData.Default;light.SunLightDirection=Vector3.Forward;light.SunColorRaw=new Vector3(2);light.SunDiffuseFactor=1;
 ulong model=backend.RegisterPassModel(new[]{new NativePassPart{Mesh=1,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10,Flags=2}}),family=backend.RegisterPassFamily(Array.Empty<float>());backend.BindPassLevel(family,0,model);
 var actor=new NativePassActor{Owner=10,Family=family,Flags=1|8|16|32,Scale=1,Lod=new(){Previous=-1}};actor.Translation[2]=-5;actor.Bounds[0]=actor.Bounds[1]=-1;actor.Bounds[2]=-5;actor.Bounds[3]=actor.Bounds[4]=1;actor.Bounds[5]=-5;actor.Basis[0]=actor.Basis[4]=actor.Basis[8]=1;actor.Handle=backend.RegisterPassActor(ref actor,Array.Empty<NativePassAppearance>());
 var frame=new NativePassFrame{Coefficient=1,GlobalFlags=3,SmoothDistance=100};frame.Global[4]=.25f;frame.Global[6]=1;var views=new[]{new NativePassView{Id=0,Kind=0,Flags=1},new NativePassView{Id=1,Kind=1,Flags=1}};
 byte[] Draw(){backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));Check(backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black),"indexed stock frame begins");backend.RequestReadback();backend.EndFrame();return backend.Readback(64,64);}
 backend.BeginPacketCollection();backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(Array.Empty<NativePassQueryResult>(),0);var reference=Draw();Check(reference.Where((v,i)=>i%4!=3).Any(v=>v!=0),"NEW stock color control has visible nonempty output");var referenceGbuffer=backend.ReadbackGbufferColor(64,64);Check(referenceGbuffer[3]==255,"world background clear preserves the stock GBuffer pipeline marker");var referenceDepth=backend.ReadbackShadow(0,256);backend.RemovePassResource(2,actor.Handle);backend.ClearPassFrame();
 var gpuActor=new NativeGpuOpaqueActor{Owner=10,Generation=1,Flags=1|16,Scale=1,SourceCount=1};gpuActor.Translation[2]=-5;gpuActor.Minimum[0]=gpuActor.Minimum[1]=-1;gpuActor.Minimum[2]=-5;gpuActor.Maximum[0]=gpuActor.Maximum[1]=1;gpuActor.Maximum[2]=-5;gpuActor.Basis[0]=gpuActor.Basis[4]=gpuActor.Basis[8]=1;gpuActor.Colour[0]=gpuActor.Colour[1]=gpuActor.Colour[2]=1;
 var gpuFamily=new NativeGpuOpaqueFamily{Generation=1,PartCount=1};var part=new NativeGpuOpaquePart{IndexCount=3,Material=10,Flags=3,Generation=1};part.Textures[0]=10;part.Textures[1]=11;part.Textures[2]=12;part.Textures[3]=0;
 ulong[] textures=new ulong[13];textures[10]=10;textures[11]=11;textures[12]=12;
 backend.InitializeGpuOpaqueReference(new[]{gpuActor},new[]{gpuFamily},new[]{part},2,new float[]{-1,-1,0,1,-1,0,0,1,0},new uint[]{0,1,2},Array.Empty<byte>(),textures,4,8);
 var original=library.Load(NativePassShaderVariants.Materials[0].Vertex).Layout;
 // The first actor's compatibility object data is not the shared NEW object
 // placeholder. Nonidentity OLD data must not leak into NEW indexed draws.
 var placeholder=WorldConstants.Object(original,MatrixD.Identity,Vector3.One,Vector3.Zero,0,0);
 var incompatibleObject=WorldConstants.Object(original,MatrixD.CreateTranslation(200,300,400),new Vector3(.25f,.5f,.75f),new Vector3(.3f,.2f,.1f),9,.8f,alphaY:.75f,lod:17);
 backend.SetGpuStockBatches(new[]{new NativeGpuOpaqueBatch{Mesh=1,MainPipeline=0,DepthPipeline=4,ForwardPipeline=uint.MaxValue,Flags=1}},new ulong[]{1},incompatibleObject);
 var gpuViews=new[]{new NativeGpuOpaqueView{Flags=1},new NativeGpuOpaqueView{Flags=1|2,Id=1}};var p=NativeBackend.MatrixValues(projection);var q=NativeBackend.MatrixValues(shadow);for(int i=0;i<16;i++){gpuViews[0].Projection[i]=p[i];gpuViews[1].Projection[i]=q[i];}
 for(uint epoch=1;epoch<=2;epoch++){var gpuFrame=new NativeGpuOpaqueFrame{Epoch=epoch,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuOpaqueFrame(ref gpuFrame,gpuViews);var actual=Draw();File.WriteAllBytes(Path.Combine(output,"new-"+epoch+".rgba"),actual);Check(actual.SequenceEqual(reference),"GPU-selected NEW stock color matches original stream pixels slot "+epoch);Check(backend.ReadbackGbufferColor(64,64).SequenceEqual(referenceGbuffer),"NEW canonical placeholder preserves exact material RGB and pipeline marker despite incompatible actor input slot "+epoch);Check(backend.ReadbackShadow(0,256).SequenceEqual(referenceDepth),"GPU-selected NEW stock depth matches original silhouette slot "+epoch);}
 if(geometryMutation!=null){
     uint epoch=10;
     byte[] GeometryFrame(){
         var info=new NativeGpuOpaqueFrame{Epoch=epoch++,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};
         backend.QueueGpuOpaqueFrame(ref info,gpuViews);
         return Draw();
     }
     backend.SetTimingReports(true); // The two stock frames above warmed the positive proof.
     Check(GeometryFrame().SequenceEqual(reference),"unchanged owned stock geometry preserves the control");
     backend.UploadWorldMesh(777,new[]{V(-1,-1),V(1,-1),V(0,1)},new uint[]{0,1,2});
     Check(GeometryFrame().SequenceEqual(reference),"an unrelated mesh upload passes full validation");
     Check(GeometryFrame().SequenceEqual(reference),"successful rescan is reusable");
     backend.SetGpuStockBatches(new[]{new NativeGpuOpaqueBatch{Mesh=1,MainPipeline=0,DepthPipeline=4,ForwardPipeline=uint.MaxValue,Flags=1}},new ulong[]{1},incompatibleObject);
     Check(GeometryFrame().SequenceEqual(reference),"stock reinstallation with unchanged mesh generations starts cold");
     Check(GeometryFrame().SequenceEqual(reference),"new stock installation reuses its own proof");
     if(geometryMutation=="replace")backend.UploadWorldMesh(1,new[]{V(0,-1),V(1,-1),V(0,1)},new uint[]{0,1,2});
     else backend.RemoveResource(3,1);
     try {GeometryFrame();throw new Exception("Did not reject "+geometryMutation+" of owned stock geometry.");}
     catch(InvalidOperationException error) when(error.Message.Contains("resident stock geometry generation disappeared")){
         Check(true,"invalid owned geometry rejected after "+geometryMutation);
     }
     var geometryStats=backend.GetStats();
     Check(geometryStats.ValidationEnabled!=0&&geometryStats.ValidationErrors==0,
         $"stock geometry {geometryMutation}: validation enabled={geometryStats.ValidationEnabled}, errors={geometryStats.ValidationErrors}");
     return 0; // The rejected recording owns this fixture's context until its disposal.
 }
 if(placeholderOnly){var stats=backend.GetStats();Check(stats.ValidationEnabled!=0&&stats.ValidationErrors==0,"canonical NEW placeholder has zero core/synchronization errors");File.WriteAllText(Path.Combine(output,"result-placeholder.json"),System.Text.Json.JsonSerializer.Serialize(new{Checks=checks,stats.ValidationEnabled,stats.ValidationErrors,Scope="Canonical newer-pipeline placeholder versus incompatible first-actor data; exact material RGB/marker and HDR/depth on both frame slots; world background clear. Excludes later resident pose/appearance cases."},new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));return 0;}
 if(parallelMainOnly){ParallelStockMainChecks(backend,Draw,Check,actor,gpuActor,placeholder,frame,views,gpuViews);Console.WriteLine(checks+" mixed parallel main checks passed");return 0;}
 if(parallelSpotsOnly){ParallelStockSpotChecks(backend,Draw,Check,actor,gpuActor,placeholder,frame,projection,shadow);Console.WriteLine(checks+" mixed conditional spot checks passed");return 0;}
 // Resident registry deltas and in-place membership (rebinds, tombstones, spare slots, appended sources) alone.
 // Needs SE_VULKAN_GPU_OPAQUE=1, _DEVICE_LOCAL=1, _RESIDENT_DELTAS=1 and _OWNED_INPUTS=1 in the parent environment.
 bool visibleSizing=Environment.GetCommandLineArgs().Contains("--visible-sizing-only");
 if(visibleSizing||Environment.GetCommandLineArgs().Contains("--resident-delta-only")){
     // The OLD source fixture needs the stock OLD pipelines and meshes the full lane prepares before it.
     foreach(uint id in new uint[]{0,32,2,34}){var spec=WorldShaderVariants.Materials.Single(s=>s.Id==id);backend.InitializeGpuStockPipeline(id,true,VulkanShaderArtifact.FromCompilation(batch.Compile(library.GpuOpaqueRequest(spec.Vertex)),"gpu-old-vs-"+id),VulkanShaderArtifact.FromCompilation(batch.Compile(library.GpuOpaqueRequest(spec.Pixel)),"gpu-old-ps-"+id));}
     var stockShadowConstants=new byte[1200];BitConverter.GetBytes(1u).CopyTo(stockShadowConstants,1192);backend.SetShadowPassConstants(stockShadowConstants);
     backend.UploadTexture(13,1,1,0,new byte[]{255,255,255,255},false);for(ulong m=2;m<=3;m++)backend.UploadWorldMesh(m,new[]{V(-.7f,-.7f),V(.7f,-.7f),V(0,.7f)},new uint[]{0,1,2});
     if(visibleSizing){VisibleSizingChecks(backend,Draw,Check,actor,gpuActor,placeholder,frame,views,gpuViews);
         Check(backend.GetStats().ValidationEnabled!=0&&backend.GetStats().ValidationErrors==0,"visible sizing lane has zero core/synchronization errors");Console.WriteLine(checks+" visible sizing checks passed");return 0;}
     ResidentDeltaChecks(backend,Draw,Check,actor,gpuActor,placeholder,frame,views,gpuViews,library);
     Check(backend.GetStats().ValidationEnabled!=0&&backend.GetStats().ValidationErrors==0,"resident delta lane has zero core/synchronization errors");Console.WriteLine(checks+" resident delta checks passed");return 0;}
 (NativeGpuOpaqueView[] Views,float[] Depth) CheckRetainedSpot(byte[] mainGbuffer){
     // GPU static signatures must retain exactly the prior depth image when
     // neither geometry membership nor LOD/appearance changed.
     backend.SetLights(new[]{new NativeLight{PositionRange=new float[]{0,0,10,30},ColorIntensity=new float[]{1,1,1,1},DirectionCone=new float[]{0,0,-1,.8f},Flags=1}});backend.SetSpots(256,new[]{new NativeSpot{Light=0,Flags=1,Cookie=0,Projection=NativeBackend.MatrixValues(shadow)}});
     var spotViews=new NativeGpuOpaqueView[3];spotViews[0]=gpuViews[0];spotViews[1]=new NativeGpuOpaqueView{Flags=1|2|16|128,Id=15,Light=0};spotViews[2]=new NativeGpuOpaqueView{Flags=1|2|8|128,Id=16,Light=0};backend.PublishGpuScene(3,12,4);
     float[] retainedSpot=null;
     for(uint e=900;e<903;e++){
         backend.SetSpotRedraw(e==900?1u:0u,0);
         var gf=new NativeGpuOpaqueFrame{Epoch=e,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};
         backend.QueueGpuSceneFrame(ref gf,spotViews);Draw();
         var depth=backend.ReadbackSpot(0,256);
         if(retainedSpot==null){Check(depth.Any(v=>v<1),"static spotlight control contains caster geometry");retainedSpot=depth;}
         else {
             Check(depth.SequenceEqual(retainedSpot),"unchanged GPU static spotlight retains exact depth slot "+e);
             Check(backend.ReadbackGbufferColor(64,64).SequenceEqual(mainGbuffer),"retained spotlight preserves main-view material pixels slot "+e);
         }
         if(e==901)CheckRetainedSpotReferences(backend,Check);
     }
     return (spotViews,retainedSpot);
 }
 if(conditionalSpotOnly){
     var casterModel=backend.RegisterGpuModel(new[]{new NativePassPart{Mesh=1,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10,Flags=2}},false);
     var caster=new NativeGpuSceneActor{Family=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{casterModel}),SourceCount=1,Input=gpuActor,Selector=new NativeGpuOpaqueSelector{Other=-1}};
     caster.Input.Colour[3]=1;
     for(int i=0;i<128;i++)caster.Object[i]=placeholder[i];
     backend.RegisterGpuActor(ref caster,Array.Empty<NativeGpuOpaqueAppearance>());
     backend.BeginPacketCollection();
     CheckRetainedSpot(referenceGbuffer);
     var stats=backend.GetStats();
     Check(stats.ValidationEnabled!=0&&stats.ValidationErrors==0,"retained spotlight has zero Vulkan validation errors");
     Console.WriteLine(checks+" conditional spotlight checks passed");
     return 0;
 }
 // Default back-face state needs a stock-facing control, independently of
 // the opposite depth winding. The double-sided case above covers both paths.
 backend.UploadWorldMesh(1,new[]{V(-1,-1),V(1,-1),V(0,1)},new uint[]{2,1,0});backend.InitializeGpuOpaqueReference(new[]{gpuActor},new[]{gpuFamily},new[]{part},2,new float[]{-1,-1,0,1,-1,0,0,1,0},new uint[]{2,1,0},Array.Empty<byte>(),textures,4,8);
 ulong frontModel=backend.RegisterPassModel(new[]{new NativePassPart{Mesh=1,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10}}),frontFamily=backend.RegisterPassFamily(Array.Empty<float>());backend.BindPassLevel(frontFamily,0,frontModel);var frontActor=actor;frontActor.Handle=0;frontActor.Family=frontFamily;frontActor.Handle=backend.RegisterPassActor(ref frontActor,Array.Empty<NativePassAppearance>());
 backend.BeginPacketCollection();backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(Array.Empty<NativePassQueryResult>(),0);var frontReference=Draw();var frontDepth=backend.ReadbackShadow(0,256);Check(frontReference.Where((v,i)=>i%4!=3).Any(v=>v!=0),"default stock back-face color control has visible geometry");backend.RemovePassResource(2,frontActor.Handle);backend.ClearPassFrame();backend.SetGpuStockInputs(1,placeholder,false,0,4);
 for(uint e=10;e<12;e++){var gf=new NativeGpuOpaqueFrame{Epoch=e,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuOpaqueFrame(ref gf,gpuViews);Check(Draw().SequenceEqual(frontReference),"default stock back-face GPU color matches visible control slot "+e);Check(backend.ReadbackShadow(0,256).SequenceEqual(frontDepth),"default stock opposite depth winding matches control slot "+e);}
 backend.UploadWorldMesh(1,new[]{V(-1,-1),V(1,-1),V(0,1)},new uint[]{0,1,2});
 foreach(uint oldKind in new uint[]{0,2,3,4}){
  var stockShadowConstants=new byte[1200];BitConverter.GetBytes(1u).CopyTo(stockShadowConstants,1192);backend.SetShadowPassConstants(stockShadowConstants);
  foreach(uint id in new[]{oldKind,oldKind+32}){var spec=WorldShaderVariants.Materials.Single(s=>s.Id==id);backend.InitializeGpuStockPipeline(id,true,VulkanShaderArtifact.FromCompilation(batch.Compile(library.GpuOpaqueRequest(spec.Vertex)),"gpu-old-vs-"+id),VulkanShaderArtifact.FromCompilation(batch.Compile(library.GpuOpaqueRequest(spec.Pixel)),"gpu-old-ps-"+id));}
  var source=new byte[64];void Float(int at,float value)=>BitConverter.GetBytes(value).CopyTo(source,at);
  if(oldKind==0||oldKind==2){Float(0,1);Float(20,1);Float(40,1);}else{Float(44,4);source[23]=7;source[27]=3;source[31]=0x12;}
  var oldActor=gpuActor;oldActor.Flags=1|2|16|(oldKind==3||oldKind==4?32u:0u);oldActor.Inverse[0]=oldActor.Inverse[5]=oldActor.Inverse[10]=1;
  backend.InitializeGpuOpaqueReference(new[]{oldActor},new[]{gpuFamily},new[]{part},2,new float[]{-1,-1,0,1,-1,0,0,1,0},new uint[]{0,1,2},source,textures,4,8);
  var specMain=WorldShaderVariants.Materials.Single(s=>s.Id==oldKind);var layout=library.Load(specMain.Vertex).Layout;
  var constants=WorldConstants.Object(layout,MatrixD.CreateTranslation(0,0,-5),new Vector3(.7f,.9f,1),Vector3.Zero,0,0);
  backend.BeginPacketCollection();backend.AddWorldPacket(oldKind,1,10,11,12,0,constants,oldKind==0?null:source,1,0,1,new Vector3(0,0,-5),2,false);
  var oldReference=Draw();var oldDepth=backend.ReadbackShadow(0,256);backend.BeginPacketCollection();backend.SetGpuStockInputs(1,constants,true,oldKind,oldKind+32);
  for(uint epoch=3;epoch<=4;epoch++){var gpuFrame=new NativeGpuOpaqueFrame{Epoch=epoch,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuOpaqueFrame(ref gpuFrame,gpuViews);var actual=Draw();File.WriteAllBytes(Path.Combine(output,"old-"+oldKind+"-"+epoch+".rgba"),actual);Check(actual.SequenceEqual(oldReference),"GPU-selected OLD "+oldKind+" stock color/UV/normal matches original pixels slot "+epoch);Check(backend.ReadbackShadow(0,256).SequenceEqual(oldDepth),"GPU-selected OLD "+oldKind+" stock depth matches original silhouette slot "+epoch);}
 }
 // Masked depth must sample the scalar alpha table and keep its stock clipping.
 foreach(uint id in new uint[]{1,5}){var spec=NativePassShaderVariants.Materials.Single(s=>s.Id==id);backend.InitializeGpuStockPipeline(id,false,VulkanShaderArtifact.FromCompilation(batch.Compile(library.GpuOpaqueRequest(spec.Vertex)),"gpu-mask-vs"),VulkanShaderArtifact.FromCompilation(batch.Compile(library.GpuOpaqueRequest(spec.Pixel)),"gpu-mask-ps"));}
 backend.UploadTexture(13,1,1,0,new byte[]{255,255,255,255},false);Array.Resize(ref textures,14);textures[13]=13;
 for(int mask=0;mask<2;mask++){
  backend.UploadTexture(13,1,1,0,mask==0?new byte[]{255,255,255,255}:new byte[]{0,0,0,0},false);
  var maskPart=part;maskPart.Textures[3]=13;backend.InitializeGpuOpaqueReference(new[]{gpuActor},new[]{gpuFamily},new[]{maskPart},2,new float[]{-1,-1,0,1,-1,0,0,1,0},new uint[]{0,1,2},Array.Empty<byte>(),textures,4,8);
  ulong maskedModel=backend.RegisterPassModel(new[]{new NativePassPart{Mesh=1,Color=10,Normal=11,Extensions=12,Alpha=13,First=0,Count=3,Material=10,Shader=1,Flags=3}}),maskedFamily=backend.RegisterPassFamily(Array.Empty<float>());backend.BindPassLevel(maskedFamily,0,maskedModel);var input=actor;input.Handle=0;input.Family=maskedFamily;input.Handle=backend.RegisterPassActor(ref input,Array.Empty<NativePassAppearance>());
  backend.BeginPacketCollection();backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(Array.Empty<NativePassQueryResult>(),0);var maskReference=Draw();var maskDepth=backend.ReadbackShadow(0,256);backend.RemovePassResource(2,input.Handle);backend.ClearPassFrame();backend.SetGpuStockBatches(new[]{new NativeGpuOpaqueBatch{Mesh=1,MainPipeline=1,DepthPipeline=5,ForwardPipeline=uint.MaxValue,Flags=1}},new ulong[]{1},placeholder);
  var gf=new NativeGpuOpaqueFrame{Epoch=(uint)(20+mask),Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuOpaqueFrame(ref gf,gpuViews);Check(Draw().SequenceEqual(maskReference),"indexed scalar alpha preserves stock color mask "+mask);Check(backend.ReadbackShadow(0,256).SequenceEqual(maskDepth),"indexed scalar alpha preserves stock depth mask "+mask);
 }
 // Distinct meshes sharing geometry pages, with NEW standard/masked and OLD
 // source streams in separate pipelines. No packet expansion on GPU treatment.
 backend.UploadTexture(13,1,1,0,new byte[]{255,255,255,255},false);
 for(ulong m=2;m<=3;m++)backend.UploadWorldMesh(m,new[]{V(-.7f,-.7f),V(.7f,-.7f),V(0,.7f)},new uint[]{0,1,2});
 var mixedActors=new NativeGpuOpaqueActor[3];var mixedFamilies=new NativeGpuOpaqueFamily[3];var mixedParts=new NativeGpuOpaquePart[3];var mixedObjects=new byte[384];
 var oldSource=new byte[64];BitConverter.GetBytes(1f).CopyTo(oldSource,0);BitConverter.GetBytes(1f).CopyTo(oldSource,20);BitConverter.GetBytes(1f).CopyTo(oldSource,40);
 for(int i=0;i<3;i++){mixedActors[i]=gpuActor;mixedActors[i].Owner=(uint)(100+i);mixedActors[i].Family=(uint)i;mixedActors[i].Translation[0]=(i-1)*2.5; mixedActors[i].Minimum[0]=-1+(i-1)*2.5;mixedActors[i].Maximum[0]=1+(i-1)*2.5;
  if(i==2){mixedActors[i].Flags|=2;mixedActors[i].Inverse[0]=mixedActors[i].Inverse[5]=mixedActors[i].Inverse[10]=1;}
  mixedFamilies[i]=new(){Generation=1,FirstPart=(uint)i,PartCount=1};mixedParts[i]=part;mixedParts[i].Family=(uint)i;mixedParts[i].Reserved=(uint)i;if(i==1)mixedParts[i].Textures[3]=13;
  var obj=WorldConstants.Object(i==2?library.Load(WorldShaderVariants.Materials.Single(x=>x.Id==2).Vertex).Layout:original,MatrixD.CreateTranslation((i-1)*2.5,0,-5),Vector3.One,Vector3.Zero,0,0);obj.CopyTo(mixedObjects,i*128);
 }
 backend.InitializeGpuOpaqueReference(mixedActors,mixedFamilies,mixedParts,2,new float[]{-1,-1,0,1,-1,0,0,1,0},new uint[]{0,1,2},oldSource,textures,12,8,3);
 var controlActors=new List<ulong>();backend.BeginPacketCollection();
 for(int i=0;i<2;i++){ulong mm=backend.RegisterPassModel(new[]{new NativePassPart{Mesh=(ulong)i+1,Color=10,Normal=11,Extensions=12,Alpha=i==1?13u:0u,First=0,Count=3,Material=10,Shader=(uint)i,Flags=(uint)i|2}}),ff=backend.RegisterPassFamily(Array.Empty<float>());backend.BindPassLevel(ff,0,mm);var aa=actor;aa.Handle=0;aa.Owner=(uint)(100+i);aa.Family=ff;aa.Translation[0]=(i-1)*2.5;aa.Bounds[0]=-1+(i-1)*2.5;aa.Bounds[3]=1+(i-1)*2.5;controlActors.Add(backend.RegisterPassActor(ref aa,Array.Empty<NativePassAppearance>()));}
 backend.AddWorldPacket(2,3,10,11,12,0,mixedObjects.Skip(256).Take(128).ToArray(),oldSource,1,0,1,new Vector3(2.5f,0,-5),2,false);
 backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(Array.Empty<NativePassQueryResult>(),0);var mixedReference=Draw();var mixedDepth=backend.ReadbackShadow(0,256);foreach(ulong h in controlActors)backend.RemovePassResource(2,h);backend.ClearPassFrame();backend.BeginPacketCollection();
 backend.SetGpuStockBatches(new[]{new NativeGpuOpaqueBatch{Mesh=1,MainPipeline=0,DepthPipeline=4,ForwardPipeline=uint.MaxValue,Flags=1},new NativeGpuOpaqueBatch{Mesh=2,MainPipeline=1,DepthPipeline=5,ForwardPipeline=uint.MaxValue,Flags=1},new NativeGpuOpaqueBatch{Mesh=3,Old=1,MainPipeline=2,DepthPipeline=34,ForwardPipeline=uint.MaxValue}},new ulong[]{1,2,3},mixedObjects);
 for(uint e=50;e<52;e++){var gf=new NativeGpuOpaqueFrame{Epoch=e,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuOpaqueFrame(ref gf,gpuViews);Check(Draw().SequenceEqual(mixedReference),"mixed NEW/OLD pipeline/page batches match original color slot "+e);Check(backend.ReadbackShadow(0,256).SequenceEqual(mixedDepth),"mixed NEW/OLD pipeline/page batches match original depth slot "+e);}
 backend.UploadTexture(12,1,1,0,new byte[]{0,128,0,0},false);
 for(uint step=0;step<2;step++){
  var tint=new Vector3(.25f+step*.25f,.7f,.4f);var hsv=new Vector3(.1f,.3f,.2f);ulong packed=new VRageMath.PackedVector.HalfVector4(new Vector4(hsv,0)).PackedValue;ulong packedTint=new VRageMath.PackedVector.HalfVector4(new Vector4(tint,1.25f)).PackedValue;
  controlActors.Clear();backend.BeginPacketCollection();ulong materialTint=new VRageMath.PackedVector.HalfVector4(new Vector4(.8f,.15f,.2f,2.5f)).PackedValue;
  for(int i=0;i<3;i++){mixedActors[i].Translation[1]=.4+step*.2;mixedActors[i].Minimum[1]=-.6+step*.2;mixedActors[i].Maximum[1]=1.4+step*.2;
   mixedActors[i].HiddenLow=i==1&&step==1?1u:0u;for(int c=0;c<3;c++)mixedActors[i].Colour[c]=c==0?tint.X:c==1?tint.Y:tint.Z;mixedActors[i].Colour[3]=1.25f;mixedActors[i].KeyColour[0]=(uint)packed;mixedActors[i].KeyColour[1]=(uint)(packed>>32);
   var obj=WorldConstants.Object(i==2?library.Load(WorldShaderVariants.Materials.Single(x=>x.Id==2).Vertex).Layout:original,MatrixD.CreateTranslation((i-1)*2.5,.4+step*.2,-5),tint,Vector3.Zero,1.25f,0);obj.CopyTo(mixedObjects,i*128);
   if(i<2){ulong mm=backend.RegisterPassModel(new[]{new NativePassPart{Mesh=(ulong)i+1,Color=10,Normal=11,Extensions=12,Alpha=i==1?13u:0u,First=0,Count=3,Material=10,Shader=(uint)i,Flags=(uint)i|2}}),ff=backend.RegisterPassFamily(Array.Empty<float>());backend.BindPassLevel(ff,0,mm);var aa=actor;aa.Handle=0;aa.Owner=(uint)(100+i);aa.Family=ff;aa.Translation[0]=(i-1)*2.5;aa.Translation[1]=.4+step*.2;aa.Bounds[0]=mixedActors[i].Minimum[0];aa.Bounds[1]=mixedActors[i].Minimum[1];aa.Bounds[3]=mixedActors[i].Maximum[0];aa.Bounds[4]=mixedActors[i].Maximum[1];for(int c=0;c<3;c++)aa.KeyColor[c]=(ushort)(packed>>(16*c));var appearance=new NativePassAppearance{Material=uint.MaxValue,Visible=1};for(int c=0;c<4;c++)appearance.Color[c]=(ushort)(packedTint>>(16*c));var overrides=new List<NativePassAppearance>{appearance};if(i==0){var special=new NativePassAppearance{Material=10,Visible=step==0?1u:0u};for(int c=0;c<4;c++)special.Color[c]=(ushort)(materialTint>>(16*c));overrides.Add(special);}if(i==1)aa.Group=1;aa.AppearanceCount=(uint)overrides.Count;controlActors.Add(backend.RegisterPassActor(ref aa,overrides.ToArray()));}
  }
  backend.AddWorldPacket(2,3,10,11,12,0,mixedObjects.Skip(256).Take(128).ToArray(),oldSource,1,0,1,new Vector3(2.5f,.4f+step*.2f,-5),2,false);backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(new[]{new NativePassQueryResult{Group=1,HiddenViews=step==1?1u:0u}},1);var changed=Draw();var changedDepth=backend.ReadbackShadow(0,256);Check(!changed.SequenceEqual(mixedReference),"pose/tint/emission fixture changes visible output "+step);foreach(ulong h in controlActors)backend.RemovePassResource(2,h);backend.ClearPassFrame();backend.BeginPacketCollection();
  var materialOverride=new NativeGpuOpaqueAppearance{Material=10,Visible=step==0?1u:0u};materialOverride.Colour[0]=(uint)materialTint;materialOverride.Colour[1]=(uint)(materialTint>>32);
  backend.UpdateGpuOpaqueAppearances(new[]{new NativeGpuOpaqueAppearanceUpdate{Actor=0,Count=1}},new[]{materialOverride});backend.UpdateGpuOpaqueActors(new uint[]{0,1,2},mixedActors,mixedObjects);
  for(uint e=0;e<2;e++){var gf=new NativeGpuOpaqueFrame{Epoch=100+step*2+e,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuOpaqueFrame(ref gf,gpuViews);Check(Draw().SequenceEqual(changed),"batched pose/material visibility/root occlusion/key/tint/emission matches stock color step/slot "+step+"/"+e);var actualDepth=backend.ReadbackShadow(0,256);if(!actualDepth.SequenceEqual(changedDepth)){File.WriteAllBytes(Path.Combine(output,"visibility-control.d32"),MemoryMarshal.AsBytes(changedDepth.AsSpan()).ToArray());File.WriteAllBytes(Path.Combine(output,"visibility-gpu.d32"),MemoryMarshal.AsBytes(actualDepth.AsSpan()).ToArray());}Check(actualDepth.SequenceEqual(changedDepth),"batched moving caster commit matches stock depth step/slot "+step+"/"+e);}
 }
 // Production registry publication uses shared geometry directly, with no
 // numerical fixture vertices/indices and no CPU selected-group producer.
 ulong registryControlModel=backend.RegisterPassModel(new[]{new NativePassPart{Mesh=1,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10,Flags=2}}),registryControlFamily=backend.RegisterPassFamily(Array.Empty<float>());backend.BindPassLevel(registryControlFamily,0,registryControlModel);var registryControlActor=actor;registryControlActor.Handle=0;registryControlActor.Family=registryControlFamily;registryControlActor.AppearanceCount=0;registryControlActor.Handle=backend.RegisterPassActor(ref registryControlActor,Array.Empty<NativePassAppearance>());
 backend.BeginPacketCollection();backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(Array.Empty<NativePassQueryResult>(),0);var registeredReference=Draw();var registeredDepth=backend.ReadbackShadow(0,256);backend.RemovePassResource(2,registryControlActor.Handle);backend.ClearPassFrame();backend.BeginPacketCollection();
 ulong registeredModel=backend.RegisterGpuModel(new[]{new NativePassPart{Mesh=1,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10,Flags=2}},false),registeredFamily=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{registeredModel});var registeredActor=new NativeGpuSceneActor{Group=77,Family=registeredFamily,SourceCount=1,Input=gpuActor,Selector=new NativeGpuOpaqueSelector{Other=-1}};registeredActor.Input.Colour[3]=1;for(int i=0;i<128;i++)registeredActor.Object[i]=placeholder[i];registeredActor.Handle=backend.RegisterGpuActor(ref registeredActor,Array.Empty<NativeGpuOpaqueAppearance>());backend.PublishGpuScene(2,8,4);
 for(uint e=800;e<802;e++){var gf=new NativeGpuOpaqueFrame{Epoch=e,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuSceneFrame(ref gf,gpuViews);Check(Draw().SequenceEqual(registeredReference),"resident registry publishes stock color from shared geometry slot "+e);Check(backend.ReadbackShadow(0,256).SequenceEqual(registeredDepth),"resident registry publishes dedicated stock depth slot "+e);}
 // A registry pose commit updates resident inputs without republishing model
 // topology or reading selectors back to the managed emitter.
 registeredActor.Input.Translation[1]=.35;registeredActor.Input.Minimum[1]=-.65;registeredActor.Input.Maximum[1]=1.35;registryControlActor.Handle=0;registryControlActor.Translation[1]=.35;registryControlActor.Bounds[1]=-.65;registryControlActor.Bounds[4]=1.35;registryControlActor.Handle=backend.RegisterPassActor(ref registryControlActor,Array.Empty<NativePassAppearance>());
 backend.BeginPacketCollection();backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(Array.Empty<NativePassQueryResult>(),0);var movedRegisteredReference=Draw();var movedRegisteredGbuffer=backend.ReadbackGbufferColor(64,64);var movedRegisteredDepth=backend.ReadbackShadow(0,256);backend.RemovePassResource(2,registryControlActor.Handle);backend.ClearPassFrame();backend.BeginPacketCollection();backend.UpdateGpuActors(new[]{registeredActor},Array.Empty<NativeGpuOpaqueAppearance>());
 for(uint e=802;e<804;e++){var gf=new NativeGpuOpaqueFrame{Epoch=e,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuSceneFrame(ref gf,gpuViews);var movedActual=Draw();if(e==802){File.WriteAllBytes(Path.Combine(output,"pose-control.rgba8"),movedRegisteredReference);File.WriteAllBytes(Path.Combine(output,"pose-indexed.rgba8"),movedActual);File.WriteAllBytes(Path.Combine(output,"pose-control-gbuffer.rgba8"),movedRegisteredGbuffer);File.WriteAllBytes(Path.Combine(output,"pose-indexed-gbuffer.rgba8"),backend.ReadbackGbufferColor(64,64));}Check(movedActual.SequenceEqual(movedRegisteredReference),"resident source pose commit matches stock color slot "+e);Check(backend.ReadbackShadow(0,256).SequenceEqual(movedRegisteredDepth),"resident source pose commit matches stock caster slot "+e);}
 var (spotViews,retainedSpot)=CheckRetainedSpot(movedRegisteredGbuffer);
 float[] SpotFrame(uint epoch){backend.SetSpotRedraw(0,0);var gf=new NativeGpuOpaqueFrame{Epoch=epoch,Coefficient=1,DistanceMult=1,Flags=3,SmoothCameraDistance=100,MaximumSeconds=1,MinimumSeconds=.25f};backend.QueueGpuSceneFrame(ref gf,spotViews);Draw();return backend.ReadbackSpot(0,256);}
 registeredActor.Input.Translation[0]=.6;registeredActor.Input.Minimum[0]=-.4;registeredActor.Input.Maximum[0]=1.6;backend.UpdateGpuActors(new[]{registeredActor},Array.Empty<NativeGpuOpaqueAppearance>());var movedSpot=SpotFrame(903);Check(!movedSpot.SequenceEqual(retainedSpot),"static caster movement updates retained spotlight without CPU redraw");Check(SpotFrame(904).SequenceEqual(movedSpot),"changed static map is retained across frame slots");
 registeredActor.Input.Flags|=8;backend.UpdateGpuActors(new[]{registeredActor},Array.Empty<NativeGpuOpaqueAppearance>());Check(SpotFrame(905).SequenceEqual(movedSpot),"static to dynamic ownership preserves spotlight silhouette");registeredActor.Input.Translation[0]=0;registeredActor.Input.Minimum[0]=-1;registeredActor.Input.Maximum[0]=1;backend.UpdateGpuActors(new[]{registeredActor},Array.Empty<NativeGpuOpaqueAppearance>());Check(SpotFrame(906).SequenceEqual(retainedSpot),"dynamic caster movement replaces previous overlay");Check(SpotFrame(907).SequenceEqual(retainedSpot),"unchanged dynamic overlay retains exact image");
 registeredActor.Input.Flags&=~1u;backend.UpdateGpuActors(new[]{registeredActor},Array.Empty<NativeGpuOpaqueAppearance>());Check(SpotFrame(908).All(v=>v==1),"hidden dynamic caster clears prior spotlight overlay");registeredActor.Input.Flags|=1;registeredActor.Input.Flags&=~8u;backend.UpdateGpuActors(new[]{registeredActor},Array.Empty<NativeGpuOpaqueAppearance>());Check(SpotFrame(909).SequenceEqual(retainedSpot),"visible static caster reentry rebuilds retained image");
 backend.SetSpotRedraw(1,1);var handoffFrame=new NativeGpuOpaqueFrame{Epoch=910,Coefficient=1,DistanceMult=1,Flags=3};backend.QueueGpuSceneFrame(ref handoffFrame,gpuViews);Draw();Check(backend.ReadbackSpot(0,256).All(v=>v==1),"GPU spotlight removal hands retained image to fallback scheduling");backend.SetSpotRedraw(1,1);handoffFrame.Epoch=911;backend.QueueGpuSceneFrame(ref handoffFrame,spotViews);Draw();Check(backend.ReadbackSpot(0,256).SequenceEqual(retainedSpot),"fallback to GPU spotlight reentry preserves depth and image layout");
 var rootFrame=new NativeGpuOpaqueFrame{Epoch=912,Coefficient=1,DistanceMult=1,Flags=3};backend.QueueGpuSceneFrame(ref rootFrame,gpuViews);var rootQueries=backend.GetGpuQueries(gpuViews);Check(rootQueries.Length==1&&rootQueries[0].Group==77&&rootQueries[0].Views==3,"sparse resident root query uses authored view identities");backend.PublishGpuVisibility(Array.Empty<NativePassQueryResult>());var rootVisible=Draw();var rootDepth=backend.ReadbackShadow(0,256);rootFrame.Epoch=913;backend.QueueGpuSceneFrame(ref rootFrame,new[]{gpuViews[1],gpuViews[0]});backend.PublishGpuVisibility(new[]{new NativePassQueryResult{Group=77,HiddenViews=1}});var rootHidden=Draw();Check(!rootHidden.SequenceEqual(rootVisible),"packed root visibility hides main after view reordering");Check(backend.ReadbackShadow(0,256).SequenceEqual(rootDepth),"main root occlusion keeps caster selection independent");rootFrame.Epoch=914;backend.QueueGpuSceneFrame(ref rootFrame,gpuViews);backend.PublishGpuVisibility(Array.Empty<NativePassQueryResult>());Check(Draw().SequenceEqual(rootVisible),"root visibility restoration matches both frame slots");
 ulong grownModel=backend.RegisterGpuModel(new[]{new NativePassPart{Mesh=1,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10,Flags=2},new NativePassPart{Mesh=1,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10,Flags=2}},false);registeredActor.Family=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{grownModel});backend.UpdateGpuActors(new[]{registeredActor},Array.Empty<NativeGpuOpaqueAppearance>());rootFrame.Epoch=915;backend.QueueGpuSceneFrame(ref rootFrame,gpuViews);Check(Draw().SequenceEqual(rootVisible),"existing actor family replacement resizes current topology without losing color");Check(backend.ReadbackShadow(0,256).SequenceEqual(rootDepth),"larger family replacement preserves caster geometry and current capacity");
 var finalSelector=backend.GetGpuSelector(registeredActor.Handle);Check(finalSelector.Initialized!=0&&finalSelector.Epoch==915,"explicit ownership handoff returns current completed GPU selector");
 ResidentDeltaChecks(backend,Draw,Check,actor,gpuActor,placeholder,frame,views,gpuViews,library);
 SparseAppearanceChecks(backend,Draw,Check,actor,gpuActor,placeholder,frame,views,gpuViews);
 Check(backend.GetStats().ValidationEnabled!=0&&backend.GetStats().ValidationErrors==0,"indexed stock raster has zero core/synchronization errors");Console.WriteLine(checks+" indexed stock checks passed");return 0;
}
}
