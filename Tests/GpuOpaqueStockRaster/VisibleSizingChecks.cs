using ClientPlugin.Rendering.Interop;
using VRageMath;

partial class Program {
// Visible-based reference sizing (Docs/ResourceCaps.md). Run --visible-sizing-only with SE_VULKAN_GPU_OPAQUE_REFERENCE_FLOOR=1
// set in the parent shell (native reads it when the renderer is made), plus the resident-delta lane's variables, so
// even this fixture starts with one reference row instead of its worst case. A frame past capacity must still draw the
// references that fit (the main view first), the next scene call must grow the tables with one republication, and the
// grown scene must match the native control exactly in both frame slots.
static unsafe void VisibleSizingChecks(NativeBackend backend,Func<byte[]> draw,Action<bool,string> check,
    NativePassActor control,NativeGpuOpaqueActor input,byte[] placeholder,NativePassFrame frame,
    NativePassView[] views,NativeGpuOpaqueView[] gpuViews){
    check(Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_REFERENCE_FLOOR")=="1","visible sizing lane has SE_VULKAN_GPU_OPAQUE_REFERENCE_FLOOR=1 in its environment");
    input.Colour[3]=1;backend.ClearGpuScene();backend.ClearPassFrame();
    NativePassPart part=new(){Mesh=1,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10,Flags=2};
    // Native pass control: the same actor through the CPU-prepared pass path.
    ulong model=backend.RegisterPassModel(new[]{part}),family=backend.RegisterPassFamily(Array.Empty<float>());backend.BindPassLevel(family,0,model);
    var passActor=control;passActor.Handle=0;passActor.Owner=13000;passActor.Family=family;passActor.AppearanceCount=0;passActor.Handle=backend.RegisterPassActor(ref passActor,Array.Empty<NativePassAppearance>());
    backend.BeginPacketCollection();backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(Array.Empty<NativePassQueryResult>(),0);
    var oracle=draw();var oracleDepth=backend.ReadbackShadow(0,256);backend.RemovePassResource(2,passActor.Handle);backend.ClearPassFrame();

    ulong gpuModel=backend.RegisterGpuModel(new[]{part},false),gpuFamily=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{gpuModel});
    var actor=new NativeGpuSceneActor{Family=gpuFamily,Group=801,SourceCount=1,Input=input,Selector=new(){Other=-1}};actor.Input.Owner=13000;
    for(int i=0;i<128;i++)actor.Object[i]=placeholder[i];actor.Handle=backend.RegisterGpuActor(ref actor,Array.Empty<NativeGpuOpaqueAppearance>());
    backend.PublishGpuScene(2,0,0);uint epoch=14000;ulong publications=backend.GetGpuTopologyCounts()[5];
    byte[] Frame(){backend.BeginPacketCollection();var f=new NativeGpuOpaqueFrame{Epoch=++epoch,Coefficient=1,DistanceMult=1,Flags=3};backend.QueueGpuSceneFrame(ref f,gpuViews);backend.PublishGpuVisibility(Array.Empty<NativePassQueryResult>());return draw();}

    // One row holds the main-view reference (lowest group offset); the shadow-view reference overflows. The main image
    // must never go blank while the tables are too small.
    int grownAt=-1;
    for(int f=0;f<8;f++){
        var image=Frame();check(image.SequenceEqual(oracle),"an undersized frame still draws its main-view reference (frame "+f+")");
        if(grownAt<0&&backend.GetGpuTopologyCounts()[5]>publications)grownAt=f;
    }
    var sizing=backend.GetGpuReferenceSizing();string state="capacity "+sizing[0]+", worst "+sizing[1]+", observed "+sizing[2]+", peak "+sizing[3]+", last "+sizing[4]+", growths "+sizing[5]+", floor "+sizing[6];
    Console.WriteLine("reference sizing: "+state);
    check(sizing[6]==1&&sizing[2]==1,"the publication is visible-sized below its worst case ("+state+")");
    check(grownAt>=0&&grownAt<=4,"reference tables grow within four frames of overflowing (grew at frame "+grownAt+"; "+state+")");
    check(backend.GetGpuTopologyCounts()[5]==publications+1,"growth costs exactly one republication ("+(backend.GetGpuTopologyCounts()[5]-publications)+")");
    for(int slot=0;slot<2;slot++){check(Frame().SequenceEqual(oracle),"grown scene matches native colour in slot "+slot);check(backend.ReadbackShadow(0,256).SequenceEqual(oracleDepth),"grown scene matches native shadow depth in slot "+slot);}
    publications=backend.GetGpuTopologyCounts()[5];for(int f=0;f<6;f++)Frame();
    check(backend.GetGpuTopologyCounts()[5]==publications,"a stable scene does not keep growing");

    // A crowd far past the grown capacity: overflows again, grows again, then holds steady.
    var crowd=new ulong[64];
    for(int h=0;h<crowd.Length;h++){var extra=actor;extra.Handle=0;extra.Group=(ulong)(900+h);extra.Input.Owner=(uint)(13100+h);
        extra.Input.Translation[1]+=(h%8-3.5)*.01;crowd[h]=backend.RegisterGpuActor(ref extra,Array.Empty<NativeGpuOpaqueAppearance>());}
    publications=backend.GetGpuTopologyCounts()[5];byte[] last=null;int stable=0;
    for(int f=0;f<16&&stable<4;f++){var image=Frame();stable=last!=null&&image.SequenceEqual(last)?stable+1:0;last=image;}
    check(backend.GetGpuTopologyCounts()[5]>publications,"a crowd past capacity grows the tables again");
    check(stable>=4,"the grown crowd renders a stable image");
    publications=backend.GetGpuTopologyCounts()[5];for(int f=0;f<6;f++)Frame();
    check(backend.GetGpuTopologyCounts()[5]==publications,"the grown crowd does not keep republishing");
    foreach(var h in crowd)backend.RemoveGpuResource(2,h);backend.RemoveGpuResource(2,actor.Handle);backend.ClearGpuScene();
}
}
